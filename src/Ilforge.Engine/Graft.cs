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
        readonly Dictionary<EventDef, EventDef> events = [];
        readonly List<IMDTokenProvider> created = [];

        /// <param name="name">What the method is called in the patch class.</param>
        public Graft(Module home, ModuleDefMD copy, ModuleDefMD compiled, MethodDef target, string name, string suffix, FrameworkReferences references, bool usesBase)
            : this(home, copy, compiled, target.DeclaringType, suffix, references, usesBase)
        {
            this.target = target;
            source = patch!.Methods.Single(m => m.Name == name);
            methods[source] = target;
            if (host!.IsValueType && !target.IsStatic) FinishStruct(compiled);
        }

        /// <summary>What C# has no words for in a static method that stands for one of a struct.</summary>
        void FinishStruct(ModuleDefMD compiled)
        {
            // async methods and iterators keep a copy of the struct, and a real method only has its address
            if (source!.Parameters[0].Type is not ByRefSig and var self)
                for (int i = source.Body.Instructions.Count - 1; i >= 0; i--)
                    if (source.Body.Instructions[i].IsLdarg() && source.Body.Instructions[i].GetParameterIndex() == 0)
                        source.Body.Instructions.Insert(i + 1, OpCodes.Ldobj.ToInstruction(self.ToTypeDefOrRef()));

            var types = compiled.CorLibTypes;
            foreach (var ins in patch!.NestedTypes.SelectMany(t => t.GetTypes().Prepend(t)).Prepend(patch).SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions))
            {
                if (ins.Operand is not IMethod m || !m.Name.StartsWith(PatchSource.BaseName) || m.DeclaringType.ScopeType != patch) continue;
                var name = m.Name.String[PatchSource.BaseName.Length..];
                var parent = types.GetTypeRef("System", name is "GetType" or "MemberwiseClone" ? "Object" : "ValueType");
                ins.Operand = new MemberRefUser(compiled, name, MethodSig.CreateInstance(m.MethodSig.RetType, [.. m.MethodSig.Params.Skip(1)]), parent);
            }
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
            nullable = NullableIn(module);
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

        /// <summary>What the patch type declares, by its number.</summary>
        public Dictionary<int, IMemberDef> Marked()
        {
            var found = new Dictionary<int, IMemberDef>();
            void Look(TypeDef t)
            {
                foreach (var m in t.Methods.Concat<IMemberDef>(t.Fields).Concat(t.Properties).Concat(t.Events).Concat(t.NestedTypes))
                    if (((IHasCustomAttribute)m).CustomAttributes.FirstOrDefault(IsMark) is { } mark) found[(int)mark.ConstructorArguments[0].Value] = m;
                foreach (var n in t.NestedTypes) Look(n);
            }
            Look(patch!);
            return found;
        }

        static bool IsMark(CustomAttribute a) => a.AttributeType.Name == MarkName;

        /// <summary>The copy of something the compiler made. It goes to the type that the patch class stands for.</summary>
        public IMemberDef Copy(IMemberDef compiled)
        {
            switch (compiled)
            {
                case TypeDef t: CopyWhole(t); return types[t];
                case MethodDef m: return CopyMethod(m);
                case FieldDef f: return CopyField(f);
                case PropertyDef p:
                    if (properties.TryGetValue(p, out var had)) return had;
                    var property = MakeProperty(p);
                    if (p.DeclaringType == patch) commit.Add(Add(host!.Properties, property));
                    return property;
                case EventDef e:
                    if (events.TryGetValue(e, out var there)) return there;
                    var made = MakeEvent(e);
                    if (e.DeclaringType == patch) commit.Add(Add(host!.Events, made));
                    return made;
                default: throw new ArgumentException(compiled.Name);
            }
        }

        /// <summary>The same, but not made part of the type, to take over parts of it.</summary>
        public MethodDef Draft(MethodDef m) => MakeMethod(m);
        public FieldDef Draft(FieldDef f) => MakeField(f);

        /// <summary>Code that uses the one means the other.</summary>
        public void Means(FieldDef compiled, FieldDef real) => fields[compiled] = real;

        public TypeSig Import(TypeSig sig) => importer.Import(sig);
        public TypeDef Patch => patch!;
        public void Attributes(IEnumerable<CustomAttribute> from, TypeDef to)
        {
            foreach (var a in from.ToList()) commit.Add(Add(to.CustomAttributes, CopyAttribute(a)));
        }

        public List<CustomAttribute> Attributes(IHasCustomAttribute from)
        {
            var list = from.CustomAttributes.Where(a => !IsEmbedded(a)).Select(CopyAttribute).ToList();
            Finish();
            return list;
        }

        public void Finish()
        {
            while (pending.TryDequeue(out var work)) work();
            foreach (var item in created) module.UpdateRowId(item);
        }

        /// <summary>Marks something of the module, unless it already is.</summary>
        public void Mark(IHasCustomAttribute owner, Func<CustomAttribute> mark, string name)
        {
            if (!owner.CustomAttributes.IsDefined(name) && marks.Add((owner, name))) commit.Add(Add(owner.CustomAttributes, mark()));
        }
        readonly HashSet<(IHasCustomAttribute, string)> marks = [];

        /// <summary>What has to be done for the copies to be part of the module.</summary>
        public IEnumerable<Step> Steps => commit;
        public IReadOnlyList<IMDTokenProvider> Created => created;

        /// <summary>The compiled code, and the attributes that say how it was made.</summary>
        public (CilBody Body, List<CustomAttribute> Machine) Body()
        {
            var body = CopyBody(source!, target!);
            var machine = source!.CustomAttributes.Where(IsStateMachine).Select(CopyAttribute).ToList();
            Finish();
            return (body, machine);
        }

        public static bool IsStateMachine(CustomAttribute a) =>
            a.TypeFullName.StartsWith("System.Runtime.CompilerServices.") && a.TypeFullName.EndsWith("StateMachineAttribute");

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
            properties[p] = made;
            pending.Enqueue(() => CopyAttributes(p, made));
            return made;
        }

        EventDef MakeEvent(EventDef e)
        {
            var made = new EventDefUser(e.Name, importer.Import(e.EventType), e.Attributes);
            if (e.AddMethod is { } a) made.AddMethod = CopyMethod(a);
            if (e.RemoveMethod is { } r) made.RemoveMethod = CopyMethod(r);
            created.Add(made);
            events[e] = made;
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
                if (m.DeclaringType == patch && m.IsInstanceConstructor) // calls the stand-in's own constructor. The real code comes later
                {
                    copy.Body = new CilBody();
                    copy.Body.Instructions.Add(OpCodes.Ldnull.ToInstruction());
                    copy.Body.Instructions.Add(OpCodes.Throw.ToInstruction());
                }
                else if (m.Body is not null) copy.Body = CopyBody(m, copy);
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
            foreach (var a in from.CustomAttributes.Where(a => !IsEmbedded(a) && !IsMark(a) && (nullable is null || !IsNullable(a)))) to.CustomAttributes.Add(CopyAttribute(a));
            foreach (var a in Nullable(from)) to.CustomAttributes.Add(a);
        }

        // ---------- string or string? ----------
        // Whether a reference can be null is in attributes. Most members have none and mean what their type says for all of
        // them, so a member that moves to another type has to say what its first one did.

        const string NullableName = "System.Runtime.CompilerServices.Nullable";
        readonly ITypeDefOrRef? nullable;

        public static bool IsNullable(CustomAttribute a) => a.TypeFullName is NullableName + "Attribute" or NullableName + "ContextAttribute";

        /// <summary>The file's own attribute, if it says such things at all.</summary>
        public static ITypeDefOrRef? NullableIn(ModuleDef module) => module.GetTypes().SelectMany(t => t.CustomAttributes.Concat(t.Methods.SelectMany(m => m.CustomAttributes)))
            .FirstOrDefault(a => a.TypeFullName == NullableName + "ContextAttribute")?.AttributeType;

        public List<CustomAttribute> Nullable(IHasCustomAttribute from)
        {
            if (nullable is null) return [];
            var made = from.CustomAttributes.Where(IsNullable).Select(a => Make(a.TypeFullName, a.ConstructorArguments[0].Value is IList<CAArgument> list
                ? new CAArgument(new SZArraySig(module.CorLibTypes.Byte), list.Select(x => new CAArgument(module.CorLibTypes.Byte, x.Value)).ToList())
                : new CAArgument(module.CorLibTypes.Byte, a.ConstructorArguments[0].Value))).ToList();
            if (from is not IMemberDef { DeclaringType: var owner } member || owner != patch || made.Any(a => from is not MethodDef and not TypeDef || a.TypeFullName.EndsWith("ContextAttribute"))) return made;
            var (theirs, ours) = (Context(patch!), Context(host!));
            var type = member switch { FieldDef f => f.FieldType, PropertyDef p => p.PropertySig.RetType, EventDef e => e.EventType.ToTypeSig(), _ => null };
            if (theirs != ours && !(type is { IsValueType: true } and not GenericInstSig))
                made.Add(Make(NullableName + (type is null ? "ContextAttribute" : "Attribute"), new CAArgument(module.CorLibTypes.Byte, theirs)));
            return made;

            static byte Context(TypeDef? t)
            {
                for (; t is not null; t = t.DeclaringType)
                    if (t.CustomAttributes.Find(NullableName + "ContextAttribute") is { } a) return (byte)a.ConstructorArguments[0].Value;
                return 0;
            }
            CustomAttribute Make(string name, CAArgument argument)
            {
                var signature = MethodSig.CreateInstance(module.CorLibTypes.Void, argument.Type);
                var simple = name[(name.LastIndexOf('.') + 1)..];
                ICustomAttributeType constructor = nullable is TypeDef d && module.Find(name, false) is { } own
                    ? own.FindMethod(".ctor", signature) ?? throw new CompileException($"Can't find {name} in the module.")
                    : new MemberRefUser(module, ".ctor", signature, new TypeRefUser(module, "System.Runtime.CompilerServices", simple, ((TypeRef)nullable).ResolutionScope));
                return new CustomAttribute(constructor, [argument]);
            }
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
            foreach (var ins in from.Body.Instructions) SetReadOnly(ins, from.Module);
            var body = new CilBody { InitLocals = from.Body.InitLocals };
            Append(from.Body, from.Body.Instructions, body, sig => importer.Import(sig), operand => operand switch
            {
                Parameter p => to.Parameters[p.Index],
                MethodSig s => importer.Import(s),
                ITypeDefOrRef t => importer.Import(t),
                MemberRef { IsFieldRef: true } f => ImportField(f),
                IMethod m => ImportMethod(m),
                IField f => ImportField(f),
                _ => operand,
            });
            if (usesBase) foreach (var ins in body.Instructions) AimAtBase(ins);
            body.OptimizeMacros();
            return body;
        }

        /// <summary>Constructors set properties that have no `set`, or only an `init`. See OpenCopy for the names.</summary>
        void SetReadOnly(Instruction ins, ModuleDef compiled)
        {
            if (ins.Operand is not MemberRef { IsMethodRef: true } r) return;
            if (r.Name.StartsWith(SetName))
            {
                ins.OpCode = r.HasThis ? OpCodes.Stfld : OpCodes.Stsfld;
                ins.Operand = new MemberRefUser(compiled, PatchSource.SpellBackingFields($"<{r.Name.String[SetName.Length..]}>k__BackingField"), new FieldSig(r.MethodSig.Params[0]), r.Class);
            }
            else if (r.Name.StartsWith(InitName))
            {
                var mark = ((CModReqdSig)host!.FindMethod("set_" + r.Name.String[InitName.Length..]).MethodSig.RetType).Modifier;
                if (mark is TypeDef) mark = new TypeRefUser(compiled, mark.Namespace, mark.Name, new AssemblyRefUser(copy.Assembly));
                var signature = r.MethodSig.Clone();
                signature.RetType = new CModReqdSig(mark, signature.RetType);
                ins.Operand = new MemberRefUser(compiled, "set_" + r.Name.String[InitName.Length..], signature, r.Class);
            }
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
            if (own is null || own.IsStatic || own.IsConstructor || own.DeclaringType != host) return;
            var found = TypeText.InBase(home, own, out bool complete);
            if (found is null && complete) throw new CompileException($"No base class of {host!.Name} has {own.Name}.");
            var aimed = found ?? new MemberRefUser(module, own.Name, own.MethodSig, host!.BaseType);
            ins.Operand = m is MethodSpec s ? new MethodSpecUser(aimed, s.GenericInstMethodSig) : aimed;
        }

        /// <summary>
        /// C# shows field initializers and `: base(...)` outside a constructor's body, but in IL they come
        /// first. Keep everything up to that call and continue with the new body.
        /// </summary>
        public CilBody KeepBaseCall(CilBody replacement)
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
