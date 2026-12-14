using System.Globalization;

namespace OpenVJ.Core.Modulation;

/// <summary>
/// Small pure expression language for <c>ctrl.custom</c>: ternary, logical, comparison, arithmetic, power
/// (right-associative), unary, parentheses, numbers, variables, constants <c>pi</c>/<c>e</c>, and a fixed
/// builtin set. Parsed once at plan compile; <see cref="Evaluate"/> allocates nothing on the frame path.
/// Division/modulo by zero and non-finite results yield 0.
/// </summary>
public sealed class CustomExpression
{
    private readonly ExprNode _root;

    private CustomExpression(ExprNode root) => _root = root;

    /// <summary>[Command] Compiles <paramref name="source"/>; false with a user-facing <paramref name="error"/> on failure.</summary>
    public static bool TryParse(
        string? source,
        string inputName,
        IReadOnlyList<string>? argNames,
        out CustomExpression? expression,
        out string? error)
    {
        expression = null;
        if (string.IsNullOrWhiteSpace(source))
        {
            error = "Выражение пустое.";
            return false;
        }

        Parser parser = new(source, inputName ?? string.Empty, argNames ?? []);
        ExprNode? root = parser.ParseExpression();
        if (root is null || parser.HasError)
        {
            error = parser.Error;
            return false;
        }

        parser.SkipWhitespace();
        if (!parser.AtEnd)
        {
            error = parser.ErrorAt($"лишний текст «{parser.CurrentWord()}»");
            return false;
        }

        expression = new CustomExpression(root);
        error = null;
        return true;
    }

    /// <summary>[Command] Evaluates with the node's input signal and scalar argument slots. Never throws.</summary>
    public float Evaluate(float input, ReadOnlySpan<float> args)
    {
        float result = _root.Eval(input, args);
        return float.IsFinite(result) ? result : 0f;
    }

    private enum BinaryOp
    {
        Add, Sub, Mul, Div, Mod, Pow,
        Lt, Le, Gt, Ge, Eq, Ne, And, Or,
    }

    private enum UnaryOp
    {
        Neg, Pos, Not,
    }

    private enum FuncOp
    {
        Sin, Cos, Tan, Asin, Acos, Atan, Atan2, Sqrt, Exp, Log, Log2, Log10, Abs, Sign,
        Min, Max, Clamp, Lerp, Smoothstep, Fract, Floor, Ceil, Round, Trunc, Pow,
    }

    private abstract class ExprNode
    {
        public abstract float Eval(float input, ReadOnlySpan<float> args);
    }

    private sealed class NumberNode(float value) : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args) => value;
    }

    private sealed class InputNode : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args) => input;
    }

    private sealed class ArgNode(int index) : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args)
            => (uint)index < (uint)args.Length ? args[index] : 0f;
    }

    private sealed class UnaryNode(UnaryOp op, ExprNode operand) : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args)
        {
            float v = operand.Eval(input, args);
            float r = op switch
            {
                UnaryOp.Neg => -v,
                UnaryOp.Pos => v,
                _ => v == 0f ? 1f : 0f,
            };
            return float.IsFinite(r) ? r : 0f;
        }
    }

    private sealed class BinaryNode(BinaryOp op, ExprNode left, ExprNode right) : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args)
        {
            float a = left.Eval(input, args);
            float b = right.Eval(input, args);
            float r = op switch
            {
                BinaryOp.Add => a + b,
                BinaryOp.Sub => a - b,
                BinaryOp.Mul => a * b,
                BinaryOp.Div => b == 0f ? 0f : a / b,
                BinaryOp.Mod => b == 0f ? 0f : a % b,
                BinaryOp.Pow => MathF.Pow(a, b),
                BinaryOp.Lt => a < b ? 1f : 0f,
                BinaryOp.Le => a <= b ? 1f : 0f,
                BinaryOp.Gt => a > b ? 1f : 0f,
                BinaryOp.Ge => a >= b ? 1f : 0f,
                BinaryOp.Eq => a == b ? 1f : 0f,
                BinaryOp.Ne => a != b ? 1f : 0f,
                BinaryOp.And => a != 0f && b != 0f ? 1f : 0f,
                _ => a != 0f || b != 0f ? 1f : 0f,
            };
            return float.IsFinite(r) ? r : 0f;
        }
    }

    private sealed class TernaryNode(ExprNode condition, ExprNode whenTrue, ExprNode whenFalse) : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args)
            => condition.Eval(input, args) != 0f
                ? whenTrue.Eval(input, args)
                : whenFalse.Eval(input, args);
    }

    private sealed class CallNode(FuncOp op, ExprNode[] arguments) : ExprNode
    {
        public override float Eval(float input, ReadOnlySpan<float> args)
        {
            float a = arguments[0].Eval(input, args);
            float b = arguments.Length > 1 ? arguments[1].Eval(input, args) : 0f;
            float c = arguments.Length > 2 ? arguments[2].Eval(input, args) : 0f;
            float r;
            switch (op)
            {
                case FuncOp.Sin: r = MathF.Sin(a); break;
                case FuncOp.Cos: r = MathF.Cos(a); break;
                case FuncOp.Tan: r = MathF.Tan(a); break;
                case FuncOp.Asin: r = MathF.Asin(a); break;
                case FuncOp.Acos: r = MathF.Acos(a); break;
                case FuncOp.Atan: r = MathF.Atan(a); break;
                case FuncOp.Atan2: r = MathF.Atan2(a, b); break;
                case FuncOp.Sqrt: r = MathF.Sqrt(a); break;
                case FuncOp.Exp: r = MathF.Exp(a); break;
                case FuncOp.Log: r = MathF.Log(a); break;
                case FuncOp.Log2: r = MathF.Log2(a); break;
                case FuncOp.Log10: r = MathF.Log10(a); break;
                case FuncOp.Abs: r = MathF.Abs(a); break;
                case FuncOp.Sign: r = a > 0f ? 1f : (a < 0f ? -1f : 0f); break;
                case FuncOp.Min: r = MathF.Min(a, b); break;
                case FuncOp.Max: r = MathF.Max(a, b); break;
                case FuncOp.Clamp:
                {
                    float lo = MathF.Min(b, c);
                    float hi = MathF.Max(b, c);
                    r = a < lo ? lo : (a > hi ? hi : a);
                    break;
                }
                case FuncOp.Lerp: r = a + (b - a) * c; break;
                case FuncOp.Smoothstep:
                {
                    float span = c - b;
                    if (MathF.Abs(span) < 1e-7f)
                        r = a >= b ? 1f : 0f;
                    else
                    {
                        float t = Math.Clamp((a - b) / span, 0f, 1f);
                        r = t * t * (3f - 2f * t);
                    }
                    break;
                }
                case FuncOp.Fract: r = a - MathF.Floor(a); break;
                case FuncOp.Floor: r = MathF.Floor(a); break;
                case FuncOp.Ceil: r = MathF.Ceiling(a); break;
                case FuncOp.Round: r = MathF.Round(a, MidpointRounding.AwayFromZero); break;
                case FuncOp.Trunc: r = MathF.Truncate(a); break;
                default: r = MathF.Pow(a, b); break;
            }

            return float.IsFinite(r) ? r : 0f;
        }
    }

    private sealed class Parser
    {
        private readonly string _source;
        private readonly string _inputName;
        private readonly IReadOnlyList<string> _argNames;
        private int _pos;

        public Parser(string source, string inputName, IReadOnlyList<string> argNames)
        {
            _source = source;
            _inputName = inputName;
            _argNames = argNames;
        }

        public bool HasError { get; private set; }

        public string Error { get; private set; } = string.Empty;

        public bool AtEnd
        {
            get
            {
                SkipWhitespace();
                return _pos >= _source.Length;
            }
        }

        public string ErrorAt(string message)
        {
            HasError = true;
            Error = $"Позиция {_pos + 1}: {message}.";
            return Error;
        }

        public string CurrentWord()
        {
            SkipWhitespace();
            int start = _pos;
            while (_pos < _source.Length && IsIdentifierPart(_source[_pos]))
                _pos++;
            return _pos > start ? _source[start.._pos] : (_pos < _source.Length ? _source[_pos].ToString() : "конец");
        }

        public void SkipWhitespace()
        {
            while (_pos < _source.Length && char.IsWhiteSpace(_source[_pos]))
                _pos++;
        }

        public ExprNode? ParseExpression()
        {
            ExprNode? condition = ParseOr();
            if (condition is null)
                return null;

            SkipWhitespace();
            if (_pos < _source.Length && _source[_pos] == '?')
            {
                _pos++;
                ExprNode? whenTrue = ParseExpression();
                if (whenTrue is null)
                    return null;
                SkipWhitespace();
                if (_pos >= _source.Length || _source[_pos] != ':')
                {
                    ErrorAt("ожидается ':' для тернарного оператора");
                    return null;
                }

                _pos++;
                ExprNode? whenFalse = ParseExpression();
                if (whenFalse is null)
                    return null;
                return new TernaryNode(condition, whenTrue, whenFalse);
            }

            return condition;
        }

        private ExprNode? ParseOr()
        {
            ExprNode? left = ParseAnd();
            while (left is not null)
            {
                SkipWhitespace();
                if (Match("||"))
                    left = new BinaryNode(BinaryOp.Or, left, ParseAnd()!);
                else
                    return left;
            }
            return null;
        }

        private ExprNode? ParseAnd()
        {
            ExprNode? left = ParseEquality();
            while (left is not null)
            {
                SkipWhitespace();
                if (Match("&&"))
                    left = new BinaryNode(BinaryOp.And, left, ParseEquality()!);
                else
                    return left;
            }
            return null;
        }

        private ExprNode? ParseEquality()
        {
            ExprNode? left = ParseRelational();
            while (left is not null)
            {
                SkipWhitespace();
                if (Match("=="))
                    left = new BinaryNode(BinaryOp.Eq, left, ParseRelational()!);
                else if (Match("!="))
                    left = new BinaryNode(BinaryOp.Ne, left, ParseRelational()!);
                else
                    return left;
            }
            return null;
        }

        private ExprNode? ParseRelational()
        {
            ExprNode? left = ParseAdditive();
            while (left is not null)
            {
                SkipWhitespace();
                if (Match("<="))
                    left = new BinaryNode(BinaryOp.Le, left, ParseAdditive()!);
                else if (Match(">="))
                    left = new BinaryNode(BinaryOp.Ge, left, ParseAdditive()!);
                else if (Match("<"))
                    left = new BinaryNode(BinaryOp.Lt, left, ParseAdditive()!);
                else if (Match(">"))
                    left = new BinaryNode(BinaryOp.Gt, left, ParseAdditive()!);
                else
                    return left;
            }
            return null;
        }

        private ExprNode? ParseAdditive()
        {
            ExprNode? left = ParseMultiplicative();
            while (left is not null)
            {
                SkipWhitespace();
                if (Match("+"))
                    left = new BinaryNode(BinaryOp.Add, left, ParseMultiplicative()!);
                else if (Match("-"))
                    left = new BinaryNode(BinaryOp.Sub, left, ParseMultiplicative()!);
                else
                    return left;
            }
            return null;
        }

        private ExprNode? ParseMultiplicative()
        {
            ExprNode? left = ParseUnary();
            while (left is not null)
            {
                SkipWhitespace();
                if (Match("*"))
                    left = new BinaryNode(BinaryOp.Mul, left, ParseUnary()!);
                else if (Match("/"))
                    left = new BinaryNode(BinaryOp.Div, left, ParseUnary()!);
                else if (Match("%"))
                    left = new BinaryNode(BinaryOp.Mod, left, ParseUnary()!);
                else
                    return left;
            }
            return null;
        }

        private ExprNode? ParseUnary()
        {
            SkipWhitespace();
            if (Match("-"))
            {
                ExprNode? operand = ParseUnary();
                return operand is null ? null : new UnaryNode(UnaryOp.Neg, operand);
            }
            if (Match("+"))
            {
                ExprNode? operand = ParseUnary();
                return operand is null ? null : new UnaryNode(UnaryOp.Pos, operand);
            }
            if (Match("!"))
            {
                ExprNode? operand = ParseUnary();
                return operand is null ? null : new UnaryNode(UnaryOp.Not, operand);
            }
            return ParsePower();
        }

        private ExprNode? ParsePower()
        {
            ExprNode? left = ParsePrimary();
            if (left is null)
                return null;
            SkipWhitespace();
            if (Match("^"))
            {
                ExprNode? right = ParseUnary(); // right-associative, and allows 2 ^ -1
                if (right is null)
                    return null;
                return new BinaryNode(BinaryOp.Pow, left, right);
            }
            return left;
        }

        private ExprNode? ParsePrimary()
        {
            SkipWhitespace();
            if (_pos >= _source.Length)
            {
                ErrorAt("ожидается значение");
                return null;
            }

            char c = _source[_pos];
            if (c == '(')
            {
                _pos++;
                ExprNode? inner = ParseExpression();
                if (inner is null)
                    return null;
                SkipWhitespace();
                if (_pos >= _source.Length || _source[_pos] != ')')
                {
                    ErrorAt("не закрыта скобка");
                    return null;
                }
                _pos++;
                return inner;
            }

            if ((c >= '0' && c <= '9') || c == '.')
                return ParseNumber();

            if (IsIdentifierStart(c))
                return ParseIdentifier();

            ErrorAt($"неожиданный символ '{c}'");
            return null;
        }

        private ExprNode? ParseNumber()
        {
            int start = _pos;
            bool digits = false;
            while (_pos < _source.Length && char.IsAsciiDigit(_source[_pos]))
            {
                _pos++;
                digits = true;
            }

            if (_pos < _source.Length && _source[_pos] == '.')
            {
                _pos++;
                bool fracDigits = false;
                while (_pos < _source.Length && char.IsAsciiDigit(_source[_pos]))
                {
                    _pos++;
                    fracDigits = true;
                }
                if (!fracDigits || _pos < _source.Length && _source[_pos] == '.')
                {
                    ErrorAt("некорректное число");
                    return null;
                }
                digits = true;
            }

            if (!digits)
            {
                ErrorAt("некорректное число");
                return null;
            }

            // Optional scientific exponent: only when followed by digits/sign+digits, so "2e" stays an error.
            if (_pos < _source.Length && (_source[_pos] == 'e' || _source[_pos] == 'E'))
            {
                int save = _pos;
                _pos++;
                if (_pos < _source.Length && (_source[_pos] == '+' || _source[_pos] == '-'))
                    _pos++;
                bool expDigits = false;
                while (_pos < _source.Length && char.IsAsciiDigit(_source[_pos]))
                {
                    _pos++;
                    expDigits = true;
                }
                if (!expDigits)
                    _pos = save;
            }

            if (_pos < _source.Length && IsIdentifierStart(_source[_pos]))
            {
                ErrorAt("ожидается оператор");
                return null;
            }

            if (!float.TryParse(_source.AsSpan(start, _pos - start), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out float value) || !float.IsFinite(value))
            {
                ErrorAt("некорректное число");
                return null;
            }

            return new NumberNode(value);
        }

        private ExprNode? ParseIdentifier()
        {
            int start = _pos;
            _pos++;
            while (_pos < _source.Length && IsIdentifierPart(_source[_pos]))
                _pos++;
            string word = _source[start.._pos];

            SkipWhitespace();
            if (_pos < _source.Length && _source[_pos] == '(')
            {
                _pos++;
                if (!TryResolveBuiltin(word, out FuncOp op, out int arity))
                {
                    ErrorAt($"неизвестная функция «{word}»");
                    return null;
                }

                List<ExprNode> args = new(arity);
                SkipWhitespace();
                if (_pos < _source.Length && _source[_pos] == ')')
                {
                    if (arity != 0)
                    {
                        ErrorAt($"функция «{word}» ожидает {arity} аргумент(ов)");
                        return null;
                    }
                    _pos++;
                    return new CallNode(op, []);
                }

                while (true)
                {
                    ExprNode? arg = ParseExpression();
                    if (arg is null)
                        return null;
                    args.Add(arg);
                    SkipWhitespace();
                    if (_pos < _source.Length && _source[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_pos < _source.Length && _source[_pos] == ')')
                    {
                        _pos++;
                        break;
                    }
                    ErrorAt("ожидается ',' или ')'");
                    return null;
                }

                if (args.Count != arity)
                {
                    ErrorAt($"функция «{word}» ожидает {arity} аргумент(ов), получено {args.Count}");
                    return null;
                }

                return new CallNode(op, [.. args]);
            }

            if (string.Equals(word, _inputName, StringComparison.Ordinal))
                return new InputNode();
            for (int i = 0; i < _argNames.Count; i++)
            {
                if (string.Equals(word, _argNames[i], StringComparison.Ordinal))
                    return new ArgNode(i);
            }
            if (string.Equals(word, "pi", StringComparison.Ordinal))
                return new NumberNode(MathF.PI);
            if (string.Equals(word, "e", StringComparison.Ordinal))
                return new NumberNode(MathF.E);

            ErrorAt($"неизвестный идентификатор «{word}»");
            return null;
        }

        private bool Match(string token)
        {
            SkipWhitespace();
            if (_pos + token.Length > _source.Length
                || string.CompareOrdinal(_source, _pos, token, 0, token.Length) != 0)
            {
                return false;
            }

            _pos += token.Length;
            return true;
        }

        private static bool TryResolveBuiltin(string name, out FuncOp op, out int arity)
        {
            switch (name)
            {
                case "sin": op = FuncOp.Sin; arity = 1; return true;
                case "cos": op = FuncOp.Cos; arity = 1; return true;
                case "tan": op = FuncOp.Tan; arity = 1; return true;
                case "asin": op = FuncOp.Asin; arity = 1; return true;
                case "acos": op = FuncOp.Acos; arity = 1; return true;
                case "atan": op = FuncOp.Atan; arity = 1; return true;
                case "atan2": op = FuncOp.Atan2; arity = 2; return true;
                case "sqrt": op = FuncOp.Sqrt; arity = 1; return true;
                case "exp": op = FuncOp.Exp; arity = 1; return true;
                case "log": op = FuncOp.Log; arity = 1; return true;
                case "log2": op = FuncOp.Log2; arity = 1; return true;
                case "log10": op = FuncOp.Log10; arity = 1; return true;
                case "abs": op = FuncOp.Abs; arity = 1; return true;
                case "sign": op = FuncOp.Sign; arity = 1; return true;
                case "min": op = FuncOp.Min; arity = 2; return true;
                case "max": op = FuncOp.Max; arity = 2; return true;
                case "clamp": op = FuncOp.Clamp; arity = 3; return true;
                case "lerp": op = FuncOp.Lerp; arity = 3; return true;
                case "smoothstep": op = FuncOp.Smoothstep; arity = 3; return true;
                case "fract": op = FuncOp.Fract; arity = 1; return true;
                case "floor": op = FuncOp.Floor; arity = 1; return true;
                case "ceil": op = FuncOp.Ceil; arity = 1; return true;
                case "round": op = FuncOp.Round; arity = 1; return true;
                case "trunc": op = FuncOp.Trunc; arity = 1; return true;
                case "pow": op = FuncOp.Pow; arity = 2; return true;
                default: op = default; arity = 0; return false;
            }
        }

        private static bool IsIdentifierStart(char c)
            => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';

        private static bool IsIdentifierPart(char c)
            => IsIdentifierStart(c) || (c >= '0' && c <= '9');
    }
}
