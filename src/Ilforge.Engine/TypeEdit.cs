using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using Ilforge.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Decompiled = ICSharpCode.Decompiler.CSharp.Syntax;

namespace Ilforge.Engine;

// Editing a type as a whole. How it works:
//   1. Compare the new text with what the decompiler says now, member by member. What is the same is left alone, down to its IL.
//   2. Rename members that are gone or have another signature, so they are out of the way but can still be called.
//   3. Add new members without their code (Shells.cs). Then all of them exist, and code can use any of them.
//   4. Compile the code that is new or different, or that uses something that is.
//   5. Remove the members from step 2, unless something outside still uses them.
// It counts as one change. If anything fails, everything is taken back.
public sealed partial class Module
{
    const string MarkName = "__IlforgeMark";

    /// <summary>What the text being compiled has at its top.</summary>
    List<string> moreUsings = [];

    public string GetTypeText(uint typeToken) { lock (gate) return Editable(TypeOf(typeToken)).Text; }

    TypeDef TypeOf(uint token) => Resolve(token) as TypeDef ?? throw new ArgumentException($"No type 0x{token:X8}");

    /// <summary>C# in which every member stands on its own. Constructors in the first line would hide some.</summary>
    (string Text, Decompiled.TypeDeclaration? Type) Editable(TypeDef type)
    {
        Decompiler();
        var plain = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false, UsePrimaryConstructorSyntax = false, UsePrimaryConstructorSyntaxForNonRecordTypes = false, ExtensionMembers = false, ShowXmlDocumentation = false };
        var tree = new CSharpDecompiler(decompiledFile!, resolver!, plain).Decompile(Handle(type.MDToken.Raw));
        var found = tree.Descendants.OfType<Decompiled.TypeDeclaration>().FirstOrDefault(t => Token(t) == type.MDToken.Raw);
        // What runs before the call of the base class can end up in the body, with a call that C# can't say. Say it in the first line
        unusual.Clear();
        foreach (var c in tree.Descendants.OfType<Decompiled.ConstructorDeclaration>().Where(c => c.Initializer is null))
            if (c.Body?.Statements.OfType<Decompiled.ExpressionStatement>().FirstOrDefault(s => s.Expression is Decompiled.InvocationExpression { Target: Decompiled.MemberReferenceExpression { MemberName: ".ctor" } }) is { } call)
            {
                var invoked = (Decompiled.InvocationExpression)call.Expression;
                bool own = ((Decompiled.MemberReferenceExpression)invoked.Target).Target is Decompiled.ThisReferenceExpression;
                if (own || invoked.Arguments.Count > 0)
                {
                    c.Initializer = new Decompiled.ConstructorInitializer { ConstructorInitializerType = own ? Decompiled.ConstructorInitializerType.This : Decompiled.ConstructorInitializerType.Base };
                    c.Initializer.Arguments.AddRange(invoked.Arguments.ToList().Select(a => { a.Remove(); return a; }));
                }
                call.Remove();
                unusual.Add(Token(c));
            }
        // Types that the compiler named. A copy of the file that code is compiled against calls them the same, see OpenCopy
        foreach (var name in tree.Descendants.OfType<Decompiled.Identifier>().Where(i => i.Name.Contains('<') && i.Parent is not Decompiled.EntityDeclaration).ToList())
            if (ICSharpCode.Decompiler.CSharp.AnnotationExtensions.GetResolveResult(name.Parent!).Type is var t && t.GetDefinition() is ICSharpCode.Decompiler.TypeSystem.ITypeDefinition { ParentModule.IsMainModule: true } d && d.Name == name.Name)
                name.Name = $"__T{System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(d.MetadataToken):X8}";
        return (Spelled(tree.ToString(plain.CSharpFormattingOptions).ReplaceLineEndings("\n")), found);
    }

    readonly HashSet<uint> unusual = []; // constructors in the last text that have to be compiled whole

    static uint Token(Decompiled.EntityDeclaration e) => (e.GetSymbol() as ICSharpCode.Decompiler.TypeSystem.IEntity)?.MetadataToken is { IsNil: false } t
        ? (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(t) : 0;

    static string Spelled(string text) => PatchSource.SpellBackingFields(text).Replace("<Clone>$", "_Clone__");

    sealed class Plan
    {
        public readonly Dictionary<Item, IMemberDef> Now = [];     // the members that stay or were added
        public readonly List<(TypeDef Host, BaseTypeDeclarationSyntax Text)> Types = []; // outer ones first
        public readonly List<(TypeDef Host, Item Item)> Added = [], Changed = [];
        public readonly List<IMemberDef> Gone = [];
        public readonly List<(TypeDef Host, BaseTypeDeclarationSyntax Old, BaseTypeDeclarationSyntax Now)> Origins = [];
        public readonly List<(IMemberDef Member, Item Item)> Attributes = [];
        public readonly HashSet<(Item Item, string Accessor)> Code = [];
        public readonly HashSet<(TypeDef Host, bool Static)> Starts = []; // types whose fields begin with other values
        public readonly HashSet<string> Names = [];                // code that says one of these has to be compiled again
        public readonly HashSet<IMemberDef> Whole = [];            // constructors that don't start with calling another one
        public bool All;                                           // code can use a change without naming it
    }

    public CompileResult ReplaceType(uint typeToken, string csharp)
    {
        lock (gate)
        {
            var type = TypeOf(typeToken);
            return Together($"Edit {type.Name}", () =>
            {
                var (before, shown) = Editable(type);
                var old = Only(Parse(before, "This type has names that C# can't spell, so it can't be edited as a whole. Edit its methods one by one."), type)!;
                var root = Parse(Spelled(csharp), null);
                var now = Only(root, type) ?? throw new CompileException($"The text has to contain {type.Name.String.Split('`')[0]}. Use rename to call it something else.");
                if (now.Parent!.ChildNodes().OfType<MemberDeclarationSyntax>().FirstOrDefault(m => m != now) is { } extra)
                    throw new CompileException($"{Shells.Where(extra)}This is outside of {type.Name}. New types that don't belong in it have their own command.");
                moreUsings = [.. root.DescendantNodes().OfType<UsingDirectiveSyntax>().Select(u => $"{Written.At(u)}{u}\n#line default\n")];
                var plan = new Plan();
                var known = new Dictionary<Item, IMemberDef>();
                Pair(old, shown!, known);
                plan.Whole.UnionWith(unusual.Select(t => Resolve(t)).OfType<IMemberDef>());
                Compare(plan, type, old, now, known);
                Carry(plan);
            });
        }
    }

    public CompileResult AddMembers(uint typeToken, string csharp)
    {
        lock (gate)
        {
            var type = TypeOf(typeToken);
            return Together($"Add to {type.Name}", () =>
            {
                if (type.IsGlobalModuleType) throw new CompileException("C# has no members outside of classes. Pick a class.");
                if (type.IsDelegate) throw new CompileException("Delegates have no members of their own.");
                var kind = type.IsEnum ? "enum" : type.IsInterface ? "interface" : type.IsValueType ? "struct" : "class";
                var root = Parse($"{kind} @{PatchSource.Identifier(type.Name.String.Split('`')[0], "C")} {{\n{Spelled(csharp)}\n}}", null, 1);
                if (root.ChildNodes().ToList() is not [BaseTypeDeclarationSyntax all]) throw new CompileException("There is a } too many.");
                try
                {
                    var plan = new Plan();
                    plan.Types.Add((type, all));
                    foreach (var item in Written.Items(all)) New(plan, type, item);
                    Carry(plan);
                }
                // Errors count lines of the text that was parsed. The user didn't write the first one
                catch (CompileException e) { throw new CompileException([.. e.Errors.Select(x => PlaceInError().Replace(x, m => $"({Math.Max(1, int.Parse(m.Groups[1].Value) - 1)},", 1))]); }
            });
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\((\d+),")] private static partial System.Text.RegularExpressions.Regex PlaceInError();

    /// <summary>Several changes that count as one, or none at all.</summary>
    CompileResult Together(string name, Action work)
    {
        int mark = done.Count;
        var redo = undone.ToList();
        var tokens = Tokens();
        IReadOnlyList<string>? errors = null;
        try { work(); }
        catch (Exception e)
        {
            while (done.Count > mark) Undo();
            undone.Clear();
            undone.AddRange(redo);
            if (e is CompileException c) errors = c.Errors;
            else if (e is ArgumentException) errors = [e.Message];
            else throw;
        }
        finally
        {
            moreUsings = [];
            copies.Clear();
            moved = Moves(tokens);
        }
        if (errors is not null) return new(false, errors);
        Merge(name, mark);
        return new(true, []);
    }

    static CompilationUnitSyntax Parse(string text, string? problem, int skip = 0)
    {
        var tree = CSharpSyntaxTree.ParseText(text, PatchSource.ParseOptions);
        var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0) throw problem is not null ? new CompileException(problem) : new CompileException([.. errors.Take(20).Select(d =>
            d.Location.GetLineSpan().StartLinePosition is var p ? $"({Math.Max(1, p.Line + 1 - skip)},{p.Character + 1}): error {d.Id}: {d.GetMessage()}" : "")]);
        return tree.GetCompilationUnitRoot();
    }

    static BaseTypeDeclarationSyntax? Only(CompilationUnitSyntax root, TypeDef type) =>
        root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<MemberDeclarationSyntax>().FirstOrDefault(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) switch
        {
            BaseTypeDeclarationSyntax t => t.Identifier.ValueText == PatchSource.Identifier(type.Name.String.Split('`')[0], t.Identifier.ValueText) ? t : null,
            DelegateDeclarationSyntax => throw new CompileException("A delegate is one line. Change it with Properties."),
            _ => null,
        };

    // ---------- comparing ----------

    /// <summary>Finds the member of the file for each one in the decompiler's text. Both list them in the same order.</summary>
    void Pair(BaseTypeDeclarationSyntax text, Decompiled.TypeDeclaration shown, Dictionary<Item, IMemberDef> known)
    {
        var items = Written.Items(text).ToList();
        var members = shown.Members.ToList();
        if (items.Count != members.Count) throw new CompileException("This type can't be edited as a whole. Edit its methods one by one.");
        foreach (var (item, member) in items.Zip(members))
        {
            if (Resolve(Token(member)) is not IMemberDef def) throw new CompileException($"{Written.Name(item)} can't be found in the file. Edit the methods of this type one by one.");
            known[item] = def;
            if (item.Syntax is BaseTypeDeclarationSyntax t && member is Decompiled.TypeDeclaration inner) Pair(t, inner, known);
        }
    }

    void New(Plan plan, TypeDef host, Item item)
    {
        if (host.IsEnum && item.Syntax is not EnumMemberDeclarationSyntax || item.Syntax is IncompleteMemberSyntax) throw new CompileException($"{Shells.Where(item.Syntax)}This is not a member.");
        if (item.Syntax is ExtensionBlockDeclarationSyntax) throw new CompileException($"{Shells.Where(item.Syntax)}Extension blocks are not supported here yet. Write extension methods.");
        plan.Names.Add(Written.Name(item)); // which can also hide something that code meant so far
        if (item.Syntax is ConstructorDeclarationSyntax && Written.IsStatic(item)) { plan.Starts.Add((host, true)); return; }
        if (Written.Start(item) is not null) plan.Starts.Add((host, Written.IsStatic(item)));
        // One the decompiler doesn't show, because it does nothing or is made up
        if (item.Syntax is ConstructorDeclarationSyntax { ParameterList.Parameters.Count: 0 } && host.FindDefaultConstructor() is { } hidden && !plan.Now.ContainsValue(hidden) && !plan.Gone.Contains(hidden))
        {
            plan.Changed.Add((host, item));
            plan.Now[item] = hidden;
        }
        else plan.Added.Add((host, item));
        foreach (var (accessor, code) in Written.Bodies(item)) if (code is not null) plan.Code.Add((item, accessor));
    }

    void Compare(Plan plan, TypeDef host, BaseTypeDeclarationSyntax old, BaseTypeDeclarationSyntax now, Dictionary<Item, IMemberDef> known)
    {
        if (Written.Header(old) != Written.Header(now)) throw new CompileException($"{Shells.Where(now)}The name and generic parameters of {host.Name} can't be changed here. Use rename for the name.");
        plan.Types.Add((host, now));
        if (Written.Origin(old) != Written.Origin(now))
        {
            plan.Origins.Add((host, old, now));
            if (Written.Norm(old.BaseList) != Written.Norm(now.BaseList))
            {
                // base means something else now, in constructors too
                plan.All = true;
                if (host is { IsValueType: false, IsInterface: false }) plan.Starts.Add((host, false));
            }
        }
        var (was, sample) = (new Item(old), new Item(now));
        CheckAttributes(was, sample);
        if (Written.FlagAttributes(was) != Written.FlagAttributes(sample)) throw new CompileException($"{Shells.Where(now)}Serializable, StructLayout and the like are flags of the type. Change them in Properties.");
        if (Written.Attributes(was) != Written.Attributes(sample)) plan.Attributes.Add((host, sample));

        var left = Written.Items(old).ToLookup(Written.Key).ToDictionary(g => g.Key, g => new Queue<Item>(g));
        var fresh = new List<Item>();
        foreach (var item in Written.Items(now))
        {
            if (!left.TryGetValue(Written.Key(item), out var same) || !same.TryDequeue(out var before)) { fresh.Add(item); continue; }
            var def = known[before];
            plan.Now[item] = def;
            if (item.Syntax is BaseTypeDeclarationSyntax t && def is TypeDef inner) { Compare(plan, inner, (BaseTypeDeclarationSyntax)before.Syntax, t, known); continue; }
            CheckAttributes(before, item);
            if (Written.Attributes(before) != Written.Attributes(item)) plan.Attributes.Add((def, item));
            if (item.Syntax is ConstructorDeclarationSyntax && Written.IsStatic(item))
            {
                if (Written.Bodies(before).Single().Code is var a && Written.Bodies(item).Single().Code is var b && Written.Norm(a) != Written.Norm(b)) plan.Starts.Add((host, true));
                continue;
            }
            if (Written.Declaration(before) != Written.Declaration(item) || Written.FlagAttributes(before) != Written.FlagAttributes(item)) { plan.Changed.Add((host, item)); plan.Names.Add(Written.Name(item)); }
            if (Written.Norm(Written.Start(before)) != Written.Norm(Written.Start(item))) plan.Starts.Add((host, Written.IsStatic(item)));
            var bodies = Written.Bodies(before).ToDictionary(x => x.Accessor, x => Written.Norm(x.Code));
            foreach (var (accessor, code) in Written.Bodies(item))
                if (code is not null && bodies.GetValueOrDefault(accessor) != Written.Norm(code)) plan.Code.Add((item, accessor));
            if (item.Syntax is ConstructorDeclarationSyntax c && Written.Norm(c.Initializer) != Written.Norm(((ConstructorDeclarationSyntax)before.Syntax).Initializer)) plan.Code.Add((item, "chain"));
        }
        foreach (var item in left.Values.SelectMany(q => q))
        {
            if (item.Syntax is ConstructorDeclarationSyntax && Written.IsStatic(item)) { plan.Starts.Add((host, true)); continue; }
            plan.Gone.Add(known[item]);
            plan.Names.Add(Written.Name(item));
            if (item.Syntax is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or IndexerDeclarationSyntax or ConstructorDeclarationSyntax) plan.All = true;
            if (Written.Start(item) is not null) plan.Starts.Add((host, Written.IsStatic(item)));
        }
        foreach (var item in fresh) New(plan, host, item);
    }

    static void CheckAttributes(Item before, Item now)
    {
        if (Written.OtherAttributes(before) != Written.OtherAttributes(now)) throw new CompileException($"{Shells.Where(now.Syntax)}Attributes with a target, like [return: ...], can't be changed here yet.");
    }

    // ---------- changing ----------

    void Carry(Plan plan)
    {
        if (plan.Added.Count + plan.Changed.Count + plan.Gone.Count + plan.Attributes.Count + plan.Code.Count + plan.Starts.Count + plan.Origins.Count == 0) return;
        References();
        // What others expect the leaving members to be there for
        var duties = plan.Gone.SelectMany(MethodsOf).Where(m => m.IsVirtual).SelectMany(m => Overridden(m, true).Where(b => b.IsAbstract).Select(b => (Method: m, For: b, m.DeclaringType, m.Name))).ToList();
        var names = plan.Gone.ToDictionary(g => g, g => $"{g.DeclaringType.Name}.{g.Name}");
        var main = module.EntryPoint;
        Change("Set aside", SetAside(plan.Gone));
        foreach (var (host, old, now) in plan.Origins) SetOrigin(host, old, now);

        foreach (var (host, _) in plan.Types) AddShells(plan, host);
        foreach (var (host, _, now) in plan.Origins) Serve(plan, host, now);
        foreach (var (method, duty, host, name) in duties)
            if (!host.IsAbstract && !host.Methods.Any(m => !names.ContainsKey(m) && m.IsVirtual && !plan.Gone.SelectMany(MethodsOf).Contains(m) && Overridden(m, true).Contains(duty)))
                throw new CompileException($"{host.Name} needs {name}, because {duty.DeclaringType.Name} has it.");

        foreach (var (member, item) in plan.Attributes)
        {
            var result = SetAttributes(member.MDToken.Raw, Written.AttributeText(item));
            if (!result.Ok) throw new CompileException(result.Errors);
        }
        AtOnce("Code", () => { foreach (var (host, text) in plan.Types) FillIn(plan, host, text, false); });

        if (plan.Gone.Count == 0) return;
        if (main is not null && plan.Gone.SelectMany(MethodsOf).Contains(main))
        {
            var next = plan.Added.Select(a => plan.Now.GetValueOrDefault(a.Item)).OfType<MethodDef>().FirstOrDefault(m => m.IsStatic && names[main].EndsWith("." + m.Name))
                ?? throw new CompileException("The program starts here. Set another entry point first.");
            Change("Move the entry point", Set(() => module.EntryPoint, m => module.EntryPoint = m, next));
        }
        var leaving = plan.Gone.SelectMany(MethodsOf).ToHashSet();
        var tokens = plan.Gone.Concat(leaving).Select(g => g.MDToken.Raw).Distinct().ToDictionary(t => t, t => names.FirstOrDefault(n => n.Key.MDToken.Raw == t || MethodsOf(n.Key).Any(m => m.MDToken.Raw == t)).Value);
        foreach (var (method, _, ins) in Instructions())
            if (!leaving.Contains(method) && LocalToken(ins.Operand) is uint used && tokens.TryGetValue(used, out var name))
                throw new CompileException($"{name} is still used by {method.DeclaringType.Name}.{method.Name}, so it can't be removed or get another signature.");
        ChangeSafely("Remove", [.. plan.Gone.SelectMany(Removing)], $"{string.Join(", ", names.Values)} can't be removed.");
    }

    /// <summary>Changes the first line of a type.</summary>
    void SetOrigin(TypeDef host, BaseTypeDeclarationSyntax old, BaseTypeDeclarationSyntax now)
    {
        var steps = new List<Step>();
        bool Has(SyntaxKind k) => now.Modifiers.Any(k);
        bool Did(SyntaxKind k) => old.Modifiers.Any(k);
        foreach (var k in new[] { SyntaxKind.ReadOnlyKeyword, SyntaxKind.RefKeyword, SyntaxKind.RecordKeyword, SyntaxKind.FileKeyword })
            if (Has(k) != Did(k)) throw new CompileException($"{Shells.Where(now)}{SyntaxFacts.GetText(k)} can't be changed here.");
        if (Has(SyntaxKind.StaticKeyword) && now.BaseList is not null) throw new CompileException($"{Shells.Where(now.BaseList)}A static class has no base type or interfaces.");

        var (open, inner, near) = (Has(SyntaxKind.PublicKeyword), Has(SyntaxKind.InternalKeyword), Has(SyntaxKind.ProtectedKeyword));
        var access = !host.IsNested ? open ? TypeAttributes.Public : TypeAttributes.NotPublic
            : open ? TypeAttributes.NestedPublic : near && inner ? TypeAttributes.NestedFamORAssem : near && Has(SyntaxKind.PrivateKeyword) ? TypeAttributes.NestedFamANDAssem
            : near ? TypeAttributes.NestedFamily : inner ? TypeAttributes.NestedAssembly : TypeAttributes.NestedPrivate;
        var mask = TypeAttributes.VisibilityMask;
        var bits = access;
        if (now is ClassDeclarationSyntax or RecordDeclarationSyntax { ClassOrStructKeyword.RawKind: not (int)SyntaxKind.StructKeyword })
        {
            mask |= TypeAttributes.Abstract | TypeAttributes.Sealed;
            if (Has(SyntaxKind.AbstractKeyword) || Has(SyntaxKind.StaticKeyword)) bits |= TypeAttributes.Abstract;
            if (Has(SyntaxKind.SealedKeyword) || Has(SyntaxKind.StaticKeyword)) bits |= TypeAttributes.Sealed;
        }
        steps.Add(Bits(() => host.Attributes, a => host.Attributes = a, mask, bits));

        if (now is not EnumDeclarationSyntax && Written.Norm(old.BaseList) != Written.Norm(now.BaseList))
        {
            // The compiler says what the names mean if there are fields of these types
            var (before, after) = (old.BaseList?.Types.ToList() ?? [], now.BaseList?.Types.ToList() ?? []);
            if (after.FirstOrDefault(t => t is not SimpleBaseTypeSyntax) is { } odd) throw new CompileException($"{Shells.Where(odd)}Arguments for the base class go to the constructors here.");
            var text = string.Concat(before.Concat(after).Select((t, i) => $"static{(i < before.Count ? "\n" : Written.At(t, 0))}{t.Type} {Shells.InterfaceOf(i)};\n#line default\n"));
            var copy = OpenCopy(host, null);
            var errors = Compile(copy, PatchSource.WriteShells((TypeDef)copy.ResolveToken(host.MDToken.Raw), text, Usings(host), false), null, host, out var bytes);
            if (errors.Count > 0) throw new CompileException(errors);
            var graft = new Graft(this, copy, ModuleDefMD.Load(bytes), host, UniqueSuffix(host), references!, false);
            var types = Enumerable.Range(0, before.Count + after.Count).Select(i => graft.Import(graft.Patch.FindField(Shells.InterfaceOf(i)).FieldType).ToTypeDefOrRef()).ToList();
            graft.Finish();
            bool IsInterface(ITypeDefOrRef t) => t.ResolveTypeDef()?.IsInterface == true;
            var wanted = types.Skip(before.Count).ToList();
            if (wanted.Count(t => !IsInterface(t)) is var classes && (classes > 1 || classes == 1 && (host.IsValueType || host.IsInterface))) throw new CompileException($"{Shells.Where(now.BaseList!)}Only interfaces can be here, after at most one class to derive from.");
            if (!host.IsValueType && !host.IsInterface)
            {
                var parent = wanted.FirstOrDefault(t => !IsInterface(t)) ?? module.CorLibTypes.Object.TypeDefOrRef;
                if (parent.ResolveTypeDef() is { IsSealed: true } or { IsValueType: true }) throw new CompileException($"{Shells.Where(now.BaseList!)}{parent.Name} can't be derived from.");
                for (var t = parent.ResolveTypeDef(); t is not null; t = t.BaseType?.ResolveTypeDef()) if (t == host) throw new CompileException($"{Shells.Where(now.BaseList!)}{host.Name} would derive from itself.");
                if (parent.FullName != host.BaseType?.FullName) steps.Add(Set(() => host.BaseType, b => host.BaseType = b, parent));
            }
            // Those that stay are left as they are, and so are those the decompiler doesn't mention
            var lost = types.Take(before.Count).Select(t => t.FullName).Except(wanted.Select(t => t.FullName)).ToHashSet();
            var kept = host.Interfaces.Where(i => !lost.Contains(i.Interface.FullName)).ToList();
            steps.Add(Fill(host.Interfaces, [.. kept, .. wanted.Where(IsInterface).Where(w => kept.All(k => k.Interface.FullName != w.FullName)).Select(w => new InterfaceImplUser(w))]));
        }
        Change("First line", steps);
    }

    /// <summary>Methods that were there before can be what a new interface asks for. If nothing is, that is a mistake.</summary>
    void Serve(Plan plan, TypeDef host, BaseTypeDeclarationSyntax now)
    {
        if (host.IsInterface || host.IsAbstract) return;
        var gone = plan.Gone.SelectMany(MethodsOf).ToHashSet();
        var mine = Bases(host).Select(b => b.Type).Prepend(host).ToList();
        var steps = new List<Step>();
        foreach (var (type, arguments) in Interfaces(host, []))
            foreach (var asked in type.Methods.Where(m => m.IsAbstract))
            {
                if (mine.SelectMany(t => t.Methods).Any(m => !gone.Contains(m) && (m.IsVirtual && m.IsPublic && m != asked && m.Name == asked.Name && Same(type, m, arguments) == asked || Overridden(m, true).Contains(asked)))) continue;
                if (host.Methods.FirstOrDefault(m => !gone.Contains(m) && m.IsPublic && !m.IsStatic && m.Name == asked.Name && Same(type, m, arguments) == asked) is { } fits)
                    steps.Add(Set(() => fits.Attributes, a => fits.Attributes = a, fits.Attributes | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot));
                else throw new CompileException($"{Shells.Where(now)}{host.Name} needs {asked.Name}, because {type.Name} has it.");
            }
        foreach (var asked in Bases(host).SelectMany(b => b.Type.Methods).Where(m => m.IsAbstract))
            if (!mine.SelectMany(t => t.Methods).Any(m => !m.IsAbstract && !gone.Contains(m) && m.IsVirtual && !m.IsNewSlot && m.Name == asked.Name && m.MethodSig.Params.Count == asked.MethodSig.Params.Count))
                throw new CompileException($"{Shells.Where(now)}{host.Name} needs {asked.Name}, because {asked.DeclaringType.Name} has it.");
        Change("Interfaces", steps);
    }

    static IEnumerable<MethodDef> MethodsOf(IMemberDef member) => member switch
    {
        MethodDef m => [m],
        PropertyDef p => p.GetMethods.Concat(p.SetMethods).Concat(p.OtherMethods),
        EventDef e => new[] { e.AddMethod, e.RemoveMethod, e.InvokeMethod }.OfType<MethodDef>().Concat(e.OtherMethods),
        TypeDef t => t.Methods.Concat(t.NestedTypes.SelectMany(MethodsOf)),
        _ => [],
    };

    List<Step> SetAside(List<IMemberDef> gone)
    {
        var pairs = new List<(IMemberDef, UTF8String)>();
        foreach (var g in gone)
        {
            string prefix = $"<old{pairs.Count}>";
            pairs.Add((g, prefix + g.Name));
            if (g is PropertyDef or EventDef) pairs.AddRange(MethodsOf(g).Select(m => ((IMemberDef)m, new UTF8String(prefix + m.Name))));
            // The field that the compiler made for it. It goes too
            if (Backing(g) is { } field) pairs.Add((field, prefix + field.Name));
        }
        return [.. Renaming(pairs)];
    }

    static FieldDef? Backing(IMemberDef member) => member switch
    {
        PropertyDef p => p.DeclaringType.FindField($"<{p.Name}>k__BackingField"),
        EventDef e => e.DeclaringType.FindField(e.Name),
        _ => null,
    };

    static IEnumerable<Step> Removing(IMemberDef member)
    {
        var host = member.DeclaringType;
        var methods = MethodsOf(member).ToList();
        if (member is TypeDef nested) return [Remove(host.NestedTypes, nested)];
        // Names have changed by now, but the two still go together
        var name = member.Name.String;
        var field = member is PropertyDef or EventDef && name.IndexOf('>') is > 0 and var end
            ? host.Fields.FirstOrDefault(f => f.Name == name || f.Name == $"{name[..(end + 1)]}<{name[(end + 1)..]}>k__BackingField") : null;
        return
        [
            .. member switch { PropertyDef p => [Remove(host.Properties, p)], EventDef e => [Remove(host.Events, e)], FieldDef f => [Remove(host.Fields, f)], _ => Array.Empty<Step>() },
            .. methods.Select(m => Remove(host.Methods, m)), .. field is null ? Array.Empty<Step>() : [Remove(host.Fields, field)],
        ];
    }

    /// <summary>Compiles the new members of one type without their code, and what changed about the others but their code.</summary>
    void AddShells(Plan plan, TypeDef host)
    {
        var added = plan.Added.Where(a => a.Host == host).Select(a => a.Item).ToList();
        var changed = plan.Changed.Where(a => a.Host == host).Select(a => a.Item).ToList();
        if (added.Count + changed.Count == 0) return;
        var copy = OpenCopy(host, null);
        var numbers = new Dictionary<Item, int>();
        var twin = (TypeDef)copy.ResolveToken(host.MDToken.Raw);
        var shells = new Shells(twin, numbers, plan.Types.First(t => t.Host == host).Text.Identifier.ValueText);
        // The value of an enum member can come from the one before it
        var wanted = host.IsEnum ? Written.Items(plan.Types.First(t => t.Host == host).Text) : added.Concat(changed);
        var text = string.Concat(wanted.Select(i => shells.Write(i)));
        if (Graft.NullableIn(module) is not null) text = "#nullable enable annotations\n" + text;
        var source = PatchSource.WriteShells(twin, text, Usings(host), added.Any(a => a.Syntax is DestructorDeclarationSyntax));
        var errors = Compile(copy, source, null, host, out var bytes);
        if (errors.Count > 0) throw new CompileException(errors);
        var graft = new Graft(this, copy, ModuleDefMD.Load(bytes), host, UniqueSuffix(host), references!, source.UsesBase);
        var marked = graft.Marked();
        var steps = new List<Step>();
        var drafts = new List<Func<IEnumerable<Step>>>();

        if (host.IsEnum)
        {
            foreach (var (item, n) in numbers)
                if (plan.Now.TryGetValue(item, out var value)) drafts.Add(Adopt(graft, (FieldDef)marked[n], (FieldDef)value));
        }
        else foreach (var item in changed)
        {
            var compiled = marked[numbers[item]];
            switch (plan.Now[item])
            {
                case MethodDef m: drafts.Add(Adopt(graft, host, item, (MethodDef)compiled, m, marked, numbers[item])); break;
                case FieldDef f: drafts.Add(Adopt(graft, (FieldDef)compiled, f)); break;
                case PropertyDef p:
                    var from = (PropertyDef)compiled;
                    drafts.Add(() => [Nullable(graft, from, p)]);
                    if (from.DeclaringType.FindField($"<{from.Name}>k__BackingField") is { } auto && Backing(p) is { } field) graft.Means(auto, field);
                    foreach (var (theirs, ours) in new[] { (from.GetMethods, p.GetMethods), (from.SetMethods, p.SetMethods) })
                    {
                        if (theirs.FirstOrDefault() is { } accessor)
                        {
                            if (ours.FirstOrDefault() is { } there) drafts.Add(Adopt(graft, host, item, accessor, there, marked, numbers[item]));
                            else
                            {
                                var made = (MethodDef)graft.Copy(accessor);
                                drafts.Add(() => { Finish(host, item, made, graft, marked, numbers[item]); return [Add(ours, made)]; });
                            }
                        }
                        else foreach (var extra in ours.ToList()) { steps.Add(Remove(ours, extra)); plan.Gone.Add(extra); }
                    }
                    break;
                case EventDef e:
                    var other = (EventDef)compiled;
                    drafts.Add(() => [Nullable(graft, other, e)]);
                    if (other.DeclaringType.FindField(other.Name) is { } behind && Backing(e) is { } real) graft.Means(behind, real);
                    drafts.Add(Adopt(graft, host, item, other.AddMethod, e.AddMethod, marked, numbers[item]));
                    drafts.Add(Adopt(graft, host, item, other.RemoveMethod, e.RemoveMethod, marked, numbers[item]));
                    break;
            }
        }

        foreach (var item in added)
        {
            var made = graft.Copy(marked[numbers[item]]);
            drafts.Add(() => { Finish(host, item, made, graft, marked, numbers[item]); Refuse(host, made); return []; });
        }
        // New nested types bring their members along
        foreach (var (item, n) in numbers) if (!plan.Now.ContainsKey(item) && marked.TryGetValue(n, out var c)) plan.Now[item] = graft.Copy(c);
        // Attributes that the compiler puts on a type because of what is in it
        graft.Attributes(graft.Patch.CustomAttributes.Where(a => a.TypeFullName is "System.Reflection.DefaultMemberAttribute" or "System.Runtime.CompilerServices.RequiredMemberAttribute"
            && !host.CustomAttributes.IsDefined(a.TypeFullName)), host);
        graft.Finish();
        foreach (var draft in drafts) steps.AddRange(draft());
        made.UnionWith(graft.Created.OfType<IMemberDef>());
        Change("Add members", [.. graft.Steps, .. steps]);
    }

    /// <summary>What the new type says about null, as in string?.</summary>
    static Step Nullable(Graft graft, IHasCustomAttribute compiled, IHasCustomAttribute real) =>
        Fill(real.CustomAttributes, [.. real.CustomAttributes.Where(a => !Graft.IsNullable(a)), .. graft.Nullable(compiled)]);

    static Func<IEnumerable<Step>> Adopt(Graft graft, FieldDef compiled, FieldDef real)
    {
        var draft = graft.Draft(compiled);
        return () => [Nullable(graft, compiled, real), Set(() => real.Attributes, a => real.Attributes = a, draft.Attributes), Set(() => real.Constant, c => real.Constant = c, draft.Constant),
            Set(() => real.FieldOffset, o => real.FieldOffset = o, draft.FieldOffset), Set(() => real.MarshalType, m => real.MarshalType = m, draft.MarshalType)];
    }

    Func<IEnumerable<Step>> Adopt(Graft graft, TypeDef host, Item item, MethodDef compiled, MethodDef real, Dictionary<int, IMemberDef> marked, int number)
    {
        var draft = graft.Draft(compiled);
        return () =>
        {
            Finish(host, item, draft, graft, marked, number);
            // What the compiler puts on parameters and generic parameters belongs to them, so they are taken over whole
            var parameters = draft.ParamDefs.ToList();
            var generics = draft.GenericParameters.ToList();
            draft.ParamDefs.Clear();
            draft.GenericParameters.Clear();
            var extension = draft.CustomAttributes.Where(a => a.TypeFullName == Extension);
            return
            [
                Set(() => real.Attributes, a => real.Attributes = a, draft.Attributes), Set(() => real.ImplAttributes, a => real.ImplAttributes = a, draft.ImplAttributes),
                Set(() => real.ImplMap, m => real.ImplMap = m, draft.ImplMap), Fill(real.ParamDefs, parameters), Fill(real.GenericParameters, generics),
                Fill(real.CustomAttributes, [.. real.CustomAttributes.Where(a => a.TypeFullName != Extension && !Graft.IsNullable(a)), .. extension, .. graft.Nullable(compiled)]),
                // Without a body it is another kind of method, as with abstract
                .. draft.Body is null && real.Body is not null ? [Set(() => real.Body, b => real.Body = b, null!)] : Array.Empty<Step>(),
                .. draft.Body is not null && real.Body is null ? [Set(() => real.Body, b => real.Body = b, draft.Body)] : Array.Empty<Step>(),
            ];
        };
    }

    const string Extension = "System.Runtime.CompilerServices.ExtensionAttribute";

    /// <summary>What C# does with a member in its own class, but could not with the stand-in.</summary>
    void Finish(TypeDef host, Item item, IMemberDef made, Graft graft, Dictionary<int, IMemberDef> marked, int number)
    {
        if (Shells.FinalName(item) is { } name && made is MethodDef o) { o.Name = name; o.IsSpecialName = true; }
        if (made is MethodDef x && item.Syntax is MethodDeclarationSyntax { ParameterList.Parameters: [{ } first, ..] } && first.Modifiers.Any(SyntaxKind.ThisKeyword))
        {
            var mark = references!.Find(Extension) ?? throw new CompileException("The file's version of .NET has no extension methods.");
            CustomAttribute Make() => new(new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), mark));
            x.CustomAttributes.Add(Make());
            foreach (var owner in new IHasCustomAttribute?[] { host, module.Assembly })
                if (owner is not null) graft.Mark(owner, Make, Extension);
        }
        var specifier = item.Syntax switch { MethodDeclarationSyntax m => m.ExplicitInterfaceSpecifier, BasePropertyDeclarationSyntax p => p.ExplicitInterfaceSpecifier, _ => null };
        if (specifier is null)
        {
            if (!host.IsInterface)
                foreach (var m in MethodsOf(made).Where(m => made is not TypeDef && m.IsPublic))
                    foreach (var (at, b) in Promises(host).SelectMany(i => Same(i.Type, m, i.Arguments) is { } b ? [(i.At, b)] : Array.Empty<(ITypeDefOrRef, MethodDef)>()).ToList())
                    {
                        if (m.IsStatic) m.Overrides.Add(new MethodOverride(m, TypeText.Mention(this, at, b)));
                        else if (!m.IsVirtual) m.IsVirtual = m.IsFinal = m.IsNewSlot = true;
                    }
            return;
        }
        // void IShape.Draw(): the interface comes from a field next to it
        var field = graft.Patch.Fields.Single(f => f.Name == Shells.InterfaceOf(number));
        var scope = graft.Import(field.FieldType).ToTypeDefOrRef();
        var of = scope.ResolveTypeDef() ?? throw new CompileException($"{Shells.Where(specifier)}Can't find {specifier.Name}.");
        if (!of.IsInterface || !Promises(host).Any(i => i.Type == of)) throw new CompileException($"{Shells.Where(specifier)}{host.Name} doesn't implement {specifier.Name}. Add it to its first line, or in Properties.");
        var arguments = (scope.ToTypeSig() as GenericInstSig)?.GenericArguments ?? [];
        var prefix = new TypeText(this, host).Write(scope.ToTypeSig()) + ".";
        var plain = Written.Name(item);
        if (made is not MethodDef) made.Name = prefix + plain;
        foreach (var m in MethodsOf(made))
        {
            var simple = m.Name.String.Replace(Shells.Hidden(number), plain);
            m.Name = simple;
            var target = Same(of, m, arguments) ?? throw new CompileException($"{Shells.Where(specifier)}{specifier.Name} has no {plain} like this.");
            m.Name = prefix + simple;
            m.Access = MethodAttributes.Private;
            if (!m.IsStatic) { m.IsVirtual = m.IsFinal = true; m.IsNewSlot = !host.IsInterface; }
            m.Overrides.Add(new MethodOverride(m, TypeText.Mention(this, scope, target)));
        }
    }

    /// <summary>The interfaces of a type, with their arguments.</summary>
    static IEnumerable<(ITypeDefOrRef At, TypeDef Type, IList<TypeSig> Arguments)> Promises(TypeDef host) => host.Interfaces.Select(i => i.Interface)
        .SelectMany(i => i.ResolveTypeDef() is { } t ? [(i, t, (i.ToTypeSig() as GenericInstSig)?.GenericArguments ?? [])] : Array.Empty<(ITypeDefOrRef, TypeDef, IList<TypeSig>)>());

    static void Refuse(TypeDef host, IMemberDef m)
    {
        bool taken = m switch
        {
            MethodDef d => host.Methods.Any(o => o.Name == d.Name && new SigComparer(SigComparerOptions.DontCompareTypeScope).Equals(o.MethodSig, d.MethodSig)),
            FieldDef d => host.Fields.Any(o => o.Name == d.Name),
            PropertyDef d => d.PropertySig.Params.Count == 0 && host.Properties.Any(o => o.Name == d.Name),
            EventDef d => host.Events.Any(o => o.Name == d.Name),
            TypeDef d => host.NestedTypes.Any(o => o.Name == d.Name),
            _ => false,
        };
        if (taken) throw new CompileException($"{host.Name} already has {(m.Name == ".ctor" ? "this constructor" : m.Name)}.");
    }

    // ---------- code ----------

    /// <param name="all">The type is new, so all of its code is.</param>
    void FillIn(Plan plan, TypeDef host, BaseTypeDeclarationSyntax text, bool all)
    {
        if (host.IsEnum) return;
        var items = Written.Items(text).ToList();
        bool Again(SyntaxNode? code) => all || plan.All || Written.IsUsed(code, plan.Names);
        foreach (var isStatic in new[] { false, true })
            if (items.Any(i => Written.IsStatic(i) == isStatic && Written.Start(i) is { } start && Again(start))) plan.Starts.Add((host, isStatic));

        bool starts = plan.Starts.Contains((host, false));
        var constructors = items.Where(i => i.Syntax is ConstructorDeclarationSyntax && !Written.IsStatic(i)).ToList();
        foreach (var item in constructors)
        {
            var c = (ConstructorDeclarationSyntax)item.Syntax;
            var target = (MethodDef)plan.Now[item];
            bool chained = c.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) == true;
            if (all || plan.Added.Any(a => a.Item == item) || plan.Changed.Any(a => a.Item == item) || plan.Code.Contains((item, "chain")) || starts && !chained || Again(c.Initializer)) Construct(target, items, c);
            else if (plan.Code.Contains((item, "")) || Again(c.Body ?? (SyntaxNode?)c.ExpressionBody))
                if (plan.Whole.Contains(target)) Construct(target, items, c);
                else if (Written.Bodies(item).Single().Code is { } code) ReplaceBody(target, Written.Statements(code, false), false, !host.IsValueType || chained);
        }
        // Without one in the text, there is still the one that C# adds
        if (constructors.Count == 0 && starts && !host.IsValueType && !host.IsInterface && host.FindDefaultConstructor() is { } implied) Construct(implied, items, null);

        var own = items.FirstOrDefault(i => i.Syntax is ConstructorDeclarationSyntax && Written.IsStatic(i));
        if (plan.Starts.Contains((host, true)) || own.Syntax is not null && Again(own.Syntax)) ConstructStatic(host, items, own.Syntax as ConstructorDeclarationSyntax);

        foreach (var item in items)
        {
            if (item.Syntax is BaseTypeDeclarationSyntax nested)
            {
                // Those that were there before have their own turn
                if (!Shells.IsWhole(nested) && plan.Types.All(t => t.Text != nested) && plan.Now.GetValueOrDefault(item) is TypeDef inner) FillIn(plan, inner, nested, true);
                continue;
            }
            if (item.Syntax is ConstructorDeclarationSyntax or DestructorDeclarationSyntax) continue;
            foreach (var (accessor, code) in Written.Bodies(item))
            {
                if (code is null || !plan.Code.Contains((item, accessor)) && !Again(code)) continue;
                var target = plan.Now[item] switch
                {
                    MethodDef m => m,
                    PropertyDef p => accessor == "get" ? p.GetMethod : p.SetMethod,
                    EventDef e => accessor == "add" ? e.AddMethod : e.RemoveMethod,
                    _ => null,
                } ?? throw new CompileException($"{Shells.Where(code)}Can't find the method for this.");
                bool async = Written.IsAsync(item);
                var type = target.MethodSig.RetType.RemovePinnedAndModifiers();
                bool returns = type.ElementType != ElementType.Void && !(async && type is not GenericInstSig);
                ReplaceBody(target, Written.Statements(code, returns), async, false);
            }
        }
    }

    /// <summary>Writes a constructor from all its parts: starting values of fields, the call of another constructor, its body.</summary>
    void Construct(MethodDef target, List<Item> items, ConstructorDeclarationSyntax? text)
    {
        var host = target.DeclaringType;
        bool chained = text?.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) == true;
        var parts = new List<CilBody>();
        var starts = chained ? "" : Starts(items, false);
        if (host.IsValueType)
        {
            if (chained) starts = $"this = new {new Printer([.. host.GenericParameters.Select(g => "@" + g.Name)], []).Name(host, [.. host.GenericParameters.Select(g => "@" + g.Name.String)])}({Arguments(text!)});\n";
            // C# clears fields that a constructor doesn't set
            else if (!host.Fields.Where(f => !f.IsStatic).All(f => Sets(text?.Body, f.Name) || items.Any(i => Written.Start(i) is not null && Written.Name(i) == Plain(f.Name)))) starts = "this = default;\n" + starts;
        }
        if (starts != "") Piece(starts, !chained);
        if (!host.IsValueType)
        {
            var copy = OpenCopy(host, target, marker: false);
            var source = PatchSource.WriteBaseCall((MethodDef)copy.ResolveToken(target.MDToken.Raw), chained, text?.Initializer is null ? "" : Arguments(text), Usings(host));
            var errors = Compile(copy, source, null, target, out var bytes);
            if (errors.Count > 0) throw new CompileException(errors);
            Take(new Graft(this, copy, ModuleDefMD.Load(bytes), target, ".ctor", UniqueSuffix(host), references!, false));
        }
        if ((text?.Body ?? (SyntaxNode?)text?.ExpressionBody) is { } code) Piece(Written.Statements(code, false), false);
        Soon("Constructor", SetBody(target, Join(target, parts), []));

        static string Plain(string name) => name.StartsWith('<') && name.IndexOf('>') is > 0 and var end ? name[1..end] : name;
        static bool Sets(BlockSyntax? body, string field) => body is not null && body.Statements.OfType<ExpressionStatementSyntax>().Any(s => s.Expression is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a
            && a.Left.ToString() is var left && (left == Plain(field) || left == "this." + Plain(field) || left == "@" + field));

        string Arguments(ConstructorDeclarationSyntax c)
        {
            var list = c.Initializer!.ArgumentList;
            return list.Arguments.Count == 0 ? "" : Written.At(list.Arguments[0]) + list.Arguments.ToFullString() + "\n#line default\n";
        }
        void Piece(string body, bool alone)
        {
            var (graft, made, _) = CompileBody(target, body, false, alone);
            Keep(graft);
            parts.Add(made);
        }
        void Take(Graft graft) { parts.Add(graft.Body().Body); Keep(graft); }
        void Keep(Graft graft)
        {
            this.made.UnionWith(graft.Created.OfType<IMemberDef>());
            Soon("Constructor", graft.Steps);
        }
    }

    /// <summary>Assignments for the values that fields and properties start with.</summary>
    static string Starts(List<Item> items, bool isStatic) => string.Concat(items.Where(i => Written.IsStatic(i) == isStatic).Select(i =>
    {
        if (Written.Start(i) is not { } value) return "";
        var name = i.Syntax is PropertyDeclarationSyntax ? $"_{Written.Name(i)}_k__BackingField" : "@" + Written.Name(i);
        // int[] x = { 1 } can leave out the type, an assignment can't
        var type = value is InitializerExpressionSyntax ? $"new {((BaseFieldDeclarationSyntax)i.Syntax).Declaration.Type} " : "";
        var before = $"{(isStatic ? "" : "this.")}{name} = {type}";
        return $"{Written.At(value, before.Length)}{before}{value};\n#line default\n";
    }));

    void ConstructStatic(TypeDef host, List<Item> items, ConstructorDeclarationSyntax? text)
    {
        var target = host.FindStaticConstructor();
        var body = Starts(items, true);
        if (body == "" && text is null)
        {
            if (target is not null) Change("Static constructor", Remove(host.Methods, target));
            return;
        }
        if (target is null)
        {
            target = new MethodDefUser(".cctor", MethodSig.CreateStatic(module.CorLibTypes.Void), MethodImplAttributes.IL,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName) { Body = new CilBody() };
            target.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            module.UpdateRowId(target);
            made.Add(target);
            Change("Static constructor", Add(host.Methods, target), Set(() => host.IsBeforeFieldInit, b => host.IsBeforeFieldInit = b, text is null));
        }
        // A block of its own, so names in it can't clash with ours
        if ((text?.Body ?? (SyntaxNode?)text?.ExpressionBody) is { } code) body += "{" + Written.Statements(code, false) + "}";
        ReplaceBody(target, body, false, false);
    }

    /// <summary>One body after another. Each but the last ends by going on with the next.</summary>
    static CilBody Join(MethodDef target, List<CilBody> parts)
    {
        var all = new CilBody { InitLocals = parts.Any(p => p.InitLocals) };
        foreach (var part in parts)
        {
            part.SimplifyMacros(target.Parameters);
            if (part != parts[^1])
            {
                var end = part.Instructions[^1];
                bool simple = part.Instructions.Count(i => i.OpCode.Code == Code.Ret) == 1 && end.OpCode.Code == Code.Ret;
                foreach (var ret in part.Instructions.Where(i => i.OpCode.Code == Code.Ret && i != end)) { ret.OpCode = OpCodes.Br; ret.Operand = end; }
                if (end.OpCode.Code == Code.Ret) end.OpCode = OpCodes.Nop;
                bool aimed = part.Instructions.Any(i => i.Operand == end || i.Operand is IList<Instruction> many && many.Contains(end))
                    || part.ExceptionHandlers.Any(h => h.TryEnd == end || h.HandlerEnd == end);
                if (simple && !aimed) part.Instructions.Remove(end);
            }
            Graft.Append(part, part.Instructions, all, t => t, o => o);
        }
        if (all.Instructions.Count == 0 || all.Instructions[^1].OpCode.Code == Code.Nop || parts.Count == 0 || !EndsWell(all)) all.Instructions.Add(OpCodes.Ret.ToInstruction());
        all.OptimizeMacros();
        return all;

        static bool EndsWell(CilBody body) => body.Instructions[^1].OpCode.FlowControl is FlowControl.Return or FlowControl.Throw or FlowControl.Branch;
    }
}
