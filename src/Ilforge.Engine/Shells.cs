using System.Text;
using TextSpan = Microsoft.CodeAnalysis.Text.TextSpan;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>A member as it is written in C#. Fields and events that share a line are one each.</summary>
    readonly record struct Item(MemberDeclarationSyntax Syntax, VariableDeclaratorSyntax? Variable = null);

    /// <summary>What can be read off the C# of a type and its members, without compiling it.</summary>
    static class Written
    {
        public static IEnumerable<Item> Items(BaseTypeDeclarationSyntax type) => type switch
        {
            EnumDeclarationSyntax e => e.Members.Select(m => new Item(m)),
            TypeDeclarationSyntax t => t.Members.SelectMany(m => m is BaseFieldDeclarationSyntax f ? f.Declaration.Variables.Select(v => new Item(m, v)) : [new Item(m)]),
            _ => [],
        };

        /// <summary>Without spaces and comments, to compare.</summary>
        public static string Norm(SyntaxNode? node) => node is null ? "" : string.Join(" ", node.DescendantTokens().Select(t => t.Text));
        static string Norm(IEnumerable<SyntaxNodeOrToken> parts) => string.Join(" ", parts.Select(p => p.IsToken ? p.AsToken().Text : Norm(p.AsNode())));

        /// <summary>What kind of type it is, its name and generic parameters.</summary>
        public static string Header(BaseTypeDeclarationSyntax type) => Norm(type.ChildNodesAndTokens().Where(c =>
            c.AsNode() is null ? !c.IsKind(SyntaxKind.OpenBraceToken) && !c.IsKind(SyntaxKind.CloseBraceToken) && !c.IsKind(SyntaxKind.SemicolonToken) && !c.IsKind(SyntaxKind.CommaToken)
                && !type.Modifiers.Contains(c.AsToken())
                : c.AsNode() is not (AttributeListSyntax or MemberDeclarationSyntax) && (type is EnumDeclarationSyntax || c.AsNode() is not BaseListSyntax)));

        /// <summary>The part of the first line that can be changed: visibility and so on, the base type and interfaces.</summary>
        public static string Origin(BaseTypeDeclarationSyntax type) => string.Join(" ", type.Modifiers.Select(m => m.Text)) + (type is EnumDeclarationSyntax ? "" : Norm(type.BaseList));

        public static string Name(Item item) => item.Variable?.Identifier.ValueText ?? item.Syntax switch
        {
            MethodDeclarationSyntax m => m.Identifier.ValueText,
            PropertyDeclarationSyntax p => p.Identifier.ValueText,
            EventDeclarationSyntax e => e.Identifier.ValueText,
            EnumMemberDeclarationSyntax e => e.Identifier.ValueText,
            BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
            DelegateDeclarationSyntax d => d.Identifier.ValueText,
            ConstructorDeclarationSyntax c => c.Identifier.ValueText,
            IndexerDeclarationSyntax => "this[]",
            _ => Norm(item.Syntax).Split('{')[0],
        };

        /// <summary>Two members with the same key are the same one. A change to anything else can be made in place.</summary>
        public static string Key(Item item)
        {
            var s = item.Syntax;
            string Has(SyntaxKind kind) => s.Modifiers.Any(kind) ? kind + " " : "";
            string By(BaseParameterListSyntax list) => "(" + string.Join(",", list.Parameters.Select(p =>
                string.Join(" ", p.Modifiers.Where(m => m.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword or SyntaxKind.ReadOnlyKeyword).Select(m => m.Text)) + Norm(p.Type))) + ")";
            var isStatic = Has(SyntaxKind.StaticKeyword);
            return s switch
            {
                MethodDeclarationSyntax m => $"method {isStatic}{Norm(m.ExplicitInterfaceSpecifier)}{m.Identifier.ValueText}`{m.TypeParameterList?.Parameters.Count ?? 0}{By(m.ParameterList)}:{Norm(m.ReturnType)}",
                OperatorDeclarationSyntax o => $"operator {Norm(o.ExplicitInterfaceSpecifier)}{o.CheckedKeyword.Text}{o.OperatorToken.Text}{By(o.ParameterList)}:{Norm(o.ReturnType)}",
                ConversionOperatorDeclarationSyntax c => $"conversion {c.ImplicitOrExplicitKeyword.Text}{c.CheckedKeyword.Text}{By(c.ParameterList)}:{Norm(c.Type)}",
                ConstructorDeclarationSyntax c => $"constructor {isStatic}{By(c.ParameterList)}",
                DestructorDeclarationSyntax d => $"destructor {Norm(d.Body ?? (SyntaxNode?)d.ExpressionBody)}", // always made anew
                PropertyDeclarationSyntax p => $"property {isStatic}{Norm(p.ExplicitInterfaceSpecifier)}{p.Identifier.ValueText}:{Norm(p.Type)} {IsAuto(p)}",
                IndexerDeclarationSyntax i => $"indexer {Norm(i.ExplicitInterfaceSpecifier)}{By(i.ParameterList)}:{Norm(i.Type)}",
                EventDeclarationSyntax e => $"event {isStatic}{Norm(e.ExplicitInterfaceSpecifier)}{e.Identifier.ValueText}:{Norm(e.Type)}",
                EventFieldDeclarationSyntax e => $"event field {isStatic}{item.Variable!.Identifier.ValueText}:{Norm(e.Declaration.Type)}",
                FieldDeclarationSyntax f => $"field {isStatic}{Has(SyntaxKind.ConstKeyword)}{item.Variable!.Identifier.ValueText}{Norm(item.Variable.ArgumentList)}:{Norm(f.Declaration.Type)}",
                EnumMemberDeclarationSyntax e => $"value {e.Identifier.ValueText}",
                TypeDeclarationSyntax t => $"{t.Kind()} {t.Identifier.ValueText}`{t.TypeParameterList?.Parameters.Count ?? 0}",
                BaseTypeDeclarationSyntax t => $"{t.Kind()} {t.Identifier.ValueText}",
                DelegateDeclarationSyntax d => "delegate " + Norm(d),
                _ => "other " + Norm(s),
            };
        }

        static bool IsAuto(PropertyDeclarationSyntax p) => p.AccessorList is { } list && list.Accessors.All(a => a.Body is null && a.ExpressionBody is null)
            && !p.Modifiers.Any(SyntaxKind.AbstractKeyword) && !p.Modifiers.Any(SyntaxKind.ExternKeyword);

        /// <summary>Everything about a member but its attributes and code.</summary>
        public static string Declaration(Item item) => item.Syntax switch
        {
            EnumMemberDeclarationSyntax e => Norm(e.EqualsValue),
            FieldDeclarationSyntax f => Norm(f.Modifiers.Select(m => (SyntaxNodeOrToken)m)) + (f.Modifiers.Any(SyntaxKind.ConstKeyword) ? Norm(item.Variable!.Initializer) : ""),
            EventFieldDeclarationSyntax e => Norm(e.Modifiers.Select(m => (SyntaxNodeOrToken)m)),
            BasePropertyDeclarationSyntax p => Norm(p.ChildNodesAndTokens().Where(c => c.AsNode() is not (AttributeListSyntax or AccessorListSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax) && !c.IsKind(SyntaxKind.SemicolonToken)))
                + (p.AccessorList is { } list ? string.Join(";", list.Accessors.Select(a => Norm(a.Modifiers.Select(m => (SyntaxNodeOrToken)m)) + a.Keyword.Text).Order()) : "get"),
            var s => Norm(s.ChildNodesAndTokens().Where(c => c.AsNode() is not (AttributeListSyntax or BlockSyntax or ArrowExpressionClauseSyntax or ConstructorInitializerSyntax)
                && !c.IsKind(SyntaxKind.SemicolonToken) && !c.IsKind(SyntaxKind.AsyncKeyword))),
        };

        /// <summary>The pieces of code in a member: one without a name, or one for each accessor.</summary>
        public static IEnumerable<(string Accessor, SyntaxNode? Code)> Bodies(Item item) => item.Syntax switch
        {
            BaseMethodDeclarationSyntax m => [("", (SyntaxNode?)m.Body ?? m.ExpressionBody)],
            PropertyDeclarationSyntax { ExpressionBody: { } e } => [("get", e)],
            IndexerDeclarationSyntax { ExpressionBody: { } e } => [("get", e)],
            BasePropertyDeclarationSyntax { AccessorList: { } list } => list.Accessors.Select(a => (a.Keyword.ValueText == "init" ? "set" : a.Keyword.ValueText, (SyntaxNode?)a.Body ?? a.ExpressionBody)),
            _ => [],
        };

        /// <summary>The starting value of a field or property that constructors have to set.</summary>
        public static ExpressionSyntax? Start(Item item) => item.Syntax switch
        {
            FieldDeclarationSyntax f when f.Modifiers.Any(SyntaxKind.ConstKeyword) => null,
            BaseFieldDeclarationSyntax => item.Variable!.Initializer?.Value,
            PropertyDeclarationSyntax p => p.Initializer?.Value,
            _ => null,
        };

        public static bool IsStatic(Item item) => item.Syntax.Modifiers.Any(SyntaxKind.StaticKeyword);
        public static bool IsAsync(Item item) => item.Syntax.Modifiers.Any(SyntaxKind.AsyncKeyword);

        // These are no attributes in the file, but flags and tables of their own
        static readonly HashSet<string> Flags = ["DllImport", "MethodImpl", "PreserveSig", "NonSerialized", "FieldOffset", "MarshalAs", "SpecialName", "Serializable", "StructLayout", "ComImport"];
        static bool IsFlag(AttributeSyntax a) => a.Name.ToString().Split('.')[^1] is var n && Flags.Contains(n.EndsWith("Attribute") ? n[..^9] : n);

        static SyntaxList<AttributeListSyntax> Lists(Item item) => item.Syntax.AttributeLists;
        public static string Attributes(Item item) => string.Join(" ", Lists(item).Where(l => l.Target is null).SelectMany(l => l.Attributes).Where(a => !IsFlag(a)).Select(Norm));
        public static string FlagAttributes(Item item) => string.Join(" ", Lists(item).Where(l => l.Target is null).SelectMany(l => l.Attributes).Where(IsFlag).Select(Norm));
        public static string OtherAttributes(Item item) => string.Join(" ", Lists(item).Where(l => l.Target is not null).Select(Norm));

        /// <summary>The attributes as the user wrote them, for SetAttributes.</summary>
        public static string AttributeText(Item item)
        {
            var lists = Lists(item);
            if (Attributes(item) == "") return "";
            var text = new StringBuilder();
            foreach (var l in lists.Where(l => l.Target is null))
                foreach (var a in l.Attributes.Where(a => !IsFlag(a))) text.Append(At(a)).Append($"[{a}]\n");
            return text.ToString();
        }

        /// <summary>Tells the compiler where in the user's text the next line comes from, so errors point there.</summary>
        /// <param name="skip">How much of ours comes first on that line.</param>
        public static string At(SyntaxNodeOrToken place, int skip = 0)
        {
            var start = place.SyntaxTree!.GetLineSpan(place.Span).StartLinePosition;
            return $"\n#line ({start.Line + 1}, {start.Character + 1}) - ({start.Line + 60000}, 1) {(skip > 0 ? skip + " " : "")}\"{User}\"\n";
        }
        public const string User = "user";

        /// <summary>A body as statements. `=> x` becomes `return x;` unless nothing is returned.</summary>
        public static string Statements(SyntaxNode code, bool returns)
        {
            const string Return = "return ";
            switch (code)
            {
                case BlockSyntax b: return b.Statements.Count == 0 ? "" : At(b.Statements[0]) + code.SyntaxTree.GetText().ToString(TextSpan.FromBounds(b.Statements[0].SpanStart, b.CloseBraceToken.SpanStart)) + "\n#line default\n";
                case ArrowExpressionClauseSyntax { Expression: ThrowExpressionSyntax t }: return At(t) + t + ";\n#line default\n";
                case ArrowExpressionClauseSyntax a: return At(a.Expression, returns ? Return.Length : 0) + (returns ? Return : "") + a.Expression + ";\n#line default\n";
                default: return "";
            }
        }

        public static bool IsUsed(SyntaxNode? node, HashSet<string> names) => node is not null && node.DescendantTokens().Any(t => t.IsKind(SyntaxKind.IdentifierToken) && names.Contains(t.ValueText));
    }

    /// <summary>
    /// Members without their code, so that signatures can be compiled first and all bodies can then use all of them.
    /// Each carries a number, by which it is found again in what the compiler made.
    /// </summary>
    sealed class Shells(TypeDef host, Dictionary<Item, int> numbers, string typeName)
    {
        const string Nothing = "{ throw null; }";

        public static string Hidden(int number) => $"__E{number}";
        public static string InterfaceOf(int number) => $"__I{number}";

        string Mark(Item item)
        {
            if (!numbers.TryGetValue(item, out int n)) numbers[item] = n = numbers.Count + 1;
            return $"[{MarkName}({n})]";
        }

        /// <summary>Types whose C# says more than their members do. They are compiled as they are.</summary>
        public static bool IsWhole(MemberDeclarationSyntax type) => type is not (ClassDeclarationSyntax { ParameterList: null } or StructDeclarationSyntax { ParameterList: null } or InterfaceDeclarationSyntax);

        public string Write(Item item, bool nested = false)
        {
            var s = item.Syntax;
            if (s is EnumMemberDeclarationSyntax) return $"{Mark(item)}{Written.At(s)}{s},\n#line default\n";
            if (s is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
            {
                if (IsWhole(s)) return $"{Mark(item)}{Written.At(s)}{s}\n#line default\n";
                var t = (TypeDeclarationSyntax)s;
                var head = s.SyntaxTree.GetText().ToString(TextSpan.FromBounds(s.SpanStart, t.OpenBraceToken.Span.End));
                return $"{Mark(item)}{Written.At(s)}{head}\n#line default\n{string.Concat(Written.Items(t).Select(i => Write(i, true)))}}}\n";
            }

            var edits = new List<(int At, int Remove, string Text)>();
            void Replace(TextSpan span, string text) => edits.Add((span.Start, span.Length, text));
            void Empty(SyntaxNode? block, ArrowExpressionClauseSyntax? arrow, SyntaxToken end)
            {
                if (block is not null) Replace(block.Span, Nothing);
                else if (arrow is not null) edits.Add((arrow.SpanStart, end.Span.End - arrow.SpanStart, Nothing));
            }
            var before = "";
            string? hidden = null;
            void Explicit(ExplicitInterfaceSpecifierSyntax? of, SyntaxToken name)
            {
                if (of is null || nested) return;
                Mark(item);
                int n = numbers[item];
                before = $"static {of.Name} {InterfaceOf(n)};\n";
                hidden = Hidden(n);
                edits.Add((of.SpanStart, name.Span.End - of.SpanStart, hidden));
            }

            switch (s)
            {
                case MethodDeclarationSyntax m:
                    Explicit(m.ExplicitInterfaceSpecifier, m.Identifier);
                    foreach (var a in m.Modifiers.Where(x => x.IsKind(SyntaxKind.AsyncKeyword) || x.IsKind(SyntaxKind.PartialKeyword))) Replace(a.Span, new string(' ', a.Span.Length));
                    if (!nested && m.ParameterList.Parameters.FirstOrDefault()?.Modifiers.FirstOrDefault(x => x.IsKind(SyntaxKind.ThisKeyword)) is { RawKind: not 0 } self) Replace(self.Span, "    ");
                    Empty(m.Body, m.ExpressionBody, m.SemicolonToken);
                    break;
                case OperatorDeclarationSyntax o when !nested:
                    if (o.ExplicitInterfaceSpecifier is not null) throw new CompileException("Operators for an interface can't be added here yet.");
                    edits.Add((o.OperatorKeyword.SpanStart, o.ParameterList.SpanStart - o.OperatorKeyword.SpanStart, OperatorName(o)));
                    Empty(o.Body, o.ExpressionBody, o.SemicolonToken);
                    break;
                case ConversionOperatorDeclarationSyntax c when !nested:
                    // Two of these can differ in just what they return, which methods can't. So the name has the number for now
                    Mark(item);
                    edits.Add((c.ImplicitOrExplicitKeyword.SpanStart, c.ParameterList.SpanStart - c.ImplicitOrExplicitKeyword.SpanStart, $"{c.Type} {Hidden(numbers[item])}"));
                    Empty(c.Body, c.ExpressionBody, c.SemicolonToken);
                    break;
                case ConstructorDeclarationSyntax c:
                    if (!nested)
                    {
                        if (c.Identifier.ValueText != typeName) throw new CompileException($"{Where(c)}A constructor is called like its type: {typeName}.");
                        Replace(c.Identifier.Span, PatchClass);
                        if (c.Initializer is { } i) Replace(i.Span, "");
                        if (!host.IsValueType && !c.Modifiers.Any(SyntaxKind.StaticKeyword)) edits.Add((c.ParameterList.Span.End, 0, " : base((int*****)null)"));
                    }
                    Empty(c.Body, c.ExpressionBody, c.SemicolonToken);
                    break;
                case DestructorDeclarationSyntax d:
                    if (!nested) Replace(d.Identifier.Span, PatchClass);
                    break;
                case BaseMethodDeclarationSyntax m: Empty(m.Body, m.ExpressionBody, m.SemicolonToken); break;
                case BasePropertyDeclarationSyntax p:
                    if (p.DescendantNodes().OfType<FieldExpressionSyntax>().FirstOrDefault() is { } own) throw new CompileException($"{Where(own)}field is not supported here yet. Declare a field for it.");
                    if (p is PropertyDeclarationSyntax named) Explicit(p.ExplicitInterfaceSpecifier, named.Identifier);
                    else if (p is EventDeclarationSyntax e) Explicit(p.ExplicitInterfaceSpecifier, e.Identifier);
                    else if (p.ExplicitInterfaceSpecifier is not null && !nested) throw new CompileException($"{Where(p)}Indexers for an interface can't be added here yet.");
                    var (arrow, end) = p switch { PropertyDeclarationSyntax x => (x.ExpressionBody, x.SemicolonToken), IndexerDeclarationSyntax x => (x.ExpressionBody, x.SemicolonToken), _ => (null, default) };
                    if (arrow is not null) edits.Add((arrow.SpanStart, end.Span.End - arrow.SpanStart, $"{{ get {Nothing} }}"));
                    foreach (var a in p.AccessorList?.Accessors ?? []) Empty(a.Body, a.ExpressionBody, a.SemicolonToken);
                    if (p is PropertyDeclarationSyntax { Initializer: { } start } auto) edits.Add((start.SpanStart, auto.SemicolonToken.Span.End - start.SpanStart, ""));
                    break;
                case BaseFieldDeclarationSyntax f:
                    // One declaration each, so each has a number
                    var first = f.Declaration.Variables[0];
                    int shift = item.Variable!.SpanStart;
                    var intro = s.SyntaxTree.GetText().ToString(TextSpan.FromBounds(s.SpanStart, first.SpanStart));
                    var name = item.Variable.Identifier.Text + item.Variable.ArgumentList;
                    return $"{Mark(item)}{Written.At(s)}{Qualify(intro, f, s.SpanStart, first.SpanStart)}{name}{(f.Modifiers.Any(SyntaxKind.ConstKeyword) ? " " + item.Variable.Initializer : "")};\n#line default\n";
                default: throw new CompileException($"{Where(s)}This kind of member can't be changed here yet.");
            }
            var all = s.ToString();
            edits.AddRange(Outer(s, s.SpanStart, s.Span.End).Where(q => !edits.Any(e => q.At >= e.At && q.At < e.At + e.Remove)));
            var text = new StringBuilder(all);
            foreach (var (at, remove, what) in edits.OrderByDescending(e => e.At)) text.Remove(at - s.SpanStart, remove).Insert(at - s.SpanStart, what);
            return $"{before}{Mark(item)}{Written.At(s)}{text}\n#line default\n";
        }

        string Qualify(string text, SyntaxNode node, int from, int to)
        {
            var sb = new StringBuilder(text);
            foreach (var (at, _, what) in Outer(node, from, to).OrderByDescending(e => e.At)) sb.Insert(at - from, what);
            return sb.ToString();
        }

        /// <summary>The stand-in of a class derives from it. Those of structs and interfaces don't, so what they nest needs its full name.</summary>
        IEnumerable<(int At, int Remove, string Text)> Outer(SyntaxNode node, int from, int to)
        {
            if (!host.IsValueType && !host.IsInterface || host.NestedTypes.Count == 0) yield break;
            var names = host.NestedTypes.Select(t => t.Name.String.Split('`')[0]).ToHashSet();
            var generics = host.GenericParameters.Select(g => "@" + g.Name.String).ToList();
            var full = new Printer(generics, []).Name(host, generics) + ".";
            foreach (var n in node.DescendantNodes().OfType<SimpleNameSyntax>())
                if (n.SpanStart >= from && n.SpanStart < to && names.Contains(n.Identifier.ValueText)
                    && !(n.Parent is QualifiedNameSyntax q && q.Right == n) && !(n.Parent is MemberAccessExpressionSyntax a && a.Name == n)) yield return (n.SpanStart, 0, full);
        }

        public static string Where(SyntaxNode node) => node.SyntaxTree.GetLineSpan(node.Span).StartLinePosition is var p ? $"({p.Line + 1},{p.Character + 1}): " : "";

        public static string OperatorName(OperatorDeclarationSyntax o)
        {
            bool one = o.ParameterList.Parameters.Count == 1;
            var name = o.OperatorToken.ValueText switch
            {
                "+" => one ? "UnaryPlus" : "Addition", "-" => one ? "UnaryNegation" : "Subtraction", "*" => "Multiply", "/" => "Division", "%" => "Modulus",
                "&" => "BitwiseAnd", "|" => "BitwiseOr", "^" => "ExclusiveOr", "<<" => "LeftShift", ">>" => "RightShift", ">>>" => "UnsignedRightShift",
                "==" => "Equality", "!=" => "Inequality", "<" => "LessThan", ">" => "GreaterThan", "<=" => "LessThanOrEqual", ">=" => "GreaterThanOrEqual",
                "!" => "LogicalNot", "~" => "OnesComplement", "++" => "Increment", "--" => "Decrement", "true" => "True", "false" => "False",
                var other => throw new CompileException($"{Where(o)}The operator {other} can't be added here yet."),
            };
            return (o.CheckedKeyword.RawKind != 0 ? "op_Checked" : "op_") + name;
        }

        /// <summary>The name a member should have in the end.</summary>
        public static string? FinalName(Item item) => item.Syntax switch
        {
            ConversionOperatorDeclarationSyntax c => (c.CheckedKeyword.RawKind != 0 ? "op_Checked" : "op_") + (c.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "Implicit" : "Explicit"),
            OperatorDeclarationSyntax o => OperatorName(o),
            _ => null,
        };
    }
}
