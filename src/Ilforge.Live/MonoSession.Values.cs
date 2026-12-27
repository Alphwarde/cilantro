using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using dnlib.DotNet;
using Ilforge.Debug;

namespace Ilforge.Live;

// Reading and changing what the program has in memory, and calling its methods
public sealed partial class MonoSession
{
    sealed record Frame(int Id, long Method, int Offset);
    sealed record TypeInfo(string Name, long Assembly, long Base, long Element, uint Token, int Rank, int Flags, long[] Arguments)
    {
        public bool IsRef => (Flags & 1) != 0;
        public bool IsPointer => (Flags & 2) != 0;
        public bool IsPrimitive => (Flags & 4) != 0;
        public bool IsStruct => (Flags & (4 | 8 | 16)) != 0; // a simple type is only marked as that
        public bool IsEnum => (Flags & 16) != 0;
    }
    sealed record FieldInfo(long Id, string Name, bool IsStatic);

    // Ids never change their meaning, so what was asked once stays known
    readonly Dictionary<long, TypeInfo> infos = [];
    readonly Dictionary<long, LiveType> types = [];
    readonly Dictionary<long, IReadOnlyList<FieldInfo>> fields = [];
    readonly Dictionary<(long Assembly, uint Token), long> typeIds = [];
    readonly Dictionary<long, Dictionary<uint, long>> methods = [];
    readonly Dictionary<long, (long Type, uint Token)> places = [];
    readonly Dictionary<string, Dictionary<uint, List<int>>> symbols = [];
    readonly Dictionary<string, List<Frame>> walks = []; // until the program moves

    void Old() { lock (walks) walks.Clear(); }

    static T Known<TKey, T>(Dictionary<TKey, T> known, TKey key, Func<T> find) where TKey : notnull
    {
        lock (known) if (known.TryGetValue(key, out var it)) return it;
        var found = find();
        lock (known) known[key] = found;
        return found;
    }

    // ---------- threads and frames ----------

    List<Frame> Frames(string thread)
    {
        lock (walks) if (walks.TryGetValue(thread, out var known)) return known;
        var found = new List<Frame>();
        if (long.TryParse(thread, out long id) && Wire.Try(About.Thread, 1, With.Id(id).Int(0).Int(-1)) is { Error: 0 } r)
            for (int i = 0, count = r.Int(); i < count; i++)
            {
                var frame = new Frame(r.Int(), r.Id(), r.Int());
                if ((r.Byte() & 2) == 0) found.Add(frame); // else it only marks where native code was called
            }
        lock (walks) walks[thread] = found;
        return found;
    }

    /// <summary>The type and token of a method.</summary>
    (long Type, uint Token) PlaceOf(long method) => Known(places, method, () =>
    {
        var r = Wire.Ask(About.Method, 6, With.Id(method));
        r.Skip(8);
        uint token = unchecked((uint)r.Int());
        return (Wire.Ask(About.Method, 2, With.Id(method)).Id(), token);
    });

    protected override IReadOnlyList<Spot> Walk(string thread) => [.. Frames(thread).Select(f =>
    {
        try
        {
            var (type, token) = PlaceOf(f.Method);
            return new Spot((token & 0xFFFFFF) == 0 ? null : FileOf(Info(type).Assembly), token, Math.Max(0, f.Offset), f);
        }
        catch (DebuggerException) { return new Spot(null, 0, 0, f); }
    })];

    Frame At(string thread, int level) => Frames(thread).ElementAtOrDefault(level) ?? throw new DebuggerException("The method has ended.");

    protected override IReadOnlyList<(string, string)> ListThreads() => [.. Wire.Ask(About.Program, 2).Ids().Select(t =>
        (t.ToString(), Wire.Try(About.Thread, 2, With.Id(t)) is { Error: 0 } name ? name.Text() : ""))];

    protected override LiveValue Argument(string thread, int level, int index)
    {
        bool hasThis = MethodAt(thread, level)?.HasThis == true;
        if (!hasThis || index > 0) return Slot(thread, level, -(hasThis ? index - 1 : index) - 1);
        return Make(Wire.Ask(About.Frame, 2, With.Id(long.Parse(thread)).Id(At(thread, level).Id)).Value(), _ => throw new DebuggerException("this can't be replaced."));
    }

    MethodDef? MethodAt(string thread, int level) => Walk(thread).ElementAtOrDefault(level) is { } s ? s.File?.Metadata?.ResolveToken(s.Method) as MethodDef : null;

    protected override LiveValue Local(string thread, int level, int index)
    {
        var spot = Walk(thread).ElementAtOrDefault(level) ?? throw new DebuggerException("The method has ended.");
        return Slot(thread, level, NumberOf(spot, index));
    }

    protected override int CountLocals(string thread, int level) => MethodAt(thread, level)?.Body?.Variables.Count ?? 0;

    LiveValue Slot(string thread, int level, int position)
    {
        MonoWire.Writer Where() => With.Id(long.Parse(thread)).Id(At(thread, level).Id).Int(1).Int(position);
        return Make(Wire.Ask(About.Frame, 1, Where()).Value(), v => Accept(Wire.Try(About.Frame, 3, Where().Value(v))));
    }

    static void Accept(MonoWire.Reader answer)
    {
        if (answer.Error == 102) throw new DebuggerException("A value of this type can't be stored here.");
        if (answer.Error != 0) throw new DebuggerException(MonoWire.Explain(answer.Error));
    }

    /// <summary>With symbols, Mono counts variables in the order the symbols have them.</summary>
    int NumberOf(Spot spot, int index)
    {
        long method = ((Frame)spot.Handle).Method;
        if (LinesOf(method).Count == 0) return index;
        var r = Wire.Ask(About.Method, 5, With.Id(method));
        if (Wire.Version >= 243) r.Skip(r.Int() * 8);
        int count = r.Int();
        var order = Known(symbols, spot.File!.Path, () => ReadSymbols(spot.File.Path)).GetValueOrDefault(spot.Method);
        if (order is null || order.Count != count) throw new DebuggerException("unknown without the program's symbol file (.pdb)");
        return order.IndexOf(index) is >= 0 and var at ? at : throw new DebuggerException("Mono doesn't show this one");
    }

    static Dictionary<uint, List<int>> ReadSymbols(string path)
    {
        var found = new Dictionary<uint, List<int>>();
        try
        {
            using var file = new PEReader(File.OpenRead(path));
            if (!file.TryOpenAssociatedPortablePdb(path, p => File.Exists(p) ? new MemoryStream(File.ReadAllBytes(p)) : null, out var provider, out _) || provider is null) return found;
            using (provider)
            {
                var pdb = provider.GetMetadataReader();
                foreach (var m in pdb.MethodDebugInformation)
                    found[(uint)MetadataTokens.GetToken(m.ToDefinitionHandle())] = [.. pdb.GetLocalScopes(m).SelectMany(s => pdb.GetLocalScope(s).GetLocalVariables()).Select(v => pdb.GetLocalVariable(v).Index)];
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException) { }
        return found;
    }

    protected override LiveValue Exception(string thread) => thrown == 0 ? throw new DebuggerException("There is no exception.") : Make(new(Tag.Object) { Id = thrown }, null);

    // ---------- types ----------

    TypeInfo Info(long type) => Known(infos, type, () =>
    {
        var r = Wire.Ask(About.Type, 1, With.Id(type));
        var (space, name, _) = (r.Text(), r.Text(), r.Text());
        var (assembly, _, parent, element) = (r.Id(), r.Id(), r.Id(), r.Id());
        uint token = unchecked((uint)r.Int());
        int rank = r.Byte();
        r.Int();
        int flags = r.Byte();
        r.Ids(); // the types nested in it
        r.Id();
        long[] arguments = (flags & 64) != 0 ? r.Ids() : [];
        return new TypeInfo(space == "" ? name : $"{space}.{name}", assembly, parent, element, token, rank, flags, arguments);
    });

    LiveType TypeOf(long type) => Known(types, type, () =>
    {
        var i = Info(type);
        if (i.IsRef) return TypeOf(i.Element);
        if (i.IsPointer) return new LiveType { Handle = type, Name = TypeOf(i.Element).Name + "*" };
        if (i.Rank > 0) return new LiveType { Handle = type, Name = $"{TypeOf(i.Element).Name}[{new string(',', i.Rank - 1)}]" };
        var file = FileOf(i.Assembly);
        var def = file.Metadata?.ResolveToken(i.Token) as TypeDef;
        return new LiveType
        {
            Handle = type, File = file, Def = def, Name = LiveType.Spell(def?.ReflectionFullName ?? i.Name, [.. i.Arguments.Select(a => TypeOf(a).Name)]),
            FindBase = () => { try { return i.Base == 0 ? null : TypeOf(i.Base); } catch (DebuggerException) { return null; } },
        };
    });

    protected override LiveType? Owner(string thread, int level) => TypeOf(PlaceOf(At(thread, level).Method).Type);

    long TypeId(long assembly, TypeDef def) => Known(typeIds, (assembly, def.MDToken.Raw), () => Wire.Try(About.Assembly, 5, With.Id(assembly).Text(def.ReflectionFullName).Bool(false)) is { Error: 0 } r ? r.Id() : 0);

    protected override LiveType? Find(LoadedFile file, TypeDef def) => def.HasGenericParameters || TypeId((long)file.Handle, def) is not (not 0 and var id) ? null : TypeOf(id);

    long MethodId(long type, uint token)
    {
        var known = Known(methods, type, () => Wire.Ask(About.Type, 2, With.Id(type)).Ids().DistinctBy(m => PlaceOf(m).Token).ToDictionary(m => PlaceOf(m).Token));
        return known.TryGetValue(token, out long id) ? id : throw new DebuggerException("Mono doesn't find the method.");
    }

    IReadOnlyList<FieldInfo> FieldsOf(long type) => Known(fields, type, () =>
    {
        var r = Wire.Ask(About.Type, 3, With.Id(type));
        var found = new List<FieldInfo>();
        for (int i = 0, count = r.Int(); i < count; i++)
        {
            var (id, name, _, attributes) = (r.Id(), r.Text(), r.Id(), r.Int());
            found.Add(new(id, name, (attributes & 0x10) != 0));
        }
        return (IReadOnlyList<FieldInfo>)found;
    });

    /// <summary>Protected programs can have many fields of one name, so the position counts.</summary>
    FieldInfo FieldOf(LiveType declaring, FieldDef field)
    {
        var all = FieldsOf((long)declaring.Handle);
        int at = field.DeclaringType.Fields.IndexOf(field);
        if (all.Count == field.DeclaringType.Fields.Count && all[at].Name == field.Name) return all[at];
        return all.FirstOrDefault(f => f.Name == field.Name) ?? throw new DebuggerException("Mono doesn't find the field.");
    }

    // ---------- values ----------

    /// <param name="Outer">As it is stored: for a boxed value the id of the box.</param>
    /// <param name="Inner">The value itself.</param>
    sealed class MonoValue : LiveValue
    {
        readonly MonoSession session;
        readonly Action<Raw>? replace;
        public Raw Outer { get; }
        public Raw Inner { get; }
        /// <summary>Writes the inside of a struct back.</summary>
        public Action<Raw>? Write { get; }

        public MonoValue(MonoSession session, Raw outer, Raw inner, Action<Raw>? replace, Action<Raw>? write, LiveKind kind, LiveType? type, object? plain = null, int[]? bounds = null) =>
            (this.session, Outer, Inner, this.replace, Write, Kind, Type, Plain, Bounds) = (session, outer, inner, replace, write, kind, type, plain, bounds ?? []);

        public override LiveValue Item(int position) => session.ItemOf(this, position);
        public override void Set(LiveValue value) => (replace ?? throw new DebuggerException("This can't be changed."))(session.Encode(Outer, value));
    }

    LiveValue ItemOf(MonoValue array, int position)
    {
        if (array.Kind != LiveKind.Array) throw new DebuggerException("It isn't an array.");
        if (position < 0 || position >= array.Length) throw new DebuggerException($"{position} is outside of the array.");
        MonoWire.Writer Where() => With.Id(array.Inner.Id).Int(position).Int(1);
        return Make(Wire.Ask(About.Array, 2, Where()).Value(), v => Accept(Wire.Try(About.Array, 3, Where().Value(v))));
    }

    MonoWire.Writer Place(long of, params long[] ids)
    {
        var w = With.Id(of).Int(ids.Length);
        foreach (var id in ids) w.Id(id);
        return w;
    }

    /// <param name="store">Puts another value in its place, or null if that can't be.</param>
    LiveValue Make(Raw raw, Action<Raw>? store)
    {
        if (raw.Tag == Tag.Null) return new MonoValue(this, raw, raw, store, null, LiveKind.Null, null);
        if (raw.Tag is Tag.Void) return LiveValue.None("nothing");
        if (raw.Tag is Tag.Type or Tag.Outer) return LiveValue.None("Mono doesn't show this one");
        var (inner, write) = (raw, store);
        if (raw.Tag == Tag.Object)
        {
            long type = Wire.Ask(About.Object, 1, With.Id(raw.Id)).Id();
            var info = Info(type);
            if (!info.IsStruct)
            {
                if (info.Rank > 0)
                {
                    var r = Wire.Ask(About.Array, 1, With.Id(raw.Id));
                    var bounds = new int[r.Int()];
                    for (int i = 0; i < bounds.Length; i++) { bounds[i] = r.Int(); r.Int(); }
                    return new MonoValue(this, raw, raw, store, null, LiveKind.Array, TypeOf(type), null, bounds);
                }
                if (info.Name == "System.String")
                {
                    var r = Wire.Ask(About.Text, 1, With.Id(raw.Id));
                    return new MonoValue(this, raw, raw, store, null, LiveKind.Plain, null, Wire.Version >= 241 && r.Byte() == 1 ? r.WideText() : r.Text());
                }
                return new MonoValue(this, raw, raw, store, null, LiveKind.Object, TypeOf(type));
            }
            // In a box
            long[] own = [.. FieldsOf(type).Where(f => !f.IsStatic).Select(f => f.Id)];
            var content = Wire.Ask(About.Object, 2, Place(raw.Id, own));
            Raw[] parts = [.. own.Select(_ => content.Value())];
            bool simple = info.IsPrimitive && !info.IsEnum && parts.Length == 1;
            inner = simple ? parts[0] : new(Tag.Struct) { Id = type, Fields = parts };
            write = v =>
            {
                var w = Place(raw.Id, own);
                foreach (var f in simple ? [v] : v.Fields) w.Value(f);
                Accept(Wire.Try(About.Object, 6, w));
            };
        }
        if (inner.Tag != Tag.Struct) return new MonoValue(this, raw, inner, store, write, LiveKind.Plain, null, inner.Plain);
        var its = TypeOf(inner.Id);
        if (IsBoxedNumber(inner)) return new MonoValue(this, raw, inner, store, null, LiveKind.Plain, null, inner.Fields[0].Plain);
        if (Info(inner.Id).IsEnum) return new MonoValue(this, raw, inner, store, write, LiveKind.Plain, its, inner.Fields[0].Plain);
        if (IsNullable(inner))
        {
            var (has, value) = Halves(inner);
            if (inner.Fields[has].Plain is not true) return new MonoValue(this, raw, inner, store, write, LiveKind.Null, its);
            return Make(inner.Fields[value], write is null ? null : v => { inner.Fields[value] = v; write(inner); });
        }
        return Decode(inner) is { } plain ? new MonoValue(this, raw, inner, store, write, LiveKind.Plain, its, plain) : new MonoValue(this, raw, inner, store, write, LiveKind.Object, its);
    }

    /// <summary>What an object variable with a number in it looks like in newer versions.</summary>
    bool IsBoxedNumber(Raw v) => v.Tag == Tag.Struct && v.Fields.Length == 1 && Info(v.Id) is { IsPrimitive: true, IsEnum: false };

    bool IsNullable(Raw v) => v.Tag == Tag.Struct && v.Fields.Length == 2 && Info(v.Id).Name == "System.Nullable`1";

    /// <summary>Where a Nullable keeps whether it has a value, and the value.</summary>
    (int Has, int Value) Halves(Raw v) => FieldsOf(v.Id).Where(f => !f.IsStatic).First().Name.StartsWith("has", StringComparison.OrdinalIgnoreCase) ? (0, 1) : (1, 0);

    /// <summary>The names of a struct's fields, the same for all versions of the base library.</summary>
    List<string> Names(Raw v) => [.. FieldsOf(v.Id).Where(f => !f.IsStatic).Select(f => f.Name.Replace("m_", "").TrimStart('_').ToLowerInvariant())];

    object? Decode(Raw v)
    {
        var name = Info(v.Id).Name;
        if (name is not ("System.Decimal" or "System.DateTime" or "System.TimeSpan" or "System.Guid" or "System.IntPtr" or "System.UIntPtr")) return null;
        var names = Names(v);
        object? Part(string part) => names.IndexOf(part) is >= 0 and var i && i < v.Fields.Length ? v.Fields[i].Plain : null;
        try
        {
            switch (name)
            {
                case "System.IntPtr": return v.Fields[0].Plain is nint n ? n : null;
                case "System.UIntPtr": return v.Fields[0].Plain switch { nuint u => u, nint p => unchecked((nuint)p), _ => null };
                case "System.TimeSpan": return Part("ticks") is long ticks ? new TimeSpan(ticks) : null;
                case "System.DateTime": return Part("datedata") is ulong data ? DateTime.FromBinary(unchecked((long)data)) : null;
                case "System.Decimal":
                    int Bits(string part) => Part(part) switch { int i => i, uint u => unchecked((int)u), _ => 0 };
                    if (Part("flags") is null) return null;
                    return Part("lo64") is ulong low ? new decimal([unchecked((int)low), unchecked((int)(low >> 32)), Bits("hi32"), Bits("flags")]) : new decimal([Bits("lo"), Bits("mid"), Bits("hi"), Bits("flags")]);
                default:
                    byte B(string part) => (byte)Part(part)!;
                    return new Guid((int)Part("a")!, (short)Part("b")!, (short)Part("c")!, B("d"), B("e"), B("f"), B("g"), B("h"), B("i"), B("j"), B("k"));
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidCastException or NullReferenceException) { return null; }
    }

    static Type Clr(Tag tag) => tag switch
    {
        Tag.Bool => typeof(bool), Tag.Char => typeof(char), Tag.I1 => typeof(sbyte), Tag.U1 => typeof(byte), Tag.I2 => typeof(short), Tag.U2 => typeof(ushort), Tag.I4 => typeof(int), Tag.U4 => typeof(uint),
        Tag.I8 => typeof(long), Tag.U8 => typeof(ulong), Tag.R4 => typeof(float), Tag.R8 => typeof(double), Tag.U => typeof(nuint), _ => typeof(nint),
    };

    static Raw Number(Tag tag, object? plain) => new(tag, LiveValue.Fit(plain, Clr(tag)));

    /// <summary>A value in the form of what is there now.</summary>
    Raw Encode(Raw old, LiveValue value)
    {
        if (old.Tag is Tag.Object or Tag.Null || IsBoxedNumber(old))
            return value switch
            {
                { Kind: LiveKind.Null } => new(Tag.Null),
                MonoValue { Outer.Tag: Tag.Object } known => known.Outer,
                { Plain: string text } => NewText(text),
                _ => throw new DebuggerException($"{value.Text} can't be stored here."),
            };
        if (old.Tag != Tag.Struct) return Number(old.Tag, value.Plain);
        if (value is MonoValue same && same.Inner.Tag == Tag.Struct && same.Inner.Id == old.Id) return same.Inner;
        if (IsNullable(old))
        {
            var (has, at) = Halves(old);
            Raw[] parts = [.. old.Fields];
            parts[has] = new(Tag.Bool, value.Kind != LiveKind.Null);
            if (value.Kind != LiveKind.Null) parts[at] = Encode(parts[at], value);
            return old with { Fields = parts };
        }
        if (Info(old.Id).IsEnum) return old with { Fields = [Number(old.Fields[0].Tag, value.Plain)] };
        if (Decode(old) is { } now)
        {
            var (plain, names) = (LiveValue.Fit(value.Plain, now.GetType()), Names(old));
            Raw Part(int i)
            {
                object? part = (plain, names[i]) switch
                {
                    (TimeSpan t, "ticks") => t.Ticks,
                    (DateTime d, "datedata") => d.ToBinary(),
                    (decimal m, var n) => decimal.GetBits(m) is var b && n switch { "flags" => b[3], "hi" or "hi32" => b[2], "mid" => b[1], "lo" => b[0], "lo64" => (long)(uint)b[1] << 32 | (uint)b[0], _ => (object?)null } is { } bits ? bits : null,
                    (nint or nuint, _) => plain,
                    _ => null,
                };
                return part is null ? throw new DebuggerException("This can't be changed.") : new(old.Fields[i].Tag, Same(part, Clr(old.Fields[i].Tag)));
            }
            return old with { Fields = [.. old.Fields.Select((_, i) => Part(i))] };
        }
        throw new DebuggerException($"{value.Text} can't be stored in a {TypeOf(old.Id).Name}.");
    }

    /// <summary>The same bits as another type of number.</summary>
    static object Same(object value, Type wanted)
    {
        long bits = value switch { nint n => n, nuint u => unchecked((long)u), int i => i, _ => Convert.ToInt64(value) };
        return unchecked(wanted == typeof(uint) ? (uint)bits : wanted == typeof(int) ? (int)bits : wanted == typeof(ulong) ? (ulong)bits : wanted == typeof(nint) ? (nint)bits : wanted == typeof(nuint) ? (nuint)bits : (object)bits);
    }

    protected override LiveValue Field(LiveValue of, LiveType declaring, FieldDef field)
    {
        if (of is not MonoValue v) throw new DebuggerException("It has nothing inside.");
        if (v.Kind == LiveKind.Null && v.Inner.Tag != Tag.Struct) throw new DebuggerException("It is null, so there is nothing inside.");
        var found = FieldOf(declaring, field);
        if (v.Inner.Tag == Tag.Struct)
        {
            int at = FieldsOf((long)declaring.Handle).Where(f => !f.IsStatic).ToList().IndexOf(found);
            if (at < 0 || at >= v.Inner.Fields.Length) throw new DebuggerException("Mono doesn't show this one");
            return Make(v.Inner.Fields[at], v.Write is not { } write ? null : x => { v.Inner.Fields[at] = x; write(v.Inner); });
        }
        if (v.Inner.Tag != Tag.Object) throw new DebuggerException("It has nothing inside.");
        return Make(Wire.Ask(About.Object, 2, Place(v.Inner.Id, found.Id)).Value(), x => Accept(Wire.Try(About.Object, 6, Place(v.Inner.Id, found.Id).Value(x))));
    }

    protected override LiveValue StaticField(LiveType declaring, FieldDef field)
    {
        var (type, id) = ((long)declaring.Handle, FieldOf(declaring, field).Id);
        return Make(Wire.Ask(About.Type, 4, Place(type, id)).Value(), x => Accept(Wire.Try(About.Type, 7, Place(type, id).Value(x))));
    }

    // ---------- calling ----------

    string lastThread = "";

    long Domain => Frames(lastThread) is [var top, ..] && Wire.Try(About.Frame, 4, With.Id(long.Parse(lastThread)).Id(top.Id)) is { Error: 0 } r ? r.Id() : Wire.Ask(About.Domain, 1).Id();

    Raw NewText(string text) => new(Tag.Object) { Id = Wire.Ask(About.Domain, 5, With.Id(Domain).Text(text)).Id() };

    protected override LiveValue Invoke(string thread, LiveType declaring, MethodDef method, LiveValue? self, IReadOnlyList<LiveValue> with)
    {
        lastThread = thread;
        long id = MethodId((long)declaring.Handle, method.MDToken.Raw);
        Raw me = new(Tag.Null);
        if (self is MonoValue known) me = method.DeclaringType.IsValueType ? known.Inner : known.Outer.Tag is Tag.Object ? known.Outer : Box(known);
        else if (self is not null) throw new DebuggerException("This has no methods to call.");
        var w = With.Id(long.Parse(thread)).Int(1 | 2).Id(id).Value(me).Int(with.Count); // no breakpoints, and only this thread moves
        for (int i = 0; i < with.Count; i++)
        {
            var (parameter, value) = (method.MethodSig.Params[i], with[i]);
            var element = parameter.RemovePinnedAndModifiers().ElementType;
            if (Clr(parameter) is { } simple && simple != typeof(string) && element != ElementType.ValueType) w.Value(Number((Tag)(byte)element, value.Plain));
            else if (value.Kind == LiveKind.Null && value is not MonoValue { Inner.Tag: Tag.Struct }) w.Value(new(Tag.Null));
            else if (value is MonoValue v) w.Value(parameter.IsValueType || v.Outer.Tag == Tag.Object ? parameter.IsValueType ? v.Inner : v.Outer : parameter is GenericSig ? v.Inner : Box(v));
            else if (value.Plain is string text) w.Value(NewText(text));
            else throw new DebuggerException($"{value.Text} can't be given to {method.Name}.");
        }
        MonoWire.Reader result;
        calling = true;
        try
        {
            var (call, answer) = Wire.Send(About.Program, 7, w);
            if (!answer.Wait(CallTime))
            {
                Wire.Try(About.Program, 9, With.Id(long.Parse(thread)).Int(call));
                answer.Wait(1500);
                throw new DebuggerException("took too long");
            }
            result = answer.Result;
        }
        catch (AggregateException e) when (e.InnerException is DebuggerException inner) { throw inner; }
        finally { calling = false; Old(); }
        if (result.Error != 0) throw new DebuggerException(result.Error is 101 or 102 ? "can't run code of the program at this point" : MonoWire.Explain(result.Error));
        bool fine = result.Byte() != 0;
        var made = Make(result.Value(), null);
        return fine ? made : throw new DebuggerException($"threw {made.TypeName}: {MessageOf(made)}");
    }

    /// <summary>A copy of a struct as an object, for methods that every object has.</summary>
    Raw Box(MonoValue v) => v.Inner.Tag == Tag.Struct
        ? new(Tag.Object) { Id = Wire.Ask(About.Domain, 7, With.Id(Domain).Id(v.Inner.Id).Value(v.Inner)).Id() }
        : throw new DebuggerException("This has no methods to call.");
}
