using System.Globalization;
using Ilforge.Debug;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CSharp.RuntimeBinder;

namespace Ilforge.Live;

/// <summary>What an expression can reach.</summary>
interface IScope
{
    /// <summary>A variable, something of `this`, or a static member of the type the code is in.</summary>
    LiveValue? Find(string name);
    LiveType? FindType(string name);
    LiveValue? Member(LiveValue of, string name);
    LiveValue? Static(LiveType type, string name);
    LiveValue Index(LiveValue of, IReadOnlyList<LiveValue> at);
    LiveValue Call(LiveValue? of, LiveType? type, string name, IReadOnlyList<LiveValue> with);
    /// <summary>A method written without anything before it.</summary>
    LiveValue CallHere(string name, IReadOnlyList<LiveValue> with);
}

/// <summary>Works out C# expressions. Arithmetic happens here, everything else in the program.</summary>
sealed class Evaluator(IScope scope)
{
    public LiveValue Evaluate(string text)
    {
        var parsed = SyntaxFactory.ParseExpression(text);
        if (parsed.GetDiagnostics().FirstOrDefault() is { } wrong) throw new DebuggerException(wrong.GetMessage(CultureInfo.InvariantCulture));
        try { return Value(parsed); }
        catch (RuntimeBinderException e) { throw new DebuggerException(e.Message); }
        catch (Exception e) when (e is ArithmeticException or InvalidCastException) { throw new DebuggerException(e.Message); }
    }

    /// <returns>A value or a LiveType.</returns>
    object? ValueOrType(ExpressionSyntax e)
    {
        switch (e)
        {
            case PredefinedTypeSyntax p: return scope.FindType(p.ToString());
            case IdentifierNameSyntax n: return scope.Find(n.Identifier.ValueText) ?? (object?)scope.FindType(n.ToString());
            case AliasQualifiedNameSyntax a: return scope.FindType(a.Name.ToString());
            case MemberAccessExpressionSyntax m when m.IsKind(SyntaxKind.SimpleMemberAccessExpression):
                var name = m.Name.Identifier.ValueText;
                return ValueOrType(m.Expression) switch
                {
                    LiveValue v => scope.Member(Present(v), name) ?? throw new DebuggerException($"{v.TypeName} has nothing called {name}."),
                    LiveType t => scope.Static(t, name) ?? (object?)scope.FindType(m.ToString()) ?? throw new DebuggerException($"{t.Name} has nothing static called {name}."),
                    _ => scope.FindType(m.ToString()),
                };
            default: return Value(e);
        }
    }

    static LiveValue Present(LiveValue v) => v.Kind switch
    {
        LiveKind.Null => throw new DebuggerException("It is null, so there is nothing inside."),
        LiveKind.Gone => throw new DebuggerException(v.Reason),
        _ => v,
    };

    LiveValue Value(ExpressionSyntax e)
    {
        switch (e)
        {
            case ParenthesizedExpressionSyntax p: return Value(p.Expression);
            case LiteralExpressionSyntax l: return l.IsKind(SyntaxKind.DefaultLiteralExpression) ? throw Unknown(e) : LiveValue.Of(l.Token.Value);
            case ThisExpressionSyntax: return scope.Find("this") ?? throw new DebuggerException("There is no this here.");
            case InterpolatedStringExpressionSyntax s:
                return LiveValue.Of(string.Concat(s.Contents.Select(c => c switch
                {
                    InterpolatedStringTextSyntax t => t.TextToken.ValueText,
                    InterpolationSyntax i => Text(Value(i.Expression)),
                    _ => "",
                })));
            case ConditionalExpressionSyntax c: return Value(True(c.Condition) ? c.WhenTrue : c.WhenFalse);
            case PrefixUnaryExpressionSyntax u: return Unary(u);
            case CastExpressionSyntax c: return Cast(c);
            case BinaryExpressionSyntax b: return Binary(b);
            case IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax c } i: return LiveValue.Of(Same(Value(i.Expression), Value(c.Expression)));
            case IsPatternExpressionSyntax { Pattern: UnaryPatternSyntax { Pattern: ConstantPatternSyntax c } } i: return LiveValue.Of(!Same(Value(i.Expression), Value(c.Expression)));
            case ElementAccessExpressionSyntax a: return scope.Index(Present(Value(a.Expression)), [.. a.ArgumentList.Arguments.Select(x => Value(x.Expression))]);
            case InvocationExpressionSyntax i:
                var with = i.ArgumentList.Arguments.Select(x => Value(x.Expression)).ToList();
                if (i.Expression is IdentifierNameSyntax own) return scope.CallHere(own.Identifier.ValueText, with);
                if (i.Expression is not MemberAccessExpressionSyntax m) throw Unknown(e);
                return ValueOrType(m.Expression) switch
                {
                    LiveValue v => scope.Call(Present(v), null, m.Name.Identifier.ValueText, with),
                    LiveType t => scope.Call(null, t, m.Name.Identifier.ValueText, with),
                    _ => throw new DebuggerException($"There is no {m.Expression} here."),
                };
            case IdentifierNameSyntax or MemberAccessExpressionSyntax or PredefinedTypeSyntax:
                return ValueOrType(e) switch
                {
                    LiveValue v => v,
                    LiveType => throw new DebuggerException($"{e} is a type."),
                    _ => throw new DebuggerException($"There is no {e} here."),
                };
            default: throw Unknown(e);
        }
    }

    static DebuggerException Unknown(ExpressionSyntax e) => new($"{e} is too much for the debugger.");

    static string Text(LiveValue v) => v.Plain is string s ? s : v.Kind == LiveKind.Null ? "" : v.Plain is char c ? c.ToString() : v.Plain is bool b ? b.ToString() : v.Text;

    static object? Plain(LiveValue v) => v.Kind switch
    {
        LiveKind.Null => null,
        LiveKind.Plain => v.Plain,
        LiveKind.Gone => throw new DebuggerException(v.Reason),
        _ => throw new DebuggerException($"Can't calculate with a {v.TypeName}."),
    };

    bool True(ExpressionSyntax e) => Value(e).Plain is bool b ? b : throw new DebuggerException($"{e} is not true or false.");

    LiveValue Unary(PrefixUnaryExpressionSyntax u)
    {
        dynamic? v = Plain(Value(u.Operand));
        return LiveValue.Of(u.Kind() switch
        {
            SyntaxKind.LogicalNotExpression => !v,
            SyntaxKind.UnaryMinusExpression => -v,
            SyntaxKind.UnaryPlusExpression => +v,
            SyntaxKind.BitwiseNotExpression => ~v,
            _ => throw Unknown(u),
        });
    }

    LiveValue Cast(CastExpressionSyntax c)
    {
        var v = Value(c.Expression);
        if (c.Type is not PredefinedTypeSyntax p)
        {
            var type = scope.FindType(c.Type.ToString()) ?? throw new DebuggerException($"There is no type {c.Type} here.");
            if (v.Kind == LiveKind.Null || v.Type is null && type.IsEnum || v.Type?.Line.Any(t => t.Name == type.Name) == true) return v; // it only says what is known already
            throw new DebuggerException($"This {v.TypeName} is not a {type.Name}.");
        }
        dynamic? n = Plain(v);
        return LiveValue.Of(p.Keyword.Kind() switch
        {
            SyntaxKind.IntKeyword => (int)n, SyntaxKind.UIntKeyword => (uint)n, SyntaxKind.LongKeyword => (long)n, SyntaxKind.ULongKeyword => (ulong)n,
            SyntaxKind.ShortKeyword => (short)n, SyntaxKind.UShortKeyword => (ushort)n, SyntaxKind.ByteKeyword => (byte)n, SyntaxKind.SByteKeyword => (sbyte)n,
            SyntaxKind.CharKeyword => (char)n, SyntaxKind.FloatKeyword => (float)n, SyntaxKind.DoubleKeyword => (double)n, SyntaxKind.DecimalKeyword => (decimal)n,
            SyntaxKind.BoolKeyword => (bool)n, SyntaxKind.StringKeyword => (string?)n, SyntaxKind.ObjectKeyword => n,
            _ => throw Unknown(c),
        });
    }

    static bool Same(LiveValue a, LiveValue b)
    {
        if (a.Kind == LiveKind.Null || b.Kind == LiveKind.Null) return a.Kind == b.Kind || a.Kind == LiveKind.Gone && Plain(a) is null;
        if (a.Kind == LiveKind.Plain && b.Kind == LiveKind.Plain) return (dynamic?)a.Plain == (dynamic?)b.Plain;
        throw new DebuggerException("Only numbers, texts and null can be compared.");
    }

    LiveValue Binary(BinaryExpressionSyntax b)
    {
        switch (b.Kind())
        {
            case SyntaxKind.LogicalAndExpression: return LiveValue.Of(True(b.Left) && True(b.Right));
            case SyntaxKind.LogicalOrExpression: return LiveValue.Of(True(b.Left) || True(b.Right));
            case SyntaxKind.EqualsExpression: return LiveValue.Of(Same(Value(b.Left), Value(b.Right)));
            case SyntaxKind.NotEqualsExpression: return LiveValue.Of(!Same(Value(b.Left), Value(b.Right)));
            case SyntaxKind.CoalesceExpression: return Value(b.Left) is { Kind: not LiveKind.Null } there ? there : Value(b.Right);
            case SyntaxKind.AsExpression: throw Unknown(b);
            case SyntaxKind.IsExpression:
                var type = b.Right.IsKind(SyntaxKind.NullLiteralExpression) ? null : scope.FindType(b.Right.ToString()) ?? throw new DebuggerException($"There is no type {b.Right} here.");
                var v = Value(b.Left);
                return LiveValue.Of(type is null ? v.Kind == LiveKind.Null : v.Kind != LiveKind.Null && (v.TypeName == type.Name || v.Type?.Line.Any(t => t.Name == type.Name) == true));
        }
        var (first, second) = (Value(b.Left), Value(b.Right));
        if (b.IsKind(SyntaxKind.AddExpression) && (first.Plain is string || second.Plain is string)) return LiveValue.Of(Text(first) + Text(second));
        dynamic? x = Plain(first), y = Plain(second);
        return LiveValue.Of(b.Kind() switch
        {
            SyntaxKind.AddExpression => x + y, SyntaxKind.SubtractExpression => x - y, SyntaxKind.MultiplyExpression => x * y, SyntaxKind.DivideExpression => x / y, SyntaxKind.ModuloExpression => x % y,
            SyntaxKind.LeftShiftExpression => x << y, SyntaxKind.RightShiftExpression => x >> y, SyntaxKind.UnsignedRightShiftExpression => x is long l ? l >>> (int)y : x is ulong ul ? ul >>> (int)y : x is uint ui ? ui >>> (int)y : (int)x >>> (int)y,
            SyntaxKind.BitwiseAndExpression => x & y, SyntaxKind.BitwiseOrExpression => x | y, SyntaxKind.ExclusiveOrExpression => x ^ y,
            SyntaxKind.LessThanExpression => x < y, SyntaxKind.LessThanOrEqualExpression => x <= y, SyntaxKind.GreaterThanExpression => x > y, SyntaxKind.GreaterThanOrEqualExpression => x >= y,
            _ => throw Unknown(b),
        });
    }
}
