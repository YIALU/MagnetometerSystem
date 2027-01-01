using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.Core.Tests;

public class PairedCalibrationCsvImporterTests
{
    private const string Axes = "X1,Y1,Z1,X2,Y2,Z2";

    [Fact]
    public void MissingEitherGroupNeverShiftsTheFollowingPair()
    {
        var result = CalibrationCsvImporter.ParsePaired([
            "", "Z2 [uT],X1,点号,Z1,Y2,Y1,X2 [µT],Temp",
            "6,1,14,3,5,2,4,23",
            "16,11,4,13,,12,14,23",
            "",
            "26,21,6,NaN,25,22,24,23",
            "36,31,7,33,35,32,34,23"
        ]);
        Assert.Null(result.Error);
        Assert.Equal("uT", result.Unit);
        Assert.Equal(new[] { 14, 4, 6, 7 }, result.PointNumbers);
        Assert.Equal(new double[] { 1, 2, 3 }, result.First[0]);
        Assert.Equal(new double[] { 4, 5, 6 }, result.Second[0]);
        Assert.Equal(new double[] { 11, 12, 13 }, result.First[1]);
        AssertMissing(result.Second[1]);
        AssertMissing(result.First[2]);
        Assert.Equal(new double[] { 24, 25, 26 }, result.Second[2]);
        Assert.Equal(new double[] { 31, 32, 33 }, result.First[3]);
        Assert.Equal(new double[] { 34, 35, 36 }, result.Second[3]);
        Assert.Equal(0, result.SkippedLines);
        Assert.Equal(2, result.InvalidPairCount);
        Assert.Contains("第 4 行（点号 4）缺少 Y2", result.InvalidPairDetails[0]);
        Assert.Contains("第 6 行（点号 6）Z1", result.InvalidPairDetails[1]);
    }

    [Fact]
    public void ImplicitPointNumbersCountNonemptyRowsIncludingMalformedRows()
    {
        var result = CalibrationCsvImporter.ParsePaired([
            "1,2,3,4,5,6", "bad,12,13,14,15,16", " ", "21,22,23", "31,32,33,34,35,36"
        ]);
        Assert.Null(result.Error);
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.PointNumbers);
        AssertMissing(result.First[1]);
        Assert.Equal(new double[] { 14, 15, 16 }, result.Second[1]);
        AssertMissing(result.First[2]);
        AssertMissing(result.Second[2]);
        Assert.Equal(36, result.Second[3][2]);
        Assert.Equal(2, result.InvalidPairCount);
    }

    [Fact]
    public void AmbiguousColumnsInvalidateBothSidesWithoutShiftingIds()
    {
        var result = CalibrationCsvImporter.ParsePaired([
            $"Point_Index,{Axes},Temp", "8,1,2,3,4,5,6,26", "9,11,12,13,14,15,26",
            "10,21,22,23,24,25,26,27", "11,31,32,33,34,35,36,\"27"
        ]);
        Assert.Null(result.Error);
        Assert.Equal(new[] { 8, 9, 10, 11 }, result.PointNumbers);
        AssertMissing(result.First[1]);
        AssertMissing(result.Second[1]);
        AssertMissing(result.First[3]);
        AssertMissing(result.Second[3]);
        Assert.Equal(26, result.Second[2][2]);
        Assert.Equal(2, result.InvalidPairCount);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2.5")]
    [InlineData("")]
    [InlineData("bad")]
    [InlineData("07")] // 与第一行重复
    public void InvalidOrDuplicateIdRejectsWholeImport(string number)
    {
        var result = CalibrationCsvImporter.ParsePaired([
            $"Point,{Axes}", "7,1,2,3,4,5,6", $"{number},11,12,13,14,15,16"
        ]);
        Assert.Contains("点号", result.Error);
        Assert.Empty(result.First);
        Assert.Empty(result.Second);
    }

    [Theory]
    [InlineData("point_index,timestamp," + Axes, "1,t,1,2,3,4,5,6", "原始记录")]
    [InlineData("CorrectionVersion," + Axes, "v1,1,2,3,4,5,6", "改正版本")]
    [InlineData("X1 [nT],Y1,Z1,X2,Y2,Z2 [T]", "1,2,3,4,5,6", "单位不同")]
    [InlineData("X1,Y1,Z1,X2,Y2,Temp", "1,2,3,4,5,6", "缺少 Z2")]
    [InlineData("Bx1," + Axes, "9,1,2,3,4,5,6", "多个 X1")]
    [InlineData("点号,point," + Axes, "9,8,1,2,3,4,5,6", "多个点号")]
    [InlineData(Axes, "1,2,3,4,5", "列数")]
    public void RejectsUnusableOrAmbiguousFiles(string header, string row, string reason)
    {
        var result = CalibrationCsvImporter.ParsePaired([header, row]);
        Assert.Contains(reason, result.Error);
        Assert.Empty(result.First);
    }

    [Fact]
    public void ExternalGapsAreReportedWithoutInsertingRowsOrRenumbering()
    {
        var parsed = CalibrationCsvImporter.ParsePaired([
            $"point,{Axes}", $"{int.MaxValue},1,2,3,4,5,6", "1,11,12,13,14,15,16", "3,21,22,23,24,25,26"
        ]);
        Assert.Null(parsed.Error);
        Assert.Equal(new[] { int.MaxValue, 1, 3 }, parsed.PointNumbers);
        Assert.Equal(3, parsed.First.Count);
        Assert.Equal([14d, 15, 16], parsed.Second[1]);
        Assert.Equal(0, parsed.InvalidPairCount);
        Assert.Contains("2 处断档", parsed.PointNumberNotice);
        Assert.Contains("1 与 3", parsed.PointNumberNotice);
        var contiguous = CalibrationCsvImporter.ParsePaired([
            $"point,{Axes}", "21,1,2,3,4,5,6", "20,7,8,9,10,11,12"
        ]);
        Assert.Empty(contiguous.PointNumberNotice);
    }

    [Fact]
    public void PreservesDecimalCommaAndAxisAliasSupport()
    {
        var result = CalibrationCsvImporter.ParsePaired([
            "ch0;ch3;ch1;ch4;ch2;ch5;point_number", "1,2;4,3;2,2;5,3;3,2;6,3;82"
        ]);
        Assert.Null(result.Error);
        Assert.Equal(new[] { 82 }, result.PointNumbers);
        Assert.Equal(new[] { 1.2, 2.2, 3.2 }, Assert.Single(result.First));
        Assert.Equal(new[] { 4.3, 5.3, 6.3 }, Assert.Single(result.Second));
    }

    [Theory]
    [InlineData("1,2,3,4,5,6,7")]
    [InlineData("1700000000,1,2,3,4,5,6")]
    [InlineData("arbitrary,1,2,3,4,5,6")]
    [InlineData(",1,2,3,4,5,6")]
    [InlineData("2026-01-01 12:30:00,1,2,3,4,5,6,v2")]
    [InlineData("2026-01-01 12:30:00,1,2,3,4,5,6,0,1,2")]
    public void HeaderlessAmbiguousRowRejectsTheFileEvenAmongGoodTimestamps(string row)
    {
        var result = CalibrationCsvImporter.ParsePaired([
            "2026-01-01 12:29:59,1,2,3,4,5,6", row, "2026-01-01 12:30:01,7,8,9,10,11,12"
        ]);
        Assert.Contains("表头", result.Error);
        Assert.Empty(result.First);
        Assert.Empty(result.Second);
    }

    [Theory]
    [InlineData("Time", 1700000000, 1)]
    [InlineData("point", 42, 42)]
    public void NumericLeadingColumnNeedsAHeaderAndNeverBecomesX1(string name, int value, int point)
    {
        var row = $"{value},1,2,3,4,5,6";
        var ambiguous = CalibrationCsvImporter.ParsePaired([row]);
        Assert.Contains("表头", ambiguous.Error);
        Assert.Empty(ambiguous.First);
        var explicitLayout = CalibrationCsvImporter.ParsePaired([$"{name},{Axes}", row]);
        Assert.Null(explicitLayout.Error);
        Assert.Equal(point, Assert.Single(explicitLayout.PointNumbers!));
        Assert.Equal([1d, 2, 3], Assert.Single(explicitLayout.First));
        Assert.Equal([4d, 5, 6], Assert.Single(explicitLayout.Second));
    }

    [Theory]
    [InlineData("2026-01-01 12:30:00.123,1,2,3,4,5,6")]
    [InlineData("2026-01-01T12:30:00Z;1;2;3;4;5;6")]
    [InlineData("12:30:00.123\t1\t2\t3\t4\t5\t6")]
    [InlineData("12:30:00,123;1;2;3;4;5;6")]
    public void ExplicitTimeWithoutHeaderUsesTheFollowingSixAxes(string row)
    {
        var result = CalibrationCsvImporter.ParsePaired([row]);
        Assert.Null(result.Error);
        Assert.Equal([1d, 2, 3], Assert.Single(result.First));
        Assert.Equal([4d, 5, 6], Assert.Single(result.Second));
    }

    [Theory]
    [InlineData("IsOrthoCorrected", "1")]
    [InlineData("IsCalibrated", "True")]
    [InlineData("X1_corrected [nT]", "9")]
    public void NamedCorrectionFlagsOrMixedColumnsRejectOriginalLookingAxes(string extra, string value)
    {
        var result = CalibrationCsvImporter.ParsePaired([
            $"{Axes},{extra}", "1,2,3,4,5,6,0", $"1,2,3,4,5,6,{value}"
        ]);
        Assert.NotNull(result.Error);
        Assert.Empty(result.First);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AllMissingTsvRowsKeepTheirNumbersEvenAtTheBeginning(bool withHeader)
    {
        const string missing = "\t\t\t\t\t";
        var lines = new List<string> { "", missing, "1\t2\t3\t4\t5\t6", missing, "7\t8\t9\t10\t11\t12" };
        if (withHeader) lines.Insert(0, Axes.Replace(',', '\t'));
        var result = CalibrationCsvImporter.ParsePaired(lines);
        Assert.Null(result.Error);
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.PointNumbers);
        Assert.Equal(2, result.InvalidPairCount);
        AssertMissing(result.First[0]);
        AssertMissing(result.Second[2]);
        Assert.Contains("点号 3", result.InvalidPairDetails[1]);
        Assert.Contains("缺少 X1", result.InvalidPairDetails[1]);
        Assert.Contains("缺少 Z2", result.InvalidPairDetails[1]);
        Assert.Equal([10d, 11, 12], result.Second[3]);
    }

    private static void AssertMissing(double[] row)
    {
        Assert.Equal(3, row.Length);
        Assert.All(row, value => Assert.True(double.IsNaN(value)));
    }
}
