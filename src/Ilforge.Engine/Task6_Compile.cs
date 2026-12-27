using System.Text;
using dnlib.DotNet;
using ICSharpCode.Decompiler.CSharp.Syntax;
using Ilforge.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ilforge.Engine;

// How it works:
//   1. Write a copy of the module where the method's own class is open: not sealed, members public.
//   2. Compile a class that derives from it and holds the new body. That makes `this`, `base` and
//      unqualified members work as they do in the original method.
//   3. Graft.cs moves the compiled method back and points everything at the real class.
public sealed partial class Module
{
    const string PatchClass = "__IlforgePatch";

    FrameworkReferences? references;

    public CompileResult ReplaceBody(uint methodToken, string csharpBody)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            try
            {
                if (method.Body is null) throw new CompileException("This method has no body to replace.");
                References();
                var copy = OpenCopy(method.DeclaringType, method);
                var name = PatchSource.Identifier(method.Name, "Method") + UniqueSuffix(method.DeclaringType);
                var source = PatchSource.Write((MethodDef)copy.ResolveToken(methodToken), name, PatchSource.SpellBackingFields(csharpBody), Usings(method.DeclaringType));
                var errors = Compile(copy, source, (name, method.Name), method, out var compiled);
                if (errors.Count > 0) return new(false, errors);

                // C# shows calls to other constructors outside the body, so for a struct the text says if there is one
                bool chained = method.IsInstanceConstructor && method.DeclaringType.IsValueType && Decompile(methodToken) is var now
                    && now.IndexOf('{') is > 0 and var open && ThisCall().IsMatch(now[..open]);
                var graft = new Graft(this, copy, ModuleDefMD.Load(compiled), method, name, references!, source.UsesBase, chained);
                graft.ReplaceBody();
                return Finish(graft, $"Edit {method.Name}");
            }
            catch (CompileException e) { return new(false, [e.Message]); }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\)\s*:\s*this\s*\(")] private static partial System.Text.RegularExpressions.Regex ThisCall();

    CompileResult Finish(Graft graft, string name)
    {
        made.UnionWith(graft.Created.OfType<IMemberDef>());
        Change(name, graft.Steps);
        return new(true, []);
    }

    FrameworkReferences References()
    {
        Decompiler(); // makes the resolver
        return references ??= new FrameworkReferences(module, resolver!);
    }

    public CompileResult AddMembers(uint typeToken, string csharp)
    {
        lock (gate)
        {
            var type = Resolve(typeToken) as TypeDef ?? throw new ArgumentException($"No type 0x{typeToken:X8}");
            try
            {
                if (type.IsValueType || type.IsInterface || type.IsDelegate) throw new CompileException("Members can only be added to classes so far.");
                if (type.IsGlobalModuleType) throw new CompileException("C# has no members outside of classes. Pick a class.");
                References();
                var copy = OpenCopy(type, null);
                var suffix = UniqueSuffix(type);
                var usings = Usings(type).ToList();
                PatchSource Write(params int[] chainToOld) => PatchSource.WriteMembers((TypeDef)copy.ResolveToken(typeToken), PatchSource.SpellBackingFields(csharp), usings, chainToOld);
                var source = Write();
                var errors = Compile(copy, source, null, type, out var bytes);
                // A this(...) that fits no new constructor may fit one the class has
                int[] old = [];
                for (int i = 0; errors.Count > 0 && Write([.. old, i]) is var other && i < 50; i++)
                    if (other.Text != source.Text && Compile(copy, other, null, type, out var second) is var left && left.Count < errors.Count)
                        (source, errors, bytes, old) = (other, left, second, [.. old, i]);
                if (errors.Count > 0) return new(false, errors);
                var compiled = ModuleDefMD.Load(bytes);
                var patch = compiled.Types.Single(t => t.Name.String.Split('`')[0] == PatchClass);
                if (patch.FindStaticConstructor() is not null) return new(false, ["New static fields can't have a starting value yet. Set it in a method."]);
                var graft = new Graft(this, copy, compiled, type, suffix, references!, source.UsesBase);
                graft.AddMembers();
                foreach (var m in graft.Created)
                {
                    bool taken = m switch
                    {
                        MethodDef d when d.DeclaringType is null => type.Methods.Any(o => o.Name == d.Name && new SigComparer(SigComparerOptions.DontCompareTypeScope).Equals(o.MethodSig, d.MethodSig)),
                        FieldDef d when d.DeclaringType is null => type.Fields.Any(o => o.Name == d.Name),
                        PropertyDef d when d.DeclaringType is null && d.PropertySig.Params.Count == 0 => type.Properties.Any(o => o.Name == d.Name),
                        EventDef d when d.DeclaringType is null => type.Events.Any(o => o.Name == d.Name),
                        TypeDef d when d.DeclaringType is null => type.NestedTypes.Any(o => o.Name == d.Name),
                        _ => false,
                    };
                    if (taken) return new(false, [$"{type.Name} already has {((IFullName)m).Name}."]);
                }
                return Finish(graft, $"Add to {type.Name}");
            }
            catch (CompileException e) { return new(false, [e.Message]); }
        }
    }

    public CompileResult AddTypes(string csharp)
    {
        lock (gate)
        {
            try
            {
                References();
                var copy = OpenCopy(null, null);
                var errors = Compile(copy, PatchSource.WriteFile(csharp, Usings(null)), null, null, out var bytes);
                if (errors.Count > 0) return new(false, errors);
                var compiled = ModuleDefMD.Load(bytes);
                var wanted = compiled.Types.Where(t => !t.IsGlobalModuleType && !t.Name.StartsWith("<") && !t.CustomAttributes.IsDefined("Microsoft.CodeAnalysis.EmbeddedAttribute")).ToList();
                if (wanted.Count == 0) return new(false, ["There is no type in this. Write a class, struct, interface, enum or delegate."]);
                if (wanted.FirstOrDefault(t => module.Types.Any(o => o.Name == t.Name && o.Namespace == t.Namespace)) is { } taken) return new(false, [$"There is already a type called {taken.FullName}."]);
                var graft = new Graft(this, copy, compiled, null, UniqueSuffix(null), references!, false);
                graft.AddTypes(wanted);
                return Finish(graft, $"Add {string.Join(", ", wanted.Take(3).Select(t => t.Name))}");
            }
            catch (CompileException e) { return new(false, [e.Message]); }
        }
    }

    // ---------- attributes ----------

    /// <summary>
    /// The attributes that C# shows and that are stored as such. Others, like Serializable or DllImport, are flags or tables of their own,
    /// and some the compiler adds by itself.
    /// </summary>
    List<(CustomAttribute Attribute, string Text)> Shown(uint token)
    {
        bool whole = token == module.MDToken.Raw;
        var owner = whole ? module.Assembly : Resolve(token) as IHasCustomAttribute ?? throw new ArgumentException($"No type or member 0x{token:X8}");
        if (owner is null) return [];
        var tree = whole ? Decompiler().DecompileModuleAndAssemblyAttributes() : Decompiler().Decompile(Handle(token));
        var sections = whole ? tree.Members.OfType<ICSharpCode.Decompiler.CSharp.Syntax.AttributeSection>()
            : tree.Descendants.OfType<EntityDeclaration>().First().Attributes;
        var texts = sections.Where(s => whole ? s.AttributeTarget == "assembly" : s.AttributeTarget == "").SelectMany(s => s.Attributes).ToList();
        var left = owner.CustomAttributes.ToList();
        var found = new List<(CustomAttribute, string)>();
        foreach (var t in texts)
        {
            var name = t.Type.ToString().Split('.')[^1];
            if (left.FirstOrDefault(a => a.AttributeType.Name.String is var n && (n == name || n == name + "Attribute")) is not { } match) continue;
            left.Remove(match);
            found.Add((match, whole ? $"[assembly: {Text(t)}]" : $"[{Text(t)}]"));
        }
        return found;
        string Text(ICSharpCode.Decompiler.CSharp.Syntax.Attribute a) => a.ToString(settings.CSharpFormattingOptions);
    }

    public string GetAttributes(uint token) { lock (gate) return string.Join("\n", Shown(token).Select(a => a.Text)); }

    public CompileResult SetAttributes(uint token, string csharp)
    {
        lock (gate)
        {
            var old = Shown(token).Select(a => a.Attribute).ToList();
            bool whole = token == module.MDToken.Raw;
            var owner = whole ? module.Assembly : (IHasCustomAttribute)Resolve(token)!;
            if (owner is null) return new(false, ["This module has no assembly."]);
            var type = owner as TypeDef ?? (owner as IMemberDef)?.DeclaringType;
            try
            {
                References();
                var copy = OpenCopy(type, null);
                // Something of the same kind to put them on, so C# can say if one doesn't belong there
                var body = owner switch
                {
                    AssemblyDef => "",
                    TypeDef { IsInterface: true } => $"interface {PatchClass} {{ }}",
                    TypeDef { IsEnum: true } => $"enum {PatchClass} {{ }}",
                    TypeDef { IsDelegate: true } => $"delegate void {PatchClass}();",
                    TypeDef { IsValueType: true } => $"struct {PatchClass} {{ }}",
                    TypeDef => $"class {PatchClass} {{ }}",
                    MethodDef { IsConstructor: true } => $"{PatchClass}() {{ }} }}",
                    MethodDef => "void M() { } }",
                    FieldDef => "int F; }",
                    PropertyDef => "int P => 0; }",
                    EventDef => "event System.Action E { add { } remove { } } }",
                    _ => throw new CompileException("Attributes of this can't be edited."),
                };
                var start = owner is AssemblyDef or TypeDef ? "" : $"class {PatchClass} {{ ";
                var usings = Usings(type);
                if (whole) usings = usings.Concat(Decompiler().DecompileModuleAndAssemblyAttributes().Members.OfType<UsingDeclaration>().Select(u => u.Namespace)).Distinct();
                if (type is { Namespace.String.Length: > 0 }) usings = usings.Append(type.Namespace.String).Distinct();
                var source = PatchSource.WriteFile(csharp, usings, "\n" + body);
                if (start != "") source = source.After(start);
                var errors = Compile(copy, source, null, owner as IMemberDef, out var bytes);
                if (errors.Count > 0) return new(false, errors);
                var compiled = ModuleDefMD.Load(bytes);
                var carrier = compiled.Types.FirstOrDefault(t => t.Name == PatchClass);
                IHasCustomAttribute from = owner switch
                {
                    AssemblyDef => compiled.Assembly,
                    TypeDef => carrier!,
                    MethodDef { IsConstructor: true } => carrier!.FindDefaultConstructor(),
                    MethodDef => carrier!.FindMethod("M"),
                    FieldDef => carrier!.FindField("F"),
                    PropertyDef => carrier!.FindProperty("P"),
                    _ => carrier!.FindEvent("E"),
                };
                var graft = new Graft(this, copy, compiled, null, UniqueSuffix(null), references!, false);
                // The compiler puts a few of its own on every assembly
                var made = graft.Attributes(from).Where(a => owner is not AssemblyDef || a.TypeFullName is not ("System.Runtime.CompilerServices.CompilationRelaxationsAttribute"
                    or "System.Runtime.CompilerServices.RuntimeCompatibilityAttribute" or "System.Diagnostics.DebuggableAttribute" or "System.Security.Permissions.SecurityPermissionAttribute")
                    || csharp.Contains(a.AttributeType.Name.String[..^9]));
                this.made.UnionWith(graft.Created.OfType<IMemberDef>());
                Change("Change attributes", [.. graft.Steps, Fill(owner.CustomAttributes, [.. owner.CustomAttributes.Where(a => !old.Contains(a)), .. made])]);
                return new(true, []);
            }
            catch (CompileException e) { return new(false, [e.Message]); }
        }
    }

    /// <summary>Appears in no name yet, so nothing generated with it can clash.</summary>
    string UniqueSuffix(TypeDef? type)
    {
        for (int n = 1; ; n++)
        {
            var tag = $"__p{n}";
            if (!module.Types.Any(t => t.Name.Contains(tag)) && (type is null || !type.Methods.Any(m => m.Name.Contains(tag)) && !type.NestedTypes.Any(t => t.Name.Contains(tag)))
                && !added.Values.OfType<IFullName>().Any(a => a.Name.Contains(tag))) return tag;
        }
    }

    /// <summary>The namespaces the decompiler imports for this type, plus the usual implicit ones.</summary>
    IEnumerable<string> Usings(TypeDef? type)
    {
        var names = type is null ? [] : Decompiler().Decompile(System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle((int)type.MDToken.Raw)).Members.OfType<UsingDeclaration>().Select(u => u.Namespace);
        return names.Concat(["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Text",
                "System.Threading", "System.Threading.Tasks"])
            .Distinct().Where(n => references!.HasNamespace(n) || module.Types.Any(t => t.Namespace == n)).ToList();
    }

    /// <summary>The module as the compiler sees it. Tokens match the original, so results can be mapped back.</summary>
    ModuleDefMD OpenCopy(TypeDef? type, MethodDef? method)
    {
        var copy = ModuleDefMD.Load(CurrentBytes());
        copy.Resources.Clear();
        var target = type is null ? null : (TypeDef)copy.ResolveToken(type.MDToken.Raw);

        // Private members are reachable from the class itself and from classes nested in it
        var reachable = new HashSet<TypeDef>();
        for (var t = target; t is not null; t = t.DeclaringType) reachable.Add(t);
        var bases = new HashSet<TypeDef>();
        for (var t = target?.BaseType?.ScopeType as TypeDef; t is not null && bases.Add(t); t = t.BaseType?.ScopeType as TypeDef) { }

        foreach (var t in copy.GetTypes()) Open(t);
        void Open(TypeDef type)
        {
            // Names C# can't spell, from the compiler or an obfuscator
            if (!PatchSource.IsIdentifier(type.Name.String.Split('`')[0]))
                type.Name = $"__T{type.MDToken.Raw:X8}";
            if (type.Namespace.String.Length > 0 && !type.Namespace.String.Split('.').All(PatchSource.IsIdentifier))
                type.Namespace = $"__N{type.MDToken.Raw:X8}";

            bool mine = reachable.Contains(type), inherited = bases.Contains(type);
            if (!type.IsNested) type.Visibility = TypeAttributes.Public;
            else if (type.IsNestedAssembly || type.IsNestedFamilyOrAssembly || reachable.Contains(type.DeclaringType)
                || inherited && !type.IsNestedPrivate || bases.Contains(type.DeclaringType) && !type.IsNestedPrivate)
                type.Visibility = TypeAttributes.NestedPublic;

            foreach (var m in type.Methods)
            {
                m.Body = null;
                if (m.IsAssembly || m.IsFamilyOrAssembly || mine && !m.IsPrivateScope || inherited && (m.IsFamily || m.IsFamilyAndAssembly))
                    m.Access = MethodAttributes.Public;
            }
            foreach (var f in type.Fields) f.Name = PatchSource.SpellBackingFields(f.Name);
            foreach (var f in type.Fields)
                if (f.IsAssembly || f.IsFamilyOrAssembly || mine && !f.IsPrivateScope || inherited && (f.IsFamily || f.IsFamilyAndAssembly))
                    f.Access = FieldAttributes.Public;

            // Inside its own class `Changed` means the field behind the event, so hide the event
            if (mine)
                foreach (var e in type.Events.Where(e => type.FindField(e.Name) is not null).ToList())
                    type.Events.Remove(e);
        }

        if (target is null) return copy;
        if (!target.IsValueType && !target.IsInterface) target.IsSealed = target.IsAbstract = false;
        if (target.FindMethod("<Clone>$") is { } clone) clone.Name = "__Clone"; // only records may derive from records
        if (method?.IsConstructor == true) // constructors may assign readonly fields
            foreach (var f in target.Fields.Where(f => f.IsStatic == method.IsStatic)) f.IsInitOnly = false;

        // The derived class needs a base constructor to call. No real one takes an int*****.
        if (!target.IsValueType && !target.IsInterface) target.Methods.Add(new MethodDefUser(".ctor", MethodSig.CreateInstance(copy.CorLibTypes.Void, PatchSource.Marker(copy)),
            MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName));
        return copy;
    }

    /// <param name="renamed">What a method is called in the source and what the user calls it.</param>
    /// <param name="member">For error messages, which should not mention the patch class.</param>
    List<string> Compile(ModuleDefMD copy, PatchSource source, (string Ours, string Theirs)? renamed, IMemberDef? member, out byte[] compiled)
    {
        compiled = [];
        var tree = CSharpSyntaxTree.ParseText(source.Text, PatchSource.ParseOptions);
        var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count == 0 && !source.IsIntact(tree)) return ["There is a } too many."];
        if (errors.Count == 0)
        {
            var image = new MemoryStream();
            SaveKeepingTokens(copy, image);
            var compilation = CSharpCompilation.Create("__ilforge_patch", [tree],
                [.. references!.Metadata, MetadataReference.CreateFromImage(image.ToArray())],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));
            if (source.NeedsThis)
            {
                source = source.SpellOutThis((MethodDef)member!, compilation, tree);
                var spelled = CSharpSyntaxTree.ParseText(source.Text, PatchSource.ParseOptions);
                compilation = compilation.ReplaceSyntaxTree(tree, spelled);
            }
            var output = new MemoryStream();
            var result = compilation.Emit(output);
            if (result.Success) { compiled = output.ToArray(); return []; }
            errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        }
        var type = member as TypeDef ?? member?.DeclaringType;
        return errors.OrderBy(d => d.Location.SourceSpan.Start).Take(20).Select(d =>
        {
            var text = $"{source.Position(d.Location)}error {d.Id}: {d.GetMessage()}".Replace("__self", "this").Replace("ref this", "this");
            if (renamed is { } r) text = text.Replace(r.Ours, r.Theirs);
            return type is null ? text : text.Replace(PatchClass, type.Name);
        }).Distinct().ToList();
    }

    sealed class CompileException(string message) : Exception(message);
}
