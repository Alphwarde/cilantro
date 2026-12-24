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
        readonly ModuleDefMD module, copy;
        readonly MethodDef target, source;
        readonly TypeDef host, patch;
        readonly FrameworkReferences references;
        readonly bool usesBase;
        readonly string suffix;
        readonly Importer importer;

        readonly Dictionary<TypeDef, TypeDef> types = [];
        readonly Dictionary<MethodDef, MethodDef> methods = [];
        readonly Dictionary<FieldDef, FieldDef> fields = [];
        readonly Queue<Action> pending = new();  // bodies and attributes, once all the shells exist
        readonly List<Action> commit = [];
        readonly List<IMDTokenProvider> created = [];

        public Graft(ModuleDefMD module, ModuleDefMD copy, ModuleDefMD compiled, MethodDef target, string name,
            FrameworkReferences references, bool usesBase)
        {
            (this.module, this.copy, this.target, this.references, this.usesBase) = (module, copy, target, references, usesBase);
            host = target.DeclaringType;
            patch = compiled.Types.Single(t => t.Name.String.Split('`')[0] == PatchClass);
            source = patch.Methods.Single(m => m.Name == name);
            suffix = name[name.LastIndexOf("__p", StringComparison.Ordinal)..];
            importer = new Importer(module, 0, default, this);
            types[patch] = host;
            methods[source] = target;
        }

        public IReadOnlyList<IMDTokenProvider> Apply()
        {
            var body = CopyBody(source, target);
            if (target.IsInstanceConstructor) body = KeepBaseCall(body);
            var stateMachine = source.CustomAttributes.Where(IsStateMachine).Select(CopyAttribute).ToList();
            while (pending.TryDequeue(out var work)) work();

            foreach (var change in commit) change();
            foreach (var item in created) module.UpdateRowId(item);
            foreach (var old in target.CustomAttributes.Where(IsStateMachine).ToList()) target.CustomAttributes.Remove(old);
            foreach (var a in stateMachine) target.CustomAttributes.Add(a);
            target.Body = body;
            return created;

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
                return module.ResolveToken(InCopy(r).MDToken.Raw) as TypeDef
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
            // <>c exists once per class already, so new top-level and direct children get a new name
            var name = parent is null || parent == host ? parts[0] + suffix + (parts.Length > 1 ? "`" + parts[1] : "") : t.Name.String;
            var copy = new TypeDefUser(t.Namespace, name) { Attributes = t.Attributes };
            types[t] = copy;
            created.Add(copy);
            if (t.ClassLayout is { } layout) copy.ClassLayout = new ClassLayoutUser(layout.PackingSize, layout.ClassSize);
            CopyGenerics(t.GenericParameters, copy.GenericParameters);
            copy.BaseType = t.BaseType is null ? null : importer.Import(t.BaseType);
            foreach (var i in t.Interfaces) copy.Interfaces.Add(new InterfaceImplUser(importer.Import(i.Interface)));
            foreach (var f in t.Fields) copy.Fields.Add(MakeField(f));
            foreach (var m in t.Methods) copy.Methods.Add(MakeMethod(m));
            foreach (var p in t.Properties)
            {
                var made2 = new PropertyDefUser(p.Name, (PropertySig)importer.Import(p.PropertySig), p.Attributes);
                foreach (var m in p.GetMethods) made2.GetMethods.Add(methods[m]);
                foreach (var m in p.SetMethods) made2.SetMethods.Add(methods[m]);
                copy.Properties.Add(made2);
                created.Add(made2);
            }
            pending.Enqueue(() => CopyAttributes(t, copy));
            commit.Add(() => { if (parent is null) module.Types.Add(copy); else parent.NestedTypes.Add(copy); });
            return copy;
        }

        FieldDef CopyField(FieldDef f)
        {
            if (!fields.ContainsKey(f))
            {
                var owner = CopyType(f.DeclaringType); // copies the fields too, unless it is the patch class
                if (!fields.ContainsKey(f)) { var made = MakeField(f); commit.Add(() => owner.Fields.Add(made)); }
            }
            return fields[f];
        }

        MethodDef CopyMethod(MethodDef m)
        {
            if (!methods.ContainsKey(m))
            {
                var owner = CopyType(m.DeclaringType);
                if (!methods.ContainsKey(m)) { var made = MakeMethod(m); commit.Add(() => owner.Methods.Add(made)); }
            }
            return methods[m];
        }

        FieldDef MakeField(FieldDef f)
        {
            var copy = new FieldDefUser(f.Name, (FieldSig)importer.Import(f.FieldSig), f.Attributes);
            if (f.HasFieldRVA) copy.InitialValue = f.InitialValue;
            if (f.Constant is { } c) copy.Constant = new ConstantUser(c.Value, c.Type);
            copy.FieldOffset = f.FieldOffset;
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
            foreach (var p in m.ParamDefs) copy.ParamDefs.Add(new ParamDefUser(p.Name, p.Sequence, p.Attributes));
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
            foreach (var a in from.CustomAttributes.Where(a => a.AttributeType is not TypeDef)) to.CustomAttributes.Add(CopyAttribute(a));
        }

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

        /// <summary>Appends instructions, their locals and exception handlers to <paramref name="to"/>.</summary>
        static void Append(CilBody from, IList<Instruction> instructions, CilBody to, Func<TypeSig, TypeSig> type, Func<object, object?> import)
        {
            var locals = from.Variables.ToDictionary(l => l, l => to.Variables.Add(new Local(type(l.Type))));
            var map = instructions.ToDictionary(i => i, i => new Instruction(i.OpCode));
            foreach (var (old, made) in map)
            {
                made.Operand = old.Operand switch
                {
                    null => null,
                    Instruction t => map[t],
                    IList<Instruction> list => list.Select(t => map[t]).ToArray(),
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
                ? host.FindMethod(r.Name, r.MethodSig) : null);
            if (own is not { IsVirtual: true } || own.DeclaringType != host) return;
            if (host.BaseType is TypeSpec) throw new CompileException("base calls into a generic base class are not supported yet.");
            var aimed = new MemberRefUser(module, own.Name, own.MethodSig, host.BaseType);
            ins.Operand = m is MethodSpec s ? new MethodSpecUser(aimed, s.GenericInstMethodSig) : aimed;
        }

        /// <summary>
        /// C# shows field initializers and `: base(...)` outside a constructor's body, but in IL they come
        /// first. Keep everything up to that call and continue with the new body.
        /// </summary>
        CilBody KeepBaseCall(CilBody replacement)
        {
            var old = target.Body;
            var comparer = new SigComparer();
            var call = old.Instructions.FirstOrDefault(i => i.OpCode.Code == Code.Call && i.Operand is IMethod { Name: var n } m
                && n == ".ctor" && (m.DeclaringType.ScopeType == host || comparer.Equals(m.DeclaringType, host.BaseType)));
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
