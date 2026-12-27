namespace MagnetometerSystem.Core.Helpers;

/// <summary>
/// 简易公式求值器（Shunting-yard 算法）
/// 支持变量：CH0~CH7、Total
/// 支持运算：+ - * / sqrt abs pow；一元负号可用于数字、变量、括号和函数，优先级高于乘除（2*-CH0、-CH0*CH1）。
/// 从文档复制来的数学负号（U+2212）、×、÷ 和全角的括号、加减乘除号、逗号按对应的半角字符处理；其他无法识别的内容和语法错误（括号不配对、缺少数值、参数个数不对等）以 <see cref="FormatException"/> 说明原文中的位置。
/// 不支持 ^，乘方用 pow：-pow(CH0,2) 先乘方再取负，pow(-CH0,2) 先取负再乘方。
/// 示例公式：CH0 / CH1、sqrt(CH0*CH0 + CH1*CH1 + CH2*CH2)
/// </summary>
public class FormulaEvaluator
{
    private readonly string _formula;
    private readonly List<Token> _rpn; // 逆波兰表达式

    public FormulaEvaluator(string formula)
    {
        _formula = formula;
        _rpn = ToRPN(Parse(formula));
    }

    /// <summary>
    /// 使用给定通道值求值
    /// </summary>
    /// <param name="channelValues">CH0~CH7 的值</param>
    /// <param name="totalField">总场值（可选）</param>
    /// <returns>计算结果，失败返回 NaN</returns>
    public double Evaluate(double[] channelValues, double? totalField = null)
    {
        var stack = new Stack<double>();

        foreach (var token in _rpn)
        {
            switch (token.Type)
            {
                case TokenType.Number:
                    stack.Push(token.Value);
                    break;

                case TokenType.Variable:
                    if (token.Name == "Total" || token.Name == "TOTAL")
                    {
                        stack.Push(totalField ?? double.NaN);
                    }
                    else if (token.Name.StartsWith("CH", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse(token.Name[2..], out int idx)
                             && idx >= 0 && idx < channelValues.Length)
                    {
                        stack.Push(channelValues[idx]);
                    }
                    else
                    {
                        return double.NaN;
                    }
                    break;

                case TokenType.Negate:
                    if (stack.Count < 1) return double.NaN;
                    stack.Push(-stack.Pop());
                    break;

                case TokenType.Operator:
                    if (stack.Count < 2) return double.NaN;
                    double b = stack.Pop(), a = stack.Pop();
                    stack.Push(token.Name switch
                    {
                        "+" => a + b,
                        "-" => a - b,
                        "*" => a * b,
                        "/" => b != 0 ? a / b : double.NaN,
                        _ => double.NaN
                    });
                    break;

                case TokenType.Function:
                    if (token.Name == "pow")
                    {
                        if (stack.Count < 2) return double.NaN;
                        double exp = stack.Pop(), bas = stack.Pop();
                        stack.Push(Math.Pow(bas, exp));
                    }
                    else
                    {
                        if (stack.Count < 1) return double.NaN;
                        double arg = stack.Pop();
                        stack.Push(token.Name switch
                        {
                            "sqrt" => Math.Sqrt(arg),
                            "abs" => Math.Abs(arg),
                            "log" => Math.Log10(arg),
                            "ln" => Math.Log(arg),
                            "sin" => Math.Sin(arg),
                            "cos" => Math.Cos(arg),
                            _ => double.NaN
                        });
                    }
                    break;
            }
        }

        return stack.Count == 1 ? stack.Pop() : double.NaN;
    }

    /// <summary>验证公式是否合法</summary>
    public static bool TryValidate(string formula, out string? error)
    {
        try
        {
            var eval = new FormulaEvaluator(formula);
            var testValues = new double[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            double result = eval.Evaluate(testValues, 10);
            if (double.IsNaN(result))
            {
                error = "公式求值结果为 NaN（检查变量名和运算）";
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>公式中第一处写错的地方及其位置，与构造求值器时的检查相同；没有时为 null。空公式、变量是否存在不在这里检查。</summary>
    public static string? FindSyntaxError(string? formula)
    {
        if (string.IsNullOrWhiteSpace(formula)) return null;
        try { Parse(formula); return null; }
        catch (FormatException ex) { return ex.Message; }
    }

    #region Tokenizer & Parser

    private enum TokenType { Number, Variable, Operator, Negate, Function, LeftParen, RightParen, Comma }

    /// <param name="Position">在原文中是第几个字符，从 1 开始。</param>
    private record Token(TokenType Type, int Position, string Name = "", double Value = 0);

    /// <summary>分词并检查语法；有问题时抛出 <see cref="FormatException"/>。求值、验证和界面提示都从这里得到同样的结论。</summary>
    private static List<Token> Parse(string formula)
    {
        var tokens = Tokenize(formula);
        CheckSyntax(tokens);
        return tokens;
    }

    /// <summary>从左到右检查：该写数值的地方要有数值，两个数值之间要有运算符，括号配对，逗号只分隔函数的参数，参数个数正确。</summary>
    private static void CheckSyntax(List<Token> tokens)
    {
        var open = new Stack<(Token Paren, Token? Function, int Arguments)>();
        Token? previous = null;
        bool needsValue = true; // 接下来应当是数值、变量、函数、左括号或负号
        foreach (var token in tokens)
        {
            switch (token.Type)
            {
                case TokenType.Number or TokenType.Variable or TokenType.Function or TokenType.LeftParen when !needsValue:
                    throw Error(token, token.Type == TokenType.LeftParen && previous?.Type == TokenType.Variable
                        ? $"的左括号不能写在“{previous.Name}”后面；可用的函数有 {string.Join("、", Functions)}，函数名与括号之间不能有空格"
                        : "前缺少运算符");
                case TokenType.Number or TokenType.Variable:
                    needsValue = false;
                    break;
                case TokenType.Operator:
                    if (needsValue) throw Error(token, $"“{token.Name}”前缺少数值");
                    needsValue = true;
                    break;
                case TokenType.LeftParen:
                    open.Push((token, previous?.Type == TokenType.Function ? previous : null, 1));
                    break;
                case TokenType.Comma:
                    if (!open.TryPop(out var call) || call.Function is null) throw Error(token, "的逗号不在函数的参数之间");
                    if (needsValue) throw Error(token, "的逗号前缺少数值");
                    if (call.Arguments == ArgumentCount(call.Function)) throw Error(token, $"的逗号多余：{call.Function.Name} 只有 {call.Arguments} 个参数");
                    open.Push((call.Paren, call.Function, call.Arguments + 1));
                    needsValue = true;
                    break;
                case TokenType.RightParen:
                    if (!open.TryPop(out var group)) throw Error(token, "的右括号没有对应的左括号");
                    if (needsValue) throw Error(token, "的右括号前缺少数值");
                    if (group.Function is { } function && group.Arguments != ArgumentCount(function))
                        throw Error(token, $"的右括号前缺少参数：{function.Name} 需要 {ArgumentCount(function)} 个");
                    break;
            }
            previous = token;
        }
        if (previous != null && needsValue) throw Error(previous, "后缺少数值");
        if (open.TryPeek(out var unclosed)) throw Error(unclosed.Paren, "的左括号没有对应的右括号");

        static int ArgumentCount(Token function) => function.Name == "pow" ? 2 : 1;
        static FormatException Error(Token token, string problem) => new($"第 {token.Position} 个字符{problem}");
    }

    private static readonly string[] Functions = ["sqrt", "abs", "pow", "log", "ln", "sin", "cos"];

    private static List<Token> Tokenize(string formula)
    {
        var tokens = new List<Token>();
        formula = string.Concat(formula.Select(ToAscii)); // 逐个替换，位置不变
        int i = 0;
        while (i < formula.Length)
        {
            char c = formula[i];

            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '(') { tokens.Add(new Token(TokenType.LeftParen, i + 1)); i++; continue; }
            if (c == ')') { tokens.Add(new Token(TokenType.RightParen, i + 1)); i++; continue; }
            if (c == ',') { tokens.Add(new Token(TokenType.Comma, i + 1)); i++; continue; }

            if (c == '+' || c == '-' || c == '*' || c == '/')
            {
                // 一元负号：出现在开头、左括号、逗号或另一个运算符之后
                if (c == '-' && (tokens.Count == 0 || tokens[^1].Type is TokenType.LeftParen or TokenType.Operator
                    or TokenType.Negate or TokenType.Comma))
                {
                    // 后面紧跟数字时直接读成负数，否则作为取负运算
                    int sign = ++i;
                    if (i < formula.Length && (char.IsDigit(formula[i]) || formula[i] == '.'))
                        tokens.Add(new Token(TokenType.Number, sign, Value: -ReadNumber(formula, ref i)));
                    else tokens.Add(new Token(TokenType.Negate, sign));
                    continue;
                }

                tokens.Add(new Token(TokenType.Operator, i + 1, Name: c.ToString()));
                i++;
                continue;
            }

            if (char.IsDigit(c) || c == '.')
            {
                tokens.Add(new Token(TokenType.Number, i + 1, Value: ReadNumber(formula, ref i)));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < formula.Length && (char.IsLetterOrDigit(formula[i]) || formula[i] == '_'))
                    i++;
                string word = formula[start..i];

                // 检查是否是函数（后面跟着左括号）
                if (Functions.Contains(word.ToLower()) && i < formula.Length && formula[i] == '(')
                {
                    tokens.Add(new Token(TokenType.Function, start + 1, Name: word.ToLower()));
                }
                else
                {
                    tokens.Add(new Token(TokenType.Variable, start + 1, Name: word));
                }
                continue;
            }

            // 跳过会改变公式的含义（例如丢掉负号或括号）。不可见字符也能凭编码找到。
            var rune = System.Text.Rune.TryGetRuneAt(formula, i, out var r) ? r : System.Text.Rune.ReplacementChar;
            throw new FormatException($"第 {i + 1} 个字符“{rune}”（U+{rune.Value:X4}）无法识别，请改正或删除");
        }
        return tokens;
    }

    /// <summary>含义确定的数学符号和全角标点换成对应的半角字符，其余原样返回。</summary>
    private static char ToAscii(char c) => c switch
    {
        '\u2212' or '\uFF0D' => '-', // 数学负号、全角减号
        '\uFF0B' => '+',
        '\u00D7' or '\uFF0A' => '*', // ×、全角星号
        '\u00F7' or '\uFF0F' => '/', // ÷、全角斜杠
        '\uFF08' => '(',
        '\uFF09' => ')',
        '\uFF0C' => ',',
        _ => c,
    };

    /// <summary>从 <paramref name="i"/> 读一个数字并移到它后面；读不成数字时说明位置，不丢掉这一段。</summary>
    private static double ReadNumber(string formula, ref int i)
    {
        int start = i;
        while (i < formula.Length && (char.IsDigit(formula[i]) || formula[i] == '.'))
            i++;
        return double.TryParse(formula[start..i], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value)
            ? value
            : throw new FormatException($"第 {start + 1} 个字符起的“{formula[start..i]}”不是有效的数字");
    }

    private static int Precedence(string op) => op switch
    {
        "+" or "-" => 1,
        "*" or "/" => 2,
        _ => 0
    };

    private static List<Token> ToRPN(List<Token> tokens)
    {
        var output = new List<Token>();
        var opStack = new Stack<Token>();

        foreach (var token in tokens)
        {
            switch (token.Type)
            {
                case TokenType.Number:
                case TokenType.Variable:
                    output.Add(token);
                    break;

                case TokenType.Function:
                case TokenType.Negate: // 前缀运算：等操作数输出后再弹出
                    opStack.Push(token);
                    break;

                case TokenType.Comma:
                    while (opStack.Count > 0 && opStack.Peek().Type != TokenType.LeftParen)
                        output.Add(opStack.Pop());
                    break;

                case TokenType.Operator:
                    while (opStack.Count > 0
                           && (opStack.Peek().Type == TokenType.Negate
                               || opStack.Peek().Type == TokenType.Operator
                               && Precedence(opStack.Peek().Name) >= Precedence(token.Name)))
                    {
                        output.Add(opStack.Pop());
                    }
                    opStack.Push(token);
                    break;

                case TokenType.LeftParen:
                    opStack.Push(token);
                    break;

                case TokenType.RightParen:
                    while (opStack.Count > 0 && opStack.Peek().Type != TokenType.LeftParen)
                        output.Add(opStack.Pop());
                    if (opStack.Count > 0) opStack.Pop(); // pop '('
                    if (opStack.Count > 0 && opStack.Peek().Type == TokenType.Function)
                        output.Add(opStack.Pop());
                    break;
            }
        }

        while (opStack.Count > 0)
            output.Add(opStack.Pop());

        return output;
    }

    #endregion
}
