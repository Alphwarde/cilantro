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
        /// <summary>The code can't be compiled in a derived class. Its `this` has to be spelled out, see SpellOutThis.</summary>
        public bool NeedsThis { get; init; }
        int bodyStart, bodyEnd;
        List<(int At, int Added)> insertions = []; // our own changes inside the user's text

        const string Self = "__self";

        static void Usings(StringBuilder sb, IEnumerable<string> usings, TypeDef? type, Printer printer)
        {
            foreach (var u in usings) sb.Append($"using {Printer.Namespace(u)};\n");
            var outermost = type;
            for (var outer = type?.DeclaringType; outer is not null; outer = outer.DeclaringType)
            {
                outermost = outer;
                if (!outer.HasGenericParameters) sb.Append($"using static {printer.Name(outer, [])};\n");
            }
            if (outermost?.Namespace.String.Length > 0) sb.Append($"namespace {Printer.Namespace(outermost.Namespace)};\n");
        }

        static void Class(StringBuilder sb, TypeDef type, List<string> typeNames, Printer printer)
        {
            sb.Append($"abstract class {PatchClass}{List(typeNames)} : {printer.Name(type, typeNames)}");
            sb.Append(printer.Constraints(type.GenericParameters, typeNames)).Append("\n{\n");
            sb.Append($"unsafe {PatchClass}(int***** x) : base(x) {{ }}\n");
        }

        /// <summary>New members, in the class that stands for theirs.</summary>
        /// <param name="chainToOld">Numbers of the constructors, counted from the last, whose this(...) means one the class already has and not a new one.</param>
        public static PatchSource WriteMembers(TypeDef type, string members, IEnumerable<string> usings, IReadOnlyCollection<int> chainToOld)
        {
            var typeNames = Names(type.GenericParameters, "T");
            var printer = new Printer(typeNames, []);
            var sb = new StringBuilder();
            Usings(sb, usings, type, printer);
            Class(sb, type, typeNames, printer);
            int start = sb.Length;
            // The class has another name here, so constructors need it too
            var simple = Identifier(type.Name.String.Split('`')[0], "");
            var root = CSharpSyntaxTree.ParseText($"class {(simple == "" ? "C" : "@" + simple)} {{\n{members}\n}}", ParseOptions).GetRoot();
            int shift = root.ToFullString().IndexOf('\n') + 1;
            var outer = root.ChildNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
            var insertions = new List<(int At, int Added)>();
            var text = new StringBuilder(members);
            int number = -1;
            foreach (var c in (outer?.Members.OfType<ConstructorDeclarationSyntax>() ?? []).Reverse())
            {
                number++;
                if (c.Modifiers.Any(SyntaxKind.StaticKeyword)) throw new CompileException("Static constructors can't be added. Edit the existing one, or give the fields a value in a static method.");
                if (c.Initializer is null) Put(c.ParameterList.Span.End, 0, " : base((int*****)null)");
                else if (c.Initializer.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword)) { if (chainToOld.Contains(number)) Put(c.Initializer.ThisOrBaseKeyword.SpanStart, 4, "base"); }
                else throw new CompileException("A new constructor can call this(...), but base(...) is not supported yet.");
                Put(c.Identifier.SpanStart, c.Identifier.Span.Length, PatchClass);
                if (!c.Modifiers.Any(SyntaxKind.UnsafeKeyword)) Put(c.Modifiers.Count > 0 ? c.Modifiers[0].SpanStart : c.Identifier.SpanStart, 0, "unsafe ");
            }
            sb.Append(text);
            int end = sb.Length;
            sb.Append("\n}\n");
            return new PatchSource { Text = sb.ToString(), bodyStart = start, bodyEnd = end, insertions = insertions, UsesBase = root.DescendantNodes().Any(n => n is BaseExpressionSyntax) };

            void Put(int at, int remove, string what)
            {
                text.Remove(at - shift, remove).Insert(at - shift, what);
                insertions.Add((at - shift, what.Length - remove));
            }
        }

        /// <summary>Whole types, or any other file. Nothing is put around it but the usual usings.</summary>
        public static PatchSource WriteFile(string text, IEnumerable<string> usings, string after = "")
        {
            var sb = new StringBuilder();
            foreach (var u in usings) sb.Append($"global using {Printer.Namespace(u)};\n");
            int start = sb.Length;
            sb.Append(text);
            return new PatchSource { Text = sb.ToString() + after, bodyStart = start, bodyEnd = sb.Length, UsesBase = false };
        }

        /// <summary>
        /// Structs and interfaces can't be derived from in a way that keeps `this`. Their methods are compiled as static ones that get
        /// it as first parameter, which is the same in IL. Names that mean members of `this` get it put in front.
        /// </summary>
        public PatchSource SpellOutThis(MethodDef method, Compilation compilation, SyntaxTree tree)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            var wrapper = root.DescendantNodes().OfType<TypeDeclarationSyntax>().First();
            var function = wrapper.Members.OfType<MethodDeclarationSyntax>().First();
            // The type itself: that of the parameter, or for static methods the one in the marker field
            var self = model.GetTypeInfo(((FieldDeclarationSyntax)wrapper.Members[0]).Declaration.Type).Type as INamedTypeSymbol
                ?? throw new CompileException("Can't find the type of this method.");
            var name = ((FieldDeclarationSyntax)wrapper.Members[0]).Declaration.Type.ToString();
            var members = self.GetMembers().Concat(self.AllInterfaces.Where(_ => self.TypeKind == Microsoft.CodeAnalysis.TypeKind.Interface).SelectMany(i => i.GetMembers()))
                .Concat(compilation.GetSpecialType(SpecialType.System_Object).GetMembers()).Where(m => m.CanBeReferencedByName).ToLookup(m => m.Name);
            var changes = new List<(int At, int Remove, string Text)>();
            foreach (var node in function.Body!.DescendantNodes())
            {
                if (node is ThisExpressionSyntax) changes.Add((node.SpanStart, 4, method.IsStatic ? "this" : Self));
                if (node is BaseExpressionSyntax) throw new CompileException("base is not supported in structs and interfaces yet. Edit the IL instead.");
                if (node is not SimpleNameSyntax used || !members.Contains(used.Identifier.ValueText)) continue;
                bool standsAlone = used.Parent switch
                {
                    MemberAccessExpressionSyntax a => a.Expression == used,
                    MemberBindingExpressionSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax or NameColonSyntax or NameEqualsSyntax => false,
                    AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } a => a.Left != used,
                    _ => true,
                };
                if (!standsAlone || used.Ancestors().Any(x => x is NameColonSyntax)) continue;
                // Something nearer can have the same name
                if (model.LookupSymbols(used.SpanStart, name: used.Identifier.ValueText).Any(s => s.Kind is SymbolKind.Local or SymbolKind.Parameter or SymbolKind.RangeVariable
                    || s is IMethodSymbol { MethodKind: MethodKind.LocalFunction })) continue;
                var member = members[used.Identifier.ValueText].First();
                if (member is INamedTypeSymbol || member.IsStatic) changes.Add((used.SpanStart, 0, name + "."));
                else if (!method.IsStatic) changes.Add((used.SpanStart, 0, Self + "."));
            }
            var text = new StringBuilder(Text);
            foreach (var (at, remove, what) in changes.OrderByDescending(c => c.At)) text.Remove(at, remove).Insert(at, what);
            return new PatchSource
            {
                Text = text.ToString(), UsesBase = false, bodyStart = bodyStart, bodyEnd = bodyEnd + changes.Sum(c => c.Text.Length - c.Remove),
                insertions = [.. changes.Select(c => (c.At - bodyStart, c.Text.Length - c.Remove))],
            };
        }

        public static PatchSource Write(MethodDef method, string name, string body, IEnumerable<string> usings)
        {
            var type = method.DeclaringType;
            var typeNames = Names(type.GenericParameters, "T");
            var methodNames = Names(method.GenericParameters, "TM");
            var printer = new Printer(typeNames, methodNames);
            var sb = new StringBuilder();

            Usings(sb, usings, type, printer);
            bool needsThis = type.IsValueType || type.IsInterface;
            var self = printer.Name(type, typeNames);
            if (!needsThis) Class(sb, type, typeNames, printer);
            // A field in a class can't have the type of a ref struct, so the marker is a pointer to nothing in one that can
            else sb.Append($"unsafe ref struct {PatchClass}{List(typeNames)}{printer.Constraints(type.GenericParameters, typeNames)}\n{{\n{self} __type;\n");

            // `await` is only a keyword in an async method, so parse it as one to find out
            var probe = CSharpSyntaxTree.ParseText($"class C {{ async void M() {{\n{body}\n}} }}", ParseOptions).GetRoot();
            bool async = probe.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .Any(n => n is AwaitExpressionSyntax
                    || n is CommonForEachStatementSyntax f && f.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                    || n is UsingStatementSyntax u && u.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                    || n is LocalDeclarationStatementSyntax l && l.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword));

            var parameters = method.Parameters.Where(p => p.IsNormalMethodParameter).Select((p, i) =>
                $"{printer.Parameter(p)} @{Identifier(p.Name, $"A_{p.Index}")}");
            if (needsThis && !method.IsStatic)
            {
                if (async && type.IsValueType) throw new CompileException("await in a struct's method is not supported yet. Edit the IL instead.");
                parameters = parameters.Prepend($"{(type.IsValueType ? "ref " : "")}{self} {Self}");
            }
            // C# does not allow await in unsafe code, so only allow pointers when nothing awaits
            bool pointers = !async && !probe.DescendantTokens().Any(t => t.IsKind(SyntaxKind.AwaitKeyword));
            sb.Append($"{(method.IsStatic || needsThis ? "static " : "")}{(pointers ? "unsafe " : "")}{(async ? "async " : "")}{printer.Return(method.MethodSig.RetType)} ");
            sb.Append($"{name}{List(methodNames)}({string.Join(", ", parameters)})");
            sb.Append(printer.Constraints(method.GenericParameters, methodNames)).Append("\n{\n");
            int start = sb.Length;
            sb.Append(body);
            int end = sb.Length;
            sb.Append("\n}\n}\n");

            return new PatchSource
            {
                Text = sb.ToString(), bodyStart = start, bodyEnd = end, NeedsThis = needsThis,
                UsesBase = probe.DescendantNodes().Any(n => n is BaseExpressionSyntax),
            };
        }

        /// <summary>The same with something put in front of the user's text, on the same line.</summary>
        public PatchSource After(string start) =>
            new() { Text = Text.Insert(bodyStart, start), bodyStart = bodyStart + start.Length, bodyEnd = bodyEnd + start.Length, UsesBase = UsesBase };

        /// <summary>False if the body closed our method early and declared something after it.</summary>
        public bool IsIntact(SyntaxTree tree) =>
            tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().FirstOrDefault(c => c.Identifier.ValueText == PatchClass) is not { } type
            || type.CloseBraceToken.SpanStart >= bodyEnd
                && type.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Body is { } b && b.OpenBraceToken.SpanStart < bodyStart && m.SpanStart < bodyStart) is var method
                && (method is null || method.Body!.CloseBraceToken.SpanStart >= bodyEnd);

        /// <summary>"(line,column): " inside the user's text, or nothing for errors about the whole method.</summary>
        public string Position(Location location)
        {
            int at = location.SourceSpan.Start;
            if (!location.IsInSource || at < bodyStart) return "";
            var before = Text.AsSpan(bodyStart, Math.Min(at, bodyEnd) - bodyStart);
            // What we put into the same line doesn't count
            int line = before.LastIndexOf('\n') + 1, added = 0;
            foreach (var (where, length) in insertions.OrderBy(i => i.At))
            {
                int here = where + insertions.Where(i => i.At < where).Sum(i => i.Added);
                if (here >= line && here < before.Length) added += length;
            }
            return $"({before.Count('\n') + 1},{Math.Max(1, before.Length - line + 1 - added)}): ";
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
