using System.Text;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Tests;

/// <summary>命令参数在构帧前按各自定义核对类型、范围和有限性；合法值的输出字节不变。</summary>
public class CommandParameterValidationTests
{
    private static DeviceCommand Find(IEnumerable<CommandGroup> groups, string name) =>
        groups.SelectMany(g => g.Commands).Single(c => c.Name == name);

    /// <summary>与界面相同：全部参数都有值，按编码方式构帧。</summary>
    private static byte[] Build(DeviceCommand cmd, params (string Key, string Value)[] changes)
    {
        var values = cmd.Parameters.ToDictionary(p => p.Key, p => p.DefaultValue);
        foreach (var (key, value) in changes) values[key] = value;
        return cmd.Encoding switch
        {
            CommandEncoding.AsciiTemplate => CommandFrameBuilder.BuildAsciiBytes(cmd, values),
            CommandEncoding.CtmbsRequest => Ctmbs3X2000FrameBuilder.BuildRequestBytes(cmd, values),
            _ => CommandFrameBuilder.BuildBinaryFrame(cmd, values).FullBytes,
        };
    }

    private static DeviceCommand One(CommandEncoding encoding, CommandParameter parameter)
    {
        parameter.Key = "v";
        if (parameter.Name.Length == 0) parameter.Name = "参数甲";
        return new() { Name = "测试", Encoding = encoding, Template = encoding == CommandEncoding.AsciiTemplate ? "SET {v}" : "set",
            AppendNewline = false, Parameters = [parameter] };
    }

    private static string Rejected(DeviceCommand cmd, params (string Key, string Value)[] changes) =>
        Assert.Throws<FormatException>(() => Build(cmd, changes)).Message;

    // ---- 非法值 ----

    [Theory]
    [InlineData("n/a")]
    [InlineData("")]
    [InlineData("0.0999")]
    [InlineData("500.0001")]
    [InlineData("-1")]
    [InlineData("1e999")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1,5")]
    [InlineData("100 ")]
    [InlineData("100\r\nRESET")]
    public void AsciiSampleRate_RejectsWithNameAndRange(string value)
    {
        var message = Rejected(Find(CommandCatalog.CreateDefault().Groups, "设置采样率 (ASCII)"), ("rate", value));
        Assert.Contains("采样率", message);
        Assert.Contains("0.1 ~ 500", message);
    }

    [Theory]
    [InlineData("sensitivity", "1e999", "灵敏度")]
    [InlineData("sensitivity", "NaN", "灵敏度")]
    [InlineData("zero", "-Infinity", "零点")]
    [InlineData("zero", "abc", "零点")]
    [InlineData("ch", "6", "通道号")]
    [InlineData("ch", "", "通道号")]
    public void ZdzSensitivity_RejectsInvalidParameterByName(string key, string value, string name) =>
        Assert.Contains(name, Rejected(Find(ProtocolConfig.CreateZdzC08().Commands, "设置磁场灵敏度和零点"), (key, value)));

    [Fact]
    public void Float32_OverflowToInfinityIsRejected()
    {
        var cmd = Find(CommandCatalog.CreateDefault().Groups, "设置采样率 (二进制)");
        Assert.Contains("采样率", Rejected(cmd, ("rate", "1e39")));
    }

    [Theory]
    [InlineData(CommandParameterType.U8, "256", "0 ~ 255")]
    [InlineData(CommandParameterType.U8, "-1", "0 ~ 255")]
    [InlineData(CommandParameterType.I8, "-129", "-128 ~ 127")]
    [InlineData(CommandParameterType.U16, "65536", "0 ~ 65535")]
    [InlineData(CommandParameterType.I16, "32768", "-32768 ~ 32767")]
    [InlineData(CommandParameterType.U32, "4294967296", "0 ~ 4294967295")]
    [InlineData(CommandParameterType.I32, "2147483648", "-2147483648 ~ 2147483647")]
    [InlineData(CommandParameterType.U16, "1.5", "0 ~ 65535")]
    public void IntegerTypes_UseTypeLimitsInEveryEncoding(CommandParameterType type, string value, string range)
    {
        foreach (var encoding in new[] { CommandEncoding.BinaryFrame, CommandEncoding.AsciiTemplate })
        {
            var message = Rejected(One(encoding, new() { Type = type }), ("v", value));
            Assert.Contains("参数甲", message);
            Assert.Contains(range, message);
        }
    }

    [Fact]
    public void DeclaredRangeAppliesToBinaryAndCtmbsFrames()
    {
        var binary = One(CommandEncoding.BinaryFrame, new() { Type = CommandParameterType.U16, Min = 10, Max = 20 });
        Assert.Contains("10 ~ 20", Rejected(binary, ("v", "21")));
        Assert.Equal([10, 0], Build(binary, ("v", "10")));
        Assert.Equal([20, 0], Build(binary, ("v", "20")));

        var ctmbs = One(CommandEncoding.CtmbsRequest, new() { Type = CommandParameterType.Int, Min = 0, Max = 5 });
        ctmbs.Parameters.Insert(0, new() { Name = "设备ID", Key = "deviceId", DefaultValue = "X1" });
        Assert.Contains("0 ~ 5", Rejected(ctmbs, ("v", "6")));
        Assert.Contains("参数甲", Rejected(ctmbs, ("v", "x")));
        Assert.Equal("GET /11+X1+set+5 /http/1.1", Encoding.UTF8.GetString(Build(ctmbs, ("v", "5"))));
    }

    [Fact]
    public void OneSidedRangeIsReportedAsDeclared()
    {
        Assert.Contains("不小于 1", Rejected(One(CommandEncoding.AsciiTemplate, new() { Type = CommandParameterType.Double, Min = 1 }), ("v", "0")));
        Assert.Contains("不大于 1", Rejected(One(CommandEncoding.AsciiTemplate, new() { Type = CommandParameterType.Double, Max = 1 }), ("v", "2")));
    }

    [Fact]
    public void TextParameterWithDeclaredRangeMustBeANumberInRange()
    {
        // 编辑器新增的 ASCII 参数默认是“文本”，用户填了 Min/Max 就按声明的范围核对。
        var cmd = One(CommandEncoding.AsciiTemplate, new() { Type = CommandParameterType.String, Min = 1, Max = 9 });
        Assert.Contains("1 ~ 9", Rejected(cmd, ("v", "10")));
        Assert.Contains("1 ~ 9", Rejected(cmd, ("v", "abc")));
        Assert.Equal("SET 9", Encoding.UTF8.GetString(Build(cmd, ("v", "9"))));
    }

    [Fact]
    public void EnumValuesOutsideTheDefinitionAreRejected()
    {
        var options = One(CommandEncoding.AsciiTemplate, new() { Type = CommandParameterType.Enum, EnumOptions = ["ON", "OFF"] });
        var message = Rejected(options, ("v", "MAYBE"));
        Assert.Contains("参数甲", message);
        Assert.Contains("ON、OFF", message);
        Assert.Equal("SET OFF", Encoding.UTF8.GetString(Build(options, ("v", "OFF"))));
        // 采样率标识 7 不在协议表中；表中的数值仍可直接写。
        var rate = Find(ProtocolConfig.CreateZdzC08().Commands, "修改采样率");
        Assert.Contains("采样率", Rejected(rate, ("rate", "7")));
        Assert.Equal(0x32, Build(rate, ("rate", "50"))[^1]);
    }

    [Theory]
    [InlineData("0G")]
    [InlineData("ABC")]
    public void HexBytesRejectInvalidTextByName(string value) =>
        Assert.Contains("开始UTC", Rejected(Find(ProtocolConfig.CreateZdzC08().Commands, "选取数据时间"), ("start", value), ("end", "02DC15D2")));

    [Fact]
    public void UnknownParameterTypeIsRejectedInsteadOfSilentlyOmitted() =>
        Assert.Contains("参数甲", Rejected(One(CommandEncoding.BinaryFrame, new() { Type = (CommandParameterType)99 }), ("v", "1")));

    // ---- 没有声明范围：不编造范围 ----

    [Theory]
    [InlineData(CommandParameterType.Double, "-1.5e300")]
    [InlineData(CommandParameterType.Int, "3000000000")]
    [InlineData(CommandParameterType.String, "任意 文本")]
    [InlineData(CommandParameterType.String, "")]
    [InlineData(CommandParameterType.Enum, "FREE")]
    public void WithoutDeclaredRangeTextIsSentUnchanged(CommandParameterType type, string value) =>
        Assert.Equal("SET " + value, Encoding.UTF8.GetString(Build(One(CommandEncoding.AsciiTemplate, new() { Type = type }), ("v", value))));

    // ---- 合法值逐字节 ----

    [Theory]
    [InlineData("0.1")]
    [InlineData("500")]
    [InlineData("100")]
    public void AsciiSampleRate_BoundaryBytes(string value) =>
        Assert.Equal(Encoding.ASCII.GetBytes($"SET_RATE {value}\r\n"),
            Build(Find(CommandCatalog.CreateDefault().Groups, "设置采样率 (ASCII)"), ("rate", value)));

    [Theory]
    [InlineData(CommandParameterType.U8, "255", "FF")]
    [InlineData(CommandParameterType.I8, "-128", "80")]
    [InlineData(CommandParameterType.U16, "65535", "FF FF")]
    [InlineData(CommandParameterType.I16, "-32768", "00 80")]
    [InlineData(CommandParameterType.U32, "4294967295", "FF FF FF FF")]
    [InlineData(CommandParameterType.I32, "-2147483648", "00 00 00 80")]
    [InlineData(CommandParameterType.Float32, "3.4028235E+38", "FF FF 7F 7F")]
    [InlineData(CommandParameterType.Float64, "1.7976931348623157E+308", "FF FF FF FF FF FF EF 7F")]
    [InlineData(CommandParameterType.U8, " 7 ", "07")]
    public void BinaryTypeLimits_Bytes(CommandParameterType type, string value, string expected) =>
        Assert.Equal(expected, CommandFrameBuilder.ToHexString(Build(One(CommandEncoding.BinaryFrame, new() { Type = type }), ("v", value))));

    [Fact]
    public void Float32DeclaredBoundaryIsNotRejectedByRounding()
    {
        // 0.1 编成 Float32 后略大于 0.1，按输入值核对范围。
        var cmd = One(CommandEncoding.BinaryFrame, new() { Type = CommandParameterType.Float32, Max = 0.1 });
        Assert.Equal("CD CC CC 3D", CommandFrameBuilder.ToHexString(Build(cmd, ("v", "0.1"))));
    }

    /// <summary>全部内置命令的默认参数字节（改动前后都必须一致）。</summary>
    [Theory]
    [InlineData("查询状态", "47 45 54 5F 53 54 41 54 55 53 0D 0A")]
    [InlineData("读取序列号", "47 45 54 5F 53 4E 0D 0A")]
    [InlineData("软件复位", "52 45 53 45 54 0D 0A")]
    [InlineData("开始采集", "53 54 41 52 54 0D 0A")]
    [InlineData("停止采集", "53 54 4F 50 0D 0A")]
    [InlineData("设置采样率 (ASCII)", "53 45 54 5F 52 41 54 45 20 31 30 30 0D 0A")]
    [InlineData("设置采样率 (二进制)", "AA 55 00 00 C8 42 D7 D5 55 AA")]
    [InlineData("修改采样率", "CC F4 00 00 00 19")]
    [InlineData("修改波特率", "CC F5 00 00 00 03")]
    [InlineData("修改存储抽点率", "CC F6 00 00 00 01")]
    [InlineData("设置磁场灵敏度和零点", "CC 57 4D 4B 00 00 00 00 00 00 00 00 F0 3F 00 00 00 00 00 00 00 00")]
    [InlineData("查询磁场灵敏度和零点", "CC 52 4D 4B 00 00")]
    public void BuiltInCommands_DefaultBytesUnchanged(string name, string expected)
    {
        var command = CommandCatalog.CreateDefault().Groups.SelectMany(g => g.Commands)
            .Concat(ProtocolConfig.CreateZdzC08().Commands.SelectMany(g => g.Commands)).First(c => c.Name == name);
        Assert.Equal(expected, CommandFrameBuilder.ToHexString(Build(command)));
    }

    [Theory]
    [InlineData("登录", "GET /42+X122PWZK0000+lin+administrator+01234567 /http/1.1\n")]
    [InlineData("启动实时推送", "GET /21+X122PWZK0000+dat+0 /http/1.1\n")]
    [InlineData("停止实时推送", "GET /19+X122PWZK0000+stp /http/1.1\n")]
    public void CtmbsCommands_DefaultBytesUnchanged(string name, string expected) =>
        Assert.Equal(expected, Encoding.UTF8.GetString(Build(Find(ProtocolConfig.CreateCtmbs3X2000().Commands, name))));

    // ---- 命令定义与枚举选项的范围（Issue #36 复核）----

    /// <summary>全部内置命令的定义都合法；有可选项的参数，每个选项都能构帧。</summary>
    [Fact]
    public void BuiltInCommandsAreNotBlockedByTheDefinitionRules()
    {
        ProtocolConfig[] presets =
        [
            ProtocolConfig.CreateDefaultAsciiTriaxial(), ProtocolConfig.CreateDefaultAsciiDualTriaxial(), ProtocolConfig.CreateDefaultBinaryTriaxial(),
            ProtocolConfig.CreateDefaultBinaryTriaxialSegments(), ProtocolConfig.CreateCct5Gradiometer(), ProtocolConfig.CreateZdzC08(),
            ProtocolConfig.CreateZdzC08MagneticOnly(), ProtocolConfig.CreateCtmbs3X2000(),
        ];
        var commands = CommandCatalog.CreateDefault().Groups.Concat(presets.SelectMany(p => p.Commands)).SelectMany(g => g.Commands).ToArray();
        Assert.True(commands.Length > 20);
        foreach (var command in commands)
        {
            Assert.Null(CommandDefinition.FindProblem(command, complete: true));
            // 必须由用户填写的 HEX 参数没有默认值，用等长的零代替。
            var values = command.Parameters.Where(p => p.Type == CommandParameterType.HexBytes)
                .Select(p => (p.Key, string.Concat(Enumerable.Repeat("00", p.ByteLength!.Value)))).ToArray();
            Assert.NotEmpty(Build(command, values));
            foreach (var parameter in command.Parameters)
                foreach (var choice in parameter.EnumMap)
                    Assert.NotEmpty(Build(command, [.. values, (parameter.Key, choice.Label)]));
        }
    }

    [Theory]
    [InlineData(CommandEncoding.BinaryFrame)]
    [InlineData(CommandEncoding.AsciiTemplate)]
    [InlineData(CommandEncoding.CtmbsRequest)]
    public void UndefinedEnumsInACommand_AreRejectedByName(CommandEncoding encoding)
    {
        DeviceCommand Command()
        {
            var command = One(encoding, new() { Type = CommandParameterType.U16 });
            command.Parameters.Insert(0, new() { Name = "设备ID", Key = "deviceId", DefaultValue = "1", Type = CommandParameterType.U8 });
            return command;
        }
        Build(Command(), ("v", "4660")); // 对照：没有改动时可以构帧

        var checksum = Command(); checksum.Checksum = (ChecksumKind)99;
        Assert.Contains("Checksum", Rejected(checksum, ("v", "4660")));
        var endian = Command(); endian.Parameters[1].Endian = (Endianness)99;
        Assert.Contains("Endian", Rejected(endian, ("v", "4660")));
        var type = Command(); type.Parameters[1].Type = (CommandParameterType)99;
        Assert.Contains("参数甲", Rejected(type, ("v", "4660")));
        var undefined = Command(); undefined.Encoding = (CommandEncoding)99;
        Assert.Contains("Encoding", Rejected(undefined, ("v", "4660")));
    }

    [Fact]
    public void EnumOptionsStillHaveToBeInsideTheDeclaredRange()
    {
        var cmd = One(CommandEncoding.AsciiTemplate, new() { Type = CommandParameterType.Enum, EnumOptions = ["1", "50", "AUTO"], Max = 10 });
        Assert.Contains("不大于 10", Rejected(cmd, ("v", "50")));
        Assert.Equal("SET 1", Encoding.UTF8.GetString(Build(cmd, ("v", "1"))));
        Assert.Equal("SET AUTO", Encoding.UTF8.GetString(Build(cmd, ("v", "AUTO")))); // 定义里写明的文字选项没有大小可比

        var map = One(CommandEncoding.BinaryFrame, new() { Type = CommandParameterType.U8, EnumMap = [new("低", 1), new("高", 50)], Max = 10 });
        Assert.Contains("10", Rejected(map, ("v", "高")));
        Assert.Equal([1], Build(map, ("v", "低")));
    }

    [Fact]
    public void CtmbsRequestSendsTheMappedValueNotTheLabel()
    {
        var cmd = One(CommandEncoding.CtmbsRequest, new() { Type = CommandParameterType.String, EnumMap = [new("快速", 5)] });
        cmd.Parameters.Insert(0, new() { Name = "设备ID", Key = "deviceId", DefaultValue = "X1" });
        Assert.Equal("GET /11+X1+set+5 /http/1.1", Encoding.UTF8.GetString(Build(cmd, ("v", "快速"))));

        // 设备 ID 是文本：下拉选项只供选择，不转换成数值。
        cmd.Parameters[0].EnumMap = [new("X1", 7)];
        Assert.Equal("GET /11+X1+set+5 /http/1.1", Encoding.UTF8.GetString(Build(cmd, ("v", "快速"))));
    }

    /// <summary>无穷大和非数字的上下限不能保存成 JSON，也不能当作范围。</summary>
    [Theory]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(null, double.NegativeInfinity)]
    [InlineData(double.NaN, null)]
    public void NonFiniteRange_IsAProblemOfTheDefinition(double? min, double? max)
    {
        var command = One(CommandEncoding.AsciiTemplate, new() { Key = "a", Name = "电流", Min = min, Max = max });
        Assert.Contains("电流", CommandDefinition.FindProblem(command, complete: false));
        Assert.Contains("有限", CommandDefinition.FindProblem(command, complete: true));
    }
}
