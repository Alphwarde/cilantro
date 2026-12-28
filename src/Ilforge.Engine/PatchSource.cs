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
    sealed partial class PatchSource
    {
        public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

        public required string Text { get; init; }
        public required bool UsesBase { get; init; }
        /// <summary>The code can't be compiled in a derived class. Its `this` has to be spelled out, see SpellOutThis.</summary>
        public bool NeedsThis { get; init; }
        int bodyStart, bodyEnd;
        List<(int At, int Added)> insertions = []; // our own changes inside the user's text

        const string Self = "__self";

        // What base means in a struct. The boxed struct goes first, and Graft calls the real ones instead.
        public const string BaseName = "__base_";
        static readonly Dictionary<string, string> BaseStubs = new()
        {
            ["ToString"] = $"static string {BaseName}ToString(object s) => throw null;",
            ["GetHashCode"] = $"static int {BaseName}GetHashCode(object s) => throw null;",
            ["Equals"] = $"static bool {BaseName}Equals(object s, object obj) => throw null;",
            ["GetType"] = $"static global::System.Type {BaseName}GetType(object s) => throw null;",
            ["MemberwiseClone"] = $"static object {BaseName}MemberwiseClone(object s) => throw null;",
        };

        /// <summary>A using as the user wrote it, and not just the namespace.</summary>
        static bool IsRaw(string u) => u.Contains('\n');

        static void Usings(StringBuilder sb, IEnumerable<string> usings, TypeDef? type, Printer printer)
        {
            foreach (var u in usings) sb.Append(IsRaw(u) ? u : $"using {Printer.Namespace(u)};\n");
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

        /// <summary>New members without their code, in a type that stands for theirs. See Shells.</summary>
        public static PatchSource WriteShells(TypeDef type, string shells, IEnumerable<string> usings, bool usesBase)
        {
            var typeNames = Names(type.GenericParameters, "T");
            var printer = new Printer(typeNames, []);
            var sb = new StringBuilder();
            Usings(sb, usings, type, printer);
            sb.Append($"[System.AttributeUsage(System.AttributeTargets.All)] sealed class {MarkName} : System.Attribute {{ public {MarkName}(int n) {{ }} }}\n");
            var name = PatchClass + List(typeNames);
            var constraints = printer.Constraints(type.GenericParameters, typeNames);
            if (type.IsEnum) sb.Append($"enum {name} : {printer.Type(type.GetEnumUnderlyingType())}\n{{\n");
            else if (type.IsInterface) sb.Append($"unsafe interface {name}{constraints}\n{{\n");
            else if (type.IsValueType) sb.Append($"unsafe {(type.CustomAttributes.IsDefined("System.Runtime.CompilerServices.IsByRefLikeAttribute") ? "ref " : "")}struct {name}{constraints}\n{{\n");
            else sb.Append($"unsafe abstract class {name} : {printer.Name(type, typeNames)}{constraints}\n{{\n{PatchClass}(int***** x) : base(x) {{ }}\n");
            int start = sb.Length;
            sb.Append(shells);
            int end = sb.Length;
            sb.Append("\n}\n");
            return new PatchSource { Text = sb.ToString(), bodyStart = start, bodyEnd = end, UsesBase = usesBase };
        }

        /// <summary>A constructor that does nothing but call another one, of the base class or of the class itself.</summary>
        public static PatchSource WriteBaseCall(MethodDef constructor, bool own, string arguments, IEnumerable<string> usings)
        {
            var type = constructor.DeclaringType;
            var typeNames = Names(type.GenericParameters, "T");
            var printer = new Printer(typeNames, []);
            var sb = new StringBuilder();
            // Static members of the class can be used in the arguments
            if (typeNames.Count == 0) usings = usings.Append($"using static {printer.Name(type, [])};\n");
            Usings(sb, usings, type, printer);
            sb.Append($"unsafe abstract class {PatchClass}{List(typeNames)} : {(own ? printer.Name(type, typeNames) : printer.Type(type.BaseType.ToTypeSig()))}{printer.Constraints(type.GenericParameters, typeNames)}\n{{\n");
            sb.Append($"{PatchClass}({string.Join(", ", Parameters(constructor, printer))}) : base(\n");
            int start = sb.Length;
            sb.Append(arguments);
            int end = sb.Length;
            sb.Append("\n) { }\n}\n");
            return new PatchSource { Text = sb.ToString(), bodyStart = start, bodyEnd = end, UsesBase = false };
        }

        static IEnumerable<string> Parameters(MethodDef method, Printer printer) => method.Parameters.Where(p => p.IsNormalMethodParameter).Select(p =>
            $"{printer.Parameter(p)} @{Identifier(p.Name, $"A_{p.Index}")}");

        [GeneratedRegex(@"^\s*(global\s+)?using\s", RegexOptions.Multiline)] private static partial Regex RawUsing();

        /// <summary>Whole types, or any other file. Nothing is put around it but the usual usings.</summary>
        public static PatchSource WriteFile(string text, IEnumerable<string> usings, string after = "")
        {
            var sb = new StringBuilder();
            foreach (var u in usings) sb.Append(IsRaw(u) ? RawUsing().Replace(u, "global using ") : $"global using {Printer.Namespace(u)};\n");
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
            var stubs = new HashSet<string>();
            foreach (var node in function.Body!.DescendantNodes())
            {
                if (node is ThisExpressionSyntax) changes.Add((node.SpanStart, 4, method.IsStatic ? "this" : Self));
                if (node is BaseExpressionSyntax)
                {
                    if (!method.DeclaringType.IsValueType || method.IsStatic) throw new CompileException($"There is no base in {(method.IsStatic ? "a static method" : "an interface")}.");
                    if (node.Parent is not MemberAccessExpressionSyntax { Name: IdentifierNameSyntax { Identifier: var called } } access || access.Parent is not InvocationExpressionSyntax call
                        || !BaseStubs.TryGetValue(called.ValueText, out var stub)) throw new CompileException($"base can only be used to call {string.Join(", ", BaseStubs.Keys)} in a struct.");
                    stubs.Add(stub);
                    changes.Add((node.SpanStart, 4, ""));
                    changes.Add((access.OperatorToken.SpanStart, 1, ""));
                    changes.Add((called.SpanStart, called.Span.Length, BaseName + called.ValueText));
                    changes.Add((call.ArgumentList.OpenParenToken.SpanStart, 1, $"({Self}{(call.ArgumentList.Arguments.Count > 0 ? ", " : "")}"));
                    continue;
                }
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
            var text = new StringBuilder(Text).Insert(wrapper.CloseBraceToken.SpanStart, string.Concat(stubs.Select(s => s + "\n")));
            foreach (var (at, remove, what) in changes.OrderByDescending(c => c.At)) text.Remove(at, remove).Insert(at, what);
            return new PatchSource
            {
                Text = text.ToString(), UsesBase = false, bodyStart = bodyStart, bodyEnd = bodyEnd + changes.Sum(c => c.Text.Length - c.Remove),
                insertions = [.. changes.Select(c => (c.At - bodyStart, c.Text.Length - c.Remove))],
            };
        }

        /// <param name="async">Even if nothing in it awaits.</param>
        /// <param name="alone">Leaves out the parameters, for the starting values of fields, which can't use them.</param>
        public static PatchSource Write(MethodDef method, string name, string body, IEnumerable<string> usings, bool async = false, bool alone = false)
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
            else sb.Append($"ref struct {PatchClass}{List(typeNames)}{printer.Constraints(type.GenericParameters, typeNames)}\n{{\n{self} __type;\n");

            // `await` is only a keyword in an async method, so parse it as one to find out
            var probe = CSharpSyntaxTree.ParseText($"class C {{ async void M() {{\n{body}\n}} }}", ParseOptions).GetRoot();
            async |= probe.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .Any(n => n is AwaitExpressionSyntax
                    || n is CommonForEachStatementSyntax f && f.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                    || n is UsingStatementSyntax u && u.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                    || n is LocalDeclarationStatementSyntax l && l.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword));

            var parameters = alone ? [] : Parameters(method, printer);
            if (needsThis && !method.IsStatic)
            {
                // Such methods work on a copy of the struct. Graft makes the copy.
                bool copied = async || probe.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).Any(n => n is YieldStatementSyntax);
                parameters = parameters.Prepend($"{(type.IsValueType && !copied ? "ref " : "")}{self} {Self}");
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
            if (!location.IsInSource) return "";
            if (location.GetMappedLineSpan() is { HasMappedPath: true, Path: Module.Written.User } place)
            {
                int first = Text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
                int ours = insertions.Sum(i => i.At + bodyStart + insertions.Where(o => o.At < i.At).Sum(o => o.Added) is var here && here >= first && here < at ? i.Added : 0);
                return $"({place.StartLinePosition.Line + 1},{Math.Max(1, place.StartLinePosition.Character + 1 - ours)}): ";
            }
            if (at < bodyStart) return "";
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

        // The decompiler shows <Name>k__BackingField in property accessors, and <name>P for a parameter in the first line of a
        // class, which are not valid C#. The replacements have the same length, so error positions stay right. The second
        // gets letters that look like bars, since _name_P could well be a real name.
        public static string SpellBackingFields(string text) =>
            Regex.Replace(Regex.Replace(text, @"<(\w+)>k__BackingField\b", "_$1_k__BackingField"), @"<(\w+)>P\b", "\u01C0$1\u01C0P");
        public static string UnspellBackingField(string name) =>
            Regex.Replace(Regex.Replace(name, @"^_(\w+)_k__BackingField$", "<$1>k__BackingField"), "^\u01C0(\\w+)\u01C0P$", "<$1>P");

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
