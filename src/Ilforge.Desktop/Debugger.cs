using Avalonia.Threading;
using Ilforge.Debug;
using Ilforge.Live;

namespace Ilforge.Desktop;

enum RunState { Off, Starting, Running, Paused }

/// <summary>A piece of a method's IL to stop at. It means the same in the C# and IL views and in the debugger.</summary>
sealed class Breakpoint(OpenModule module, uint method, int start, int end, string name, string text) : System.ComponentModel.INotifyPropertyChanged
{
    public OpenModule Module => module;
    public uint Method { get; set; } = method; // an added one can get another token
    public int Start => start;
    public int End => end;
    public string Name => name;
    public string Text => text;
    public string? Condition { get; set; }
    public bool IsEnabled { get; set; } = true;
    /// <summary>Goes on without stopping until it was here this often.</summary>
    public int FromHit { get; set; } = 1;
    /// <summary>Printed instead of stopping. {name} is replaced with a value.</summary>
    public string? Message { get; set; }
    public int Hits { get; set; } // in this run
    public string Shown => string.Join(", ", new[]
    {
        Condition is null ? "" : "if " + Condition, FromHit > 1 ? $"from hit {FromHit}" : "", Message is null ? "" : $"prints \"{Message}\"",
        Hits == 0 ? "" : Hits == 1 ? "hit once" : $"hit {Hits} times",
    }.Where(s => s != ""));

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new(null));
    public int? Number { get; set; } // the running program's
}

/// <param name="StopAtStart">At the first line, or right away for a program that runs already.</param>
sealed record StartOptions(string Arguments, bool StopAtStart, bool StopAtExceptions, string Exceptions = "")
{
    public IEnumerable<string> Caught => StopAtExceptions ? Exceptions.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries).DefaultIfEmpty("*") : [];
}

/// <summary>
/// Runs one program at a time. Everything here is called on the window's thread; the debugger itself answers on others,
/// so the window never waits for it.
/// </summary>
sealed class Debugger
{
    readonly SemaphoreSlim gate = new(1); // the program is moving, or someone is looking at it
    readonly Func<string, byte[]?> contents;
    LiveSession? session;
    TargetPipes? pipes;
    int? once;       // the breakpoint of RunTo
    object? current; // changes with every start and stop, so old answers can be told apart

    public RunState State { get; private set; }
    public List<Breakpoint> Breakpoints { get; } = [];

    public event Action? Changed;
    public event Action<string>? Wrote;
    public event Action<string>? Said;
    /// <summary>The program stopped or finished.</summary>
    public event Action<Stop>? Stopped;

    /// <param name="contents">Gives a file's bytes as they are in the window, or null if it isn't open.</param>
    public Debugger(Func<string, byte[]?> contents) => this.contents = contents;

    void Set(RunState state) { State = state; Changed?.Invoke(); }

    // ---------- running ----------

    /// <summary>The program was running before, and stopping only lets go of it.</summary>
    public bool IsAttached => session?.IsAttached == true;
    /// <summary>The program can be written to.</summary>
    public bool HasInput => pipes is not null;

    /// <param name="open">Files open in the window. Those next to the program can be looked into while it runs.</param>
    public Task Start(string program, StartOptions options, IReadOnlyList<string> open) => Begin(options, (say, me) =>
    {
        var files = new ProgramFiles(program, say, contents);
        foreach (var file in open.Where(f => Path.GetDirectoryName(f) == Path.GetDirectoryName(program) && f.EndsWith(".dll")))
            try { files.AddLibrary(Path.GetFileName(file)); }
            catch (DebuggerException e) { say(e.Message); }
        var io = new TargetPipes(Collect(me));
        try { return (ClrSession.Launch(files, options.Arguments, io.Redirections, Path.GetDirectoryName(program), say), io); }
        catch { io.Dispose(); throw; }
    });

    /// <param name="make">Gives the session that attaches or connects.</param>
    public Task Attach(StartOptions options, Func<Action<string>, LiveSession> make) => Begin(options, (say, _) => (make(say), null));

    async Task Begin(StartOptions options, Func<Action<string>, object, (LiveSession, TargetPipes?)> make)
    {
        await Stop();
        var me = current = new object();
        Set(RunState.Starting);
        LiveSession? s = null;
        TargetPipes? p = null;
        try
        {
            void Say(string text) => Dispatcher.UIThread.Post(() => { if (current == me) Said?.Invoke(text); });
            (s, p) = await Task.Run(() => make(Say, me));
            foreach (var name in options.Caught) s.Catch(name);
            if (current != me) { await Task.Run(() => Close(s, p)); return; }
            (session, pipes) = (s, p);
            foreach (var b in Breakpoints.ToList()) { b.Hits = 0; await Insert(b); }
            if (current != me) return;
            await Move(options.StopAtStart ? x => x.Run(true) : x => x.Run(false));
        }
        catch (Exception) when (current != me) { }
        catch (Exception) { await Stop(); throw; }
    }

    /// <summary>What the program prints can come faster than the window can draw, so pieces are put together.</summary>
    Action<string> Collect(object me)
    {
        var text = new System.Text.StringBuilder();
        return piece =>
        {
            while (text.Length > 1 << 20) Thread.Sleep(10); // the program then waits too
            lock (text)
            {
                bool first = text.Length == 0;
                text.Append(piece);
                if (first) Dispatcher.UIThread.Post(() =>
                {
                    string all;
                    lock (text) { all = text.ToString(); text.Clear(); }
                    if (current == me || current is null) Wrote?.Invoke(all);
                }, DispatcherPriority.Background);
            }
        };
    }

    public Task Continue() => State == RunState.Paused ? Move(s => s.Continue()) : Task.CompletedTask;
    public Task Take(Step step) => State == RunState.Paused ? Move(s => s.Take(step), step: true) : Task.CompletedTask;
    public Task Pause() => State == RunState.Running && session is { } s ? Task.Run(s.Interrupt) : Task.CompletedTask;

    /// <summary>Continues until it gets to a place, unless something else stops it first.</summary>
    public async Task RunTo(Breakpoint b)
    {
        if (State != RunState.Paused || session is not { } s) return;
        if (!await Insert(b, once: true)) throw new DebuggerException("The running program doesn't use this file, so it can't get there.");
        await Move(x => x.Continue());
    }

    /// <summary>Breakpoints can have more to say than the debugger underneath knows of: hit counts and messages.</summary>
    async Task<bool> StaysAt(Stop stop, LiveSession s, bool step)
    {
        if (stop.Exited || stop.Reason != "breakpoint-hit" || s.NumberOf(stop.Details.Get("bkptno")) is not int number) return true;
        if (Breakpoints.FirstOrDefault(b => b.Number == number) is not { } b) return true;
        b.Hits++;
        b.Refresh();
        if (b.Message is { } message)
        {
            var text = await Task.Run(() => System.Text.RegularExpressions.Regex.Replace(message, @"\{([^{}]+)\}", m =>
            {
                try { return s.Evaluate(m.Groups[1].Value).Value.Value; }
                catch (DebuggerException) { return m.Value; }
            }));
            Wrote?.Invoke(text + "\n");
        }
        return step || b.Message is null && b.Hits >= b.FromHit;
    }

    async Task Move(Func<LiveSession, Stop> how, bool step = false)
    {
        var (s, me) = (session!, current);
        Set(RunState.Running);
        Stop stop;
        await gate.WaitAsync();
        try
        {
            stop = await Task.Run(() => how(s));
            while (!await StaysAt(stop, s, step) && current == me) stop = await Task.Run(s.Continue);
            if (once is int temporary && !stop.Exited) await Task.Run(() => s.Delete(temporary));
            once = null;
        }
        catch (Exception) when (current != me) { return; } // stopped by the user
        catch (Exception)
        {
            if (s.Alive) Set(RunState.Paused); else await Stop();
            throw;
        }
        finally { gate.Release(); }
        if (current != me) return;
        if (stop.Exited) await Stop(); else Set(RunState.Paused);
        Stopped?.Invoke(stop);
    }

    /// <summary>The file the program started with. Waits a little for the program to tell.</summary>
    public async Task<string?> MainFile()
    {
        var me = current;
        for (int i = 0; i < 60 && current == me; i++)
        {
            if (session is { } s && await Task.Run(() => s.MainFile) is { Length: > 0 } file) return file;
            await Task.Delay(50);
        }
        return null;
    }

    /// <summary>Asks something about the paused program. Cancelled if it moves on first.</summary>
    public async Task<T> Ask<T>(Func<LiveSession, T> question)
    {
        var me = current;
        await gate.WaitAsync();
        try
        {
            if (State != RunState.Paused || current != me || session is not { } s) throw new OperationCanceledException();
            return await Task.Run(() => question(s));
        }
        catch (DebuggerException) when (current != me) { throw new OperationCanceledException(); }
        finally { gate.Release(); }
    }

    public async Task Stop()
    {
        if (current is null) return;
        current = null;
        var (s, p) = (session, pipes);
        (session, pipes) = (null, null);
        foreach (var b in Breakpoints) b.Number = null;
        once = null;
        Set(RunState.Off);
        await Task.Run(() => Close(s, p));
    }

    static void Close(LiveSession? s, TargetPipes? p) { s?.Dispose(); p?.Dispose(); }

    /// <summary>Ends the program right away, when Cilantro closes. Can be called from any thread.</summary>
    public void End() => Close(Interlocked.Exchange(ref session, null), Interlocked.Exchange(ref pipes, null));

    public Task Write(string text) => pipes is { } p ? Task.Run(() => p.Write(text)) : Task.CompletedTask;
    public void CloseInput() => pipes?.CloseInput();

    // ---------- breakpoints ----------

    public async Task Add(Breakpoint b)
    {
        Breakpoints.Add(b);
        Changed?.Invoke();
        if (session is not null && b.IsEnabled && !await Insert(b)) Said?.Invoke("The running program doesn't use this file, so it can't stop here.");
    }

    public async Task Remove(Breakpoint b)
    {
        Breakpoints.Remove(b);
        Changed?.Invoke();
        if (b.Number is int n && session is { } s) { b.Number = null; await Task.Run(() => s.Delete(n)); }
    }

    public Task SetCondition(Breakpoint b, string? condition) => Change(b, () => b.Condition = string.IsNullOrWhiteSpace(condition) ? null : condition.Trim());

    /// <summary>Changes something about a breakpoint, also in the running program.</summary>
    public async Task Change(Breakpoint b, Action change)
    {
        int at = Breakpoints.IndexOf(b);
        if (at < 0) return;
        if (b.Number is int n && session is { } s) { b.Number = null; await Task.Run(() => s.Delete(n)); }
        change();
        b.Refresh();
        Changed?.Invoke();
        if (session is not null && Breakpoints.Contains(b)) await Insert(b);
    }

    async Task<bool> Insert(Breakpoint b, bool once = false)
    {
        if (session is not { } s || !b.IsEnabled) return false;
        var made = await Task.Run(() => s.Break(b.Module.Path, b.Method, b.Start, b.End, b.Condition));
        if (made is not int number || s != session) return made is not null;
        if (once) this.once = number;
        else if (Breakpoints.Contains(b) && b.IsEnabled) b.Number = number;
        else await Task.Run(() => s.Delete(number)); // removed in the meantime
        return true;
    }
}
