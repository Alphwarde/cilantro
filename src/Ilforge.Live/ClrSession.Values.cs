using System.Runtime.InteropServices;
using ClrDebug;
using dnlib.DotNet;
using Ilforge.Debug;

namespace Ilforge.Live;

// Reading and changing what the program has in memory, and calling its methods
public sealed partial class ClrSession
{
    readonly List<CorDebugHandleValue> kept = []; // what called methods returned, until the program goes on
    readonly ManualResetEventSlim called = new();
    readonly Dictionary<string, (int Generation, IReadOnlyList<Spot> Spots)> walks = [];
    string lastThread = "";
    volatile bool calling;
    bool threw;

    CorDebugThread? ThreadWith(string id) => process?.Threads.FirstOrDefault(t => Id(t) == id);

    protected override IReadOnlyList<Spot> Walk(string thread) => Safe<IReadOnlyList<Spot>>(() =>
    {
        lastThread = thread;
        lock (walks)
        {
            if (walks.TryGetValue(thread, out var known) && known.Generation == generation) return known.Spots;
            var spots = new List<Spot>();
            foreach (var chain in ThreadWith(thread)?.Chains ?? [])
            {
                if (!chain.IsManaged) continue;
                foreach (var frame in chain.Frames)
                {
                    if (frame is not CorDebugILFrame il) continue;
                    try { spots.Add(new(FileWith((long)il.Function.Module.BaseAddress), (uint)il.FunctionToken, il.IP.pnOffset, il)); }
                    catch (DebugException) { } // made while the program runs, without a method in a file
                }
            }
            walks[thread] = (generation, spots);
            return spots;
        }
    });

    CorDebugILFrame Frame(string thread, int level) => Walk(thread).ElementAtOrDefault(level)?.Handle as CorDebugILFrame ?? throw new DebuggerException("The method has ended.");

    protected override IReadOnlyList<(string, string)> ListThreads() => Safe<IReadOnlyList<(string, string)>>(() => [.. process!.Threads.Select((t, i) =>
    {
        string? name = null;
        try { var it = Make(() => t.Object); name = it.Type?.Def?.Fields.FirstOrDefault(f => f.Name == "_name") is { } field ? Field(it, it.Type, field).Plain as string : null; }
        catch (Exception e) when (e is DebugException or DebuggerException) { }
        return (Id(t), name ?? (child?.Id == t.Id || target == t.Id ? "Main thread" : ""));
    })]);

    protected override LiveValue Argument(string thread, int level, int index) => Make(() => Frame(thread, level).GetArgument(index));
    protected override LiveValue Local(string thread, int level, int index) => Make(() => Frame(thread, level).GetLocalVariable(index));
    protected override int CountLocals(string thread, int level) => Safe(() => Frame(thread, level).LocalVariables.Length);
    protected override LiveValue Exception(string thread) => Make(() => ThreadWith(thread)!.CurrentException);

    // ---------- types ----------

    LiveType TypeOf(CorDebugType t)
    {
        switch (t.Type)
        {
            case CorElementType.SZArray: return new() { Handle = t, Name = TypeOf(t.FirstTypeParameter).Name + "[]" };
            case CorElementType.Array: return new() { Handle = t, Name = $"{TypeOf(t.FirstTypeParameter).Name}[{new string(',', t.Rank - 1)}]" };
            case CorElementType.ByRef: return TypeOf(t.FirstTypeParameter);
            case CorElementType.Ptr: return new() { Handle = t, Name = TypeOf(t.FirstTypeParameter).Name + "*" };
            case CorElementType.FnPtr: return new() { Handle = t, Name = "delegate*" };
            case CorElementType.Void: return new() { Handle = t, Name = "void" };
        }
        CorDebugClass c;
        try { c = t.Class; }
        catch (DebugException) { return new() { Handle = t, Name = Simple(t.Type) is { } simple ? LiveType.Spell(simple.FullName!, []) : t.Type == CorElementType.Object ? "object" : t.Type == CorElementType.String ? "string" : t.Type.ToString() }; } // a simple type
        var file = FileWith((long)c.Module.BaseAddress);
        var def = file?.Metadata?.ResolveToken((uint)c.Token) as TypeDef;
        var arguments = t.TypeParameters.Select(p => TypeOf(p).Name).ToList();
        return new()
        {
            Handle = t, File = file, Def = def, Name = def is null ? $"0x{(uint)c.Token:X8}" : LiveType.Spell(def.ReflectionFullName, arguments),
            FindBase = () => { try { return t.Base is { } b ? TypeOf(b) : null; } catch (Exception e) when (e is DebugException or NullReferenceException) { return null; } },
        };
    }

    static CorElementType Element(TypeDef def) => def.IsValueType ? CorElementType.ValueType : CorElementType.Class;

    protected override LiveType? Owner(string thread, int level) => Safe(() =>
    {
        var frame = Frame(thread, level);
        var owner = frame.Function.Class;
        if (FileWith((long)owner.Module.BaseAddress)?.Metadata?.ResolveToken((uint)owner.Token) is not TypeDef def) return null;
        var arguments = frame.TypeParameters.Take(def.GenericParameters.Count).Select(p => p.Raw).ToArray();
        return TypeOf(owner.GetParameterizedType(Element(def), arguments.Length, arguments));
    });

    protected override LiveType? Find(LoadedFile file, TypeDef def)
    {
        if (def.HasGenericParameters || !modules.TryGetValue((long)file.Handle, out var module)) return null;
        try { return TypeOf(module.GetClassFromToken((mdTypeDef)def.MDToken.Raw).GetParameterizedType(Element(def), 0, [])); }
        catch (DebugException) { return null; }
    }

    // ---------- values ----------

    /// <param name="Get">Finds it in the program again. What the runtime gave out is worth nothing after the program ran.</param>
    sealed class ClrValue : LiveValue
    {
        readonly ClrSession session;
        public Func<CorDebugValue> Get { get; }

        public ClrValue(ClrSession session, Func<CorDebugValue> get, LiveKind kind, LiveType? type, object? plain = null, int[]? bounds = null) =>
            (this.session, Get, Kind, Type, Plain, Bounds) = (session, get, kind, type, plain, bounds ?? []);

        public override LiveValue Item(int position) => session.Make(() => (Unwrap(Get()) as CorDebugArrayValue ?? throw new DebuggerException("It isn't an array.")).GetElementAtPosition(position));
        public override void Set(LiveValue value) => session.Store(this, value);
    }

    /// <returns>What it refers to, or null.</returns>
    static CorDebugValue? Unwrap(CorDebugValue v)
    {
        while (true)
        {
            if (v is CorDebugReferenceValue r)
            {
                if (r.IsNull) return null;
                if (r.Type is CorElementType.Ptr or CorElementType.FnPtr) return r;
                v = r.Dereference();
            }
            else if (v is CorDebugBoxValue b) v = b.Object;
            else return v;
        }
    }

    static unsafe byte[] Bytes(CorDebugValue v)
    {
        var bytes = new byte[v.Size];
        fixed (byte* p = bytes) new CorDebugGenericValue((ICorDebugGenericValue)v.Raw).GetValue((nint)p);
        return bytes;
    }

    static unsafe void Write(CorDebugValue v, byte[] bytes)
    {
        if (v.Size != bytes.Length) throw new DebuggerException("It has another size.");
        fixed (byte* p = bytes) new CorDebugGenericValue((ICorDebugGenericValue)v.Raw).SetValue((nint)p);
    }

    static Type? Simple(string? name) => name switch
    {
        "System.Boolean" => typeof(bool), "System.Char" => typeof(char), "System.SByte" => typeof(sbyte), "System.Byte" => typeof(byte), "System.Int16" => typeof(short), "System.UInt16" => typeof(ushort),
        "System.Int32" => typeof(int), "System.UInt32" => typeof(uint), "System.Int64" => typeof(long), "System.UInt64" => typeof(ulong), "System.Single" => typeof(float), "System.Double" => typeof(double),
        "System.IntPtr" => typeof(nint), "System.UIntPtr" => typeof(nuint), "System.Decimal" => typeof(decimal), "System.DateTime" => typeof(DateTime), "System.TimeSpan" => typeof(TimeSpan), "System.Guid" => typeof(Guid),
        _ => null,
    };

    static Type? Simple(CorElementType t) => t switch
    {
        CorElementType.Boolean => typeof(bool), CorElementType.Char => typeof(char), CorElementType.I1 => typeof(sbyte), CorElementType.U1 => typeof(byte), CorElementType.I2 => typeof(short), CorElementType.U2 => typeof(ushort),
        CorElementType.I4 => typeof(int), CorElementType.U4 => typeof(uint), CorElementType.I8 => typeof(long), CorElementType.U8 => typeof(ulong), CorElementType.R4 => typeof(float), CorElementType.R8 => typeof(double),
        CorElementType.I => typeof(nint), CorElementType.U => typeof(nuint), _ => null,
    };

    /// <summary>How a value looks here: its own type for simple ones, the number's for an enum.</summary>
    static Type? Simple(CorDebugValue v, LiveType? type) => Simple(v.Type) ?? (type is { IsEnum: true } e ? Clr(e.Def!.GetEnumUnderlyingType()) : Simple(type?.Def?.ReflectionFullName));

    static object Decode(byte[] bytes, Type type)
    {
        T Read<T>() where T : struct => MemoryMarshal.Read<T>(bytes);
        if (type == typeof(bool)) return bytes[0] != 0;
        if (type == typeof(char)) return Read<char>();
        if (type == typeof(sbyte)) return Read<sbyte>();
        if (type == typeof(byte)) return bytes[0];
        if (type == typeof(short)) return Read<short>();
        if (type == typeof(ushort)) return Read<ushort>();
        if (type == typeof(int)) return Read<int>();
        if (type == typeof(uint)) return Read<uint>();
        if (type == typeof(long)) return Read<long>();
        if (type == typeof(ulong)) return Read<ulong>();
        if (type == typeof(float)) return Read<float>();
        if (type == typeof(double)) return Read<double>();
        if (type == typeof(nint)) return Read<nint>();
        if (type == typeof(nuint)) return Read<nuint>();
        if (type == typeof(decimal)) return Read<decimal>();
        if (type == typeof(DateTime)) return Read<DateTime>();
        if (type == typeof(TimeSpan)) return Read<TimeSpan>();
        return Read<Guid>();
    }

    static byte[] Encode(object value) => value switch
    {
        bool b => [b ? (byte)1 : (byte)0], char c => BitConverter.GetBytes(c), sbyte n => [unchecked((byte)n)], byte n => [n], short n => BitConverter.GetBytes(n), ushort n => BitConverter.GetBytes(n),
        int n => BitConverter.GetBytes(n), uint n => BitConverter.GetBytes(n), long n => BitConverter.GetBytes(n), ulong n => BitConverter.GetBytes(n), float n => BitConverter.GetBytes(n), double n => BitConverter.GetBytes(n),
        nint n => BitConverter.GetBytes((long)n)[..IntPtr.Size], nuint n => BitConverter.GetBytes((ulong)n)[..IntPtr.Size],
        decimal n => MemoryMarshal.AsBytes([n]).ToArray(), DateTime n => MemoryMarshal.AsBytes([n]).ToArray(), TimeSpan n => MemoryMarshal.AsBytes([n]).ToArray(), Guid n => MemoryMarshal.AsBytes([n]).ToArray(),
        _ => throw new DebuggerException($"{LiveValue.Show(value)} can't be written."),
    };

    LiveValue Make(Func<CorDebugValue> get) => Safe(() =>
    {
        var outer = get();
        var v = Unwrap(outer);
        LiveType? Exact(CorDebugValue x) { try { return x.ExactType is { } t ? TypeOf(t) : null; } catch (DebugException) { return null; } }
        if (v is null) return new ClrValue(this, get, LiveKind.Null, Exact(outer));
        if (v is CorDebugReferenceValue pointer) return new ClrValue(this, get, LiveKind.Plain, Exact(pointer), (nint)pointer.Value);
        if (v is CorDebugStringValue s) return new ClrValue(this, get, LiveKind.Plain, null, s.Length == 0 ? "" : s.GetString(s.Length));
        var type = Exact(v);
        if (v is CorDebugArrayValue a) return new ClrValue(this, get, LiveKind.Array, type, null, a.GetDimensions(a.Rank));
        if (Simple(v, type) is { } simple) return new ClrValue(this, get, LiveKind.Plain, type, Decode(Bytes(v), simple));
        if (type?.Def?.ReflectionFullName == "System.Nullable`1")
        {
            FieldDef Part(string name) => type.Def.Fields.First(f => f.Name == name);
            var whole = new ClrValue(this, get, LiveKind.Object, type);
            return Field(whole, type, Part("hasValue")).Plain is true ? Field(whole, type, Part("value")) : new ClrValue(this, get, LiveKind.Null, type);
        }
        return new ClrValue(this, get, LiveKind.Object, type);
    });

    protected override LiveValue Field(LiveValue of, LiveType declaring, FieldDef field) => of is not ClrValue v ? throw new DebuggerException("It has nothing inside.") :
        Make(() => (Unwrap(v.Get()) as CorDebugObjectValue ?? throw new DebuggerException("It is null, so there is nothing inside.")).GetFieldValue(((CorDebugType)declaring.Handle).Class.Raw, (mdFieldDef)field.MDToken.Raw));

    protected override LiveValue StaticField(LiveType declaring, FieldDef field) => Make(() =>
        ((CorDebugType)declaring.Handle).GetStaticFieldValue((mdFieldDef)field.MDToken.Raw, (Walk(lastThread).FirstOrDefault()?.Handle as CorDebugILFrame)?.Raw));

    void Store(ClrValue into, LiveValue value) => Safe(() =>
    {
        CorDebugValue Target()
        {
            var t = into.Get();
            while (t.Type == CorElementType.ByRef) t = ((CorDebugReferenceValue)t).Dereference();
            return t;
        }
        var target = Target();
        if (target is CorDebugReferenceValue reference && target.Type is not (CorElementType.Ptr or CorElementType.FnPtr))
        {
            if (value.Kind == LiveKind.Null) { reference.Value = 0; return; }
            if (value is not ClrValue && value.Plain is not string) throw new DebuggerException($"{value.Text} can't be stored in a {into.TypeName}.");
            string[] Line(LiveValue v) => v.Plain is string ? ["string"] : [.. (v.Type?.Line ?? []).Select(t => t.Name).Where(n => n is not ("object" or "System.ValueType"))];
            var (old, mine) = (Line(into), Line(value));
            if (old.Length > 0 && into.Type?.Def?.IsInterface != true && !old.Intersect(mine).Any()) throw new DebuggerException($"A {value.TypeName} can't be stored in a {into.TypeName}.");
            var from = value is ClrValue known ? known.Get : NewString((string)value.Plain!);
            if (from() is not CorDebugReferenceValue source) throw new DebuggerException($"A {value.TypeName} can't be stored here.");
            ((CorDebugReferenceValue)Target()).Value = source.Value;
            return;
        }
        if (into.Type?.Def?.ReflectionFullName == "System.Nullable`1") throw new DebuggerException("An empty nullable can't be filled.");
        var place = Unwrap(target)!;
        if (Simple(place, into.Type) is { } simple) Write(place, Encode(LiveValue.Fit(value.Plain, simple)));
        else if (value is ClrValue same && same.TypeName == into.TypeName) Write(place, Bytes(Unwrap(same.Get())!));
        else throw new DebuggerException($"{value.Text} can't be stored in a {into.TypeName}.");
    });

    // ---------- calling ----------

    /// <summary>Lets one thread run something, until it is done. Gives the way to what came out.</summary>
    Func<CorDebugValue>? Call(string thread, Action<CorDebugEval> start)
    {
        var on = ThreadWith(thread) ?? throw new DebuggerException("The thread has ended.");
        CorDebugEval eval;
        lock (sync)
        {
            if (disposed || running || !Alive) throw new DebuggerException("The program is running.");
            eval = on.CreateEval();
            start(eval);
            (threw, calling, running) = (false, true, true);
            called.Reset();
            generation++;
            process!.SetAllThreadsDebugState(CorDebugThreadState.THREAD_SUSPEND, on.Raw);
            process.Continue(false);
        }
        bool done = called.Wait(CallTime);
        if (!done)
        {
            foreach (var abort in new Action[] { eval.Abort, eval.RudeAbort })
            {
                try { abort(); } catch (DebugException) { }
                if (called.Wait(1500)) break;
            }
        }
        lock (sync)
        {
            calling = false;
            if (!Alive || disposed) throw new DebuggerException("The program has ended.");
            if (running) { process!.Stop(0); running = false; } // it can't be ended, so leave it where it is
            generation++;
            process!.SetAllThreadsDebugState(CorDebugThreadState.THREAD_RUN, null);
        }
        if (!done) throw new DebuggerException("took too long");
        CorDebugValue? result;
        try { result = eval.Result; } catch (DebugException) when (!threw) { return null; }
        if (result is null) return null;
        Func<CorDebugValue> get;
        if (result is CorDebugHandleValue handle) { kept.Add(handle); get = () => handle; }
        else if (result is CorDebugReferenceValue { IsNull: false } r && r.Dereference() is CorDebugHeapValue heap) { var strong = heap.CreateHandle(CorDebugHandleType.HANDLE_STRONG); kept.Add(strong); get = () => strong; }
        else get = () => result;
        if (!threw) return get;
        var thrown = Make(get);
        throw new DebuggerException($"threw {thrown.TypeName}: {MessageOf(thrown)}");
    }

    Func<CorDebugValue> NewString(string text) => Call(lastThread, e => e.NewString(text)) ?? throw new DebuggerException("The text could not be made.");

    protected override LiveValue Invoke(string thread, LiveType declaring, MethodDef method, LiveValue? self, IReadOnlyList<LiveValue> with) => Safe(() =>
    {
        lastThread = thread;
        if (declaring.File is not { } file) throw new DebuggerException("Its file isn't there.");
        var ready = new List<Func<CorDebugEval, CorDebugValue>>();
        if (self is ClrValue me) ready.Add(_ => method.DeclaringType.IsValueType ? Unwrap(me.Get())! : me.Get());
        else if (self is not null) throw new DebuggerException("This has no methods to call.");
        for (int i = 0; i < with.Count; i++)
        {
            var parameter = method.MethodSig.Params[i];
            var value = with[i];
            if (value is ClrValue known && (known.Kind != LiveKind.Plain || known.Plain is string || Clr(parameter) is null || LiveType.Spell(parameter) == known.TypeName)) ready.Add(_ => known.Kind == LiveKind.Null ? known.Get() : Clr(parameter) is not null && known.Plain is not string ? Unwrap(known.Get())! : known.Get());
            else if (value.Kind == LiveKind.Null) ready.Add(e => e.CreateValue(CorElementType.Class, null));
            else if (value.Plain is string text) { var made = NewString(text); ready.Add(_ => made()); }
            else if (Clr(parameter) is { } wanted && parameter.RemovePinnedAndModifiers().ElementType is var element && element != ElementType.ValueType)
            {
                var bytes = Encode(LiveValue.Fit(value.Plain, wanted));
                ready.Add(e => { var made = e.CreateValue((CorElementType)(int)element, null); Write(made, bytes); return made; });
            }
            else throw new DebuggerException($"{value.Text} can't be given to {method.Name}.");
        }
        var function = modules[(long)file.Handle].GetFunctionFromToken((mdMethodDef)method.MDToken.Raw);
        var types = ((CorDebugType)declaring.Handle).TypeParameters.Select(t => t.Raw).ToArray();
        var result = Call(thread, e => e.CallParameterizedFunction(function.Raw, types.Length, types, ready.Count, [.. ready.Select(r => r(e).Raw)]));
        return result is null || method.ReturnType.ElementType == ElementType.Void ? LiveValue.None("nothing") : Make(result);
    });
}
