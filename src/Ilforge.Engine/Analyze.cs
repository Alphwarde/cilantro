using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Ilforge.Core;

namespace Ilforge.Engine;

// How types and members are connected.
public sealed partial class Module
{
    public MemberKey? KeyOf(uint token)
    {
        lock (gate)
            return Resolve(token) switch
            {
                TypeDef t => new(AssemblyName, t.FullName, "", ""),
                MethodDef m => new(AssemblyName, m.DeclaringType.FullName, m.Name, m.MethodSig.ToString()),
                FieldDef f => new(AssemblyName, f.DeclaringType.FullName, f.Name, f.FieldSig.ToString()),
                _ => null,
            };
    }

    string AssemblyName => module.Assembly?.Name.String ?? module.Name;

    string NameOf(IMemberDef m) => m is TypeDef t ? t.FullName.Replace('/', '.') : $"{m.DeclaringType.FullName.Replace('/', '.')}.{m.Name}";

    AnalysisItem ItemOf(IMemberDef m, int? index = null, string text = "")
    {
        if (m.Module == module) return new(m.MDToken.Raw, NameOf(m), text, index);
        return new(0, NameOf(m), m.Module?.Assembly?.Name ?? "", null, PlaceOf(m));
    }

    /// <summary>A member of this module, or one of another module that is mentioned here.</summary>
    /// <param name="Own">The definition if it is here.</param>
    /// <param name="IsMention">Otherwise, tells if a reference means it.</param>
    sealed record Subject(IMemberDef? Own, Func<object, bool> IsMention, bool IsType)
    {
        /// <summary>The definition, even when it is in another file.</summary>
        public IMemberDef? Definition { get; init; } = Own;
    }

    /// <summary>What an operand is about, without generic arguments.</summary>
    static object? Bare(object? operand) => operand switch
    {
        MethodSpec s => Bare(s.Method),
        TypeSpec s => s.ScopeType is TypeDef or TypeRef ? s.ScopeType : null,
        MemberRef r when r.DeclaringType?.ScopeType is TypeDef owner => (r.IsMethodRef ? (object?)owner.FindMethod(r.Name, r.MethodSig) : owner.FindField(r.Name, r.FieldSig)) ?? r,
        _ => operand,
    };

    bool Means(Subject s, object? operand) => Bare(operand) is { } bare && ((s.Own is not null ? bare == s.Own : s.IsMention(bare)));

    IEnumerable<(MethodDef Method, int Index, Instruction Ins)> Instructions() =>
        module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions.Select((ins, i) => (m, i, ins)));

    AnalysisGroup Uses(string name, Func<Instruction, bool> match) =>
        new(name, [.. Instructions().Where(c => match(c.Ins)).Select(c => ItemOf(c.Method, c.Index, $"{c.Ins.OpCode.Name} {Format(c.Ins.Operand)}"))]);

    static bool Reads(Instruction i) => i.OpCode.Code is Code.Ldfld or Code.Ldsfld or Code.Ldflda or Code.Ldsflda or Code.Ldtoken;
    static bool Writes(Instruction i) => i.OpCode.Code is Code.Stfld or Code.Stsfld or Code.Ldflda or Code.Ldsflda;
    static bool Creates(Instruction i) => i.OpCode.Code is Code.Newobj or Code.Newarr or Code.Initobj;

    public IReadOnlyList<AnalysisGroup> Analyze(uint token)
    {
        lock (gate)
        {
            foreach (var m in module.GetTypes().SelectMany(t => t.Methods)) m.Body?.UpdateInstructionOffsets();
            var list = new List<AnalysisGroup>();
            void All(MethodDef m, string prefix)
            {
                var self = new Subject(m, _ => false, false);
                list.Add(Uses(prefix + "Used by", i => Means(self, i.Operand)));
                if (m.IsVirtual)
                {
                    list.Add(new(prefix + "Overrides or implements", [.. Overridden(m, true).Select(b => ItemOf(b))]));
                    list.Add(new(prefix + "Overridden or implemented by", OverridesOf(self)));
                }
            }
            switch (Resolve(token))
            {
                case MethodDef m:
                    All(m, "");
                    list.Add(new("Uses", Mentioned(m)));
                    break;
                case FieldDef f:
                    var field = new Subject(f, _ => false, false);
                    list.Add(Uses("Read by", i => Reads(i) && Means(field, i.Operand)));
                    list.Add(Uses("Assigned by", i => Writes(i) && Means(field, i.Operand)));
                    break;
                case PropertyDef p:
                    foreach (var g in p.GetMethods) All(g, "get: ");
                    foreach (var s in p.SetMethods) All(s, "set: ");
                    break;
                case EventDef e:
                    if (e.AddMethod is { } add) All(add, "add: ");
                    if (e.RemoveMethod is { } remove) All(remove, "remove: ");
                    if (e.DeclaringType.FindField(e.Name) is { } behind)
                        list.Add(Uses("Raised by", i => Reads(i) && Means(new(behind, _ => false, false), i.Operand)));
                    break;
                case TypeDef t:
                    list.Add(new("Base types", [.. Bases(t).Select(b => ItemOf(b.Type)), .. Interfaces(t, []).Select(i => ItemOf(i.Type))]));
                    list.AddRange(OfTypeUse(new(t, _ => false, true)));
                    break;
                default: throw new ArgumentException($"No type or member 0x{token:X8}");
            }
            return list;
        }
    }

    public IReadOnlyList<AnalysisGroup> Analyze(MemberKey key)
    {
        lock (gate)
        {
            if (key.Assembly == AssemblyName || SubjectFor(key) is not { } s) return [];
            foreach (var m in Instructions().Select(c => c.Method).Distinct()) m.Body.UpdateInstructionOffsets();
            if (s.IsType) return OfTypeUse(s);
            if (!key.Signature.Contains('(')) return [Uses("Read by", i => Reads(i) && Means(s, i.Operand)), Uses("Assigned by", i => Writes(i) && Means(s, i.Operand))];
            return [Uses("Used by", i => Means(s, i.Operand)), new("Overridden or implemented by", OverridesOf(s))];
        }
    }

    Subject? SubjectFor(MemberKey key)
    {
        // The reference may name an assembly that only passes the type on, so ask where it really is
        bool There(object? o) => o is TypeRef t && t.FullName == key.Type && (t.DefinitionAssembly?.Name == key.Assembly || t.ResolveTypeDef()?.Module.Assembly?.Name == key.Assembly);
        // Nothing here, nothing to look for
        if (module.GetTypeRefs().Concat(added.Values.OfType<TypeRef>()).Concat(Instructions().Select(c => Bare((c.Ins.Operand as IMemberRef)?.DeclaringType)).OfType<TypeRef>())
            .FirstOrDefault(There) is not { } first) return null;
        var type = first.ResolveTypeDef();
        if (key.Member == "") return new(null, There, true) { Definition = type };
        return new(null, o => o is MemberRef r && r.Name == key.Member && There(Bare(r.DeclaringType)) && Signature(r) == key.Signature, false)
        {
            Definition = (IMemberDef?)type?.Methods.FirstOrDefault(m => m.Name == key.Member && m.MethodSig.ToString() == key.Signature) ?? type?.FindField(key.Member),
        };

        // As the definition has it, with !0 and not the name that T has where it is used
        static string Signature(MemberRef r) => r.IsMethodRef ? r.ResolveMethodDef()?.MethodSig.ToString() ?? r.MethodSig.ToString() : r.ResolveFieldDef()?.FieldSig.ToString() ?? r.FieldSig.ToString();
    }

    /// <summary>Methods here that override or implement it, directly or not.</summary>
    List<AnalysisItem> OverridesOf(Subject s)
    {
        if (s.Definition is not MethodDef { IsVirtual: true } wanted) return [];
        return [.. module.GetTypes().SelectMany(t => t.Methods).Where(m => m.IsVirtual && m != wanted && (m.Name == wanted.Name || m.HasOverrides) && Overridden(m, true).Contains(wanted)).Select(m => ItemOf(m))];
    }

    List<AnalysisItem> Mentioned(MethodDef m)
    {
        if (m.Body is null) return [];
        var seen = new HashSet<string>();
        var list = new List<AnalysisItem>();
        for (int i = 0; i < m.Body.Instructions.Count; i++)
        {
            var operand = m.Body.Instructions[i].Operand;
            if (operand is not (ITypeDefOrRef or IMethod or IField) || Bare(operand) is not IFullName named || !seen.Add(named.FullName)) continue;
            if (named is IMemberDef here) list.Add(ItemOf(here));
            else list.Add(new(0, named.FullName, "", null, PlaceOf(operand)));
        }
        return list;
    }

    List<AnalysisGroup> OfTypeUse(Subject s)
    {
        bool InSignature(TypeSig? sig)
        {
            for (; sig is not null; sig = sig.Next)
            {
                if (sig is TypeDefOrRefSig t && Means(s, t.TypeDefOrRef)) return true;
                if (sig is GenericInstSig g && (Means(s, g.GenericType.TypeDefOrRef) || g.GenericArguments.Any(InSignature))) return true;
            }
            return false;
        }
        var all = module.GetTypes().ToList();
        var derived = all.Where(t => t != s.Own && (Means(s, t.BaseType) || t.Interfaces.Any(i => Means(s, i.Interface)))).ToHashSet();
        for (bool grew = true; grew;)
            grew = all.Count(t => !derived.Contains(t) && (t.BaseType?.ScopeType is TypeDef b && derived.Contains(b) || t.Interfaces.Any(i => i.Interface.ScopeType is TypeDef d && derived.Contains(d))) && derived.Add(t)) > 0;
        return
        [
            new("Derived types", [.. derived.Select(t => ItemOf(t))]),
            Uses("Created by", i => Creates(i) && (i.Operand is IMethod { IsMethod: true } c ? Means(s, c.DeclaringType) : Means(s, i.Operand))),
            new("Used by", [.. Instructions().Where(c => c.Method.DeclaringType != s.Own && (Means(s, c.Ins.Operand as ITypeDefOrRef)
                    || c.Ins.Operand is IMemberRef { DeclaringType: { } owner } and not ITypeDefOrRef && Means(s, owner)))
                .DistinctBy(c => c.Method).Select(c => ItemOf(c.Method, c.Index, $"{c.Ins.OpCode.Name} {Format(c.Ins.Operand)}"))]),
            new("In signatures of", [.. all.SelectMany(t => t.Fields.Where(f => InSignature(f.FieldType)).Cast<IMemberDef>()
                .Concat(t.Methods.Where(m => InSignature(m.MethodSig.RetType) || m.MethodSig.Params.Any(InSignature)))).Where(m => m.DeclaringType != s.Own).Select(m => ItemOf(m))]),
            new("Extension methods", [.. all.Where(t => t.IsAbstract && t.IsSealed).SelectMany(t => t.Methods).Where(m => m.CustomAttributes.IsDefined("System.Runtime.CompilerServices.ExtensionAttribute")
                && m.MethodSig.Params.Count > 0 && InSignature(m.MethodSig.Params[0])).Select(m => ItemOf(m))]),
        ];
    }
}
