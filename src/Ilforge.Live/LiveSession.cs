using Ilforge.Debug;

namespace Ilforge.Live;

/// <summary>Something that stopped the program.</summary>
public abstract record Happening(string Thread)
{
    public sealed record Exited(int? Code) : Happening("");
    public sealed record Paused(string Thread) : Happening(Thread);
    public sealed record AskedToStop(string Thread) : Happening(Thread);
    public sealed record Hit(string Thread, LoadedFile File, uint Method, int Offset) : Happening(Thread);
    public sealed record Stepped(string Thread) : Happening(Thread);
    public sealed record Threw(string Thread, string Name, string Message, bool Unhandled) : Happening(Thread);
}

/// <summary>A method that is running. Handle is the engine's.</summary>
public sealed record Spot(LoadedFile? File, uint Method, int Offset, object Handle);

/// <summary>
/// Debugs a running .NET program and shows it as decompiled C#. What is the same for every runtime is here; an engine
/// underneath talks to the runtime itself. One caller at a time, except for Interrupt, Break, Delete and Dispose.
/// </summary>
public abstract partial class LiveSession : IDisposable
{
    sealed class Point
    {
        public required int Number { get; init; }
        public required string Path { get; init; }
        public required uint Method { get; init; }
        public required int Offset { get; init; }
        public string? Condition { get; init; }
        public bool IsEntry { get; init; }
        public bool IsStep { get; init; } // only until the step is over
        public List<object> Planted { get; } = [];
    }

    sealed record Plan(Step Step, string Thread, LoadedFile? File, uint Method, CodeRange? Range, bool Awaits);

    readonly List<Point> points = [];  // locked while it changes
    readonly List<LoadedFile> loaded = []; // the same
    readonly HashSet<string> refused = [];
    int lastPoint;
    Plan? plan;
    string thread = ""; // the one being looked at
    string stopped = "";
    bool throwing;      // stopped at an exception
    volatile bool interrupt; // someone wants it to pause

    protected Action<string> Say { get; }

    protected LiveSession(Action<string>? say) => Say = say ?? (_ => { });

    /// <summary>Exceptions to stop at as soon as they are thrown. "*" is all of them.</summary>
    public HashSet<string> Catches { get; } = [];
    public bool Alive { get; protected set; }
    /// <summary>It was running before, and goes on when debugging ends.</summary>
    public abstract bool IsAttached { get; }

    // ---------- what an engine does ----------

    /// <summary>Starts, attaches or connects. Then the program runs, up to the first thing that stops it.</summary>
    protected abstract void Begin();
    protected abstract Happening Next();
    protected abstract void Resume();
    protected abstract void Suspend();
    /// <summary>Runs until the thread leaves a piece of the current method's IL. Out ignores the piece.</summary>
    protected abstract void StepOnce(string thread, Step step, int from, int to);
    protected abstract void CancelStep();
    protected abstract object Plant(LoadedFile file, uint method, int offset);
    protected abstract void Unplant(object planted);
    protected abstract IReadOnlyList<Spot> Walk(string thread);
    protected abstract IReadOnlyList<(string Id, string Name)> ListThreads();
    protected abstract void Jump(string thread, Spot spot, int offset);
    /// <summary>The decompiled copy of a file, if its code can be looked into.</summary>
    protected abstract DebugCopy? CopyOf(string path);

    protected abstract LiveValue Argument(string thread, int level, int index);
    protected abstract LiveValue Local(string thread, int level, int index);
    protected abstract int CountLocals(string thread, int level);
    protected abstract LiveValue Exception(string thread);
    /// <summary>The type whose code runs in a frame, with its generic arguments.</summary>
    protected abstract LiveType? Owner(string thread, int level);
    protected abstract LiveType? Find(LoadedFile file, dnlib.DotNet.TypeDef type);
    protected abstract LiveValue Field(LiveValue of, LiveType declaring, dnlib.DotNet.FieldDef field);
    protected abstract LiveValue StaticField(LiveType declaring, dnlib.DotNet.FieldDef field);
    /// <summary>Runs a method of the program in the stopped thread.</summary>
    protected abstract LiveValue Invoke(string thread, LiveType declaring, dnlib.DotNet.MethodDef method, LiveValue? self, IReadOnlyList<LiveValue> with);

    public abstract void Dispose();

    protected bool Wants(string exception) => Catches.Contains("*") || Catches.Contains(exception);

    /// <summary>The engine calls this for every file, before any of its code runs.</summary>
    protected void Add(LoadedFile file)
    {
        lock (points)
        {
            loaded.Add(file);
            foreach (var p in points.Where(p => SamePath(p.Path, file.Path))) TryPlant(p, file);
        }
    }

    protected void Remove(LoadedFile file) { lock (points) loaded.Remove(file); }

    protected LoadedFile? FileWith(object handle) { lock (points) return loaded.FirstOrDefault(f => f.Handle.Equals(handle)); }
    protected IReadOnlyList<LoadedFile> Files { get { lock (points) return [.. loaded]; } }

    protected static bool SamePath(string a, string b) => a.Equals(b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    void TryPlant(Point p, LoadedFile file)
    {
        try { p.Planted.Add(Plant(file, p.Method, p.Offset)); }
        catch (DebuggerException e) { Say($"A breakpoint in {file.Name} could not be set: {e.Message}"); }
    }

    // ---------- running ----------

    /// <param name="stayAtEntry">Stop on the first line, or as soon as possible in a program that was running already.</param>
    public Stop Run(bool stayAtEntry)
    {
        if (stayAtEntry && EntryPoint() is { } entry) lock (points) points.Add(new() { Number = ++lastPoint, Path = entry.Path, Method = entry.Method, Offset = entry.Offset, IsEntry = true });
        Begin();
        if (stayAtEntry && IsAttached || interrupt) Suspend();
        return Wait();
    }

    protected virtual (string Path, uint Method, int Offset)? EntryPoint() => null;

    public Stop Continue()
    {
        Move();
        Go(Resume);
        return Wait();
    }

    public Stop Take(Step step)
    {
        if (step is not (Step.Into or Step.Over or Step.Out)) throw new DebuggerException("Single instructions can't be stepped in .NET programs.");
        var id = thread;
        var spot = Walk(id).FirstOrDefault() ?? throw new DebuggerException("This thread is not in .NET code, so it can't be stepped.");
        var range = RangeAt(spot);
        bool awaits = step != Step.Out && range is { } r && spot.File?.Copy is { } code && Awaits(code, spot.Method, r);
        plan = new(step, id, spot.File, spot.Method, range, awaits);
        if (awaits)
            // The method returns while it waits and goes on later, maybe in another thread. Whatever line comes next is the end of the step
            foreach (var next in spot.File!.Copy!.Ranges(spot.Method).Where(x => x.Line > 0 && x.Start != range!.Value.Start)) Plant(new() { Number = 0, Path = spot.File.Path, Method = spot.Method, Offset = next.Start, IsStep = true });
        Move();
        Go(() => StepOnce(id, range is null ? Step.Out : step, range?.Start ?? 0, range?.End ?? 0));
        return Wait();
    }

    static bool Awaits(DebugCopy copy, uint method, CodeRange range) =>
        copy.Metadata.ResolveToken(method) is dnlib.DotNet.MethodDef { Body: { } body } &&
        // What it does to wait has no line, and comes after the line
        copy.Ranges(method).Where(r => r.Line > 0 && r.Start > range.Start).Select(r => r.Start).DefaultIfEmpty(int.MaxValue).Min() is var end &&
        body.Instructions.Any(i => i.Offset >= range.Start && i.Offset < end && i.Operand is dnlib.DotNet.IMethod { Name.String: "AwaitUnsafeOnCompleted" or "AwaitOnCompleted" });

    /// <summary>Null outside of the code that is shown.</summary>
    static CodeRange? RangeAt(Spot spot)
    {
        if (spot.File?.Copy?.Ranges(spot.Method) is not { Count: > 0 } ranges) return null;
        return ranges.LastOrDefault(r => r.Start <= spot.Offset) is { End: > 0 } r ? r : ranges[0];
    }

    Stop Wait()
    {
        while (true)
        {
            var h = Next();
            if (h is Happening.Exited over)
            {
                Alive = false;
                plan = null;
                var details = new MiValue();
                if (over.Code is { } code) details.Items.Add(("exit-code", new() { Text = code.ToString() }));
                return new("exited", true, details);
            }
            stopped = thread = h.Thread;
            throwing = h is Happening.Threw;
            Prepare();
            Stop? stop = h switch
            {
                Happening.Hit hit => At(hit),
                Happening.Stepped => Stepped(),
                Happening.Threw t => new("exception-received", false, Details(("exception-name", t.Name), ("exception", t.Message), ("exception-stage", t.Unhandled ? "unhandled" : "throw"))),
                Happening.AskedToStop => new("break-statement", false, MiValue.Empty),
                _ => new("signal-received", false, MiValue.Empty),
            };
            if (stop is null) continue; // it is running again
            if (plan is not null) EndStep();
            interrupt = false;
            return stop;
        }
    }

    static MiValue Details(params (string Name, string Text)[] items)
    {
        var v = new MiValue();
        foreach (var (name, text) in items) v.Items.Add((name, new() { Text = text }));
        return v;
    }

    void EndStep()
    {
        plan = null;
        CancelStep();
        List<Point> helpers;
        lock (points) { helpers = [.. points.Where(p => p.IsStep)]; points.RemoveAll(p => p.IsStep); }
        foreach (var planted in helpers.SelectMany(p => p.Planted)) Unplant(planted);
    }

    Stop? At(Happening.Hit hit)
    {
        List<Point> here;
        lock (points) here = [.. points.Where(p => SamePath(p.Path, hit.File.Path) && p.Method == hit.Method && p.Offset == hit.Offset).OrderBy(p => p.IsStep).ThenBy(p => p.IsEntry)];
        foreach (var p in here)
        {
            if (p.IsStep) { if (plan is not null) return new("end-stepping-range", false, MiValue.Empty); continue; }
            if (p.IsEntry) { Delete(p.Number); return new("entry-point-hit", false, MiValue.Empty); }
            if (p.Condition is { } condition)
                try { if (Look(condition, 0).Plain is false) continue; }
                catch (DebuggerException e) { Say($"The condition {condition} can't be checked, so it stopped: {e.Message}"); }
            return new("breakpoint-hit", false, Details(("bkptno", p.Number.ToString())));
        }
        Move();
        Go(Resume);
        return null;
    }

    /// <summary>The engine finished a step. Goes on if it isn't at a place that can be shown yet.</summary>
    Stop? Stepped()
    {
        if (plan is not { } p) { Move(); Go(Resume); return null; }
        // Mono follows an await by itself, and can come out in another thread
        if (Walk(thread).FirstOrDefault() is not { } spot) { Move(); Go(Resume); return null; }
        // It returned in order to wait. The next line comes when that is over
        if (p.Awaits && (spot.File != p.File || spot.Method != p.Method)) { Move(); Go(Resume); return null; }
        var range = RangeAt(spot);
        if (range is not { } r) { Move(); Go(() => StepOnce(thread, Step.Out, 0, 0)); return null; }
        bool sameLine = p.Step != Step.Out && spot.File == p.File && spot.Method == p.Method && p.Range is { } was && was.Start == r.Start && spot.Offset > r.Start;
        // Debug builds stop at the opening brace first, where there is nothing to see
        bool brace = spot.Offset == 0 && spot.File!.Copy!.Start(spot.Method) is { } start && start.Method == spot.Method && start.Offset > 0;
        if (r.Line > 0 && !sameLine && !brace) return new("end-stepping-range", false, MiValue.Empty);
        Move();
        Go(() => StepOnce(thread, sameLine ? p.Step : Step.Over, r.Start, r.End));
        return null;
    }

    /// <summary>Pauses the program. It may be about to move, so this is remembered until it stopped.</summary>
    public void Interrupt()
    {
        interrupt = true;
        if (Alive) try { Suspend(); } catch (DebuggerException) { }
    }

    void Go(Action move)
    {
        move();
        if (interrupt) Suspend();
    }

    /// <summary>Makes the thread go on from another place in the method it is in.</summary>
    public void SetNext(string path, uint method, int start, int end)
    {
        var spot = Walk(thread).FirstOrDefault();
        if (spot?.File is not { Copy: { } copy } file || spot.Method != method || !SamePath(file.Path, path)) throw new DebuggerException("Only a line of the method that is running right now can be next.");
        Jump(thread, spot, OffsetIn(copy, method, start, end) ?? throw new DebuggerException("There is no code here."));
        Forget();
    }

    // ---------- files ----------

    /// <summary>Decompiles files that are wanted and that the program has loaded by now.</summary>
    void Prepare()
    {
        foreach (var f in Files)
        {
            if (f.Copy is not null || refused.Contains(f.Path)) continue;
            try
            {
                if (CopyOf(f.Path) is not { } copy) continue;
                if (f.Version is { } v && copy.Metadata.Mvid != v) throw new DebuggerException($"{Path.GetFileName(f.Path)} is not the same any more as when the program started, so its code can't be shown.");
                f.Copy = copy;
            }
            catch (DebuggerException e) { refused.Add(f.Path); Say(e.Message); }
        }
    }

    /// <summary>Every .NET file the program has loaded so far.</summary>
    public IReadOnlyList<string> Loaded() => [.. Files.Select(f => f.Path).Where(p => p != "").Distinct().OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The file the program starts with, once it is loaded, or the one with the game's own code in Unity.</summary>
    public string? MainFile => Files.FirstOrDefault(f => f.Name == "Assembly-CSharp" && File.Exists(f.Path))?.Path ?? Files.FirstOrDefault(f => f.Metadata?.EntryPoint is not null)?.Path;

    // ---------- breakpoints ----------

    static int? OffsetIn(DebugCopy copy, uint method, int start, int end)
    {
        // Lines can start a little later than in other decompiled code, see DebugCopy
        var lines = copy.Ranges(method).Where(r => r.Line > 0).ToList();
        if (lines.Count == 0) return null;
        return (lines.Where(r => r.Start >= start && r.Start < end).Select(r => (int?)r.Start).FirstOrDefault() ?? lines.Where(r => r.Start <= start).Select(r => (int?)r.Start).LastOrDefault()) ?? lines[0].Start;
    }

    /// <summary>Stops at a piece of a method's IL. Null if the program doesn't use the file, or if there is no code there.</summary>
    public int? Break(string path, uint method, int start, int end, string? condition)
    {
        if (CopyOf(path) is not { } copy || OffsetIn(copy, method, start, end) is not { } offset) return null;
        if (Files.Any(f => SamePath(f.Path, path) && f.Version is { } v && v != copy.Metadata.Mvid)) return null; // was built again since
        return Plant(new() { Number = Interlocked.Increment(ref lastPoint), Path = path, Method = method, Offset = offset, Condition = condition });
    }

    int Plant(Point p)
    {
        lock (points)
        {
            points.Add(p);
            foreach (var f in loaded.Where(f => SamePath(f.Path, p.Path)).ToList()) TryPlant(p, f);
        }
        return p.Number;
    }

    public bool Delete(int number)
    {
        Point? p;
        lock (points)
        {
            p = points.FirstOrDefault(x => x.Number == number);
            if (p is null) return false;
            points.Remove(p);
        }
        if (Alive) foreach (var planted in p.Planted) Unplant(planted);
        return true;
    }

    /// <summary>The breakpoint a stop was at, from the stop's bkptno.</summary>
    public int? NumberOf(string id) => int.TryParse(id, out int n) ? n : null;

    /// <summary>Stops when this exception is thrown, even if the program handles it. "*" is every exception.</summary>
    public void Catch(string exception) => Catches.Add(exception);

    // ---------- looking ----------

    /// <summary>The program moves, and what was read from it is old.</summary>
    void Move() { Forget(); throwing = false; }

    void Forget()
    {
        variables.Clear();
        shown.Clear();
    }

    public IReadOnlyList<DotNetThread> Threads() => [.. ListThreads().Select(t => new DotNetThread(t.Id, t.Name, t.Id == thread))];

    /// <summary>Looks at another thread, until the program moves again.</summary>
    public void SelectThread(string id) => thread = ListThreads().Any(t => t.Id == id) ? id : throw new DebuggerException($"There is no thread {id}.");

    public IReadOnlyList<DotNetFrame> Frames(int most) => [.. Walk(thread).Take(most).Select((s, i) =>
    {
        var range = RangeAt(s);
        return new DotNetFrame(i, Name(s), range?.File ?? "", range?.Line ?? 0, s.Method, s.Offset, s.File?.Name ?? "") { Path = s.File?.Path };
    })];

    static string Name(Spot s)
    {
        if (s.File?.Metadata?.ResolveToken(s.Method) is not dnlib.DotNet.MethodDef m) return $"0x{s.Method:X8}";
        var type = m.DeclaringType;
        // Async methods, iterators and lambdas are known by the method they were written in
        string? written = type.Name.String is ['<', ..] && type.DeclaringType is not null && m.Name == "MoveNext" ? Inner(type.Name) : null;
        string? lambda = m.Name.String is ['<', ..] ? Inner(m.Name) + (m.Name.String.Contains(">g__") ? "." + m.Name.String.Split(">g__")[1].Split('|')[0] : " (lambda)") : null;
        while (type.Name.String is ['<', ..] && type.DeclaringType is { } outer) type = outer;
        var parameters = written is null ? $"({string.Join(", ", m.Parameters.Where(p => p.IsNormalMethodParameter).Select(p => LiveType.Spell(p.Type)))})" : "()";
        return $"{LiveType.Spell(type.ReflectionFullName, [])}.{written ?? lambda ?? m.Name.String}{parameters}";
    }

    static string Inner(string name) => name[1..Math.Max(1, name.IndexOf('>'))];
}
