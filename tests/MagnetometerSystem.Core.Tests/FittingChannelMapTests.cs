using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Tests;

public class FittingChannelMapTests
{
    private static int[]? Suggest(ProtocolConfig protocol, int groups) =>
        FittingChannelMap.Suggest(protocol.DerivedChannelNames, protocol.DerivedChannelUnits, groups);

    [Fact]
    public void IndependentOrder_UsesActualAxesAndRejectsUncertainIdentities()
    {
        string[] reversed = ["Y2", "Z1", "Y1", "X1", "Z2", "X2"];
        string[] units = Enumerable.Repeat("nT", 6).ToArray();
        var automatic = FittingChannelMap.Suggest(reversed, units, 2)!;
        Assert.Equal([5, 0, 4, 3, 2, 1], automatic);
        var (a, b) = FittingChannelMap.IdentifyProbes(reversed, units, automatic);
        Assert.Equal(FittedProbe.Probe2, a);
        Assert.Equal(FittedProbe.Probe1, b);
        // 手工交换完整分组仍能识别，混选或更换 XYZ 顺序则必须手填。
        var swapped = FittingChannelMap.IdentifyProbes(reversed, units, [3, 2, 1, 5, 0, 4]);
        Assert.Equal(FittedProbe.Probe1, swapped.First);
        Assert.Equal(FittedProbe.Probe2, swapped.Second);
        var custom = FittingChannelMap.IdentifyProbes(reversed, units, [3, 0, 1, 5, 2, 4]);
        Assert.Equal(FittedProbe.Manual, custom.First);
        Assert.Equal(FittedProbe.Manual, custom.Second);

        var first = new OrthogonalityParams { Name = "P", Probe = a };
        var second = new OrthogonalityParams { Name = "P", Probe = b };
        var resolved = FittingChannelMap.SuggestCorrection(reversed, units, first, second);
        Assert.Equal([5, 0, 4], resolved.First);
        Assert.Equal([3, 2, 1], resolved.Second);
        var numbered = FittingChannelMap.SuggestCorrection(reversed, units);
        Assert.Equal(resolved.Second, numbered.First);
        Assert.Equal(resolved.First, numbered.Second);
        var manual = FittingChannelMap.SuggestCorrection(reversed, units, new(), new());
        Assert.Null(manual.First);
        Assert.Null(manual.Second);
        var single = FittingChannelMap.SuggestCorrection(reversed, units, first, null);
        Assert.Equal([5, 0, 4], single.First);
        Assert.Null(single.Second);
    }

    [Fact]
    public void CorrectionOrdersAxesByProbeNumberAndRefusesUncertainMappings()
    {
        var cct5 = ProtocolConfig.CreateCct5Gradiometer();
        var map = FittingChannelMap.SuggestCorrection(cct5.DerivedChannelNames, cct5.DerivedChannelUnits);
        Assert.Equal([0, 2, 4], map.First);
        Assert.Equal([1, 3, 5], map.Second);
        var units = Enumerable.Repeat("nT", 6).ToArray();
        var reversed = FittingChannelMap.SuggestCorrection(["Hz2", "Hy2", "Hx2", "Hz1", "Hy1", "Hx1"], units);
        Assert.Equal([5, 4, 3], reversed.First);
        Assert.Equal([2, 1, 0], reversed.Second);
        Assert.Equal([2, 1, 0], FittingChannelMap.SuggestCorrection(["Bz", "By", "Bx"], units[..3]).First);

        // 只按磁场通道数兜底会在错轴时悄悄扣错偏移。
        foreach (var names in new string[][]
        {
            ["CH0", "CH1", "CH2", "CH3", "CH4", "CH5"],
            ["X1", "X2", "Y1", "Y2", "Z1", "Y2"],
            ["X1", "X2", "Y1", "Y2", "Z1", "V"],
            ["X1", "Bx1", "Y1", "By1", "Z1", "Bz1"]
        })
        {
            var uncertain = FittingChannelMap.SuggestCorrection(names, units);
            Assert.Null(uncertain.First);
            Assert.Null(uncertain.Second);
        }
        Assert.Null(FittingChannelMap.SuggestCorrection(["X", "Y", "Z"], ["nT", "nT", "uT"]).First);
        Assert.Null(FittingChannelMap.SuggestCorrection(["X", "Y", "Z"], ["nT", "nT"]).First);
    }

    [Fact]
    public void Suggest_DataCardFullFrame_PicksMagneticComponentsNotGradientsOrAttitude()
    {
        var protocol = ProtocolConfig.CreateZdzC08();   // 21 通道：X1..Z2、ΔX..ΔZ（nT）、GPS、加速度、陀螺、磁力仪（设备单位）、深度
        Assert.Equal(new[] { 0, 1, 2 }, Suggest(protocol, 1));
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, Suggest(protocol, 2));
    }

    [Fact]
    public void Suggest_Cct5InterleavedOrder_GroupsByProbe()
    {
        // CCT-5 的通道顺序是 X1、X2、Y1、Y2、Z1、Z2、ADC6、ADC7：按顺序取前三个会得到 X1、X2、Y1。
        var protocol = ProtocolConfig.CreateCct5Gradiometer();
        Assert.Equal(new[] { 0, 2, 4 }, Suggest(protocol, 1));
        Assert.Equal(new[] { 0, 2, 4, 1, 3, 5 }, Suggest(protocol, 2));
    }

    [Theory]
    [InlineData(new[] { "Bz", "By", "Bx" }, new[] { 2, 1, 0 })]           // 名称识别轴，不按顺序
    [InlineData(new[] { "温度", "X", "Y", "Z" }, new[] { 1, 2, 3 })]       // 非磁场通道跳过
    [InlineData(new[] { "Mag_X", "Mag_Y", "Mag_Z" }, new[] { 0, 1, 2 })]
    public void Suggest_RecognisesAxisLetters(string[] names, int[] expected)
    {
        var units = names.Select(n => n == "温度" ? "°C" : "nT").ToArray();
        Assert.Equal(expected, FittingChannelMap.Suggest(names, units, 1));
    }

    [Theory]
    [InlineData("Max", "May", "Maz")]
    [InlineData("Xaxis", "Yaxis", "Zaxis")]
    [InlineData("Lax", "Lay", "Laz")]
    public void Suggest_LongerWordsEndingInAxisLettersAreNotAxes(string a, string b, string c)
    {
        // 多一个看不出轴的磁场通道，排除“按顺序”的兜底：名称不能被当作 X / Y / Z 组。
        Assert.Null(FittingChannelMap.Suggest([a, b, c, "CH3"], ["nT", "nT", "nT", "nT"], 1));
        // 单个前缀字母仍然识别（Bx / By / Bz 是常见命名）。
        Assert.Equal(new[] { 0, 1, 2 }, FittingChannelMap.Suggest(["Bx", "By", "Bz", "CH3"], ["nT", "nT", "nT", "nT"], 1));
        Assert.Equal(new[] { 0, 1, 2 }, FittingChannelMap.Suggest(["Hx1", "Hy1", "Hz1", "CH3"], ["nT", "nT", "nT", "nT"], 1));
    }

    [Fact]
    public void Suggest_WithoutAxisNames_OnlyFillsInOrderWhenTheCountIsExact()
    {
        Assert.Equal(new[] { 0, 1, 2 }, FittingChannelMap.Suggest(["CH0", "CH1", "CH2"], ["nT", "nT", "nT"], 1));
        Assert.Equal(new[] { 1, 2, 3 }, FittingChannelMap.Suggest(["T", "CH1", "CH2", "CH3"], ["°C", "uT", "µT", "uT"], 1));
        Assert.Equal(Enumerable.Range(0, 6), FittingChannelMap.Suggest(
            Enumerable.Range(0, 7).Select(i => $"CH{i}").ToArray(), ["nT", "nT", "nT", "nT", "nT", "nT", "°C"], 2));
        // 多于所需、少于所需或单位不同：不截取前缀，交给用户选择。
        Assert.Null(FittingChannelMap.Suggest(["CH0", "CH1", "CH2", "CH3"], ["nT", "nT", "nT", "nT"], 1));
        Assert.Null(FittingChannelMap.Suggest(["CH0", "CH1"], ["nT", "nT"], 1));
        Assert.Null(FittingChannelMap.Suggest(["CH0", "CH1", "CH2"], ["nT", "uT", "nT"], 1));
        Assert.Null(FittingChannelMap.Suggest(["CH0", "CH1", "CH2"], ["nT", "", "nT"], 1));
        Assert.Null(FittingChannelMap.Suggest(["X", "Y", "Z"], ["nT", "nT"], 1));
    }

    [Fact]
    public void Suggest_ProbeMustShareOneUnit()
    {
        Assert.Null(FittingChannelMap.Suggest(["X", "Y", "Z", "T"], ["nT", "uT", "nT", "nT"], 1));
        Assert.Equal(new[] { 3, 4, 5 }, FittingChannelMap.Suggest(
            ["X1", "Y1", "Z1", "X2", "Y2", "Z2"], ["nT", "uT", "nT", "nT", "nT", "nT"], 1));
    }

    [Fact]
    public void NullNamesOrUnitsAreTreatedAsUnknown()
    {
        string[] names = [null!, "X", "Y", "Z"];
        string[] units = ["nT", null!, "nT", "nT"];
        // 单位为 null 的 X 不算磁场通道；剩下恰好 3 个同单位磁场通道，按顺序分配（不抛异常）。
        Assert.Equal(new[] { 0, 2, 3 }, FittingChannelMap.Suggest(names, units, 1));
        Assert.Equal(new[] { 1, 2, 3 }, FittingChannelMap.Suggest(names, ["°C", "nT", "nT", "nT"], 1));
        Assert.Contains("单位", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([1, 2, 3], units, 1)).Message);
    }

    [Fact]
    public void FromJson_ExplicitNullChannelTextBecomesEmpty()
    {
        var protocol = ProtocolConfig.CreateCct5Gradiometer();
        var json = System.Text.RegularExpressions.Regex.Replace(protocol.ToJson(), @"""Unit"": ""nT""", @"""Unit"": null");
        json = json.Replace(@"""Name"": ""X1""", @"""Name"": null");
        var ascii = ProtocolConfig.CreateDefaultAsciiTriaxial().ToJson().Replace(@"""Unit"": ""nT""", @"""Unit"": null");

        var restored = ProtocolConfig.FromJson(json)!;
        var restoredAscii = ProtocolConfig.FromJson(ascii)!;

        restored.Validate();
        Assert.All(restored.DerivedChannelUnits, unit => Assert.Equal("", unit));
        Assert.Equal("", restored.DerivedChannelNames[0]);
        Assert.All(restoredAscii.DerivedChannelUnits, unit => Assert.Equal("", unit));
    }

    [Fact]
    public void Validate_ReturnsUnitOrExplainsTheProblem()
    {
        string[] units = ["nT", "µT", "uT", "uT", "°C", "nT"];
        Assert.Equal("uT", FittingChannelMap.Validate([1, 2, 3], units, 1));
        Assert.Contains("各选一个", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([1, 2, -1], units, 1)).Message);
        Assert.Contains("各选一个", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([1, 2, 6], units, 1)).Message);
        Assert.Contains("各选一个", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([1, 2, 3], units, 2)).Message);
        Assert.Contains("重复", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([1, 2, 2], units, 1)).Message);
        Assert.Contains("单位", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([0, 1, 2], units, 1)).Message);
        Assert.Contains("单位", Assert.Throws<ArgumentException>(() => FittingChannelMap.Validate([2, 3, 4], units, 1)).Message);
    }
}
