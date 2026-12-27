using MagnetometerSystem.Core.Helpers;

namespace MagnetometerSystem.Core.Tests;

public class FormulaEvaluatorTests
{
    private static readonly double[] DefaultChannels = { 100, 200, 300, 400, 500, 600, 700, 800 };

    [Fact]
    public void Evaluate_BasicAddition()
    {
        var eval = new FormulaEvaluator("CH0 + CH1");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(300.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_ArithmeticPrecedence()
    {
        // 100 + 200 * 300 = 100 + 60000 = 60100
        var eval = new FormulaEvaluator("CH0 + CH1 * CH2");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(60100.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_Parentheses()
    {
        // (100 + 200) * 300 = 90000
        var eval = new FormulaEvaluator("(CH0 + CH1) * CH2");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(90000.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_VariableSubstitution_Total()
    {
        var eval = new FormulaEvaluator("Total");
        double result = eval.Evaluate(DefaultChannels, totalField: 54321.0);
        Assert.Equal(54321.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_Sqrt()
    {
        // sqrt(400) = 20
        var eval = new FormulaEvaluator("sqrt(CH3)");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(20.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_Abs_NegativeResult()
    {
        // abs(100 - 300) = abs(-200) = 200
        var eval = new FormulaEvaluator("abs(CH0 - CH2)");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(200.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_Pow()
    {
        // pow(100, 2) = 10000
        var eval = new FormulaEvaluator("pow(CH0, 2)");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(10000.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_SinCos()
    {
        // sin(0) = 0, cos(0) = 1
        double[] channels = { 0, 0, 0, 0, 0, 0, 0, 0 };
        var sinEval = new FormulaEvaluator("sin(CH0)");
        var cosEval = new FormulaEvaluator("cos(CH0)");

        Assert.Equal(0.0, sinEval.Evaluate(channels), precision: 10);
        Assert.Equal(1.0, cosEval.Evaluate(channels), precision: 10);
    }

    [Fact]
    public void Evaluate_Log10()
    {
        // log(100) = 2
        var eval = new FormulaEvaluator("log(CH0)");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(2.0, result, precision: 10);
    }

    [Fact]
    public void Evaluate_DivisionByZero_ReturnsNaN()
    {
        double[] channels = { 100, 0, 0, 0, 0, 0, 0, 0 };
        var eval = new FormulaEvaluator("CH0 / CH1");
        double result = eval.Evaluate(channels);
        Assert.True(double.IsNaN(result));
    }

    [Fact]
    public void Evaluate_InvalidVariable_ReturnsNaN()
    {
        var eval = new FormulaEvaluator("CH99");
        double result = eval.Evaluate(DefaultChannels);
        Assert.True(double.IsNaN(result));
    }

    [Fact]
    public void Evaluate_ComplexFormula_MagnitudeCalculation()
    {
        // sqrt(CH0*CH0 + CH1*CH1 + CH2*CH2)
        // = sqrt(10000 + 40000 + 90000) = sqrt(140000)
        var eval = new FormulaEvaluator("sqrt(CH0*CH0 + CH1*CH1 + CH2*CH2)");
        double result = eval.Evaluate(DefaultChannels);
        double expected = Math.Sqrt(100 * 100 + 200 * 200 + 300 * 300);
        Assert.Equal(expected, result, precision: 6);
    }

    [Fact]
    public void Evaluate_NegativeNumberLiteral()
    {
        // -5 + CH0 = -5 + 100 = 95
        var eval = new FormulaEvaluator("-5 + CH0");
        double result = eval.Evaluate(DefaultChannels);
        Assert.Equal(95.0, result, precision: 10);
    }

    [Fact]
    public void TryValidate_ValidFormula_ReturnsTrue()
    {
        bool valid = FormulaEvaluator.TryValidate("CH0 + CH1", out string? error);
        Assert.True(valid);
        Assert.Null(error);
    }

    [Fact]
    public void TryValidate_InvalidFormula_ReturnsFalse()
    {
        bool valid = FormulaEvaluator.TryValidate("CH99", out string? error);
        Assert.False(valid);
        Assert.NotNull(error);
    }

    // ---- 一元负号：CH0 = 5，CH1 = 2 ----

    [Theory]
    [InlineData("-CH0", -5)]
    [InlineData("- CH0", -5)]
    [InlineData("-(CH0-CH1)", -3)]
    [InlineData("(-CH0)", -5)]
    [InlineData("2--CH0", 7)]
    [InlineData("2 - -3", 5)]
    [InlineData("2+-CH0", -3)]
    [InlineData("2*-CH0", -10)]
    [InlineData("2*-(CH0-CH1)", -6)]
    [InlineData("-CH0*CH1", -10)]
    [InlineData("-CH0+CH1", -3)]
    [InlineData("10/-CH0*CH1", -4)]
    [InlineData("--CH0", 5)]
    [InlineData("-sqrt(4)", -2)]
    [InlineData("-sqrt(4)*CH0", -10)]
    [InlineData("abs(-CH0)", 5)]
    [InlineData("pow(-CH0,2)", 25)]
    [InlineData("-pow(CH0,2)", -25)]
    [InlineData("pow(CH0,-CH1)", 0.04)]
    [InlineData("pow(CH0,-2)", 0.04)]
    [InlineData("-Total", -9)]
    public void Evaluate_UnaryMinus(string formula, double expected)
    {
        Assert.Equal(expected, new FormulaEvaluator(formula).Evaluate([5, 2], totalField: 9), precision: 12);
        Assert.True(FormulaEvaluator.TryValidate(formula, out var error), error);
    }

    /// <summary>原来就正确的公式，结果不能变。</summary>
    [Theory]
    [InlineData("-5 + CH0", 0)]
    [InlineData("-5*CH0", -25)]
    [InlineData("CH0*-2", -10)]
    [InlineData("CH0--2", 7)]
    [InlineData("(-2)*CH0", -10)]
    [InlineData("-.5*CH1", -1)]
    [InlineData("CH0-CH1-1", 2)]
    [InlineData("CH0-CH1*2", 1)]
    [InlineData("CH0/CH1/2", 1.25)]
    [InlineData("(CH0-CH1)*-1", -3)]
    [InlineData("sqrt(CH0*CH0+CH1*CH1)", 5.385164807134504)]
    public void Evaluate_ExistingFormulasKeepTheirResults(string formula, double expected) =>
        Assert.Equal(expected, new FormulaEvaluator(formula).Evaluate([5, 2]), precision: 12);

    [Theory]
    [InlineData("-")]
    [InlineData("CH0-")]
    [InlineData("CH0*-")]
    [InlineData("-()")]
    [InlineData("-CH0^2")] // 不支持 ^；平方写成 pow(CH0,2)，负号在函数外时先算乘方
    public void TryValidate_RejectsIncompleteOrUnsupportedMinus(string formula) =>
        Assert.False(FormulaEvaluator.TryValidate(formula, out _));

    // ---- 复制来的数学负号与无法识别的字符（Issue #36 复核）----

    [Theory]
    [InlineData("\u2212CH0", -5)]
    [InlineData("CH0\u2212CH1", 3)]
    [InlineData("\u22125 + CH0", 0)]
    [InlineData("2*\u2212(CH0 \u2212 CH1)", -6)]
    [InlineData("pow(CH0,\u22122)", 0.04)]
    public void MathematicalMinusSign_IsAMinus(string formula, double expected)
    {
        Assert.Equal(expected, new FormulaEvaluator(formula).Evaluate([5, 2]), precision: 12);
        Assert.True(FormulaEvaluator.TryValidate(formula, out var error), error);
    }

    [Theory]
    [InlineData("\uFF08CH0-CH1\uFF09*2", 6)]
    [InlineData("CH0\uFF0BCH1", 7)]
    [InlineData("\uFF0DCH0\uFF0DCH1", -7)]
    [InlineData("pow\uFF08CH0\uFF0C2\uFF09", 25)]
    [InlineData("CH0\u00D7CH1", 10)]
    [InlineData("CH0\u00F7\uFF0D2", -2.5)]
    [InlineData("CH0\uFF0ACH1", 10)]
    [InlineData("CH0\uFF0FCH1", 2.5)]
    [InlineData("\uFF08CH0+CH1\uFF09*2", 14)]
    public void FullWidthPunctuationAndMultiplicationSigns_MeanTheSameAsAscii(string formula, double expected)
    {
        Assert.Equal(expected, new FormulaEvaluator(formula).Evaluate([5, 2]), precision: 12);
        Assert.Null(FormulaEvaluator.FindUnrecognizedText(formula));
    }

    [Theory]
    [InlineData("\u2013CH0", 1)]               // 短横线
    [InlineData("CH0 # CH1", 5)]
    [InlineData("CH0;", 4)]
    [InlineData("CH0\uFF1BCH1", 4)]            // 全角分号
    [InlineData("CH0\u200B", 4)]               // 零宽空格
    [InlineData("CH0 + 1.2.3", 7)]             // 读不成数字的一段原来也被丢掉
    [InlineData("1.2.3 CH0", 1)]
    [InlineData("CH0*-1.2.3", 6)]
    [InlineData("CH0 + \uFF15", 7)]            // 全角数字
    [InlineData("CH0\U0001F600", 4)]
    public void UnrecognizedText_IsRejectedWithItsPosition(string formula, int position)
    {
        Assert.False(FormulaEvaluator.TryValidate(formula, out var error));
        Assert.Contains($"第 {position} 个字符", error);
        Assert.Throws<FormatException>(() => new FormulaEvaluator(formula));
    }

    // ---- 语法检查：写错的公式不能给出数值（PR #62 复审），CH0 = 5，CH1 = 2 ----

    /// <summary>位置是原文中的字符位置；验证、实际求值和界面提示用同一个检查。</summary>
    [Theory]
    [InlineData("CH0+CH1\uFF09*2", 8)]
    [InlineData("CH0+CH1\uFF0C*2", 8)]
    [InlineData("CH0+CH1\uFF0C/2", 8)]
    [InlineData("pow\uFF08CH0\uFF0C2\uFF0C\uFF09", 10)]
    [InlineData("CH0+CH1)*2", 8)]
    [InlineData("CH0+CH1,*2", 8)]
    [InlineData("pow(CH0,2,)", 10)]
    [InlineData("pow(CH0)", 8)]
    [InlineData("pow(,2)", 5)]
    [InlineData("abs(CH0,2)", 8)]
    [InlineData("abs()", 5)]
    [InlineData("(CH0,CH1)", 5)]
    [InlineData("(CH0+CH1", 1)]
    [InlineData("2*sqrt(4", 7)]
    [InlineData("CH0+*2", 5)]
    [InlineData("CH0*", 4)]
    [InlineData("CH0 CH1", 5)]
    [InlineData("2(CH0)", 2)]
    [InlineData("(CH0)2", 6)]
    [InlineData("()", 2)]
    public void SyntaxErrors_AreRejectedWithTheirPosition(string formula, int position)
    {
        Assert.False(FormulaEvaluator.TryValidate(formula, out var error));
        Assert.Contains($"第 {position} 个字符", error);
        Assert.Throws<FormatException>(() => new FormulaEvaluator(formula));
        Assert.Contains($"第 {position} 个字符", new MagnetometerSystem.Core.Models.ComputedChannelDefinition { Formula = formula }.FormulaError);
        Assert.Null(new MagnetometerSystem.Core.Processing.ComputedChannelEvaluator().Evaluate(formula, [[5], [2]], 0, 1, missing: 0));
    }

    [Theory]
    [InlineData("CH0+CH1*2", 9)]
    [InlineData("((CH0))", 5)]
    [InlineData("pow((CH0+1),abs(-2))", 36)]
    [InlineData("sqrt(pow(CH0,2)-pow(CH1,2)*4)", 3)]
    [InlineData("pow(abs(-(CH0-CH1)),-(-2))", 9)]
    [InlineData("-(-(-CH0))", -5)]
    public void NestedFormulas_KeepTheirResults(string formula, double expected)
    {
        Assert.Equal(expected, new FormulaEvaluator(formula).Evaluate([5, 2]), precision: 12);
        Assert.True(FormulaEvaluator.TryValidate(formula, out var error), error);
    }
}
