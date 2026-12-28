using MagnetometerSystem.Core.Processing;

namespace MagnetometerSystem.Core.Tests;

public class ComputedChannelEvaluatorTests
{
    [Fact]
    public void EvaluatesEachPointOfTheRequestedWindow()
    {
        double[][] channels = [[1, 2, 3, 4], [10, 20, 30, 40]];

        var values = new ComputedChannelEvaluator().Evaluate("CH0 + CH1", channels, start: 1, count: 2, missing: 0);

        Assert.Equal([22, 33], values);
    }

    [Fact]
    public void MissingChannelValuesUseTheFillTheCallerGives()
    {
        double[][] channels = [[1, 2, 3], [10]];
        var evaluator = new ComputedChannelEvaluator();

        // 绘图按 0 补，一键归零按 NaN 补（不计入均值）。
        Assert.Equal([11, 2, 3], evaluator.Evaluate("CH0 + CH1", channels, 0, 3, missing: 0));
        var forZero = evaluator.Evaluate("CH0 + CH1", channels, 0, 3, missing: double.NaN)!;
        Assert.Equal(11, forZero[0]);
        Assert.True(double.IsNaN(forZero[1]) && double.IsNaN(forZero[2]));
    }

    [Fact]
    public void ChannelsTheFormulaCannotReachEvaluateToNaN()
    {
        var values = new ComputedChannelEvaluator().Evaluate("CH5 * 2", [[1, 2]], 0, 2, missing: 0)!;

        Assert.All(values, v => Assert.True(double.IsNaN(v)));
    }

    [Fact]
    public void FormulaWithUnrecognizedText_IsKeptAndExplained()
    {
        var channel = new MagnetometerSystem.Core.Models.ComputedChannelDefinition { Formula = "CH0" };
        Assert.Null(channel.FormulaError);
        var changed = new List<string?>();
        channel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        channel.Formula = "CH0 # 1";
        Assert.Contains("第 5 个字符", channel.FormulaError);
        Assert.Equal("CH0 # 1", channel.Formula);
        Assert.Contains(nameof(channel.FormulaError), changed);
        Assert.Null(new ComputedChannelEvaluator().Evaluate(channel.Formula, [[1, 2]], 0, 2, missing: 0));

        channel.Formula = "\u2212CH0";
        Assert.Null(channel.FormulaError);
    }

    [Fact]
    public void ParsedFormulasAreCachedUntilForgottenOrCleared()
    {
        var evaluator = new ComputedChannelEvaluator();
        var first = evaluator.GetOrCreate("sqrt(CH0*CH0 + CH1*CH1)");

        Assert.NotNull(first);
        Assert.Same(first, evaluator.GetOrCreate("sqrt(CH0*CH0 + CH1*CH1)"));

        evaluator.Forget("sqrt(CH0*CH0 + CH1*CH1)");
        var second = evaluator.GetOrCreate("sqrt(CH0*CH0 + CH1*CH1)");
        Assert.NotSame(first, second);

        evaluator.Clear();
        Assert.NotSame(second, evaluator.GetOrCreate("sqrt(CH0*CH0 + CH1*CH1)"));
    }
}
