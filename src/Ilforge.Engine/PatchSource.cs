using System.Text;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>The C# file that gets compiled: a derived class with one method, holding the user's code.</summary>
    sealed class PatchSource
    {
        public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

        public required string Text { get; init; }
        public required bool UsesBase { get; init; }
        int bodyStart, bodyEnd;

        public static PatchSource Write(MethodDef method, string name, string body, IEnumerable<string> usings)
        {
            var type = method.DeclaringType;
            var typeNames = Names(type.GenericParameters, "T");
            var methodNames = Names(method.GenericParameters, "TM");
            var printer = new Printer(typeNames, methodNames);
            var sb = new StringBuilder();

            foreach (var u in usings) sb.Append($"using {Printer.Namespace(u)};\n");
            var outermost = type;
            for (var outer = type.DeclaringType; outer is not null; outer = outer.DeclaringType)
            {
                outermost = outer;
                if (!outer.HasGenericParameters) sb.Append($"using static {printer.Name(outer, [])};\n");
            }
            if (outermost.Namespace.String.Length > 0) sb.Append($"namespace {Printer.Namespace(outermost.Namespace)};\n");

            sb.Append($"abstract class {PatchClass}{List(typeNames)} : {printer.Name(type, typeNames)}");
            sb.Append(printer.Constraints(type.GenericParameters, typeNames)).Append("\n{\n");
            sb.Append($"unsafe {PatchClass}() : base((int*****)null) {{ }}\n");

            // `await` is only a keyword in an async method, so parse it as one to find out
            var probe = CSharpSyntaxTree.ParseText($"class C {{ async void M() {{\n{body}\n}} }}", ParseOptions).GetRoot();
            bool async = probe.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .Any(n => n is AwaitExpressionSyntax
                    || n is CommonForEachStatementSyntax f && f.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                    || n is UsingStatementSyntax u && u.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                    || n is LocalDeclarationStatementSyntax l && l.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword));

            var parameters = method.Parameters.Where(p => p.IsNormalMethodParameter).Select((p, i) =>
                $"{printer.Parameter(p)} @{Identifier(p.Name, $"A_{p.Index}")}");
            // C# does not allow await in unsafe code, so only allow pointers when nothing awaits
            bool pointers = !async && !probe.DescendantTokens().Any(t => t.IsKind(SyntaxKind.AwaitKeyword));
            sb.Append($"{(method.IsStatic ? "static " : "")}{(pointers ? "unsafe " : "")}{(async ? "async " : "")}{printer.Return(method.MethodSig.RetType)} ");
            sb.Append($"{name}{List(methodNames)}({string.Join(", ", parameters)})");
            sb.Append(printer.Constraints(method.GenericParameters, methodNames)).Append("\n{\n");
            int start = sb.Length;
            sb.Append(body);
            int end = sb.Length;
            sb.Append("\n}\n}\n");

            return new PatchSource
            {
                Text = sb.ToString(), bodyStart = start, bodyEnd = end,
                UsesBase = probe.DescendantNodes().Any(n => n is BaseExpressionSyntax),
            };
        }

        /// <summary>False if the body closed our method early and declared something after it.</summary>
        public bool IsIntact(SyntaxTree tree) =>
            tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Body is { } block
            && block.OpenBraceToken.SpanStart < bodyStart && block.CloseBraceToken.SpanStart >= bodyEnd;

        /// <summary>"(line,column): " inside the user's text, or nothing for errors about the whole method.</summary>
        public string Position(Location location)
        {
            int at = location.SourceSpan.Start;
            if (!location.IsInSource || at < bodyStart) return "";
            var before = Text.AsSpan(bodyStart, Math.Min(at, bodyEnd) - bodyStart);
            return $"({before.Count('\n') + 1},{before.Length - before.LastIndexOf('\n')}): ";
        }

        // The decompiler shows <Name>k__BackingField in property accessors, which is not valid C#.
        // The replacement has the same length, so error positions stay right.
        public static string SpellBackingFields(string text) =>
            Regex.Replace(text, @"<(\w+)>k__BackingField\b", "_$1_k__BackingField");
        public static string UnspellBackingField(string name) =>
            Regex.Replace(name, @"^_(\w+)_k__BackingField$", "<$1>k__BackingField");

        public static bool IsIdentifier(string s) => SyntaxFacts.IsValidIdentifier(s);
        public static string Identifier(string? s, string otherwise) => s is not null && IsIdentifier(s) ? s : otherwise;

        /// <summary>The type int*****, see OpenCopy.</summary>
        public static TypeSig Marker(ModuleDef module)
        {
            TypeSig sig = module.CorLibTypes.Int32;
            for (int i = 0; i < 5; i++) sig = new PtrSig(sig);
            return sig;
        }

        static string List(List<string> names) => names.Count == 0 ? "" : $"<{string.Join(", ", names)}>";
        static List<string> Names(IList<GenericParam> list, string prefix) =>
            list.Select((g, i) => "@" + Identifier(g.Name, $"__{prefix}{i}")).ToList();
    }

    /// <summary>Metadata types as fully qualified C#.</summary>
    sealed class Printer(List<string> typeNames, List<string> methodNames)
    {
        public static string Namespace(string ns) => string.Join(".", ns.Split('.').Select(p => "@" + p));

        public string Return(TypeSig sig) =>
            sig.RemovePinnedAndModifiers() is ByRefSig r ? "ref " + Type(r.Next) : Type(sig);

        public string Parameter(Parameter p)
        {
            if (p.Type.RemovePinnedAndModifiers() is not ByRefSig r) return Type(p.Type);
            var def = p.ParamDef;
            var kind = def is null ? "ref" : def.IsOut && !def.IsIn ? "out"
                : def.CustomAttributes.IsDefined("System.Runtime.CompilerServices.IsReadOnlyAttribute") ? "in" : "ref";
            return $"{kind} {Type(r.Next)}";
        }

        public string Type(TypeSig? sig)
        {
            switch (sig = sig.RemovePinnedAndModifiers())
            {
                case CorLibTypeSig { ElementType: ElementType.Void }: return "void";
                case GenericInstSig g: return Name(g.GenericType.TypeDefOrRef, g.GenericArguments.Select(Type).ToList());
                case TypeDefOrRefSig t: return Name(t.TypeDefOrRef, []);
                case GenericVar v when v.Number < typeNames.Count: return typeNames[(int)v.Number];
                case GenericMVar v when v.Number < methodNames.Count: return methodNames[(int)v.Number];
                case PtrSig p: return Type(p.Next) + "*";
                case SZArraySig or ArraySig:
                    // C# writes the outer array first: int[][,] is an array of int[,]
                    var ranks = "";
                    for (; sig is SZArraySig or ArraySig; sig = sig.Next.RemovePinnedAndModifiers())
                        ranks += sig is ArraySig a ? $"[{new string(',', (int)a.Rank - 1)}]" : "[]";
                    return Type(sig) + ranks;
                default: throw new CompileException($"The signature uses a type that is not supported yet: {sig}");
            }
        }

        /// <summary>Generic arguments in metadata are one flat list. C# spreads them over the nested names.</summary>
        public string Name(ITypeDefOrRef type, List<string> arguments)
        {
            var chain = new Stack<ITypeDefOrRef>();
            for (var t = type; t is not null; t = t.DeclaringType) chain.Push(t);
            var ns = chain.Peek().Namespace;
            var text = "global::" + (ns.Length > 0 ? Namespace(ns) + "." : "");
            int used = 0;
            return text + string.Join(".", chain.Select(t =>
            {
                var parts = t.Name.ToString().Split('`');
                int count = parts.Length == 2 && int.TryParse(parts[1], out var n) ? n : 0;
                if (ReferenceEquals(t, type)) count = arguments.Count - used; // renamed types lose their `n
                var own = arguments.Skip(used).Take(count).ToList();
                used += own.Count;
                return "@" + parts[0] + (own.Count > 0 ? $"<{string.Join(", ", own)}>" : "");
            }));
        }

        public string Constraints(IList<GenericParam> list, List<string> names)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                var parts = new List<string>();
                if (g.CustomAttributes.IsDefined("System.Runtime.CompilerServices.IsUnmanagedAttribute")) parts.Add("unmanaged");
                else if (g.HasNotNullableValueTypeConstraint) parts.Add("struct");
                else if (g.HasReferenceTypeConstraint) parts.Add("class");
                parts.AddRange(g.GenericParamConstraints.Select(c => c.Constraint.ToTypeSig())
                    .Where(s => s.RemovePinnedAndModifiers().FullName is not ("System.ValueType" or "System.Object")).Select(Type));
                if (g.HasDefaultConstructorConstraint && !g.HasNotNullableValueTypeConstraint) parts.Add("new()");
                if (((int)g.Flags & 0x20) != 0) parts.Add("allows ref struct");
                if (parts.Count > 0) sb.Append($" where {names[i]} : {string.Join(", ", parts)}");
            }
            return sb.ToString();
        }
    }
}
