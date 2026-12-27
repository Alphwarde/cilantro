using System.Globalization;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.MD;
using dnlib.PE;
using Ilforge.Core;

namespace Ilforge.Engine;

// Names, visibility, types and flags of everything that has them.
public sealed partial class Module
{
    static readonly string[] MemberAccess = ["private", "private protected", "protected", "internal", "protected internal", "public", "unreachable"];
    const string TypeHelp = "As in C#, like string[] or System.Collections.Generic.List<int>. A token such as 0x02000004 works too.";

    public IReadOnlyList<Setting> GetSettings(uint token) { lock (gate) return [.. Knobs(token).Select(k => k.Setting)]; }

    /// <summary>A setting, and what has to happen for a new value.</summary>
    readonly record struct Knob(Setting Setting, Func<string, IEnumerable<Step>> Apply);

    public void SetSettings(uint token, IReadOnlyDictionary<string, string> values)
    {
        lock (gate)
        {
            var knobs = Knobs(token);
            if (values.Keys.FirstOrDefault(k => knobs.All(x => x.Setting.Name != k)) is { } unknown) throw new ArgumentException($"There is no setting called {unknown} here.");
            var name = token == module.MDToken.Raw ? module.Name.String : (Resolve(token) as IFullName)?.Name.String;
            var steps = new List<Step>();
            if (Resolve(token) is TypeDef type && (values.ContainsKey("Name") || values.ContainsKey("Namespace")))
            {
                // Together, since the full name is what has to be free
                var (ns, simple) = (values.GetValueOrDefault("Namespace", type.Namespace).Trim(), values.GetValueOrDefault("Name", type.Name).Trim());
                if (ns != type.Namespace || simple != type.Name) steps.AddRange(Moving(type, ns, simple));
                knobs.RemoveAll(k => k.Setting.Name is "Name" or "Namespace");
            }
            foreach (var k in knobs)
                if (values.TryGetValue(k.Setting.Name, out var value) && value != k.Setting.Value)
                    try { steps.AddRange(k.Apply(value.Trim())); }
                    catch (Exception e) when (e is ArgumentException or CompileException) { throw new ArgumentException($"{k.Setting.Name}: {e.Message}"); }
            if (steps.Count > 0) ChangeSafely($"Change {name}", steps, "The file can't be written with that.");
        }
    }

    static Knob Text(string name, string value, Func<string, Step> apply, string tip = "") => new(new(name, "text", value, null, tip), v => [apply(v)]);
    static Knob Choice(string name, string value, IReadOnlyList<string> choices, Func<string, Step> apply, string tip = "") =>
        new(new(name, "choice", value, choices, tip), v => choices.Contains(v) ? [apply(v)] : throw new ArgumentException($"{v} is not one of {string.Join(", ", choices)}."));
    static Knob Flag(string name, bool value, Func<bool, Step> apply, string tip = "") =>
        new(new(name, "flag", value ? "true" : "false", null, tip), v => [apply(bool.TryParse(v, out var b) ? b : throw new ArgumentException("Use true or false."))]);

    // The flags of a member share one number, so each step only touches its own bits
    static Step Bit<T>(Func<T> get, Action<T> set, T bit, bool on) where T : struct, Enum
    {
        long mask = Convert.ToInt64(bit), old = Convert.ToInt64(get()) & mask;
        void Put(long bits) => set((T)Enum.ToObject(typeof(T), Convert.ToInt64(get()) & ~mask | bits));
        return new(() => Put(on ? mask : 0), () => Put(old));
    }
    static Step Bits<T>(Func<T> get, Action<T> set, T mask, T value) where T : struct, Enum
    {
        long m = Convert.ToInt64(mask), old = Convert.ToInt64(get()) & m;
        void Put(long bits) => set((T)Enum.ToObject(typeof(T), Convert.ToInt64(get()) & ~m | bits));
        return new(() => Put(Convert.ToInt64(value)), () => Put(old));
    }

    List<Knob> Knobs(uint token) => token == module.MDToken.Raw ? OfModule() : Resolve(token) switch
    {
        TypeDef t => OfType(t),
        MethodDef m => OfMethod(m),
        FieldDef f => OfField(f),
        PropertyDef p => [new(new("Name", "text", p.Name), v => Renaming(p, v)), Flag("Special name", p.IsSpecialName, on => Bit(() => p.Attributes, a => p.Attributes = a, PropertyAttributes.SpecialName, on))],
        EventDef e => [new(new("Name", "text", e.Name), v => Renaming(e, v)), Flag("Special name", e.IsSpecialName, on => Bit(() => e.Attributes, a => e.Attributes = a, EventAttributes.SpecialName, on))],
        _ => throw new ArgumentException($"No type or member 0x{token:X8}"),
    };

    static Version ParseVersion(string v) => Version.TryParse(v, out var n) && n is { Build: >= 0, Revision: >= 0 } && new[] { n.Major, n.Minor, n.Build, n.Revision }.All(x => x <= ushort.MaxValue)
        ? n : throw new ArgumentException("Write four numbers, like 1.0.0.0.");

    List<Knob> OfModule()
    {
        var list = new List<Knob>();
        if (module.Assembly is { } a)
        {
            list.Add(Text("Assembly name", a.Name, v => Set(() => a.Name, n => a.Name = n, new UTF8String(NotEmpty(v))), "Other files refer to it by this name."));
            list.Add(Text("Version", a.Version.ToString(), v => Set(() => a.Version, n => a.Version = n, ParseVersion(v))));
            list.Add(Text("Culture", a.Culture ?? "", v => Set(() => a.Culture, n => a.Culture = n, new UTF8String(v))));
            if (a.HasPublicKey) list.Add(new(new("Strong name", "flag", "true", null, "A changed file no longer matches its signature. Remove it if something refuses to load the file."), v => v == "true" ? [] :
                [Set(() => a.PublicKey, k => a.PublicKey = k, new PublicKey([])), Bit(() => a.Attributes, x => a.Attributes = x, AssemblyAttributes.PublicKey, false),
                    Bit(() => module.Cor20HeaderFlags, x => module.Cor20HeaderFlags = x, ComImageFlags.StrongNameSigned, false)]));
        }
        list.Add(Text("Module name", module.Name, v => Set(() => module.Name, n => module.Name = n, new UTF8String(NotEmpty(v)))));
        list.Add(Text("Entry point", module.EntryPoint is { } main ? $"0x{main.MDToken.Raw:X8}" : "", v => Set(() => module.EntryPoint, m => module.EntryPoint = m,
            v == "" ? null : TryToken(v, out var t) && Resolve(t) is MethodDef { IsStatic: true } method ? method : throw new ArgumentException("Give the token of a static method, or nothing.")), "The token of the method the program starts with."));
        list.Add(Choice("Kind", module.Kind.ToString(), Enum.GetNames<ModuleKind>(), v => Set(() => module.Kind, k => module.Kind = k, Enum.Parse<ModuleKind>(v)), "Console programs, Windows programs and libraries (Dll)."));
        list.Add(Choice("Machine", module.Machine.ToString(), [.. new[] { module.Machine, Machine.I386, Machine.AMD64, Machine.ARM64 }.Distinct().Select(m => m.ToString())],
            v => Set(() => module.Machine, m => module.Machine = m, Enum.Parse<Machine>(v)), "I386 without the 32 bit flags means any processor."));
        list.Add(Flag("32 bit required", module.Is32BitRequired, on => Bit(() => module.Cor20HeaderFlags, x => module.Cor20HeaderFlags = x, ComImageFlags.Bit32Required, on)));
        list.Add(Flag("32 bit preferred", module.Is32BitPreferred, on => Bit(() => module.Cor20HeaderFlags, x => module.Cor20HeaderFlags = x, ComImageFlags.Bit32Preferred, on)));
        list.Add(Text("Runtime version", module.RuntimeVersion, v => Set(() => module.RuntimeVersion, n => module.RuntimeVersion = n, NotEmpty(v))));
        list.Add(Text("MVID", module.Mvid?.ToString() ?? "", v => Set(() => module.Mvid, n => module.Mvid = n, Guid.TryParse(v, out var g) ? g : throw new ArgumentException("That is not a GUID."))));
        return list;
    }

    static string NotEmpty(string v) => v.Length > 0 ? v : throw new ArgumentException("This can't be empty.");

    static readonly (string Name, TypeAttributes Value)[] TypeAccess =
    [
        ("internal", TypeAttributes.NotPublic), ("public", TypeAttributes.Public), ("private", TypeAttributes.NestedPrivate), ("private protected", TypeAttributes.NestedFamANDAssem),
        ("protected", TypeAttributes.NestedFamily), ("internal", TypeAttributes.NestedAssembly), ("protected internal", TypeAttributes.NestedFamORAssem), ("public", TypeAttributes.NestedPublic),
    ];

    List<Knob> OfType(TypeDef t)
    {
        Step Has(TypeAttributes bit, bool on) => Bit(() => t.Attributes, a => t.Attributes = a, bit, on);
        var access = t.IsNested ? TypeAccess[2..] : TypeAccess[..2];
        var types = new TypeText(this, t);
        if (t.BaseType is { } known) types.Remember(known.ToTypeSig());
        foreach (var i in t.Interfaces) types.Remember(i.Interface.ToTypeSig());
        var list = new List<Knob>
        {
            new(new("Name", "text", t.Name), v => Renaming(t, v)),
            Choice("Access", access.First(a => a.Value == t.Visibility).Name, [.. access.Select(a => a.Name)], v => Bits(() => t.Attributes, a => t.Attributes = a, TypeAttributes.VisibilityMask, access.First(a => a.Name == v).Value)),
        };
        if (!t.IsNested) list.Insert(1, new(new("Namespace", "text", t.Namespace), v => Moving(t, v, t.Name)));
        if (!t.IsInterface && t.BaseType is not null)
            list.Add(Text("Base type", types.Write(t.BaseType.ToTypeSig()), v => Set(() => t.BaseType, b => t.BaseType = b, types.Read(v).ToTypeDefOrRef()), TypeHelp));
        list.Add(Text("Implements", string.Join(", ", t.Interfaces.Select(i => types.Write(i.Interface.ToTypeSig()))), v =>
        {
            var wanted = TypeText.SplitArguments(v).Select(x => (Text: x, Type: types.Read(x).ToTypeDefOrRef())).ToList();
            var old = t.Interfaces.ToList(); // the ones that stay keep their attributes
            return Fill(t.Interfaces, wanted.Select(w => old.FirstOrDefault(o => types.Write(o.Interface.ToTypeSig()) == w.Text) ?? new InterfaceImplUser(w.Type)));
        }, "Interfaces, with commas in between."));
        list.AddRange([
            Flag("Abstract", t.IsAbstract, on => Has(TypeAttributes.Abstract, on), "A static class is abstract and sealed."),
            Flag("Sealed", t.IsSealed, on => Has(TypeAttributes.Sealed, on)),
            Flag("Serializable", t.IsSerializable, on => Has(TypeAttributes.Serializable, on)),
            Flag("Special name", t.IsSpecialName, on => Has(TypeAttributes.SpecialName, on)),
            Flag("Initialize early", t.IsBeforeFieldInit, on => Has(TypeAttributes.BeforeFieldInit, on), "beforefieldinit: static fields may be set up before they are needed."),
            Choice("Layout", t.IsSequentialLayout ? nameof(TypeAttributes.SequentialLayout) : t.IsExplicitLayout ? nameof(TypeAttributes.ExplicitLayout) : nameof(TypeAttributes.AutoLayout), [nameof(TypeAttributes.AutoLayout), nameof(TypeAttributes.SequentialLayout), nameof(TypeAttributes.ExplicitLayout)],
                v => Bits(() => t.Attributes, a => t.Attributes = a, TypeAttributes.LayoutMask, Enum.Parse<TypeAttributes>(v))),
        ]);
        return list;
    }

    List<Knob> OfMethod(MethodDef m)
    {
        Step Has(MethodAttributes bit, bool on) => Bit(() => m.Attributes, a => m.Attributes = a, bit, on);
        Step Runs(MethodImplAttributes bit, bool on) => Bit(() => m.ImplAttributes, a => m.ImplAttributes = a, bit, on);
        var types = new TypeText(this, m);
        types.Remember(m.MethodSig.RetType);
        foreach (var p in m.MethodSig.Params) types.Remember(p);
        var list = new List<Knob>
        {
            new(new("Name", "text", m.Name), v => Renaming(m, v)),
            Choice("Access", MemberAccess[Array.IndexOf(AccessBits, (int)m.Access)], MemberAccess, v => Bits(() => m.Attributes, a => m.Attributes = a, MethodAttributes.MemberAccessMask, (MethodAttributes)AccessBits[Array.IndexOf(MemberAccess, v)])),
            Text("Returns", types.Write(m.MethodSig.RetType), v => Signature(m, types.Read(v), null), TypeHelp + " Calls to it are not changed."),
            Text("Parameters", string.Join(", ", m.Parameters.Where(p => p.IsNormalMethodParameter).Select(p => $"{types.Write(p.Type)} {PatchSource.Identifier(p.Name, $"A_{p.Index}")}")),
                v => Signature(m, null, [.. TypeText.SplitArguments(v).Select(p => p.LastIndexOf(' ') is > 0 and var at ? (types.Read(p[..at]), p[(at + 1)..]) : throw new ArgumentException($"{p}: write a type and a name."))]),
                "Types and names, like string key, ref int count. Calls to it are not changed."),
            Flag("Virtual", m.IsVirtual, on => Has(MethodAttributes.Virtual, on)),
            Flag("Abstract", m.IsAbstract, on => Has(MethodAttributes.Abstract, on)),
            Flag("Final", m.IsFinal, on => Has(MethodAttributes.Final, on), "Can't be overridden any further."),
            Flag("New slot", m.IsNewSlot, on => Has(MethodAttributes.NewSlot, on), "Doesn't override a base method of the same name."),
            Flag("Hide by signature", m.IsHideBySig, on => Has(MethodAttributes.HideBySig, on)),
            Flag("Special name", m.IsSpecialName, on => Has(MethodAttributes.SpecialName, on)),
            Flag("Never inline", m.IsNoInlining, on => Runs(MethodImplAttributes.NoInlining, on)),
            Flag("Always inline", m.IsAggressiveInlining, on => Runs(MethodImplAttributes.AggressiveInlining, on)),
            Flag("Synchronized", m.IsSynchronized, on => Runs(MethodImplAttributes.Synchronized, on)),
        };
        if (m.ImplMap is { } map)
        {
            list.Add(Text("Native library", map.Module?.Name ?? "", v => Set(() => map.Module, x => map.Module = x, module.UpdateRowId(new ModuleRefUser(module, NotEmpty(v))))));
            list.Add(Text("Native function", map.Name, v => Set(() => map.Name, x => map.Name = x, new UTF8String(NotEmpty(v)))));
        }
        return list;
    }

    static readonly int[] AccessBits = [1, 2, 4, 3, 5, 6, 0];

    Step Signature(MethodDef m, TypeSig? returns, List<(TypeSig Type, string Name)>? parameters)
    {
        if (parameters is not null)
        {
            if (parameters.Count < m.MethodSig.Params.Count && m.HasBody
                && m.Body.Instructions.Any(i => i.Operand is Parameter { IsNormalMethodParameter: true } p && p.MethodSigIndex >= parameters.Count))
                throw new ArgumentException("The code still uses a parameter that would be gone.");
            foreach (var p in parameters) if (!PatchSource.IsIdentifier(p.Name)) throw new ArgumentException($"'{p.Name}' is not a name.");
        }
        // Return type and parameters can both change, so each takes the other from the signature of the moment
        MethodSig? before = null;
        List<ParamDef> names = [.. m.ParamDefs];
        return new(() =>
        {
            before = m.MethodSig;
            var now = before.Clone();
            if (returns is not null) now.RetType = returns;
            if (parameters is not null)
            {
                now.Params.Clear();
                foreach (var p in parameters) now.Params.Add(p.Type);
                m.ParamDefs.Clear();
                foreach (var d in names.Where(d => d.Sequence == 0)) m.ParamDefs.Add(d);
                for (int i = 0; i < parameters.Count; i++)
                {
                    var was = names.FirstOrDefault(d => d.Sequence == i + 1);
                    if (was?.Name == parameters[i].Name) { m.ParamDefs.Add(was); continue; }
                    var made = new ParamDefUser(parameters[i].Name, (ushort)(i + 1), was?.Attributes ?? 0) { Constant = was?.Constant, MarshalType = was?.MarshalType };
                    foreach (var a in was?.CustomAttributes ?? Enumerable.Empty<CustomAttribute>()) made.CustomAttributes.Add(a);
                    m.ParamDefs.Add(made);
                }
            }
            m.MethodSig = now;
            m.Parameters.UpdateParameterTypes();
        }, () =>
        {
            m.MethodSig = before!;
            if (parameters is not null) { m.ParamDefs.Clear(); foreach (var d in names) m.ParamDefs.Add(d); }
            m.Parameters.UpdateParameterTypes();
        });
    }

    List<Knob> OfField(FieldDef f)
    {
        Step Has(FieldAttributes bit, bool on) => Bit(() => f.Attributes, a => f.Attributes = a, bit, on);
        var types = new TypeText(this, f);
        types.Remember(f.FieldType);
        var list = new List<Knob>
        {
            new(new("Name", "text", f.Name), v => Renaming(f, v)),
            Choice("Access", MemberAccess[Array.IndexOf(AccessBits, (int)f.Access)], MemberAccess, v => Bits(() => f.Attributes, a => f.Attributes = a, FieldAttributes.FieldAccessMask, (FieldAttributes)AccessBits[Array.IndexOf(MemberAccess, v)])),
            Text("Type", types.Write(f.FieldType), v => Set(() => f.FieldSig, s => f.FieldSig = s, new FieldSig(types.Read(v))), TypeHelp),
            Flag("Static", f.IsStatic, on => Has(FieldAttributes.Static, on), "Code that uses the field is not changed."),
            Flag("Read only", f.IsInitOnly, on => Has(FieldAttributes.InitOnly, on)),
            Flag("Not serialized", f.IsNotSerialized, on => Has(FieldAttributes.NotSerialized, on)),
            Flag("Special name", f.IsSpecialName, on => Has(FieldAttributes.SpecialName, on)),
        };
        if (f.Constant is { } c)
            list.Add(Text("Value", c.Value is string s ? Quote(s) : Convert.ToString(c.Value, CultureInfo.InvariantCulture) ?? "null",
                v => Set(() => f.Constant, x => f.Constant = x, module.UpdateRowId(new ConstantUser(ParseConstant(v, c.Type), c.Type))), "Code that was compiled with the old value keeps it."));
        if (f.DeclaringType.IsExplicitLayout && !f.IsStatic)
            list.Add(Text("Offset", f.FieldOffset?.ToString() ?? "", v => Set(() => f.FieldOffset, x => f.FieldOffset = x, uint.TryParse(v, out var n) ? n : throw new ArgumentException("Write a number."))));
        return list;
    }

    static object? ParseConstant(string text, ElementType type)
    {
        T Whole<T>(int bits, Func<long, T> cast) => cast(ParseInteger(text, bits));
        T Unsigned<T>(ulong most, Func<ulong, T> cast)
        {
            bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return ulong.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= most
                ? cast(n) : throw new ArgumentException($"Write a whole number from 0 to {most}.");
        }
        return type switch
        {
            ElementType.String => text == "null" ? null : Unquote(text),
            ElementType.Class => text == "null" ? null : throw new ArgumentException("This can only be null."),
            ElementType.Boolean => bool.TryParse(text, out var b) ? b : throw new ArgumentException("Use true or false."),
            ElementType.Char => text.Length == 1 ? text[0] : Unsigned(char.MaxValue, n => (char)n),
            ElementType.I1 => Whole(8, n => (sbyte)n), ElementType.I2 => Whole(16, n => (short)n), ElementType.I4 => Whole(32, n => (int)n), ElementType.I8 => ParseInteger(text, 64),
            ElementType.U1 => Unsigned(byte.MaxValue, n => (byte)n), ElementType.U2 => Unsigned(ushort.MaxValue, n => (ushort)n), ElementType.U4 => Unsigned(uint.MaxValue, n => (uint)n), ElementType.U8 => Unsigned(ulong.MaxValue, n => n),
            ElementType.R4 => (float)ParseDouble(text), ElementType.R8 => ParseDouble(text),
            _ => throw new ArgumentException("This kind of value can't be changed."),
        };
    }

    // ---------- renaming ----------

    /// <summary>
    /// Members of generic types are also mentioned by name inside this file, and overrides go by name, so those change along.
    /// </summary>
    IEnumerable<Step> Renaming(IMemberDef member, string name)
    {
        NotEmpty(name);
        if (member is TypeDef type) return Moving(type, type.Namespace, name);
        var now = new UTF8String(name);
        var family = member is MethodDef { IsVirtual: true } m ? Family(m) : [member];
        // Accessors are called like their property. The decompiler and C# expect that to stay so
        var pairs = new List<(IMemberDef Member, UTF8String Name)>(family.Select(x => (x, now)));
        foreach (var x in family)
        {
            var accessors = x switch
            {
                PropertyDef p => p.GetMethods.Concat(p.SetMethods),
                EventDef e => new[] { e.AddMethod, e.RemoveMethod, e.InvokeMethod }.OfType<MethodDef>(),
                _ => [],
            };
            foreach (var a in accessors)
                foreach (var one in a.IsVirtual ? Family(a) : [a])
                    if (one.Name.String.EndsWith("_" + x.Name) && pairs.All(p => p.Member != one)) pairs.Add((one, one.Name.String[..^x.Name.String.Length] + name));
        }
        // An overriding property has to follow too
        foreach (var other in pairs.Select(p => p.Member).OfType<MethodDef>().ToList())
            foreach (var p in other.DeclaringType.Properties.Where(p => p.Name == member.Name && member is PropertyDef && (p.GetMethods.Contains(other) || p.SetMethods.Contains(other))))
                if (pairs.All(x => x.Member != p)) pairs.Add((p, now));
        return Renaming(pairs);
    }

    /// <summary>These and no others, but with every mention of them.</summary>
    IEnumerable<Step> Renaming(IReadOnlyCollection<(IMemberDef Member, UTF8String Name)> pairs)
    {
        var steps = new List<Step>();
        // dnlib makes these anew for every method that uses generics, so only the ones in the code itself count
        var mentions = Instructions().Select(c => c.Ins.Operand is MethodSpec s ? s.Method : c.Ins.Operand).OfType<MemberRef>()
            .Concat(module.GetTypes().SelectMany(t => t.Methods).SelectMany(o => o.Overrides).Select(o => o.MethodDeclaration).OfType<MemberRef>()).ToHashSet();
        foreach (var (x, n) in pairs)
        {
            steps.Add(Set(() => x.Name, v => x.Name = v, n));
            foreach (var r in mentions.Where(r => r.Name == x.Name && r.DeclaringType?.ScopeType is TypeDef owner
                && (r.IsMethodRef ? owner.FindMethod(r.Name, r.MethodSig) == x as MethodDef && x is MethodDef : owner.FindField(r.Name, r.FieldSig) == x as FieldDef && x is FieldDef)).ToList())
                steps.Add(Set(() => r.Name, v => r.Name = v, n));
        }
        return steps;
    }

    /// <summary>Resources that belong to a type are found by its full name.</summary>
    IEnumerable<Step> Moving(TypeDef t, string space, string name)
    {
        if (name.Length == 0) throw new ArgumentException("This can't be empty.");
        if ((t.DeclaringType?.NestedTypes ?? module.Types).Any(o => o != t && o.Name == name && o.Namespace == space)) throw new ArgumentException($"There is already a type called {name} there.");
        string before = t.FullName, after = (space.Length > 0 ? space + "." : "") + name;
        yield return Set(() => t.Name, v => t.Name = v, new UTF8String(name));
        yield return Set(() => t.Namespace, v => t.Namespace = v, new UTF8String(space));
        if (t.IsNested) yield break;
        foreach (var r in module.Resources.Where(r => r.Name == before + ".resources").ToList())
            yield return Set(() => r.Name, v => { r.Name = v; resources = null; }, new UTF8String(after + ".resources"));
    }

    /// <summary>Every method in this module that overrides, or is overridden or implemented by, this one.</summary>
    HashSet<IMemberDef> Family(MethodDef start)
    {
        var family = new HashSet<IMemberDef> { start };
        var links = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.IsVirtual && m.Name == start.Name)
            .SelectMany(m => Overridden(m, false).Select(b => (m, b))).ToList();
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var (m, b) in links)
                if (family.Contains(m) != family.Contains(b)) { family.Add(m); family.Add(b); grew = true; }
        }
        if (family.FirstOrDefault(m => m.Module != module) is { } outside)
            throw new ArgumentException($"{start.Name} belongs to {outside.DeclaringType.FullName}, which is in another file, so it has to keep its name.");
        return family;
    }

    /// <summary>The methods this one stands in for: in base classes and in interfaces.</summary>
    /// <param name="named">Also those it implements under another name.</param>
    IEnumerable<MethodDef> Overridden(MethodDef m, bool named)
    {
        if (!m.IsVirtual) yield break;
        var found = new HashSet<MethodDef>();
        if (named)
            foreach (var o in m.Overrides)
                if ((o.MethodDeclaration as IMethod).ResolveMethodDef() is { } d && found.Add(d)) yield return d;
        if (!m.IsNewSlot)
            foreach (var (type, arguments) in Bases(m.DeclaringType))
                if (Same(type, m, arguments) is { } b && found.Add(b)) yield return b;
        foreach (var t in Bases(m.DeclaringType).Select(b => b.Type).Prepend(m.DeclaringType).ToList())
        {
            // An interface of a base class is already served by that class, unless the method overrides its method
            foreach (var (type, arguments) in Interfaces(t, []))
                if ((t == m.DeclaringType || !m.IsNewSlot) && Same(type, m, arguments) is { } i && found.Add(i)) yield return i;
        }
    }

    static MethodDef? Same(TypeDef type, MethodDef m, IList<TypeSig> arguments, bool isVirtual = true) => type.Methods.FirstOrDefault(b => (isVirtual ? b.IsVirtual : !b.IsStatic && !b.IsPrivate) && b != m && b.Name == m.Name && b.MethodSig.Params.Count == m.MethodSig.Params.Count
        && b.MethodSig.GenParamCount == m.MethodSig.GenParamCount && b.MethodSig.Params.Zip(m.MethodSig.Params).All(p => new SigComparer(SigComparerOptions.DontCompareTypeScope).Equals(TypeText.Fill(p.First, arguments), p.Second)));

    /// <summary>A type as text, with the arguments of a generic base filled in.</summary>
    static string Filled(TypeSig sig, IList<TypeSig> arguments) => TypeText.Fill(sig, arguments).FullName;

    static IEnumerable<(TypeDef Type, IList<TypeSig> Arguments)> Bases(TypeDef t)
    {
        var seen = new HashSet<TypeDef>();
        for (var b = t.BaseType; b?.ResolveTypeDef() is { } type && seen.Add(type); b = type.BaseType)
            yield return (type, (b.ToTypeSig() as GenericInstSig)?.GenericArguments ?? []);
    }

    static IEnumerable<(TypeDef Type, IList<TypeSig> Arguments)> Interfaces(TypeDef t, HashSet<TypeDef> seen)
    {
        foreach (var i in t.Interfaces)
        {
            if (i.Interface.ResolveTypeDef() is not { } type || !seen.Add(type)) continue;
            yield return (type, (i.Interface.ToTypeSig() as GenericInstSig)?.GenericArguments ?? []);
            foreach (var more in Interfaces(type, seen)) yield return more;
        }
    }

    // ---------- removing ----------

    public void Delete(uint token)
    {
        lock (gate)
        {
            IEnumerable<Step> steps = Resolve(token) switch
            {
                TypeDef { IsGlobalModuleType: true } => throw new ArgumentException("Every module needs this type."),
                TypeDef t => [Remove(t.DeclaringType?.NestedTypes ?? module.Types, t)],
                MethodDef m => [.. m.DeclaringType.Properties.Where(p => p.GetMethods.Contains(m) || p.SetMethods.Contains(m) || p.OtherMethods.Contains(m))
                        .SelectMany(p => new[] { p.GetMethods, p.SetMethods, p.OtherMethods }.Where(l => l.Contains(m)).Select(l => Remove(l, m))),
                    .. m.DeclaringType.Events.Where(e => e.AddMethod == m || e.RemoveMethod == m || e.InvokeMethod == m).Select(e => Remove(m.DeclaringType.Events, e)),
                    Remove(m.DeclaringType.Methods, m)],
                FieldDef f => [Remove(f.DeclaringType.Fields, f)],
                PropertyDef p => [Remove(p.DeclaringType.Properties, p), .. p.GetMethods.Concat(p.SetMethods).Concat(p.OtherMethods).ToList().Select(m => Remove(p.DeclaringType.Methods, m))],
                EventDef e => [Remove(e.DeclaringType.Events, e), .. new[] { e.AddMethod, e.RemoveMethod, e.InvokeMethod }.OfType<MethodDef>().Concat(e.OtherMethods).ToList().Select(m => Remove(e.DeclaringType.Methods, m))],
                _ => throw new ArgumentException($"No type or member 0x{token:X8}"),
            };
            var member = (IMemberDef)Resolve(token)!;
            if (module.EntryPoint is { } main && (main == member || member is TypeDef t2 && Within(main.DeclaringType, t2))) throw new ArgumentException("The program starts here. Set another entry point first.");
            ChangeSafely($"Delete {member.Name}", steps, $"{member.Name} is still used, so it can't be deleted.");

            static bool Within(TypeDef? inner, TypeDef outer) { for (; inner is not null; inner = inner.DeclaringType) if (inner == outer) return true; return false; }
        }
    }
}
