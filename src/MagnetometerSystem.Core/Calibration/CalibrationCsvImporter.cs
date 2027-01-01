using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Calibration;

/// <summary>
/// CSV 导入结果：第一组、第二组（仅双三轴）三轴样本，以及无法解析而跳过的行数（空行不计）。
/// 独立拟合时第二组可能比第一组少。联合拟合时两组和点号始终等长，缺测侧用三个 NaN 占位。
/// </summary>
public sealed record CalibrationCsvImport(List<double[]> First, List<double[]> Second, int SkippedLines)
{
    /// <summary>整个文件不能导入的原因（表头缺列、单位不明确或是校正采集的原始记录）；为 null 时按样本数判断。</summary>
    public string? Error { get; init; }

    /// <summary>表头为所用各轴写明的磁场单位（nT / uT / mT / T）；没有写明时为空。</summary>
    public string Unit { get; init; } = "";

    /// <summary>表头带有改正版本列：文件里是改正后的数值，不是原始读数。</summary>
    public bool IsCorrectedExport { get; init; }

    /// <summary>前几个跳过的行：行号，以及缺少或无法解析的轴和列号。</summary>
    public IReadOnlyList<string> SkippedDetails { get; init; } = [];

    /// <summary>双三轴：前几个只缺第二组的行。</summary>
    public IReadOnlyList<string> SecondGroupDetails { get; init; } = [];

    /// <summary>联合拟合的原点号，顺序与两组样本一致。独立拟合为 null。</summary>
    public int[]? PointNumbers { get; init; }
    public string PointNumberNotice { get; init; } = "";
    public int InvalidPairCount { get; init; }
    public IReadOnlyList<string> InvalidPairDetails { get; init; } = [];
}

/// <summary>
/// 解析外部 CSV / 文本文件中的三轴校正样本；只处理文本行，不读文件、不弹窗。
/// 分隔符为逗号、制表符或分号，数值按不变区域性解析（支持指数）；分号或制表符分隔的文件可用逗号作小数点，没有表头又无法确定时不导入。空字段保留位置：缺少任一必需轴的行跳过，不用后面的列补位。
/// 第一行认得出轴名，或列数足够且全部不是数值时视为表头，按列名定位各轴（列名后的“[单位]”不影响匹配）；
/// 否则按位置取值，首列不是数值时视为时间戳并跳过。
/// 表头和数据行用同一种规则拆分，列名里的其他分隔符只是名称的一部分；两者的分隔符完全一致时才能混用几种；没有一行数据与表头的列数相符时不导入，个别列数不符的行跳过。
/// </summary>
public static class CalibrationCsvImporter
{
    private const int MaxDetails = 3;
    private const string AllSeparators = ",;\t";

    public static CalibrationCsvImport Parse(IReadOnlyList<string> lines, bool dual) =>
        ParseCore(lines, dual, paired: false);

    /// <summary>同步双探头：保留每个数据行（含全空字段）。表头没有点号列时按数据行顺序从 1 编号。</summary>
    public static CalibrationCsvImport ParsePaired(IReadOnlyList<string> lines) =>
        ParseCore(lines, dual: true, paired: true);

    private static CalibrationCsvImport ParseCore(IReadOnlyList<string> lines, bool dual, bool paired)
    {
        if (IsCollectionSidecar(lines))
            return Failed("这是校正采集的原始记录文件，不能导入：跳过、重录、撤销和清空只写成 # 注释，已作废的点仍留在数据行里，"
                + "直接导入会把它们算进拟合。请改用“已保存会话”加载同一次采集，或从数据页导出该会话的 CSV 再导入。");

        var first = new List<double[]>();
        var second = new List<double[]>();
        var skippedDetails = new List<string>();
        var secondDetails = new List<string>();
        int skippedLines = 0;
        int requiredCols = dual ? 6 : 3;
        int pointColumn = -1, invalidPairs = 0;
        int[] stateColumns = [];
        List<int>? points = paired ? [] : null;
        HashSet<int>? seenPoints = null;
        var invalidDetails = new List<string>();

        // 前导空行不改变表头识别。诊断中的行号仍指向文件原行。
        int leading = paired ? lines.TakeWhile(IsBlankPairedLine).Count() : 0;
        if (leading > 0) lines = lines.Skip(leading).ToArray();

        int startIdx = 0;
        var separators = AllSeparators;
        HeaderLayout? header = null;
        string? error = null;
        var unit = "";
        bool corrected = false;
        if (lines.Count > 0)
        {
            header = FindHeader(lines, dual, out var headerError);
            if (headerError != null) return Failed(headerError);
            if (header != null)
            {
                startIdx = 1;
                separators = header.Separators;
                corrected = header.Columns.Any(c => c.Name.Equals("CorrectionVersion", StringComparison.OrdinalIgnoreCase));
                error = CheckHeader(header.Columns, header.Map, dual, out unit);
                if (paired)
                {
                    if (corrected) return Failed("文件含改正版本列，双探头联合拟合请使用原始读数。");
                    if (header.Columns.Any(c => c.Name.EndsWith("_corrected", StringComparison.OrdinalIgnoreCase)))
                        return Failed("文件含改正值列，双探头联合拟合请使用纯原始读数。");
                    if (error != null) return Failed(error);
                    if (CheckPairedHeader(header, out pointColumn) is { } issue) return Failed(issue);
                    if (pointColumn >= 0) seenPoints = [];
                    stateColumns = Enumerable.Range(0, header.Columns.Length).Where(i =>
                        header.Columns[i].Name.ToLowerInvariant() is "iscalibrated" or "isorthocorrected" or "isorthogonalitycorrected").ToArray();
                }
                if (error == null && DescribeMismatch(lines, header) is { } mismatch) return Failed(mismatch);
            }
        }

        bool decimalComma = false;
        if (separators.Length == 1)
        {
            // 表头已确定各列的位置：只看会导入的行里所用各轴的列。不能确定时含逗号的行照旧跳过，并说明原因。
            decimalComma = FindCommaUse(lines.Skip(startIdx).Where(SampleTest(separators)), separators, requiredCols, header!.Map, _ => true) == CommaUse.Decimal;
        }
        else if (error == null) foreach (var separator in new[] { ";", "\t" })
        {
            var use = header != null
                ? FindCommaUse(lines.Skip(startIdx).Where(l => header.Fits(l, out _)), separator, requiredCols, null, _ => true)
                : FindCommaUse(lines, separator, requiredCols, null, SampleTest(separator));
            if (use == CommaUse.Separator) continue;
            var name = separator == ";" ? "分号" : "制表符";
            if (header != null)
                return Failed($"表头用了不止一种分隔符，数据行又同时用了{name}和逗号，不能确定逗号是小数点还是列分隔符。"
                    + "请把小数点改为“.”，表头只用一种分隔符（如 X;Y;Z）后再导入。");
            if (use == CommaUse.Undetermined)
                return Failed($"文件没有表头，又同时用了{name}和逗号，不能确定逗号是小数点、千位分隔符还是列分隔符。"
                    + "请把小数点改为“.”，并加上表头（如 X;Y;Z）后再导入。");
            decimalComma = true;
            separators = separator;
            break;
        }

        var layouts = header == null && !paired ? FindFirstColumnLayouts(lines, SplitRow) : [];
        for (int i = startIdx; i < lines.Count; i++)
        {
            var line = lines[i];
            if (paired ? IsBlankPairedLine(line) : string.IsNullOrWhiteSpace(line)) continue;

            var parts = SplitCells(line, out var unclosedQuote);
            var located = TryLocate(line, parts, header, layouts, requiredCols, paired, out var map, out var problem);
            if (points != null)
            {
                if (header == null && !located && parts.Length >= requiredCols)
                    return Failed($"第 {leading + i + 1} 行{problem}");
                if (header != null && !located && parts.Skip(header.Columns.Length).Any(p => p.Length != 0))
                    return Failed($"第 {leading + i + 1} 行有表头以外的额外列，请确认只包含原始读数。");
                if (located && stateColumns.Any(c => parts[c] != "0" && !parts[c].Equals("false", StringComparison.OrdinalIgnoreCase))
                    && parts.Any(p => p.Length != 0))
                    return Failed($"第 {leading + i + 1} 行标记为已校正或状态不明确，请使用纯原始读数。");
                int number = points.Count + 1;
                if (pointColumn >= 0)
                {
                    // 错列后只有首列仍可独立定位；不从可能已经移动的数值列猜点号。
                    if (!located && pointColumn != 0)
                        return Failed($"第 {leading + i + 1} 行无法确定点号位置，{problem}。");
                    if (!int.TryParse(parts[pointColumn], NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 1)
                        return Failed($"第 {leading + i + 1} 行点号必须是正整数。");
                    if (!seenPoints!.Add(number)) return Failed($"第 {leading + i + 1} 行点号 {number} 重复。");
                }
                points.Add(number);
                if (unclosedQuote) problem = "引号没有闭合，不能确定各列的位置";
                if (!located || unclosedQuote)
                {
                    first.Add(Missing());
                    second.Add(Missing());
                }
                else
                {
                    first.Add(TryExtract(parts, map, 0, dual, out var a, out var reasonA) ? a : Missing());
                    second.Add(TryExtract(parts, map, 3, dual, out var b, out var reasonB) ? b : Missing());
                    problem = reasonA.Length == 0 ? reasonB : reasonB.Length == 0 ? reasonA : $"{reasonA}，{reasonB}";
                }
                if (problem.Length > 0)
                {
                    invalidPairs++;
                    if (invalidDetails.Count < MaxDetails) invalidDetails.Add($"第 {leading + i + 1} 行（点号 {number}）{problem}");
                }
                continue;
            }
            if (!located || !TryExtract(parts, map, 0, dual, out var triple, out problem))
            {
                Skip(i, problem);
                continue;
            }
            first.Add(triple);
            if (!dual) continue;
            if (TryExtract(parts, map, 3, dual, out var triple2, out problem)) second.Add(triple2);
            else if (secondDetails.Count < MaxDetails) secondDetails.Add(Describe(i, problem));
        }

        return new CalibrationCsvImport(first, second, skippedLines)
        {
            Error = error, Unit = unit, IsCorrectedExport = corrected,
            SkippedDetails = skippedDetails, SecondGroupDetails = secondDetails,
            PointNumbers = points?.ToArray(), InvalidPairCount = invalidPairs, InvalidPairDetails = invalidDetails,
            PointNumberNotice = pointColumn < 0 ? "" : CalibrationSamples.DescribeExternalGaps(points!.Order()),
        };

        static double[] Missing() => [double.NaN, double.NaN, double.NaN];
        string[] SplitRow(string line) => SplitCells(line, out _);
        string[] SplitCells(string line, out bool unclosedQuote)
        {
            var parts = Split(line, separators, out unclosedQuote);
            return decimalComma ? parts.Select(p => p.Replace(',', '.')).ToArray() : parts;
        }

        // 逗号按小数点理解时，这一行能不能导入：导入不了的行不能证明逗号是小数点。
        Func<string, bool> SampleTest(string separator)
        {
            var rowLayouts = header == null && !paired ? FindFirstColumnLayouts(lines, Cells) : [];
            return line =>
            {
                var cells = Cells(line);
                return TryLocate(line, cells, header, rowLayouts, requiredCols, paired, out var map, out _)
                    && TryExtract(cells, map, 0, dual, out _, out _)
                    && (!paired || TryExtract(cells, map, 3, dual, out _, out _));
            };

            string[] Cells(string line) => Split(line, separator, out _).Select(p => p.Replace(',', '.')).ToArray();
        }

        void Skip(int index, string reason)
        {
            skippedLines++;
            if (skippedDetails.Count < MaxDetails) skippedDetails.Add(Describe(index, reason));
        }

        static string Describe(int index, string reason) => $"第 {index + 1} 行{(char.IsAscii(reason[0]) ? " " : "")}{reason}";
    }

    private static CalibrationCsvImport Failed(string error) => new([], [], 0) { Error = error };

    // TSV 中只含分隔符的行仍有字段，不能把整对缺测压缩掉。
    private static bool IsBlankPairedLine(string line) => string.IsNullOrWhiteSpace(line) && !line.Contains('\t');

    private static string? CheckPairedHeader(HeaderLayout header, out int pointColumn)
    {
        pointColumn = -1;
        for (int i = 0; i < header.Columns.Length; i++)
        {
            if (header.Columns[i].Name.ToLowerInvariant() is not ("point" or "point_index" or "point_number" or "point_no" or "点号"))
                continue;
            if (pointColumn >= 0) return "表头中有多个点号列，无法确定原点号。";
            pointColumn = i;
        }
        for (int i = 0; i < header.Map.Length; i++)
        {
            if (header.Map[i] < 0) return $"双探头联合拟合需要六轴，表头缺少 {AxisName(i, true)} 列。";
            if (header.Columns.Count(c => DualAxisNames[i].Contains(c.Name, StringComparer.OrdinalIgnoreCase)) > 1)
                return $"表头中有多个 {AxisName(i, true)} 列，无法确定拟合通道。";
        }
        return null;
    }

    /// <summary>
    /// 校正采集时写的旁路记录（*_raw.csv）：以“# Calibration Profile”开头，或第一行非注释是 point_index,timestamp,…。
    /// </summary>
    private static bool IsCollectionSidecar(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("# Calibration Profile", StringComparison.Ordinal)) return true;
            if (line.StartsWith('#')) continue;
            var fields = Split(line, AllSeparators, out _);
            return fields.Length >= 2 && fields[0].Equals("point_index", StringComparison.OrdinalIgnoreCase)
                && fields[1].Equals("timestamp", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>
    /// 首行按某种规则拆成的表头；行尾多余的分隔符产生的空列不算。Map 为各轴所在的列，长度 3 或 6，没有的为 -1。
    /// Marks 是引号外的分隔符，按出现的顺序排列。
    /// </summary>
    private sealed record HeaderLayout(string Separators, string Marks, string[] Fields, HeaderColumn[] Columns, int[] Map)
    {
        public int NamedAxes => Map.Count(c => c >= 0);
        public bool HasFirstGroup => Map.Take(3).All(c => c >= 0);
        public bool IsMixed => Marks.Distinct().Count() > 1;

        /// <summary>引号没有闭合时返回 null。</summary>
        public static HeaderLayout? Read(string line, string separators, bool dual)
        {
            var marks = new StringBuilder();
            var fields = Split(line, separators, out var unclosedQuote, marks: marks);
            if (unclosedQuote) return null;
            fields = fields[..(Array.FindLastIndex(fields, f => f.Length > 0) + 1)];
            var columns = fields.Select(HeaderColumn.Parse).ToArray();
            return new(separators, marks.ToString(), fields, columns, BuildColumnMap(columns, dual));
        }

        /// <summary>
        /// 数据行能否按表头的位置取值；不能时说明原因。比表头多出来的列只能是行尾的空列，比表头少时不能确定缺的是哪几列；
        /// 混用分隔符时，每个分隔符还要与表头的位置和符号相同，只可以省去表头末尾多余的那些。
        /// </summary>
        public bool Fits(string line, out string problem)
        {
            var marks = new StringBuilder();
            var parts = Split(line, Separators, out _, marks: marks);
            problem = "";
            if (IsMixed && !Marks.StartsWith(marks.ToString(), StringComparison.Ordinal))
            {
                problem = "分隔符的位置或符号与表头不同，不能确定各列的位置";
                return false;
            }
            if (parts.Length >= Columns.Length && parts.Skip(Columns.Length).All(p => p.Length == 0)) return true;
            problem = parts.Length < Columns.Length
                ? $"只有 {parts.Length} 列，表头有 {Columns.Length} 列，不能确定缺的是哪几列；没有数值的列也要保留分隔符"
                : $"有 {parts.Length} 列，表头有 {Columns.Length} 列，不能确定各列的位置";
            return false;
        }
    }

    /// <summary>
    /// 首行是不是表头，以及怎样拆分。平时只用一种分隔符；只有数据行在引号外的分隔符与表头完全一致（位置和符号都相同）时，
    /// 才按混用分隔符处理（如 Time;X,Y,Z）。两种拆法都说得通而结果不同时拒绝。
    /// 只要认出了轴名就是表头，缺少的轴由 <see cref="CheckHeader"/> 说明，不退回按位置取值。
    /// 不能确定时给出原因；不是表头时返回 null。
    /// </summary>
    private static HeaderLayout? FindHeader(IReadOnlyList<string> lines, bool dual, out string? error)
    {
        error = null;
        var rows = lines.Skip(1).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        var single = AllSeparators.Select(c => HeaderLayout.Read(lines[0], c.ToString(), dual)).OfType<HeaderLayout>().ToArray();
        var mixed = HeaderLayout.Read(lines[0], AllSeparators, dual);

        var located = single.Where(h => h.HasFirstGroup).ToArray();
        if (located.Length > 1 && rows.Length > 0) located = located.Where(h => rows.Any(r => h.Fits(r, out _))).ToArray();
        if (located.Length > 1) return Ambiguous(out error);
        var one = located.FirstOrDefault();

        if (mixed is { IsMixed: true, HasFirstGroup: true })
        {
            var agrees = rows.Any(r => mixed.Fits(r, out _));
            if (one == null || !rows.Any(r => one.Fits(r, out _)))
            {
                if (agrees) return mixed;
                if (one == null)
                {
                    error = "表头用了不止一种分隔符，数据行的分隔符与它的位置或符号不同，或没有名称的列里有数值，不能确定各列的位置。请只用一种分隔符，给有数值的列补上名称后再导入。";
                    return null;
                }
            }
            else if (agrees)
            {
                // 两种拆法都说得通：同一个轴必须在同一处。
                for (int axis = 0; axis < mixed.Map.Length; axis++)
                    if (mixed.Map[axis] >= 0 && one.Map[axis] >= 0
                        && mixed.Marks.Take(mixed.Map[axis]).Count(m => m == one.Separators[0]) != one.Map[axis])
                        return Ambiguous(out error);
                if (mixed.NamedAxes > one.NamedAxes)
                    return rows.Any(r => one.Fits(r, out _) && !mixed.Fits(r, out _)) ? Ambiguous(out error) : mixed;
            }
        }
        if (one != null) return one;

        if (mixed == null)
        {
            error = "表头的引号没有闭合（列名中可能有换行），不能确定各列的位置。";
            return null;
        }
        // 没有一种拆法能找到第一组的三个轴：认出过轴名的仍是表头，由调用方说明缺了哪些。
        if (single.Append(mixed).MaxBy(h => h.NamedAxes) is { NamedAxes: > 0 } partial) return partial;
        // 没有认出所选类型的轴名：写的是另一种类型的轴名（如双三轴文件选了单三轴），或整行都是文字时，仍是表头。
        var isHeader = BuildColumnMap(mixed.Columns, !dual).Any(c => c >= 0)
            || mixed.Fields.Count(f => f.Length > 0) >= mixed.Map.Length && !mixed.Fields.Any(f => TryParseDouble(f, out _) || DecimalCommaNumber.IsMatch(f));
        return isHeader ? mixed : null;

        static HeaderLayout? Ambiguous(out string? error)
        {
            error = "表头按不同的分隔符拆分都能找到三轴，数据行也不能说明用的是哪一种，不能确定各列的位置。请只用一种分隔符后再导入。";
            return null;
        }
    }

    /// <summary>没有一行数据与表头的列数相符时说明原因：此时列名和数值的对应关系没有依据，不能按表头的位置取值。</summary>
    private static string? DescribeMismatch(IReadOnlyList<string> lines, HeaderLayout header)
    {
        int headerColumns = header.Columns.Length;
        int? firstCount = null;
        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (header.Fits(line, out _)) return null;
            firstCount ??= Split(line, header.Separators, out _).Length;
        }
        return firstCount is not { } count ? null
            : $"表头有 {headerColumns} 列，数据行的列数与它不同（第一行数据有 {count} 列），不能确定各列的位置。"
                + "可能是列名或数值里带有没加引号的分隔符，或表头与数据用了不同的分隔符；没有数值的列也要保留分隔符，有数值而没有名称的列请补上名称。请改正后再导入，本软件采集的数据也可以从“已保存会话”加载。";
    }

    /// <summary>确定一行里各轴所在的列；不能确定时返回 false 并说明原因。</summary>
    private static bool TryLocate(string line, string[] parts, HeaderLayout? header, Dictionary<int, FirstColumn> layouts,
        int requiredCols, bool paired, out int[] map, out string problem)
    {
        map = header?.Map ?? [];
        problem = "";
        if (header != null) return header.Fits(line, out problem);
        if (parts.Length < requiredCols)
        {
            problem = $"只有 {parts.Length} 列，至少需要 {requiredCols} 列";
            return false;
        }
        if (paired)
        {
            // 联合模式不按多数行猜首列，不容许吞掉改正版本、标志或另一套读数等尾列。
            bool timestamp = parts[0].Contains(':') && DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, out _);
            if (parts.Length != requiredCols + (timestamp ? 1 : 0))
            {
                problem = "无法确认原始六轴的位置。无表头时只接受六轴或明确的时间加六轴，数字时间、点号和其他列请加表头，勿导入改正值。";
                return false;
            }
            map = timestamp ? [1, 2, 3, 4, 5, 6] : [0, 1, 2, 3, 4, 5];
            return true;
        }
        // 列数刚好够时没有多余的首列；全部行的首列都为空时没有记录，按没有时间戳处理。
        var layout = parts.Length > requiredCols ? layouts.GetValueOrDefault(parts.Length) : FirstColumn.X;
        if (layout == FirstColumn.Ambiguous)
        {
            problem = "首列在有的行是数值、有的行不是，不能确定它是时间戳还是 X，请加上表头";
            return false;
        }
        map = Enumerable.Range(layout == FirstColumn.Timestamp ? 1 : 0, requiredCols).ToArray();
        return true;
    }

    private enum CommaUse { Separator, Decimal, Undetermined }

    private static readonly Regex DecimalCommaNumber = new(@"^[+-]?\d+,\d+([eE][+-]?\d+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex ThousandsNumber = new(@"^[+-]?[1-9]\d{0,2},\d{3}$", RegexOptions.CultureInvariant);
    private static readonly Regex TimeWithDecimalComma = new(@":\d{1,2},\d+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// 判断按 <paramref name="separator"/> 分列的文件里逗号的用途。只有全部依据一致才认定是小数点：拆开后带逗号的列都是“数字,数字”，
    /// 至少一个不可能是千位分隔，至少一行列数足够，并且没有用“.”作小数点的数值，也没有只用逗号分隔的数据行。
    /// 没有这种写法的列时，逗号按原来的规则当分隔符；依据互相矛盾或不足时不猜。
    /// 有表头时只看 <paramref name="columnMap"/> 所用的列：备注、温度等其他列怎样写都不影响三轴。
    /// 不满足 <paramref name="isSample"/> 的行会被跳过，只能作为矛盾的依据，不能证明逗号是小数点。
    /// </summary>
    private static CommaUse FindCommaUse(IEnumerable<string> lines, string separator, int requiredCols, int[]? columnMap, Func<string, bool> isSample)
    {
        bool decimals = false, certain = false, enoughColumns = false, conflict = false, otherComma = false;
        bool timeComma = false, enoughAfterTime = false;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            // 没有表头时，与逗号相邻的制表符只是对齐用的空白，不是分列的依据。
            var cells = Split(line, separator, out _, columnMap == null ? AllSeparators : separator);
            if (cells.Length == 1)
            {
                conflict |= Split(line, ",", out _).Count(c => TryParseDouble(c, out _)) >= requiredCols;
                continue;
            }
            var sample = isSample(line);
            enoughColumns |= sample && cells.Length >= requiredCols;
            for (int i = 0; i < cells.Length; i++)
            {
                if (columnMap != null && !columnMap.Contains(i)) continue;
                var cell = cells[i];
                if (i == 0 && cell.Contains(':')) // 时间里的逗号是毫秒，不作小数点的依据
                {
                    timeComma |= TimeWithDecimalComma.IsMatch(cell);
                    enoughAfterTime |= sample && cells.Length > requiredCols;
                    continue;
                }
                if (DecimalCommaNumber.IsMatch(cell))
                {
                    decimals = true;
                    certain |= sample && !ThousandsNumber.IsMatch(cell);
                }
                else
                {
                    otherComma |= cell.Contains(',');
                    conflict |= cell.Contains(',') || cell.Contains('.') && TryParseDouble(cell, out _);
                }
            }
        }
        // 只有时间带逗号：后面的列数足够且都没有逗号时，它是毫秒的小数点，不能另拆出一列当成 X；否则分不清。
        if (!decimals && timeComma) return enoughAfterTime && !otherComma ? CommaUse.Decimal : CommaUse.Undetermined;
        return !decimals ? CommaUse.Separator
            : certain && enoughColumns && !conflict ? CommaUse.Decimal : CommaUse.Undetermined;
    }

    private enum FirstColumn { X, Timestamp, Ambiguous }

    /// <summary>
    /// 没有表头时，按列数判断首列是 X 还是时间戳。首列全部不是数值，或日期多于数值，才是时间戳；数值占多数时是 X。
    /// 其余情况没有依据，不能靠写坏的行把正常行移一列。首列为空的行不参与判断：它是缺了首列，不能再用后面的列补位。
    /// </summary>
    private static Dictionary<int, FirstColumn> FindFirstColumnLayouts(IReadOnlyList<string> lines, Func<string, string[]> split)
    {
        var votes = new Dictionary<int, (int Text, int Number, int Date)>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = split(line);
            if (parts[0].Length == 0) continue;
            var (text, number, date) = votes.GetValueOrDefault(parts.Length);
            if (TryParseDouble(parts[0], out _)) number++;
            else
            {
                text++;
                if (DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, out _)) date++;
            }
            votes[parts.Length] = (text, number, date);
        }
        return votes.ToDictionary(v => v.Key, v => v.Value.Number == 0 || v.Value.Date > v.Value.Number ? FirstColumn.Timestamp
            : v.Value.Number > v.Value.Text ? FirstColumn.X : FirstColumn.Ambiguous);
    }

    /// <summary>
    /// 按分隔符拆分并保留空字段；支持双引号字段（与本软件导出的转义一致）。
    /// 与逗号或分号相邻的制表符只当空白，不另算一列。<paramref name="marks"/> 依次记下起作用的分隔符。
    /// </summary>
    private static string[] Split(string line, string separators, out bool unclosedQuote, string? paddingMarks = null, StringBuilder? marks = null)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && string.IsNullOrWhiteSpace(field.ToString())) { field.Clear(); quoted = true; }
            else if (separators.Contains(c) && !(c == '\t' && IsPadding(line, i, paddingMarks ?? separators)))
            {
                fields.Add(field.ToString().Trim());
                field.Clear();
                marks?.Append(c);
            }
            else field.Append(c);
        }
        fields.Add(field.ToString().Trim());
        unclosedQuote = quoted;
        return fields.ToArray();
    }

    private static bool IsPadding(string line, int tab, string separators)
    {
        bool IsMark(int i) => i >= 0 && i < line.Length && line[i] is ',' or ';' && separators.Contains(line[i]);
        int before = tab - 1, after = tab + 1;
        while (before >= 0 && line[before] == ' ') before--;
        while (after < line.Length && line[after] == ' ') after++;
        return IsMark(before) || IsMark(after);
    }

    private static bool TryParseDouble(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    /// <summary>按映射取一组三轴；任一轴缺少、无法解析或不是有限数值时返回 false，并说明是哪个轴、哪一列。</summary>
    private static bool TryExtract(string[] parts, int[] map, int start, bool dual, out double[] result, out string problem)
    {
        result = new double[3];
        var problems = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            int col = map[start + i];
            var axis = AxisName(start + i, dual);
            if (col < 0) problems.Add($"缺少 {axis}（表头没有这一列）");
            else if (col >= parts.Length || parts[col].Length == 0) problems.Add($"缺少 {axis}（第 {col + 1} 列）");
            else if (!TryParseDouble(parts[col], out result[i]) || !double.IsFinite(result[i]))
                problems.Add($"{axis}（第 {col + 1} 列）不是有效数值"
                    + (parts[col].Contains(',') ? "，不能确定其中的逗号是小数点还是千位分隔符" : ""));
        }
        problem = string.Join("，", problems);
        return problems.Count == 0;
    }

    private static string AxisName(int index, bool dual) => "XYZ"[index % 3] + (dual ? (index / 3 + 1).ToString() : "");

    /// <summary>表头的一列：名称，以及名称后“[单位]”中的单位文字（导出时的“未知单位”视为没有写明）。</summary>
    private sealed record HeaderColumn(string Name, string Unit)
    {
        public static HeaderColumn Parse(string text)
        {
            int open = text.LastIndexOf('[');
            if (open <= 0 || !text.EndsWith(']')) return new(text, "");
            var unit = text[(open + 1)..^1].Trim();
            return new(text[..open].Trim(), unit == "未知单位" ? "" : unit);
        }
    }

    /// <summary>检查表头：第一组的三个轴都在，写明的单位都是同一个磁场单位。返回不能导入的原因，没有问题时为 null。</summary>
    private static string? CheckHeader(HeaderColumn[] columns, int[] map, bool dual, out string unit)
    {
        unit = "";
        var missing = Enumerable.Range(0, 3).Where(i => map[i] < 0).Select(i => AxisName(i, dual)).ToArray();
        if (missing.Length > 0)
            return $"表头中没有 {string.Join("、", missing)} 列（列名为 {string.Join("、", columns.Select(c => c.Name))}）。";
        var declared = map.Where(c => c >= 0).Select(c => columns[c].Unit).Where(u => u.Length > 0).Distinct().ToArray();
        var units = declared.Select(OrthogonalityParams.CanonicalUnit).Distinct().ToArray();
        if (units.Contains(""))
            return $"表头中三轴的单位是 {string.Join("、", declared)}，不是 nT / uT / mT / T 磁场单位。";
        if (units.Length > 1)
            return $"表头中各轴的单位不同（{string.Join("、", declared)}），不会自动换算。";
        unit = units.FirstOrDefault() ?? "";
        return null;
    }

    private static readonly string[][] DualAxisNames =
    [
        ["x1", "bx1", "ch0"], ["y1", "by1", "ch1"], ["z1", "bz1", "ch2"],
        ["x2", "bx2", "ch3"], ["y2", "by2", "ch4"], ["z2", "bz2", "ch5"]
    ];

    /// <summary>
    /// 按 header 列名定位 X/Y/Z (双三轴: X1/Y1/Z1/X2/Y2/Z2)。
    /// 找不到的列返回 -1，取值时会因此跳行。
    /// </summary>
    private static int[] BuildColumnMap(HeaderColumn[] headers, bool dual)
    {
        var lower = headers.Select(h => h.Name.ToLowerInvariant()).ToArray();

        int find(params string[] names)
        {
            foreach (var n in names)
            {
                int idx = Array.IndexOf(lower, n);
                if (idx >= 0) return idx;
            }
            return -1;
        }

        if (dual) return DualAxisNames.Select(find).ToArray();
        return new[]
        {
            find("x", "bx", "ch0"),
            find("y", "by", "ch1"),
            find("z", "bz", "ch2"),
        };
    }
}
