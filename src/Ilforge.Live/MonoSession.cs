using System.Collections.Concurrent;
using dnlib.DotNet;
using Ilforge.Debug;

namespace Ilforge.Live;

/// <summary>
/// Debugs a program on Mono that waits for a debugger: one started with --debugger-agent, a Unity game made as a
/// development build, or the Unity editor.
/// </summary>
public sealed partial class MonoSession : LiveSession
{
    enum Kind { Start, Death, DomainCreate = 4, AssemblyLoad = 8, AssemblyUnload, Breakpoint, Step, Exception = 13, UserBreak = 15 }

    /// <summary>Something that arrived. Everything in one group stopped the program once, together.</summary>
    sealed record Arrival(Kind Kind, int Request, string Thread, long Object, long Offset, bool Last);
    sealed record Request(LoadedFile File, uint Method, int Offset);

    const int OldestVersion = 224, OurVersion = 244; // 2.24 and 2.44

    readonly string host;
    readonly int port;
    readonly Func<string, bool> wanted;
    readonly Func<string, string?> locate;
    readonly BlockingCollection<Arrival> arrivals = [];
    readonly Dictionary<int, Request> requests = []; // breakpoints, by the number Mono gave them
    readonly Dictionary<long, LoadedFile> assemblies = [];
    readonly HashSet<long> domains = [];
    readonly Dictionary<string, DebugCopy> copies = [];
    readonly object sync = new(); // held while the program is stopped or let go
    MonoWire? wire;
    Thread? dispatcher;
    bool running, disposed, more;
    volatile bool calling;
    int stepRequest, caughtRequest, uncaughtRequest;
    (int From, int To, string Thread, long Method, bool First)? stepping;
    long thrown;
    (string Thread, uint Method, int Offset)? jumped; // a breakpoint there is not news

    MonoWire Wire => wire ?? throw new DebuggerException("There is no program.");
    static MonoWire.Writer With => new();

    public override bool IsAttached => true;

    MonoSession(string host, int port, Func<string, bool> wanted, Func<string, string?> locate, Action<string>? say) : base(say) => (this.host, this.port, this.wanted, this.locate) = (host, port, wanted, locate);

    /// <param name="wanted">The files whose code should be shown. Asked again at every stop.</param>
    /// <param name="locate">Finds a file here by its name, for a program that runs from somewhere else.</param>
    public static MonoSession Connect(string host, int port, Func<string, bool> wanted, Func<string, string?>? locate = null, Action<string>? say = null) => new(host, port, wanted, locate ?? (_ => null), say);

    protected override DebugCopy? CopyOf(string path)
    {
        lock (copies)
        {
            if (copies.TryGetValue(path, out var known)) return known;
            if (path == "" || !wanted(path) || !File.Exists(path)) return null;
            return copies[path] = DebugCopy.For(path, () => Say($"Decompiling {Path.GetFileName(path)}. This is only needed once..."));
        }
    }

    // ---------- starting and ending ----------

    protected override void Begin()
    {
        var made = new MonoWire(host, port);
        lock (sync)
        {
            if (disposed) { made.Dispose(); throw new DebuggerException("Debugging was stopped."); }
            wire = made;
        }
        var version = made.Ask(About.Program, 1);
        version.Text();
        int theirs = version.Int() * 100 + version.Int();
        if (theirs < OldestVersion) throw new DebuggerException("This version of Mono is too old.");
        made.Version = Math.Min(theirs, OurVersion);
        made.Try(About.Program, 8, With.Int(made.Version / 100).Int(made.Version % 100));
        made.Ask(About.Program, 3); // it must not move while we look around
        (Alive, running) = (true, true);
        foreach (var kind in new[] { Kind.DomainCreate, Kind.AssemblyLoad, Kind.AssemblyUnload, Kind.UserBreak }) made.Try(About.Request, 1, With.Byte((int)kind).Byte(2).Byte(0));
        ListenForExceptions();
        LookAround();
        dispatcher = new Thread(Dispatch) { IsBackground = true, Name = "Mono events" };
        dispatcher.Start();
        made.Ask(About.Program, 4);
    }

    /// <summary>Finds the files that were loaded before we came. In Unity they are in a domain of their own, which only its threads know.</summary>
    void LookAround()
    {
        AddDomain(Wire.Ask(About.Domain, 1).Id());
        foreach (var thread in Wire.Ask(About.Program, 2).Ids())
        {
            var frames = Wire.Try(About.Thread, 1, With.Id(thread).Int(0).Int(-1));
            if (frames.Error != 0) continue;
            for (int i = 0, count = frames.Int(); i < count; i++)
            {
                int id = frames.Int();
                frames.Id(); frames.Int(); frames.Byte();
                if (Wire.Try(About.Frame, 4, With.Id(thread).Id(id)) is { Error: 0 } domain) AddDomain(domain.Id());
            }
        }
    }

    void AddDomain(long id)
    {
        lock (assemblies) if (!domains.Add(id)) return;
        if (Wire.Try(About.Domain, 3, With.Id(id)) is { Error: 0 } all) foreach (var a in all.Ids()) FileOf(a);
    }

    LoadedFile FileOf(long assembly)
    {
        lock (assemblies)
        {
            if (assemblies.TryGetValue(assembly, out var known)) return known;
            var path = Wire.Try(About.Assembly, 1, With.Id(assembly)) is { Error: 0 } location ? location.Text() : "";
            Guid? version = null;
            if (Wire.Try(About.Assembly, 3, With.Id(assembly)) is { Error: 0 } module && Wire.Try(About.Module, 1, With.Id(module.Id())) is { Error: 0 } about)
            {
                var name = about.Text();
                about.Text();
                var full = about.Text();
                if (Guid.TryParse(about.Text(), out var id)) version = id;
                if (path == "") path = full == "" ? name : full;
            }
            // It may run from memory, or on another computer
            if (!File.Exists(path)) path = locate(path[(path.LastIndexOfAny(['/', '\\']) + 1)..]) ?? path;
            var file = new LoadedFile { Path = path, Handle = assembly, Version = version };
            assemblies[assembly] = file;
            Add(file);
            return file;
        }
    }

    void ListenForExceptions()
    {
        if (uncaughtRequest == 0) uncaughtRequest = Listen(false);
        if (caughtRequest == 0 && Catches.Count > 0) caughtRequest = Listen(true);
        int Listen(bool caught)
        {
            var with = With.Byte((int)Kind.Exception).Byte(2).Byte(1).Byte(8).Id(0).Bool(caught).Bool(!caught);
            if (Wire.Version >= 225) with.Bool(true);
            return Wire.Try(About.Request, 1, with) is { Error: 0 } made ? made.Int() : 0;
        }
    }

    /// <summary>Lets go of the program. It runs on, and can be connected to again.</summary>
    public override void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
        }
        if (wire is not null)
        {
            if (Alive)
                try
                {
                    CancelStep();
                    int[] all;
                    lock (requests) { all = [.. requests.Keys]; requests.Clear(); }
                    foreach (var id in all) Wire.Try(About.Request, 2, With.Byte((int)Kind.Breakpoint).Int(id));
                    Wire.Send(About.Program, 6).Answer.Wait(2000);
                }
                catch (Exception e) when (e is DebuggerException or AggregateException) { }
            wire.Dispose();
        }
        Alive = false;
        arrivals.Add(new(Kind.Death, 0, "", 0, -1, true));
    }

    // ---------- what Mono tells ----------

    /// <summary>Takes care of what the user doesn't need to know, in a thread of its own, because that takes questions.</summary>
    void Dispatch()
    {
        int? code = null;
        foreach (var e in Wire.Events.GetConsumingEnumerable())
        {
            try { Sort(e, ref code); }
            catch (DebuggerException x) { if (!disposed && Alive) Say(x.Message); }
        }
        arrivals.Add(new(Kind.Death, 0, "", 0, code ?? -1, true));
    }

    void Sort(MonoWire.Reader e, ref int? code)
    {
        bool stopped = e.Byte() != 0;
        var found = new List<Arrival>();
        for (int i = 0, count = e.Int(); i < count; i++)
        {
            var kind = (Kind)e.Byte();
            int request = e.Int();
            long thread = e.Id();
            switch (kind)
            {
                case Kind.Death: if (Wire.Version >= 227) code = e.Int(); break;
                case Kind.DomainCreate: AddDomain(e.Id()); break;
                case Kind.AssemblyLoad: FileOf(e.Id()); break;
                case Kind.AssemblyUnload:
                    lock (assemblies) if (assemblies.Remove(e.Id(), out var gone)) Remove(gone);
                    break;
                case Kind.Breakpoint or Kind.Step: found.Add(new(kind, request, thread.ToString(), e.Id(), e.Long(), false)); break;
                case Kind.Exception: found.Add(new(kind, request, thread.ToString(), e.Id(), 0, false)); break;
                case Kind.UserBreak: found.Add(new(kind, request, thread.ToString(), 0, 0, false)); break;
            }
        }
        if (!stopped) return;
        lock (sync)
        {
            if (found.Count == 0 || calling || disposed) { Wire.Send(About.Program, 4); return; }
            running = false;
            Old();
            for (int i = 0; i < found.Count; i++) arrivals.Add(found[i] with { Last = i == found.Count - 1 });
        }
    }

    protected override Happening Next()
    {
        while (true)
        {
            var a = arrivals.Take();
            more = !a.Last;
            thrown = 0;
            switch (a.Kind)
            {
                case Kind.Death: return new Happening.Exited(a.Offset < 0 ? null : (int)a.Offset);
                case Kind.Start: return new Happening.Paused(a.Thread);
                case Kind.UserBreak: return new Happening.AskedToStop(a.Thread);
                case Kind.Breakpoint:
                    Request? at;
                    lock (requests) at = requests.GetValueOrDefault(a.Request);
                    if (at is not null && jumped == (a.Thread, at.Method, at.Offset)) break;
                    jumped = null;
                    if (at is not null) return new Happening.Hit(a.Thread, at.File, at.Method, at.Offset);
                    break;
                case Kind.Step when a.Request == stepRequest && stepping is { } s:
                    // Mono stops at every place it can. Only leaving the line counts, or starting it again
                    bool inside = a.Object == s.Method && a.Offset >= s.From && a.Offset < s.To && (a.Offset > s.From || s.First);
                    stepping = s with { First = false };
                    if (inside) break;
                    jumped = null;
                    CancelStep(); // it would go on and on
                    return new Happening.Stepped(a.Thread);
                case Kind.Exception:
                    try
                    {
                        thrown = a.Object;
                        var exception = Exception(a.Thread);
                        var name = exception.Type?.Def?.ReflectionFullName ?? exception.TypeName;
                        bool unhandled = a.Request == uncaughtRequest;
                        if (unhandled || Wants(name)) return new Happening.Threw(a.Thread, name, MessageOf(exception), unhandled);
                    }
                    catch (DebuggerException) { }
                    break;
            }
            Resume();
        }
    }

    // ---------- moving ----------

    protected override void Resume()
    {
        lock (sync)
        {
            if (disposed || !Alive) return;
            if (more) { more = false; return; } // something else happened at the same moment, and comes next
            if (Catches.Count > 0) ListenForExceptions();
            Old();
            running = true;
            Wire.Ask(About.Program, 4);
        }
    }

    protected override void Suspend()
    {
        lock (sync)
        {
            if (disposed || !running || wire is null) return;
            Wire.Ask(About.Program, 3);
            running = false;
            Old();
            var threads = Wire.Ask(About.Program, 2).Ids().Select(t => t.ToString()).ToList();
            var shown = threads.FirstOrDefault(t => Walk(t).Any(s => s.File is { Path: not "" } f && CopyOf(f.Path) is not null)) ?? threads.FirstOrDefault(t => Walk(t).Count > 0) ?? threads.FirstOrDefault() ?? "";
            arrivals.Add(new(Kind.Start, 0, shown, 0, 0, true));
        }
    }

    protected override void StepOnce(string thread, Step step, int from, int to)
    {
        CancelStep();
        var top = Frames(thread).FirstOrDefault() ?? throw new DebuggerException("The thread has ended.");
        // Size 0 is the next place, and the filter leaves nothing out
        var with = With.Byte((int)Kind.Step).Byte(2).Byte(1).Byte(10).Id(long.Parse(thread)).Int(0).Int(step switch { Step.Into => 0, Step.Over => 1, _ => 2 }).Int(0);
        stepping = (from, step == Step.Out ? from : to, thread, top.Method, top.Offset == from);
        stepRequest = Wire.Ask(About.Request, 1, with).Int();
        Resume();
    }

    protected override void CancelStep()
    {
        if (stepRequest == 0) return;
        Wire.Try(About.Request, 2, With.Byte((int)Kind.Step).Int(stepRequest));
        (stepRequest, stepping) = (0, null);
    }

    protected override void Jump(string thread, Spot spot, int offset)
    {
        var frame = (Frame)spot.Handle;
        var answer = Wire.Try(About.Thread, 7, With.Id(long.Parse(thread)).Id(frame.Method).Long(Place(frame.Method, spot.File!, spot.Method, offset)));
        if (answer.Error != 0) throw new DebuggerException($"The program can't go on from there. {(answer.Error == 102 ? "" : MonoWire.Explain(answer.Error))}".Trim());
        jumped = (thread, spot.Method, offset);
        Old();
    }

    // ---------- breakpoints ----------

    protected override object Plant(LoadedFile file, uint method, int offset)
    {
        if (file.Metadata?.ResolveToken(method) is not MethodDef { DeclaringType: { } owner }) throw new DebuggerException("The method isn't there.");
        long type = TypeId((long)file.Handle, owner);
        if (type == 0) throw new DebuggerException($"Mono doesn't find {owner.FullName}.");
        long id = MethodId(type, method);
        lock (requests) // so that it can't be hit before it is known
        {
            int made = Wire.Ask(About.Request, 1, With.Byte((int)Kind.Breakpoint).Byte(2).Byte(1).Byte(7).Id(id).Long(Place(id, file, method, offset))).Int();
            requests[made] = new(file, method, offset);
            return made;
        }
    }

    protected override void Unplant(object planted)
    {
        lock (requests) if (!requests.Remove((int)planted)) return;
        try { Wire.Try(About.Request, 2, With.Byte((int)Kind.Breakpoint).Int((int)planted)); } catch (DebuggerException) { }
    }

    /// <summary>Mono only stops at certain places. Finds the one for a line.</summary>
    int Place(long id, LoadedFile file, uint token, int offset)
    {
        var places = LinesOf(id);
        if (places.Count == 0 && file.Metadata?.ResolveToken(token) is MethodDef { Body: { } body } method)
        {
            // Without symbols it stops wherever nothing is left on the stack
            int stack = 0;
            var starts = body.ExceptionHandlers.Where(h => h.IsCatch || h.IsFilter).SelectMany(h => new[] { h.HandlerStart, h.FilterStart }).Where(i => i is not null).ToHashSet();
            foreach (var i in body.Instructions)
            {
                if (starts.Contains(i)) stack = 1;
                if (stack <= 0) { stack = 0; places.Add((int)i.Offset); }
                i.UpdateStack(ref stack, method.HasReturnType);
            }
        }
        if (places.Count == 0 || places.Contains(offset)) return offset;
        int end = (file.Copy ?? CopyOf(file.Path))?.Ranges(token).FirstOrDefault(r => r.Start == offset) is { End: > 0 } range ? range.End : offset + 1;
        return places.Where(p => p > offset && p < end).Select(p => (int?)p).Min() ?? places.Where(p => p < offset).Select(p => (int?)p).Max() ?? places.Min();
    }

    /// <summary>Where the program's own symbols have lines, if it has any.</summary>
    List<int> LinesOf(long method)
    {
        if (Wire.Try(About.Method, 3, With.Id(method)) is not { Error: 0 } r) return [];
        r.Int();
        for (int i = 0, files = r.Int(); i < files; i++) { r.Text(); r.Skip(16); }
        var lines = new List<int>();
        for (int i = 0, count = r.Int(); i < count; i++)
        {
            lines.Add(r.Int());
            r.Skip(Wire.Version >= 232 ? 20 : 12); // line, file, column, and where it ends
        }
        return lines;
    }
}
