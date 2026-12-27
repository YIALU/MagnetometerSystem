using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.Core.Tests;

public class CalibrationCsvImporterTests
{
    private static void AssertSamples(IReadOnlyList<double[]> actual, params double[][] expected)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i]);
    }

    [Fact]
    public void HeaderAliasesLocateAxesByNameInAnyOrderAndCase()
    {
        var result = CalibrationCsvImporter.Parse(["time,BZ,bx,by", "0.1,3,1,2", "0.2,6,4,5", "", "bad,row"], dual: false);

        AssertSamples(result.First, [1, 2, 3], [4, 5, 6]);
        Assert.Empty(result.Second);
        Assert.Equal(1, result.SkippedLines);   // 空行不计入跳过数
    }

    [Fact]
    public void ChannelNumberAliasesAreAcceptedAsHeaders()
    {
        var result = CalibrationCsvImporter.Parse(["CH2,CH0,CH1", "3,1,2"], dual: false);

        AssertSamples(result.First, [1, 2, 3]);
    }

    [Fact]
    public void HeaderWithoutAnAxisColumnSkipsEveryRow()
    {
        var result = CalibrationCsvImporter.Parse(["x,y,temp", "1,2,3", "4,5,6"], dual: false);

        Assert.Empty(result.First);
        Assert.Equal(2, result.SkippedLines);
    }

    [Fact]
    public void WithoutHeaderANonNumericFirstColumnIsTreatedAsTimestamp()
    {
        var result = CalibrationCsvImporter.Parse(["2026-10-10T08:00:00,1.5,-2.5,3e2", "1,2,3"], dual: false);

        AssertSamples(result.First, [1.5, -2.5, 300], [1, 2, 3]);
        Assert.Equal(0, result.SkippedLines);
    }

    [Fact]
    public void CommaSemicolonTabAndExponentsAreAccepted()
    {
        var result = CalibrationCsvImporter.Parse(["1;2;3", "4\t5\t6", "7, 8 ;\t9", "1e-3,-2E+2,.5"], dual: false);

        AssertSamples(result.First, [1, 2, 3], [4, 5, 6], [7, 8, 9], [0.001, -200, 0.5]);
        Assert.Equal(0, result.SkippedLines);
    }

    [Fact]
    public void FirstLineWithTooFewColumnsIsDataNotAHeader()
    {
        var result = CalibrationCsvImporter.Parse(["a,b", "1,2,3"], dual: false);

        AssertSamples(result.First, [1, 2, 3]);
        Assert.Equal(1, result.SkippedLines);
    }

    /// <summary>首行认得出轴名，就不能当成没有表头、按位置取值。</summary>
    [Theory]
    [InlineData("x,y", "1,2,3", false, "Z")]
    [InlineData("Z,Y", "3,2,1", false, "X")]
    [InlineData("X,Y,Z", "1,2,3,4,5,6", true, "X1")]
    [InlineData("Z1,X1,Y1", "3,1,2,6,4,5", true, "列数")]
    public void HeaderThatNamesOnlySomeAxes_IsNeverReadByPosition(string header, string row, bool dual, string missing)
    {
        var result = CalibrationCsvImporter.Parse([header, row, row], dual);
        Assert.Empty(result.First);
        Assert.Contains(missing, result.Error);
    }

    [Fact]
    public void DualWithoutHeaderNeedsSixColumnsAndKeepsTheFirstGroupWhenTheSecondIsInvalid()
    {
        var result = CalibrationCsvImporter.Parse(
            ["1,2,3,4,5,6", "1,2,3", "t,7,8,9,10,11,12", "13,14,15,x,17,18"], dual: true);

        AssertSamples(result.First, [1, 2, 3], [7, 8, 9], [13, 14, 15]);
        AssertSamples(result.Second, [4, 5, 6], [10, 11, 12]);
        Assert.Equal(1, result.SkippedLines);   // 只有 3 列的行在双三轴下整行跳过
    }

    [Fact]
    public void DualWithHeaderKeepsTheFirstGroupWhenSecondGroupColumnsAreMissing()
    {
        var result = CalibrationCsvImporter.Parse(["x1,y1,z1,x2,y2,z2", "1,2,3,4,5,6", "7,8,9,,,"], dual: true);

        AssertSamples(result.First, [1, 2, 3], [7, 8, 9]);
        AssertSamples(result.Second, [4, 5, 6]);
        Assert.Equal(0, result.SkippedLines);
    }

    [Fact]
    public void RowsWithoutThreeValidValuesAreSkipped()
    {
        var result = CalibrationCsvImporter.Parse(["x,y,z", "1,2", "1,two,3"], dual: false);

        Assert.Empty(result.First);
        Assert.Equal(2, result.SkippedLines);
    }

    [Fact]
    public void EmptyInputYieldsNoSamples()
    {
        var result = CalibrationCsvImporter.Parse([], dual: true);

        Assert.Empty(result.First);
        Assert.Empty(result.Second);
        Assert.Equal(0, result.SkippedLines);
    }

    // ---- 缺列时保持列位置（Issue #35-05）----

    [Theory]
    [InlineData(',')]
    [InlineData('\t')]
    [InlineData(';')]
    public void EmptyAxisSkipsTheRowInsteadOfTakingTheNextColumn(char separator)
    {
        string Row(string text) => text.Replace(',', separator);
        var result = CalibrationCsvImporter.Parse(
            [Row("X,Y,Z,Temp"), Row("1,,3,25"), Row("1,2,,25"), Row(",2,3,25"), Row("4,5,6,25"), Row("7,8,9,")], dual: false);

        AssertSamples(result.First, [4, 5, 6], [7, 8, 9]);   // 温度缺失不影响三轴
        Assert.Equal(3, result.SkippedLines);
    }

    [Fact]
    public void DualRowsNeverFillAnAxisFromTheOtherProbeOrTemperature()
    {
        var result = CalibrationCsvImporter.Parse(
            ["X1,Y1,Z1,X2,Y2,Z2,Temp", "1,2,,4,5,6,25", "1,2,3,4,,6,25", "7,8,9,10,11,12,25"], dual: true);

        AssertSamples(result.First, [1, 2, 3], [7, 8, 9]);
        AssertSamples(result.Second, [10, 11, 12]);
        Assert.Equal(1, result.SkippedLines);
    }

    [Fact]
    public void WithoutHeaderMissingAxesDoNotShiftLaterColumns()
    {
        // 没有时间戳列：第一列为空或无法解析是缺 X，不能当成时间戳跳过后用温度补 Z。
        var plain = CalibrationCsvImporter.Parse(
            ["1,2,3,25", "4,5,6,25", "1,,3,25", ",2,3,25", "--,2,3,25"], dual: false);
        AssertSamples(plain.First, [1, 2, 3], [4, 5, 6]);
        Assert.Equal(3, plain.SkippedLines);

        var timestamped = CalibrationCsvImporter.Parse(
            ["2026-01-01 08:00:00,1,2,3,25", "2026-01-01 08:00:01,,2,3,25", "2026-01-01 08:00:02,1,2,,25"], dual: false);
        AssertSamples(timestamped.First, [1, 2, 3]);
        Assert.Equal(2, timestamped.SkippedLines);

        var dual = CalibrationCsvImporter.Parse(["1,2,3,4,5,6,25", "1,2,,4,5,6,25"], dual: true);
        AssertSamples(dual.First, [1, 2, 3]);
        AssertSamples(dual.Second, [4, 5, 6]);
    }

    [Fact]
    public void WithoutHeaderAmbiguousFirstColumnIsRejectedInsteadOfShifted()
    {
        // 写坏的 X 占多数：不能据此认定首列是时间戳，把正常行移成 [2, 3, 25]。
        var ambiguous = CalibrationCsvImporter.Parse(["1,2,3,25", "--,2,3,25", "--,2,3,25"], dual: false);
        Assert.Empty(ambiguous.First);
        Assert.Equal(3, ambiguous.SkippedLines);

        // 首列多数是日期时才有依据：个别写成数值的时间戳不影响三轴的位置。
        var dated = CalibrationCsvImporter.Parse(
            ["2026-01-01 08:00:00,1,2,3", "2026-01-01 08:00:01,4,5,6", "45000.5,7,8,9"], dual: false);
        AssertSamples(dated.First, [1, 2, 3], [4, 5, 6], [7, 8, 9]);
    }

    [Fact]
    public void RowsAreSplitOnlyByTheHeaderSeparator()
    {
        // 小数逗号不能被拆成两列，把 5 当成 Y；写法一致时按小数读入。
        var result = CalibrationCsvImporter.Parse(["X;Y;Z", "1,5;2,5;3,5", "1;2;3"], dual: false);

        AssertSamples(result.First, [1.5, 2.5, 3.5], [1, 2, 3]);
        Assert.Equal(0, result.SkippedLines);
    }

    [Fact]
    public void NonFiniteValuesCountAsMissing()
    {
        var result = CalibrationCsvImporter.Parse(["x,y,z", "NaN,2,3", "1,Infinity,3", "1,2,3"], dual: false);

        AssertSamples(result.First, [1, 2, 3]);
        Assert.Equal(2, result.SkippedLines);
    }

    // ---- 表头带单位（Issue #36-20）----

    [Fact]
    public void HeaderUnitsAreIgnoredWhenLocatingAxes()
    {
        var single = CalibrationCsvImporter.Parse(
            ["Timestamp,\"Temp, board [°C]\",X [nT],Y [nT],Z [nT]", "2026-01-01 08:00:00.000,25,1,2,3"], dual: false);
        AssertSamples(single.First, [1, 2, 3]);

        var dual = CalibrationCsvImporter.Parse(
            ["Timestamp,X1 [uT],X2 [uT],Y1 [uT],Y2 [uT],Z1 [uT],Z2 [uT]", "t,1,4,2,5,3,6"], dual: true);
        AssertSamples(dual.First, [1, 2, 3]);
        AssertSamples(dual.Second, [4, 5, 6]);
    }

    // ---- 没有表头、分号分隔、逗号作小数点 ----

    [Fact]
    public void SemicolonFileWithDecimalCommas_IsReadCorrectly()
    {
        var single = CalibrationCsvImporter.Parse(["1,5;-2,5;3,25E2", "4;5;6", "--;7,5;8,5", "7,5;;8,5"], dual: false);
        Assert.Null(single.Error);
        AssertSamples(single.First, [1.5, -2.5, 325], [4, 5, 6]);
        Assert.Equal(2, single.SkippedLines);

        var dual = CalibrationCsvImporter.Parse(["1,5;2,5;3,5;4,5;5,5;6,5"], dual: true);
        AssertSamples(dual.First, [1.5, 2.5, 3.5]);
        AssertSamples(dual.Second, [4.5, 5.5, 6.5]);

        var quoted = CalibrationCsvImporter.Parse(["\"1,5\";\"2,5\";\"3,5\""], dual: false);
        AssertSamples(quoted.First, [1.5, 2.5, 3.5]);
    }

    [Theory]
    [InlineData("07.10.2026 08:00:00")]
    [InlineData("2026-10-07 08:00:00,123")]
    [InlineData("2026-10-07T08:00:00")]
    public void SemicolonFileWithDecimalCommas_KeepsTimestampAndExtraColumnsInPlace(string time)
    {
        var result = CalibrationCsvImporter.Parse([$"{time};48123,456;2,5;3,5;25,1", $"{time};4,5;5,5;6,5;25,2"], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [48123.456, 2.5, 3.5], [4.5, 5.5, 6.5]);
    }

    [Theory]
    [InlineData("1,234;2,345;3,456")]                 // 小数点还是千位分隔符
    [InlineData("1.234,5;2,5;3,5")]                   // 同时有点和逗号
    [InlineData("1,5;2.5;3")]                         // 两种小数点
    [InlineData("1,5;2,5")]                           // 按分号只有两列，按逗号有四列
    [InlineData("1,5;2,5;3,5|1,2,3")]                 // 有的行没有分号
    [InlineData("1,5;2,5;3,5|1,2,3;4,5,6")]           // 同一文件里两种写法
    public void SemicolonAndCommaThatCannotBeTold_AreRejectedWithAReason(string text)
    {
        var result = CalibrationCsvImporter.Parse(text.Split('|'), dual: false);
        Assert.Empty(result.First);
        Assert.Contains("小数点", result.Error);
        Assert.Contains("表头", result.Error);
    }

    [Fact]
    public void DecimalCommaFileWithTooFewColumnsForDual_IsRejectedInsteadOfSplitIntoSix()
    {
        var result = CalibrationCsvImporter.Parse(["1,5;2,5;3,5"], dual: true);
        Assert.Empty(result.First);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void SemicolonsBetweenCommaSeparatedGroups_StillSplitOnBoth()
    {
        var grouped = CalibrationCsvImporter.Parse(["1,2,3;4,5,6"], dual: true);
        AssertSamples(grouped.First, [1, 2, 3]);
        AssertSamples(grouped.Second, [4, 5, 6]);
        AssertSamples(CalibrationCsvImporter.Parse(["2026-10-07 08:00:00;1,2,3"], dual: false).First, [1, 2, 3]);
    }

    // ---- 制表符分隔、逗号作小数点（没有表头），以及有表头的小数逗号 ----

    [Fact]
    public void TabFileWithDecimalCommas_IsReadCorrectly()
    {
        var single = CalibrationCsvImporter.Parse(["28000,5\t-2500,2\t42000,1", "28001\t-2500,25\t4,2E4", "--\t7,5\t8,5"], dual: false);
        Assert.Null(single.Error);
        AssertSamples(single.First, [28000.5, -2500.2, 42000.1], [28001, -2500.25, 42000]);
        Assert.Equal(1, single.SkippedLines);

        // 只有一列带小数：以前按逗号多拆一列，得到 28000、-2500、2。
        var partial = CalibrationCsvImporter.Parse(["28000\t-2500,2\t42000"], dual: false);
        AssertSamples(partial.First, [28000, -2500.2, 42000]);

        var dual = CalibrationCsvImporter.Parse(["1,5\t2,5\t3,5\t4,5\t5,5\t6,5"], dual: true);
        AssertSamples(dual.First, [1.5, 2.5, 3.5]);
        AssertSamples(dual.Second, [4.5, 5.5, 6.5]);
    }

    [Theory]
    [InlineData("07.10.2026 08:00:00")]
    [InlineData("2026-10-07 08:00:00,123")]
    [InlineData("2026-10-07T08:00:00")]
    public void TabFileWithDecimalCommas_KeepsTimestampAndExtraColumnsInPlace(string time)
    {
        var result = CalibrationCsvImporter.Parse([$"{time}\t48123,456\t2,5\t3,5\t25,1", $"{time}\t4,5\t5,5\t6,5\t25,2"], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [48123.456, 2.5, 3.5], [4.5, 5.5, 6.5]);
    }

    [Theory]
    [InlineData("1,234\t2,345\t3,456")]                 // 小数点还是千位分隔符
    [InlineData("1.234,5\t2,5\t3,5")]                   // 同时有点和逗号
    [InlineData("1,5\t2.5\t3")]                         // 两种小数点
    [InlineData("1,5\t2,5")]                            // 按制表符只有两列，按逗号有四列
    [InlineData("1,5\t2,5\t3,5|1,2,3")]                 // 有的行没有制表符
    [InlineData("1,5\t2,5;3,5")]                        // 制表符和分号混用
    public void TabAndCommaThatCannotBeTold_AreRejectedWithAReason(string text)
    {
        var result = CalibrationCsvImporter.Parse(text.Split('|'), dual: false);
        Assert.Empty(result.First);
        Assert.Contains("小数点", result.Error);
        Assert.Contains("表头", result.Error);
    }

    /// <summary>时间里的毫秒逗号不能另拆出一列，把 123 当成 X。</summary>
    [Theory]
    [InlineData('\t')]
    [InlineData(';')]
    public void MillisecondCommaInTheTimestamp_DoesNotShiftTheAxes(char separator)
    {
        string Row(string text) => text.Replace('|', separator);
        var result = CalibrationCsvImporter.Parse(
            [Row("2026-10-07 08:00:00,123|1.5|2.5|3.5"), Row("2026-10-07 08:00:01,456|4|5|6")], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [1.5, 2.5, 3.5], [4, 5, 6]);

        // 数值之间用逗号分隔时，不能确定时间里的逗号是不是分隔符。
        var mixed = CalibrationCsvImporter.Parse([Row("2026-10-07 08:00:00,123|1,2,3")], dual: false);
        Assert.Empty(mixed.First);
        Assert.NotNull(mixed.Error);
    }

    [Theory]
    [InlineData(';')]
    [InlineData('\t')]
    public void HeaderFileWithDecimalCommas_IsReadByColumnName(char separator)
    {
        string Row(string text) => text.Replace('|', separator);
        var single = CalibrationCsvImporter.Parse(
            [Row("Time|Z [nT]|X [nT]|Y [nT]|Note"), Row("2026-10-07 08:00:00,123|42000,1|28000,5|-2500,2|ok, 1.5"), Row("t|3|1|2|")], dual: false);
        Assert.Null(single.Error);
        AssertSamples(single.First, [28000.5, -2500.2, 42000.1], [1, 2, 3]);
        Assert.Equal("nT", single.Unit);

        var dual = CalibrationCsvImporter.Parse([Row("X1|Y1|Z1|X2|Y2|Z2"), Row("1,5|2,5|3,5|4,5|5,5|6,5")], dual: true);
        AssertSamples(dual.First, [1.5, 2.5, 3.5]);
        AssertSamples(dual.Second, [4.5, 5.5, 6.5]);
    }

    [Fact]
    public void QuotedCommaInTheHeader_DoesNotSplitDecimalCommas()
    {
        // 以前表头里出现逗号就把数据也按逗号拆开，得到 5、2、5。
        var result = CalibrationCsvImporter.Parse(["X;Y;Z;\"Temp, board\"", "1,5;2,5;3,5;25,1"], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [1.5, 2.5, 3.5]);

        // 没有引号时，只有按分号才能找到三轴，数据的列数也与之相符，列名里的逗号不影响读取。
        var unquoted = CalibrationCsvImporter.Parse(["X;Y;Z;Temp, board", "1,5;2,5;3,5;25,1"], dual: false);
        Assert.Null(unquoted.Error);
        AssertSamples(unquoted.First, [1.5, 2.5, 3.5]);
    }

    [Fact]
    public void HeaderFileWithUndeterminedCommas_SkipsThoseRowsAndSaysWhy()
    {
        var result = CalibrationCsvImporter.Parse(["X;Y;Z", "1,234;2;3", "4;5;6"], dual: false);
        AssertSamples(result.First, [4, 5, 6]);
        Assert.Equal(1, result.SkippedLines);
        Assert.Contains("第 2 行", Assert.Single(result.SkippedDetails));
        Assert.Contains("逗号", result.SkippedDetails[0]);
    }

    /// <summary>逗号分隔、小数点的文件：制表符只是对齐用的空白，或与逗号同为分隔符时，结果与以前相同。</summary>
    [Theory]
    [InlineData("28000.5,-2500.2,42000.1")]
    [InlineData("28000.5,\t-2500.2,\t42000.1")]
    [InlineData("28000.5 ,\t-2500.2\t, 42000.1")]
    [InlineData("2026-10-07 08:00:00,28000.5,-2500.2,42000.1")]
    [InlineData("2026-10-07 08:00:00\t28000.5,-2500.2,42000.1")]
    [InlineData("28000.5,-2500.2,42000.1\t25")]
    public void CommaSeparatedDecimalPoints_AreUnchanged(string row)
    {
        var result = CalibrationCsvImporter.Parse([row, row], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [28000.5, -2500.2, 42000.1], [28000.5, -2500.2, 42000.1]);
        Assert.Equal(0, result.SkippedLines);
    }

    [Theory]
    [InlineData("28000,\t-2500,42000")]                 // 只有部分逗号后面补了制表符
    [InlineData("28000,-2500\t,42000")]
    public void CommaSeparatedIntegersWithTabPadding_AreUnchanged(string row) =>
        AssertSamples(CalibrationCsvImporter.Parse([row], dual: false).First, [28000, -2500, 42000]);

    // ---- 表头与数据用同一种分隔规则（Issue #35 复核）----

    /// <summary>与本软件导出时的转义一致：只有逗号、双引号和换行才加引号。</summary>
    private static string Exported(string name) =>
        name.IndexOfAny([',', '"']) >= 0 ? '"' + name.Replace("\"", "\"\"") + '"' : name;

    [Theory]
    [InlineData("Aux")]
    [InlineData("Aux,board")]
    [InlineData("Aux;board")]
    [InlineData("Aux\tboard")]
    [InlineData("Aux\"board")]
    [InlineData("\"Aux\";board")]
    [InlineData("a;b;c\td")]
    [InlineData("a;\"b,c\"\td")]
    [InlineData("Aux;5")]
    public void SeparatorsInsideAChannelName_DoNotShiftTheAxes(string name)
    {
        var single = CalibrationCsvImporter.Parse(
            [$"Timestamp,{Exported(name + " [V]")},X [nT],Y [nT],Z [nT],Temp [°C]", "2026-01-01 08:00:00.000,99,1,2,3,25", "2026-01-01 08:00:00.100,99,4,5,6,25"], dual: false);
        Assert.Null(single.Error);
        AssertSamples(single.First, [1, 2, 3], [4, 5, 6]);
        Assert.Equal(0, single.SkippedLines);
        Assert.Equal("nT", single.Unit);

        var dual = CalibrationCsvImporter.Parse(
            [$"Timestamp,X1,Y1,Z1,{Exported(name)},X2,Y2,Z2,Temp", "t,1,2,3,99,4,5,6,25"], dual: true);
        AssertSamples(dual.First, [1, 2, 3]);
        AssertSamples(dual.Second, [4, 5, 6]);
    }

    /// <summary>早期版本导出时不给名称加引号：表头比数据多出一列，不能把温度当成 Z。</summary>
    [Theory]
    [InlineData("Timestamp,Aux,board,X,Y,Z,Temp", "t,99,1,2,3,25")]
    [InlineData("X,Y,Z", "7,1,2,3")]                                  // 数据多一列：可能是没有写表头的序号
    [InlineData("Time,X,Y,Z", "2026-10-07 08:00:00,123,1,2,3")]       // 时间里的毫秒逗号
    [InlineData("X,Y,Z", "1,5,2,5,3,5")]                              // 小数逗号与分隔符相同
    public void HeaderThatDoesNotLineUpWithTheRows_IsRejectedWithAReason(string header, string row)
    {
        var result = CalibrationCsvImporter.Parse([header, row, row], dual: false);
        Assert.Empty(result.First);
        Assert.Contains("列数", result.Error);
    }

    [Fact]
    public void RowWithMoreColumnsThanTheHeader_IsSkippedInsteadOfShifted()
    {
        var result = CalibrationCsvImporter.Parse(["Time,X,Y,Z", "08:00:00,1,2,3", "08:00:00,123,4,5,6", "08:00:01,7,8,9,"], dual: false);
        AssertSamples(result.First, [1, 2, 3], [7, 8, 9]);   // 行尾多一个逗号不算多一列
        Assert.Contains("第 3 行", Assert.Single(result.SkippedDetails));
    }

    /// <summary>表头里时间与数值的分隔符不同、数据写法相同的文件，原来能读，继续能读。</summary>
    [Theory]
    [InlineData("Time;X,Y,Z", "t;1,2,3")]
    [InlineData("Time\tX,Y,Z", "t\t1,2,3")]
    [InlineData("X,\tY,\tZ", "1,\t2,\t3")]
    [InlineData("X;Y;Z;Note", "1;2;3;")]
    [InlineData("X\tY\tZ\t", "1\t2\t3")]     // 表头末尾多一个分隔符
    [InlineData("X,Y,Z,", "1,2,3")]
    [InlineData("X,Y,Z,", "1,2,3,")]
    public void HeadersAlreadySupported_StillWork(string header, string row)
    {
        var result = CalibrationCsvImporter.Parse([header, row, header.EndsWith("Note") ? "4;5;6;x" : row.Replace('1', '4').Replace('2', '5').Replace('3', '6')], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [1, 2, 3], [4, 5, 6]);
    }

    /// <summary>双三轴表头混用分隔符：六个轴名都写明时按名称取值，轴序和单位都不能丢。</summary>
    [Theory]
    [InlineData("Z1 [uT],X1 [uT],Y1 [uT],Z2 [uT];X2 [uT];Y2 [uT]", "3,1,2,6;4;5")]
    [InlineData("Time,Z1 [uT],X1 [uT],Y1 [uT],Z2 [uT];X2 [uT];Y2 [uT]", "t,3,1,2,6;4;5")]
    [InlineData("Time;Z1 [uT],X1 [uT],Y1 [uT]\tZ2 [uT],X2 [uT],Y2 [uT]", "t;3,1,2\t6,4,5")]
    public void DualHeaderWithMixedSeparators_IsReadByName(string header, string row)
    {
        var result = CalibrationCsvImporter.Parse([header, row, row], dual: true);
        Assert.Null(result.Error);
        AssertSamples(result.First, [1, 2, 3], [1, 2, 3]);
        AssertSamples(result.Second, [4, 5, 6], [4, 5, 6]);
        Assert.Equal("uT", result.Unit);
        Assert.Equal(0, result.SkippedLines);
    }

    [Fact]
    public void DualHeaderWithMixedSeparators_IsRejectedWhenItCannotBeVerified()
    {
        var units = CalibrationCsvImporter.Parse(["Z1 [uT],X1 [uT],Y1 [uT],Z2 [nT];X2 [nT];Y2 [nT]", "3,1,2,6;4;5"], dual: true);
        Assert.Contains("单位不同", units.Error);

        var columns = CalibrationCsvImporter.Parse(["Z1,X1,Y1,Z2;X2;Y2", "9,3,1,2,6;4;5"], dual: true);
        Assert.Empty(columns.First);
        Assert.Contains("列数", columns.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RowWithFewerColumnsThanTheHeader_IsSkippedWithAReason(bool dual)
    {
        // 漏写了 Aux 连同它的分隔符：缺的不是行尾，不能读成 5、6、25。
        var result = dual
            ? CalibrationCsvImporter.Parse(["Aux,X1,Y1,Z1,X2,Y2,Z2,Temp", "99,1,2,3,4,5,6,25", "1,2,3,4,5,6,25"], dual)
            : CalibrationCsvImporter.Parse(["Time,Aux,X,Y,Z,Temp", "t,99,1,2,3,25", "t,4,5,6,25"], dual);
        AssertSamples(result.First, [1, 2, 3]);
        Assert.Equal(1, result.SkippedLines);
        var detail = Assert.Single(result.SkippedDetails);
        Assert.Contains("第 3 行", detail);
        Assert.Contains("列", detail);
    }

    [Fact]
    public void ExtraSeparatorAfterTheHeader_DoesNotHideAMillisecondComma()
    {
        var result = CalibrationCsvImporter.Parse(["Time,X,Y,Z,", "08:00:00,123,1,2,3"], dual: false);
        Assert.Empty(result.First);
        Assert.Contains("列数", result.Error);
    }

    /// <summary>被跳过的行不能证明逗号是小数点：1,234 仍然分不清是 1.234 还是 1234。</summary>
    [Theory]
    [InlineData("X;Y;Z", "1,5;2,5;3,5;extra")]
    [InlineData("X;Y;Z", "1,5;abc;3,5")]
    [InlineData(null, "1,5;abc;3,5")]
    public void SkippedRows_DoNotDecideWhatACommaMeans(string? header, string skipped)
    {
        string[] rows = ["1,234;2,345;3,456", skipped];
        var result = CalibrationCsvImporter.Parse(header is null ? rows : [header, .. rows], dual: false);
        Assert.Empty(result.First);
        if (header is null) Assert.Contains("小数点", result.Error);
        else Assert.Equal(2, result.SkippedLines);
    }

    // ---- 混合拆分只看分隔符的位置和符号，不看能认出几个轴名（PR #62 复审）----

    /// <summary>通道名“Aux;X2”里的分号不是列分隔符：数据行没有它，或分号在别的列，都不能多拆出一个 X2，把温度当成 Z2。</summary>
    [Theory]
    [InlineData("Timestamp,Aux;X2 [uT],X1 [uT],Y1 [uT],Z1 [uT],Y2 [uT],Z2 [uT],Temp [°C],Flag", "2026-12-27 01:47:20.592,99,1,2,3,4,5,25,6")]
    [InlineData("Timestamp,Aux\tX2 [uT],X1 [uT],Y1 [uT],Z1 [uT],Y2 [uT],Z2 [uT],Temp [°C],Flag", "2026-12-27 01:47:20.592,99,1,2,3,4,5,25,6")]
    [InlineData("Time,Aux;X2 [uT],X1 [uT],Y1 [uT],Z1 [uT],Y2 [uT],Z2 [uT],Temp,Note", "t,99,1,2,3,4,5,25,a;b")]
    [InlineData("Time,Aux\tX2 [uT],X1 [uT],Y1 [uT],Z1 [uT],Y2 [uT],Z2 [uT],Temp,Note", "t,99,1,2,3,4,5,25,a\tb")]
    public void SeparatorInsideANameThatEndsWithAnAxis_DoesNotShiftTheSecondGroup(string header, string row)
    {
        var result = CalibrationCsvImporter.Parse([header, row, row], dual: true);
        Assert.Null(result.Error);
        AssertSamples(result.First, [1, 2, 3], [1, 2, 3]);
        Assert.Empty(result.Second);
        Assert.Contains("X2", result.SecondGroupDetails[0]);
        Assert.Equal("uT", result.Unit);
    }

    /// <summary>最后一个通道没有名称却有数值：列数对不上，说明怎样改正，不能错列。</summary>
    [Theory]
    [InlineData(';')]
    [InlineData('\t')]
    public void UnnamedLastColumnWithValues_IsRejectedInsteadOfShifted(char separator)
    {
        var result = CalibrationCsvImporter.Parse(
            [$"Timestamp,Aux{separator}X2 [uT],X1 [uT],Y1 [uT],Z1 [uT],Y2 [uT],Z2 [uT],Temp [°C],", "2026-12-27 01:47:20.592,99,1,2,3,4,5,25,6"], dual: true);
        Assert.Empty(result.First);
        Assert.Contains("列数", result.Error);
        Assert.Contains("没有名称", result.Error);
    }

    [Fact]
    public void RealAxisNamedElsewhere_WinsOverTheOneInsideAnotherName()
    {
        var result = CalibrationCsvImporter.Parse(
            ["Timestamp,Aux;X2 [uT],X1 [uT],Y1 [uT],Z1 [uT],Y2 [uT],Z2 [uT],Temp [°C],X2 [uT]", "2026-12-27 01:47:20.592,99,1,2,3,4,5,25,6"], dual: true);
        AssertSamples(result.First, [1, 2, 3]);
        AssertSamples(result.Second, [6, 4, 5]);
    }

    /// <summary>两种拆法都说得通而轴的位置不同，或表头与数据行的分隔符不一致时，拒绝并说明。</summary>
    [Theory]
    [InlineData(false, "A;X,X,Y,Z", "9;8,1,2,3")]
    [InlineData(true, "Time,Aux;X2,X1,Y1,Z1,Y2,Z2,Temp,Note", "t,99,1,2,3,4,5,25,ab|t,99;7,1,2,3,4,5,25,ab")]
    [InlineData(false, "Time;X,Y,Z", "t,1,2,3")]
    [InlineData(false, "Time;X,Y,Z", "t,1;2,3")]
    public void MixedSeparatorsThatDoNotAgree_AreRejectedWithAReason(bool dual, string header, string rows)
    {
        var result = CalibrationCsvImporter.Parse([header, .. rows.Split('|')], dual);
        Assert.Empty(result.First);
        Assert.Contains("分隔符", result.Error);
    }

    [Fact]
    public void RowWhoseSeparatorsDifferFromAMixedHeader_IsSkippedWithAReason()
    {
        var result = CalibrationCsvImporter.Parse(["Time;X,Y,Z", "t;1,2,3", "t,4;5,6", "t;7,8,9"], dual: false);
        AssertSamples(result.First, [1, 2, 3], [7, 8, 9]);
        Assert.Contains("分隔符", Assert.Single(result.SkippedDetails));
    }

    // ---- 混合表头末尾有空列（PR #62 第三次复审）----

    /// <summary>时间的毫秒逗号没有加引号，数值整体右移一列，占用了末尾的空列：不能把 123,1,2 当成 X,Y,Z。</summary>
    [Theory]
    [InlineData("Date;Time,X [nT],Y [nT],Z [nT],", "2026-12-27;12:00:00,123,1,2,3|2026-12-27;12:00:00,124,1,2,3")]
    [InlineData("Date\tTime,X [nT],Y [nT],Z [nT],", "2026-12-27\t12:00:00,123,1,2,3|2026-12-27\t12:00:00,124,1,2,3")]
    [InlineData("Time;X,Y,Z,", "t;1,5,2,3")]
    [InlineData("Time\tX,Y,Z,", "t\t1,5,2,3")]
    public void ValuesInTheUnnamedLastColumnOfAMixedHeader_AreRejected(string header, string rows)
    {
        var result = CalibrationCsvImporter.Parse([header, .. rows.Split('|')], dual: false);
        Assert.Empty(result.First);
        Assert.Contains("没有名称", result.Error);
    }

    /// <summary>对照：时间用小数点或加了引号，末尾的空列确实为空时，照常取值。</summary>
    [Theory]
    [InlineData("Date;Time,X [nT],Y [nT],Z [nT],", "2026-12-27;12:00:00.123,1,2,3,")]
    [InlineData("Date\tTime,X [nT],Y [nT],Z [nT],", "2026-12-27\t12:00:00.123,1,2,3,")]
    [InlineData("Date;Time,X [nT],Y [nT],Z [nT],", "2026-12-27;\"12:00:00,123\",1,2,3,")]
    [InlineData("Date\tTime,X [nT],Y [nT],Z [nT],", "2026-12-27\t\"12:00:00,123\",1,2,3,")]
    [InlineData("Time;X [nT],Y [nT],Z [nT],", "t;1,2,3,")]
    [InlineData("Time;X [nT],Y [nT],Z [nT],", "t;1,2,3")]
    [InlineData("Time\tX [nT],Y [nT],Z [nT],,", "t\t1,2,3")]
    [InlineData("Date;Time,X [nT],Y [nT],Z [nT],", "2026-12-27;\"12:00:00,123\",1,2,3")]
    public void EmptyLastColumnOfAMixedHeader_DoesNotMatter(string header, string row)
    {
        var result = CalibrationCsvImporter.Parse([header, row, row], dual: false);
        Assert.Null(result.Error);
        AssertSamples(result.First, [1, 2, 3], [1, 2, 3]);
        Assert.Equal("nT", result.Unit);
    }

    [Fact]
    public void RowWithAValueInTheUnnamedLastColumnOfAMixedHeader_IsSkippedWithAReason()
    {
        var result = CalibrationCsvImporter.Parse(["Time;X,Y,Z,", "t;1,2,3,", "t;1,5,2,3", "t;7,8,9,"], dual: false);
        AssertSamples(result.First, [1, 2, 3], [7, 8, 9]);
        Assert.Contains("有 5 列，表头有 4 列", Assert.Single(result.SkippedDetails));
    }
}
