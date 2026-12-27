using dnlib.DotNet;
using Ilforge.Debug;

namespace Ilforge.Live;

// Variables, and what is inside them
public abstract partial class LiveSession : IScope
{
    const int CallMilliseconds = 3000, AllCallsMilliseconds = 4000;
    protected static TimeSpan CallTime => TimeSpan.FromMilliseconds(CallMilliseconds);

    sealed record Shown(string Name, LiveValue Value, Action<LiveValue>? Set, int Level);

    readonly Dictionary<(string, int), List<(string Name, LiveValue Value)>> variables = [];
    readonly Dictionary<string, Shown> shown = []; // what the window can ask more about
    int scopeLevel;

    static DebuggerException NotHere(string name) => new($"There is no {name} here.");

    List<(string Name, LiveValue Value)> Variables(int level)
    {
        if (variables.TryGetValue((thread, level), out var known)) return known;
        var found = new List<(string Name, LiveValue Value)>();
        if (Walk(thread).ElementAtOrDefault(level) is not { } spot) return found;
        void Add(string name, LiveValue value) { if (name != "" && found.All(f => f.Name != name)) found.Add((name, value)); }
        LiveValue Try(Func<LiveValue> read)
        {
            try { return read(); }
            catch (DebuggerException e) { return LiveValue.None(e.Message); }
        }
        if (level == 0 && throwing) Add("$exception", Try(() => Exception(thread)));
        var method = spot.File?.Metadata?.ResolveToken(spot.Method) as MethodDef;
        int index = 0;
        if (method is not null)
        {
            if (method.HasThis)
            {
                var self = Try(() => Argument(thread, level, 0));
                index = 1;
                if (IsMade(method.DeclaringType)) Spread(self, Add); else Add("this", self);
            }
            foreach (var p in method.Parameters.Where(p => p.IsNormalMethodParameter))
            {
                int at = index++;
                Add(string.IsNullOrWhiteSpace(p.Name) ? $"P_{p.MethodSigIndex}" : p.Name, Try(() => Argument(thread, level, at)));
            }
        }
        var locals = spot.File?.Copy?.Variables(spot.Method, spot.Offset) ?? [];
        if (spot.File?.Copy is null)
            try { locals = [.. Enumerable.Range(0, CountLocals(thread, level)).Select(i => (i, $"V_{i}"))]; } catch (DebuggerException) { }
        foreach (var (i, name) in locals)
        {
            var value = Try(() => Local(thread, level, i));
            if (value.Type?.Def is { } def && def.Name.Contains("DisplayClass") && IsMade(def)) Spread(value, Add); else Add(name, value);
        }
        return variables[(thread, level)] = found;
    }

    static bool IsMade(TypeDef? t) => t?.Name.String is ['<', ..] && t.DeclaringType is not null;

    /// <summary>The compiler keeps variables of lambdas, iterators and async methods in fields. This shows them as they were written.</summary>
    void Spread(LiveValue keeper, Action<string, LiveValue> add)
    {
        if (keeper.Type is not { Def: { } def } type || keeper.Kind != LiveKind.Object) return;
        foreach (var f in def.Fields.Where(f => !f.IsStatic))
        {
            var name = f.Name.String;
            LiveValue value;
            try { value = Field(keeper, type, f); } catch (DebuggerException e) { value = LiveValue.None(e.Message); }
            if (name.EndsWith("__this")) add("this", value);
            else if (value.Type?.Def is { } inner && inner.Name.Contains("DisplayClass") && IsMade(inner)) Spread(value, add);
            else if (name is ['<', not '>', ..]) add(Inner(name), value);
            else if (name is not ['<', ..] && !name.StartsWith("CS$")) add(name, value);
        }
    }

    public IReadOnlyList<Variable> Locals(int frame = 0) => [.. Variables(frame).Select(v => new Variable(v.Name, v.Value.TypeName, Text(v.Value)))];

    LiveValue Look(string expression, int level)
    {
        expression = expression.Trim();
        if (Variables(level).FirstOrDefault(v => v.Name == expression) is { Value: { } known }) return known;
        scopeLevel = level;
        return new Evaluator(this).Evaluate(expression.Replace("$exception", "__exception")); // which C# could not read
    }

    /// <summary>A variable or expression that can be opened with Inside.</summary>
    public InspectedValue Inspect(string expression, int frame = 0)
    {
        var value = Look(expression, frame);
        if (value.Kind == LiveKind.Gone && Variables(frame).All(v => v.Name != expression)) throw new DebuggerException(value.Reason);
        return Keep(new(expression, value, null, frame));
    }

    public (Variable Value, IReadOnlyList<Variable> Children) Evaluate(string expression, int frame = 0, int most = 32)
    {
        var v = Inspect(expression, frame);
        return (new(expression, v.Type, v.Value), v.Parts == 0 ? [] : [.. Inside(v.Id, 0, most).Select(p => new Variable(p.Name, p.Type, p.Value))]);
    }

    InspectedValue Keep(Shown s)
    {
        var id = $"v{shown.Count}";
        shown[id] = s;
        return new(id, s.Name, s.Value.TypeName, Text(s.Value), Parts(s.Value).Count());
    }

    /// <summary>Fields, properties or items.</summary>
    public IReadOnlyList<InspectedValue> Inside(string id, int first, int count)
    {
        if (!shown.TryGetValue(id, out var from)) throw new DebuggerException("The program has moved on.");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = new List<InspectedValue>();
        foreach (var part in Parts(from.Value).Skip(first).Take(count))
        {
            LiveValue value;
            if (part.Runs && clock.ElapsedMilliseconds > AllCallsMilliseconds) value = LiveValue.None("not worked out, the others took too long");
            else
                try { value = part.Get(); }
                catch (DebuggerException e) { value = LiveValue.None(e.Message); }
            result.Add(Keep(new(part.Name, value, part.Set, from.Level)));
        }
        return result;
    }

    public void Change(InspectedValue variable, string value)
    {
        if (!shown.TryGetValue(variable.Id, out var target)) throw new DebuggerException("The program has moved on.");
        var made = Look(value, target.Level);
        if (made.Kind == LiveKind.Gone) throw new DebuggerException(made.Reason);
        if (target.Set is { } set) set(made); else target.Value.Set(made);
        Forget();
    }

    // ---------- parts ----------

    /// <param name="Runs">It has to run code of the program to know.</param>
    sealed record Part(string Name, Func<LiveValue> Get, Action<LiveValue>? Set = null, bool Runs = false);

    static bool Is(LiveValue v, string fullName) => v.Kind == LiveKind.Object && v.Type?.Def?.ReflectionFullName == fullName;
    LiveValue? OwnField(LiveValue v, string name)
    {
        foreach (var t in v.Type?.Line ?? [])
            if (t.Def?.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == name) is { } field) return Field(v, t, field);
        return null;
    }

    protected string MessageOf(LiveValue exception)
    {
        foreach (var t in exception.Type?.Line ?? [])
            if (t.Def?.Fields.FirstOrDefault(f => f.Name == "_message") is { } field)
                try { return Field(exception, t, field).Plain as string ?? ""; } catch (DebuggerException) { }
        return "";
    }

    /// <summary>The items of the usual collections, read from memory, so that nothing has to run.</summary>
    List<Part>? Items(LiveValue v)
    {
        try
        {
            if (v.Kind == LiveKind.Array)
                return [.. Enumerable.Range(0, v.Length).Select(i => new Part($"[{string.Join(", ", Position(i, v.Bounds))}]", () => v.Item(i)))];
            if (Is(v, "System.Collections.Generic.List`1") && OwnField(v, "_items") is { } items && OwnField(v, "_size")?.Plain is int size)
                return [.. Enumerable.Range(0, Math.Min(size, items.Length)).Select(i => new Part($"[{i}]", () => items.Item(i)))];
            if (Is(v, "System.Collections.Generic.Dictionary`2") && (OwnField(v, "_count") ?? OwnField(v, "count"))?.Plain is int count && (OwnField(v, "_entries") ?? OwnField(v, "entries")) is { } entries)
            {
                var found = new List<Part>();
                for (int i = 0; i < Math.Min(Math.Min(count, entries.Length), 5000); i++)
                {
                    var entry = entries.Item(i);
                    if (OwnField(entry, "next")?.Plain is not int next || next < -1) continue; // a removed one
                    found.Add(new($"[{OwnField(entry, "key")?.Text}]", () => OwnField(entry, "value") ?? throw NotHere("value")));
                }
                return found;
            }
        }
        catch (DebuggerException) { }
        return null;
    }

    static int[] Position(int i, int[] bounds)
    {
        var at = new int[bounds.Length];
        for (int d = bounds.Length - 1; d >= 0; d--) { at[d] = i % bounds[d]; i /= bounds[d]; }
        return at;
    }

    string Text(LiveValue v) => Items(v) is { } items && v.Kind == LiveKind.Object ? $"{v.Text} Count = {items.Count}" : v.Text;

    IEnumerable<Part> Parts(LiveValue v)
    {
        if (v.Kind is not (LiveKind.Object or LiveKind.Array)) return [];
        if (Items(v) is { } items) return items;
        var parts = new List<Part>();
        var names = new HashSet<string>();
        foreach (var type in v.Type?.Line ?? [])
        {
            if (type.Def is not { } def) continue;
            foreach (var f in def.Fields.Where(f => !f.IsStatic))
            {
                var name = f.Name.String;
                if (name.EndsWith(">k__BackingField")) name = Inner(name);
                if (names.Add(name)) parts.Add(new(name, () => Field(v, type, f)));
            }
            foreach (var p in def.Properties)
            {
                if (p.GetMethod is not { IsStatic: false } get || get.MethodSig.Params.Count > 0 || p.Name.String.Contains('.') || !names.Add(p.Name)) continue;
                if (get.ReturnType.RemovePinnedAndModifiers() is ByRefSig or PtrSig || get.ReturnType.ToTypeDefOrRef()?.ResolveTypeDef()?.CustomAttributes.IsDefined("System.Runtime.CompilerServices.IsByRefLikeAttribute") == true) continue;
                if (p.CustomAttributes.Find("System.Diagnostics.DebuggerBrowsableAttribute")?.ConstructorArguments is [{ Value: 0 }]) continue;
                if (p.Name == "Result" && def.Name.StartsWith("Task")) continue; // would wait for it
                parts.Add(new(p.Name, () => Invoke(thread, type, get, v, []), p.SetMethod is { } set ? value => Invoke(thread, type, set, v, [value]) : null, true));
            }
        }
        return parts;
    }

    // ---------- what expressions can reach ----------

    LiveValue? IScope.Find(string name)
    {
        if (name == "__exception") name = "$exception";
        if (Variables(scopeLevel).FirstOrDefault(v => v.Name == name) is { Value: { } variable }) return variable;
        var self = Variables(scopeLevel).FirstOrDefault(v => v.Name == "this").Value;
        if (self is { Kind: not (LiveKind.Null or LiveKind.Gone) } && ((IScope)this).Member(self, name) is { } member) return member;
        foreach (var type in Around())
            foreach (var t in type.Line)
                if (((IScope)this).Static(t, name) is { } value) return value;
        return null;
    }

    /// <summary>The type the code is in, and the ones that one is nested in.</summary>
    IEnumerable<LiveType> Around()
    {
        var owner = Owner(thread, scopeLevel);
        if (owner is null) yield break;
        yield return owner;
        if (owner.File is not { } file) yield break;
        for (var outer = owner.Def?.DeclaringType; outer is not null; outer = outer.DeclaringType)
            if (Find(file, outer) is { } t) yield return t;
    }

    static readonly Dictionary<string, string> Words = new()
    {
        ["bool"] = "System.Boolean", ["byte"] = "System.Byte", ["sbyte"] = "System.SByte", ["char"] = "System.Char", ["decimal"] = "System.Decimal", ["double"] = "System.Double", ["float"] = "System.Single",
        ["int"] = "System.Int32", ["uint"] = "System.UInt32", ["long"] = "System.Int64", ["ulong"] = "System.UInt64", ["short"] = "System.Int16", ["ushort"] = "System.UInt16", ["object"] = "System.Object", ["string"] = "System.String",
    };

    LiveType? IScope.FindType(string name)
    {
        name = name.StartsWith("global::") ? name[8..] : name;
        if (name.Contains('<') || name.Contains('[')) return null;
        name = Words.GetValueOrDefault(name, name);
        var files = Files.OrderBy(f => f.Copy is null).ToList();
        var here = Owner(thread, scopeLevel)?.Def;
        while (here?.DeclaringType is { } outer) here = outer;
        var spaces = new List<string> { "" };
        for (var space = here?.Namespace.String ?? ""; space != ""; space = space.Contains('.') ? space[..space.LastIndexOf('.')] : "") spaces.Add(space + ".");
        spaces.AddRange(["System.", "System.Collections.Generic.", "System.Linq.", "System.IO.", "System.Threading."]);
        foreach (var file in files)
            foreach (var space in spaces)
                if (Nested(file, space + name) is { } def && Find(file, def) is { } type) return type;
        if (name.Contains('.')) return null;
        foreach (var file in files.Where(f => f.Copy is not null))
            if (file.Metadata!.GetTypes().FirstOrDefault(t => t.Name == name) is { } def && Find(file, def) is { } type) return type;
        return null;
    }

    /// <summary>A.B.C can be a type C in a namespace, or nested in B.</summary>
    static TypeDef? Nested(LoadedFile file, string name)
    {
        while (true)
        {
            if (file.Metadata?.Find(name, true) is { } def) return def;
            int dot = name.LastIndexOf('.');
            if (dot < 0) return null;
            name = $"{name[..dot]}+{name[(dot + 1)..]}";
        }
    }

    LiveValue? IScope.Member(LiveValue of, string name)
    {
        if (of.Plain is string s && name == "Length") return LiveValue.Of(s.Length);
        if (of.Kind == LiveKind.Array) return name switch { "Length" => LiveValue.Of(of.Length), "Rank" => LiveValue.Of(of.Bounds.Length), _ => null };
        foreach (var t in of.Type?.Line ?? [])
        {
            if (t.Def is not { } def) continue;
            if (def.Fields.FirstOrDefault(f => !f.IsStatic && (f.Name == name || f.Name == $"<{name}>k__BackingField")) is { } field) return Field(of, t, field);
            if (def.Properties.FirstOrDefault(p => p.Name == name && p.GetMethod is { IsStatic: false } g && g.MethodSig.Params.Count == 0) is { } p) return Invoke(thread, t, p.GetMethod, of, []);
        }
        if (of.Plain is { } plain && plain.GetType().GetProperty(name) is { } own) return LiveValue.Of(own.GetValue(plain));
        return null;
    }

    LiveValue? IScope.Static(LiveType type, string name)
    {
        if (type.Def is not { } def) return null;
        if (def.Fields.FirstOrDefault(f => f.IsStatic && (f.Name == name || f.Name == $"<{name}>k__BackingField")) is { } field)
            return field.IsLiteral ? new Constant(field.Constant?.Value, type.IsEnum ? type : null) : StaticField(type, field);
        if (def.Properties.FirstOrDefault(p => p.Name == name && p.GetMethod is { IsStatic: true }) is { } p) return Invoke(thread, type, p.GetMethod, null, []);
        return null;
    }

    sealed class Constant : LiveValue
    {
        public Constant(object? value, LiveType? type) => (Kind, Plain, Type) = (value is null ? LiveKind.Null : LiveKind.Plain, value, type);
    }

    LiveValue IScope.Index(LiveValue of, IReadOnlyList<LiveValue> at)
    {
        int Number(LiveValue v) => (int)LiveValue.Fit(v.Plain, typeof(int));
        if (of.Plain is string s) return Number(at[0]) is var i && i >= 0 && i < s.Length ? LiveValue.Of(s[i]) : throw new DebuggerException($"{i} is outside of the text.");
        if (of.Kind == LiveKind.Array)
        {
            if (at.Count != of.Bounds.Length) throw new DebuggerException($"This array has {of.Bounds.Length} dimensions.");
            int position = 0;
            for (int d = 0; d < at.Count; d++)
            {
                int n = Number(at[d]);
                if (n < 0 || n >= of.Bounds[d]) throw new DebuggerException($"{n} is outside of the array.");
                position = position * of.Bounds[d] + n;
            }
            return of.Item(position);
        }
        if (Is(of, "System.Collections.Generic.List`1") && Items(of) is { } items && at[0].Plain is int n0) return n0 >= 0 && n0 < items.Count ? items[n0].Get() : throw new DebuggerException($"{n0} is outside of the list.");
        return ((IScope)this).Call(of, null, "get_Item", at);
    }

    /// <summary>Types whose methods only calculate, so they can run here instead of in the program.</summary>
    static readonly Type[] Pure = [typeof(Math), typeof(string), typeof(char), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(short), typeof(ushort), typeof(byte), typeof(sbyte), typeof(double), typeof(float), typeof(decimal), typeof(bool), typeof(DateTime), typeof(TimeSpan), typeof(Guid)];

    LiveValue IScope.Call(LiveValue? of, LiveType? type, string name, IReadOnlyList<LiveValue> with)
    {
        foreach (var gone in with.Where(w => w.Kind == LiveKind.Gone)) throw new DebuggerException(gone.Reason);
        bool simple = with.All(w => w.Kind is LiveKind.Plain or LiveKind.Null && w.Type is not { IsEnum: true });
        var pure = of is { Kind: LiveKind.Plain, Type: not { IsEnum: true } } ? of.Plain!.GetType() : of is null ? Pure.FirstOrDefault(p => p.FullName == type!.Def?.ReflectionFullName) : null;
        if (pure is not null && simple)
            try
            {
                return LiveValue.Of(pure.InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod | System.Reflection.BindingFlags.Public | (of is null ? System.Reflection.BindingFlags.Static : System.Reflection.BindingFlags.Instance),
                    null, of?.Plain, [.. with.Select(w => w.Plain)], System.Globalization.CultureInfo.InvariantCulture)) is { } made && (made.Kind == LiveKind.Null || made.Plain!.GetType() is { } t && (t.IsPrimitive || Pure.Contains(t)))
                    ? made : throw new DebuggerException($"What {name} gives can't be shown.");
            }
            catch (System.Reflection.TargetInvocationException e) { throw new DebuggerException(e.InnerException!.Message); }
            catch (MissingMethodException) { throw new DebuggerException($"There is no {name} for this."); }
        foreach (var t in (of is null ? type : of.Type)?.Line ?? [])
        {
            var best = t.Def?.Methods.Where(m => m.Name == name && m.IsStatic == (of is null) && m.MethodSig.Params.Count == with.Count && !m.HasGenericParameters)
                .Select(m => (Method: m, Score: Score(m, with))).Where(x => x.Score >= 0).OrderByDescending(x => x.Score).FirstOrDefault().Method;
            if (best is not null) return Invoke(thread, t, best, of, with);
        }
        throw new DebuggerException($"{of?.TypeName ?? type?.Name} has no {(name == "get_Item" ? "indexer" : name)} for this.");
    }

    LiveValue IScope.CallHere(string name, IReadOnlyList<LiveValue> with)
    {
        var self = Variables(scopeLevel).FirstOrDefault(v => v.Name == "this").Value;
        bool Has(LiveType t, bool isStatic) => t.Line.Any(l => l.Def?.Methods.Any(m => m.Name == name && m.IsStatic == isStatic && m.MethodSig.Params.Count == with.Count) == true);
        if (self?.Type is { } mine && Has(mine, false)) return ((IScope)this).Call(self, null, name, with);
        foreach (var t in Around()) if (Has(t, true)) return ((IScope)this).Call(null, t, name, with);
        throw NotHere(name);
    }

    /// <summary>How well values fit a method's parameters, or -1.</summary>
    static int Score(MethodDef m, IReadOnlyList<LiveValue> with)
    {
        int score = 0;
        for (int i = 0; i < with.Count; i++)
        {
            var p = m.MethodSig.Params[i].RemovePinnedAndModifiers();
            var v = with[i];
            if (v.Kind == LiveKind.Null) { if (p.IsValueType) return -1; continue; }
            var name = LiveType.Spell(p);
            if (name == v.TypeName) { score += 3; continue; }
            if (p is GenericSig || p.ElementType == ElementType.Object || v.Type?.Line.Any(t => t.Name == name) == true) { score++; continue; }
            if (Clr(p) is { } number && number != typeof(string) && number != typeof(bool) && v.Plain is not (null or string or bool)) { score += number == typeof(double) ? 1 : 2; continue; }
            if (p.IsValueType || v.Plain is not null) return -1;
        }
        return score;
    }

    /// <summary>The same simple type here.</summary>
    protected static Type? Clr(TypeSig sig) => sig.RemovePinnedAndModifiers().ElementType switch
    {
        ElementType.Boolean => typeof(bool), ElementType.Char => typeof(char), ElementType.String => typeof(string),
        ElementType.I1 => typeof(sbyte), ElementType.U1 => typeof(byte), ElementType.I2 => typeof(short), ElementType.U2 => typeof(ushort), ElementType.I4 => typeof(int), ElementType.U4 => typeof(uint),
        ElementType.I8 => typeof(long), ElementType.U8 => typeof(ulong), ElementType.R4 => typeof(float), ElementType.R8 => typeof(double), ElementType.I => typeof(nint), ElementType.U => typeof(nuint),
        ElementType.ValueType when sig.ToTypeDefOrRef()?.ResolveTypeDef() is { IsEnum: true } e => Clr(e.GetEnumUnderlyingType()),
        _ => null,
    };
}
