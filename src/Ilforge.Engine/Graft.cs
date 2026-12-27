using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>
    /// Moves a compiled method into the real module. Types the compiler generated for lambdas, async and
    /// so on are copied when something refers to them. The module only changes at the end of Apply, so a
    /// failure leaves it as it was.
    /// </summary>
    sealed class Graft : ImportMapper
    {
        readonly Module home;
        readonly ModuleDefMD module, copy;
        readonly MethodDef? target, source;
        readonly bool chained;
        readonly TypeDef? host, patch;
        readonly FrameworkReferences references;
        readonly bool usesBase;
        readonly string suffix;
        readonly Importer importer;

        readonly Dictionary<TypeDef, TypeDef> types = [];
        readonly Dictionary<MethodDef, MethodDef> methods = [];
        readonly Dictionary<FieldDef, FieldDef> fields = [];
        readonly Queue<Action> pending = new();  // bodies and attributes, once all the shells exist
        readonly List<Step> commit = [];
        readonly Dictionary<PropertyDef, PropertyDef> properties = [];
        readonly List<IMDTokenProvider> created = [];

        public Graft(Module home, ModuleDefMD copy, ModuleDefMD compiled, MethodDef target, string name,
            FrameworkReferences references, bool usesBase, bool chained) : this(home, copy, compiled, target.DeclaringType, name[name.LastIndexOf("__p", StringComparison.Ordinal)..], references, usesBase)
        {
            (this.target, this.chained) = (target, chained);
            source = patch!.Methods.Single(m => m.Name == name);
            methods[source] = target;
        }

        /// <param name="host">The type that the patch class stands for, if there is one.</param>
        /// <param name="suffix">Makes the names of generated types differ from those already there.</param>
        public Graft(Module home, ModuleDefMD copy, ModuleDefMD compiled, TypeDef? host, string suffix, FrameworkReferences references, bool usesBase)
        {
            (this.home, module, this.copy, this.host, this.suffix, this.references, this.usesBase) = (home, home.module, copy, host, suffix, references, usesBase);
            importer = new Importer(module, 0, default, this);
            if (host is null) return;
            patch = compiled.Types.Single(t => t.Name.String.Split('`')[0] == PatchClass);
            types[patch] = host;
        }

        /// <summary>Whole types, with everything in them.</summary>
        public void AddTypes(IEnumerable<TypeDef> wanted)
        {
            foreach (var t in wanted) CopyWhole(t);
            Finish();
        }

        void CopyWhole(TypeDef t)
        {
            CopyType(t);
            foreach (var n in t.NestedTypes.Where(n => !n.Name.StartsWith("<"))) CopyWhole(n);
        }

        /// <summary>Everything the patch class declares goes to the type it stands for.</summary>
        public void AddMembers()
        {
            foreach (var t in patch!.NestedTypes.Where(t => !t.Name.StartsWith("<"))) CopyWhole(t);
            foreach (var f in patch.Fields) CopyField(f);
            foreach (var m in patch.Methods.Where(m => !(m.IsInstanceConstructor && IsMarker(m.MethodSig)))) CopyMethod(m);
            foreach (var p in patch.Properties) { var made = MakeProperty(p); commit.Add(Add(host!.Properties, made)); }
            foreach (var e in patch.Events) { var made = MakeEvent(e); commit.Add(Add(host!.Events, made)); }
            Finish();
        }

        public List<CustomAttribute> Attributes(IHasCustomAttribute from)
        {
            var list = from.CustomAttributes.Where(a => !IsEmbedded(a)).Select(CopyAttribute).ToList();
            Finish();
            return list;
        }

        void Finish()
        {
            while (pending.TryDequeue(out var work)) work();
            foreach (var item in created) module.UpdateRowId(item);
        }

        /// <summary>What has to be done for the copies to be part of the module.</summary>
        public IEnumerable<Step> Steps => commit;
        public IReadOnlyList<IMDTokenProvider> Created => created;

        public void ReplaceBody()
        {
            var body = CopyBody(source!, target!);
            if (target!.IsInstanceConstructor && (!target.DeclaringType.IsValueType || chained)) body = KeepBaseCall(body);
            var stateMachine = source!.CustomAttributes.Where(IsStateMachine).Select(CopyAttribute).ToList();
            Finish();
            commit.Add(Fill(target.CustomAttributes, [.. target.CustomAttributes.Where(a => !IsStateMachine(a)), .. stateMachine]));
            commit.Add(Set(() => target.Body, b => target.Body = b, body));

            static bool IsStateMachine(CustomAttribute a) =>
                a.TypeFullName.StartsWith("System.Runtime.CompilerServices.") && a.TypeFullName.EndsWith("StateMachineAttribute");
        }

        // ---------- what things are called in the real module ----------

        public override ITypeDefOrRef? Map(ITypeDefOrRef source) => source switch
        {
            TypeDef t => CopyType(t),
            TypeRef t => MapRef(t),
            _ => null, // the importer takes TypeSpecs apart and asks about each piece
        };
        public override IField Map(FieldDef source) => CopyField(source);
        public override IMethod Map(MethodDef source) => CopyMethod(source);

        ITypeDefOrRef MapRef(TypeRef r)
        {
            if (r.DefinitionAssembly?.Name == copy.Assembly?.Name)
                return home.Resolve(InCopy(r).MDToken.Raw) as TypeDef
                    ?? throw new CompileException($"Can't find {r.FullName} in the module.");
            if (r.DeclaringType is TypeRef outer)
                return new TypeRefUser(module, r.Namespace, r.Name, (IResolutionScope)MapRef(outer));
            return new TypeRefUser(module, r.Namespace, r.Name, references.ScopeFor(r.FullName, r.DefinitionAssembly!));
        }

        TypeDef InCopy(TypeRef r) =>
            (r.DeclaringType is TypeRef outer
                ? InCopy(outer).NestedTypes.FirstOrDefault(t => t.Name == r.Name)
                : copy.Types.FirstOrDefault(t => t.Name == r.Name && t.Namespace == r.Namespace))
            ?? throw new CompileException($"Can't find {r.FullName} in the module.");

        IMethod ImportMethod(IMethod m)
        {
            if (m is MethodSpec spec)
                return new MethodSpecUser((IMethodDefOrRef)ImportMethod(spec.Method), (GenericInstMethodSig)importer.Import(spec.GenericInstMethodSig));
            return m is MethodDef def ? CopyMethod(def) : (IMethod)ImportMember((MemberRef)m);
        }

        IField ImportField(IField f) => f is FieldDef def ? CopyField(def) : (IField)ImportMember((MemberRef)f);

        /// <summary>A MemberRef, or the definition itself when it is a plain member of this module.</summary>
        object ImportMember(MemberRef r)
        {
            if (r.IsFieldRef && r.DeclaringType?.DefinitionAssembly?.Name == copy.Assembly?.Name
                || r.IsFieldRef && r.Class is TypeSpec { ScopeType: TypeDef })
                r.Name = PatchSource.UnspellBackingField(r.Name);
            // In a generic class, even our own members are reached through a MemberRef
            if (r.Class is TypeSpec { ScopeType: TypeDef generated })
            {
                if (r.IsFieldRef) { if (generated.FindField(r.Name, r.FieldSig) is { } f) CopyField(f); }
                else if (generated.FindMethod(r.Name, r.MethodSig) is { } m) CopyMethod(m);
            }
            var result = importer.Import(r);
            if (result.Class is not TypeDef owner) return result;
            const SigComparerOptions names = SigComparerOptions.DontCompareTypeScope;
            object? found = result.IsFieldRef
                ? owner.FindField(result.Name, result.FieldSig, names)
                : owner.FindMethod(result.Name, result.MethodSig, names);
            if (found is null && result.IsMethodRef && result.MethodSig.IsVarArg) return result;
            return found ?? throw new CompileException($"Can't find {result.FullName} in the module.");
        }

        // ---------- copying what the compiler generated ----------

        TypeDef CopyType(TypeDef t)
        {
            if (types.TryGetValue(t, out var made)) return made;
            var parent = t.DeclaringType is null ? null : CopyType(t.DeclaringType);
            var parts = t.Name.String.Split('`');
            // <>c exists once per class already, so what the compiler made up gets a new name
            var name = t.Name.StartsWith("<") && (parent is null || parent == host) ? parts[0] + suffix + (parts.Length > 1 ? "`" + parts[1] : "") : t.Name.String;
            var copy = new TypeDefUser(t.Namespace, name) { Attributes = t.Attributes };
            types[t] = copy;
            created.Add(copy);
            if (t.ClassLayout is { } layout) copy.ClassLayout = new ClassLayoutUser(layout.PackingSize, layout.ClassSize);
            CopyGenerics(t.GenericParameters, copy.GenericParameters);
            copy.BaseType = t.BaseType is null ? null : importer.Import(t.BaseType);
            foreach (var i in t.Interfaces) copy.Interfaces.Add(new InterfaceImplUser(importer.Import(i.Interface)));
            foreach (var f in t.Fields) copy.Fields.Add(MakeField(f));
            foreach (var m in t.Methods) copy.Methods.Add(MakeMethod(m));
            foreach (var p in t.Properties) copy.Properties.Add(MakeProperty(p));
            foreach (var e in t.Events) copy.Events.Add(MakeEvent(e));
            pending.Enqueue(() => CopyAttributes(t, copy));
            commit.Add(Add(parent is null ? module.Types : parent.NestedTypes, copy));
            return copy;
        }

        PropertyDef MakeProperty(PropertyDef p)
        {
            var made = new PropertyDefUser(p.Name, (PropertySig)importer.Import(p.PropertySig), p.Attributes);
            foreach (var m in p.GetMethods) made.GetMethods.Add(CopyMethod(m));
            foreach (var m in p.SetMethods) made.SetMethods.Add(CopyMethod(m));
            created.Add(made);
            pending.Enqueue(() => CopyAttributes(p, made));
            return made;
        }

        EventDef MakeEvent(EventDef e)
        {
            var made = new EventDefUser(e.Name, importer.Import(e.EventType), e.Attributes);
            if (e.AddMethod is { } a) made.AddMethod = CopyMethod(a);
            if (e.RemoveMethod is { } r) made.RemoveMethod = CopyMethod(r);
            created.Add(made);
            pending.Enqueue(() => CopyAttributes(e, made));
            return made;
        }

        FieldDef CopyField(FieldDef f)
        {
            if (!fields.ContainsKey(f))
            {
                var owner = CopyType(f.DeclaringType); // copies the fields too, unless it is the patch class
                if (!fields.ContainsKey(f)) { var made = MakeField(f); commit.Add(Add(owner.Fields, made)); }
            }
            return fields[f];
        }

        MethodDef CopyMethod(MethodDef m)
        {
            if (!methods.ContainsKey(m))
            {
                var owner = CopyType(m.DeclaringType);
                if (!methods.ContainsKey(m)) { var made = MakeMethod(m); commit.Add(Add(owner.Methods, made)); }
            }
            return methods[m];
        }

        FieldDef MakeField(FieldDef f)
        {
            var copy = new FieldDefUser(f.Name, (FieldSig)importer.Import(f.FieldSig), f.Attributes);
            if (f.HasFieldRVA) copy.InitialValue = f.InitialValue;
            if (f.Constant is { } c) copy.Constant = new ConstantUser(c.Value, c.Type);
            copy.FieldOffset = f.FieldOffset;
            copy.MarshalType = f.MarshalType;
            fields[f] = copy;
            created.Add(copy);
            pending.Enqueue(() => CopyAttributes(f, copy));
            return copy;
        }

        MethodDef MakeMethod(MethodDef m)
        {
            var copy = new MethodDefUser(m.Name, null, m.ImplAttributes, m.Attributes);
            methods[m] = copy;
            created.Add(copy);
            CopyGenerics(m.GenericParameters, copy.GenericParameters);
            copy.MethodSig = (MethodSig)importer.Import(m.MethodSig);
            foreach (var p in m.ParamDefs)
            {
                var made = new ParamDefUser(p.Name, p.Sequence, p.Attributes) { MarshalType = p.MarshalType };
                if (p.Constant is { } c) made.Constant = new ConstantUser(c.Value, c.Type);
                copy.ParamDefs.Add(made);
                pending.Enqueue(() => CopyAttributes(p, made));
            }
            if (m.ImplMap is { } map) copy.ImplMap = new ImplMapUser(new ModuleRefUser(module, map.Module.Name), map.Name, map.Attributes);
            copy.Parameters.UpdateParameterTypes();
            pending.Enqueue(() =>
            {
                CopyAttributes(m, copy);
                foreach (var o in m.Overrides)
                    copy.Overrides.Add(new MethodOverride(copy, (IMethodDefOrRef)ImportMethod(o.MethodDeclaration)));
                if (m.Body is not null) copy.Body = CopyBody(m, copy);
            });
            return copy;
        }

        void CopyGenerics(IList<GenericParam> from, IList<GenericParam> to)
        {
            foreach (var g in from)
            {
                var copy = new GenericParamUser(g.Number, g.Flags, g.Name);
                to.Add(copy);
                pending.Enqueue(() =>
                {
                    foreach (var c in g.GenericParamConstraints)
                        copy.GenericParamConstraints.Add(new GenericParamConstraintUser(importer.Import(c.Constraint)));
                });
            }
        }

        void CopyAttributes(IHasCustomAttribute from, IHasCustomAttribute to)
        {
            // Attributes the compiler embeds itself carry hints for other compilers. Leave them out.
            foreach (var a in from.CustomAttributes.Where(a => !IsEmbedded(a))) to.CustomAttributes.Add(CopyAttribute(a));
        }

        static bool IsEmbedded(CustomAttribute a) => a.AttributeType is TypeDef t && t.CustomAttributes.IsDefined("Microsoft.CodeAnalysis.EmbeddedAttribute");

        CustomAttribute CopyAttribute(CustomAttribute a)
        {
            var constructor = (ICustomAttributeType)ImportMethod(a.Constructor);
            if (a.IsRawBlob) return new CustomAttribute(constructor, a.RawData);
            return new CustomAttribute(constructor, a.ConstructorArguments.Select(Argument),
                a.NamedArguments.Select(n => new CANamedArgument(n.IsField, importer.Import(n.Type), n.Name, Argument(n.Argument))));

            CAArgument Argument(CAArgument x) => new(importer.Import(x.Type), x.Value switch
            {
                TypeSig t => importer.Import(t),
                CAArgument boxed => Argument(boxed),
                IList<CAArgument> list => list.Select(Argument).ToList(),
                var value => value,
            });
        }

        // ---------- bodies ----------

        CilBody CopyBody(MethodDef from, MethodDef to)
        {
            from.Body.SimplifyMacros(from.Parameters); // ldloc.0 becomes ldloc V_0, so locals can move
            var body = new CilBody { InitLocals = from.Body.InitLocals };
            Append(from.Body, from.Body.Instructions, body, sig => importer.Import(sig), operand => operand switch
            {
                MemberRef { IsMethodRef: true } marker when IsMarker(marker.MethodSig) => PatchClass,
                Parameter p => to.Parameters[p.Index],
                MethodSig s => importer.Import(s),
                ITypeDefOrRef t => importer.Import(t),
                MemberRef { IsFieldRef: true } f => ImportField(f),
                IMethod m => ImportMethod(m),
                IField f => ImportField(f),
                _ => operand,
            });
            if (from.DeclaringType == patch && from.IsInstanceConstructor) CallRealBase(body);
            if (usesBase) foreach (var ins in body.Instructions) AimAtBase(ins);
            body.OptimizeMacros();
            return body;
        }

        static bool IsMarker(MethodSig sig) => sig.Params is [PtrSig { Next: PtrSig { Next: PtrSig { Next: PtrSig { Next: PtrSig } } } }];

        /// <summary>A new constructor without `: this(...)` was compiled to call the marker. It has to call the base class.</summary>
        void CallRealBase(CilBody body)
        {
            int at = body.Instructions.ToList().FindIndex(i => i.Operand is PatchClass);
            if (at < 0) return;
            body.Instructions[at].Operand = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), host!.BaseType);
            while (body.Instructions[at - 1].OpCode.Code != Code.Ldarg) body.Instructions.RemoveAt(--at); // the null
        }

        /// <summary>Appends instructions, their locals and exception handlers to <paramref name="to"/>.</summary>
        public static void Append(CilBody from, IList<Instruction> instructions, CilBody to, Func<TypeSig, TypeSig> type, Func<object, object?> import)
        {
            var locals = from.Variables.ToDictionary(l => l, l => to.Variables.Add(new Local(type(l.Type))));
            var map = instructions.ToDictionary(i => i, i => new Instruction(i.OpCode));
            foreach (var (old, made) in map)
            {
                made.Operand = old.Operand switch
                {
                    null => null,
                    Instruction t => map[t],
                    IList<Instruction> list => list.Select(t => t is null ? null! : map[t]).ToArray(),
                    Local l => locals[l],
                    var other => import(other),
                };
            }
            foreach (var i in instructions) to.Instructions.Add(map[i]);
            foreach (var h in from.ExceptionHandlers.Where(h => map.ContainsKey(h.TryStart)))
                to.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
                {
                    TryStart = map[h.TryStart], TryEnd = End(h.TryEnd),
                    HandlerStart = map[h.HandlerStart], HandlerEnd = End(h.HandlerEnd),
                    FilterStart = End(h.FilterStart),
                    CatchType = h.CatchType is null ? null : (ITypeDefOrRef?)import(h.CatchType),
                });
            Instruction? End(Instruction? i) => i is null ? null : map[i];
        }

        /// <summary>
        /// `base.X()` compiled in the derived class calls the real class's own X, which may be the very
        /// method being replaced. A non-virtual call to a virtual method only comes from `base`.
        /// </summary>
        void AimAtBase(Instruction ins)
        {
            if (ins.OpCode.Code != Code.Call || ins.Operand is not IMethod m) return;
            var called = m is MethodSpec spec ? spec.Method : (IMethodDefOrRef)m;
            var own = called as MethodDef ?? (called is MemberRef { IsMethodRef: true } r && r.DeclaringType?.ScopeType == host
                ? host!.FindMethod(r.Name, r.MethodSig) : null);
            if (own is not { IsVirtual: true } || own.DeclaringType != host) return;
            if (host!.BaseType is TypeSpec) throw new CompileException("base calls into a generic base class are not supported yet.");
            var aimed = new MemberRefUser(module, own.Name, own.MethodSig, host.BaseType);
            ins.Operand = m is MethodSpec s ? new MethodSpecUser(aimed, s.GenericInstMethodSig) : aimed;
        }

        /// <summary>
        /// C# shows field initializers and `: base(...)` outside a constructor's body, but in IL they come
        /// first. Keep everything up to that call and continue with the new body.
        /// </summary>
        CilBody KeepBaseCall(CilBody replacement)
        {
            var old = target!.Body;
            var comparer = new SigComparer();
            var call = old.Instructions.FirstOrDefault(i => i.OpCode.Code == Code.Call && i.Operand is IMethod { Name: var n } m
                && n == ".ctor" && (m.DeclaringType.ScopeType == host || comparer.Equals(m.DeclaringType, host!.BaseType)));
            if (call is null) throw new CompileException("Can't find where this constructor calls its base. Edit the IL instead.");

            old.SimplifyMacros(target.Parameters);
            var prefix = old.Instructions.Take(old.Instructions.IndexOf(call) + 1).ToList();
            var inside = prefix.ToHashSet();
            bool leaves = prefix.Any(i => i.Operand is Instruction t && !inside.Contains(t)
                || i.Operand is IList<Instruction> list && !list.All(inside.Contains))
                || old.ExceptionHandlers.Any(h => inside.Contains(h.TryStart));
            if (leaves) { old.OptimizeMacros(); throw new CompileException("The code before this constructor's base call is too complex to keep. Edit the IL instead."); }

            var body = new CilBody { InitLocals = old.InitLocals || replacement.InitLocals };
            Append(old, prefix, body, t => t, o => o);
            replacement.SimplifyMacros(target.Parameters);
            Append(replacement, replacement.Instructions, body, t => t, o => o);
            old.OptimizeMacros();
            body.OptimizeMacros();
            return body;
        }
    }
}
