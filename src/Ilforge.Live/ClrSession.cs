using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClrDebug;
using dnlib.DotNet;
using Ilforge.Debug;

namespace Ilforge.Live;

/// <summary>Debugs a program on modern .NET through the runtime's own debugging interface: one it starts, or one that runs already.</summary>
public sealed partial class ClrSession : LiveSession
{
    [ThreadStatic] static bool inCallback;

    readonly object sync = new(); // held while the program is stopped or let go
    readonly BlockingCollection<Happening> happenings = [];
    readonly ConcurrentDictionary<long, CorDebugModule> modules = new(); // by address
    readonly List<CorDebugBreakpoint> active = [];
    readonly ProgramFiles? files;
    readonly Func<string, bool> wanted;
    readonly Dictionary<string, DebugCopy> copies = [];
    readonly string arguments = "";
    readonly TargetPipes? pipes;
    readonly int target; // the program to attach to
    readonly RuntimeStartupCallback? startup;
    CorDebug? debug;
    CorDebugProcess? process;
    CorDebugManagedCallback? handler;
    CorDebugStepper? stepper;
    Process? child;
    string? runFolder;
    bool running, disposed;
    int generation; // changes whenever what was read from the runtime gets old
    (string Thread, long Module, uint Method, int Offset)? ignore; // told twice

    public override bool IsAttached => files is null;
    /// <summary>The folder a started program starts in.</summary>
    public string? StartFolder { get; init; }

    ClrSession(ProgramFiles? files, int target, string arguments, TargetPipes? pipes, Func<string, bool> wanted, Action<string>? say) : base(say)
    {
        (this.files, this.target, this.arguments, this.pipes, this.wanted) = (files, target, arguments, pipes, wanted);
        startup = OnStartup;
    }

    /// <param name="pipes">Where its input comes from and its output goes.</param>
    public static ClrSession Launch(ProgramFiles files, string arguments, TargetPipes pipes, string? folder, Action<string>? say = null) =>
        new(files, 0, arguments, pipes, _ => true, say) { StartFolder = folder };

    /// <param name="wanted">The files whose code should be shown. Asked again at every stop.</param>
    public static ClrSession Attach(int process, Func<string, bool> wanted, Action<string>? say = null) => new(null, process, "", null, wanted, say);

    static readonly Lazy<DbgShim> Shim = new(() =>
    {
        foreach (var name in new[] { "dbgshim", "libdbgshim" })
            if (NativeLibrary.TryLoad(name, typeof(ClrSession).Assembly, null, out var library)) return new DbgShim(library);
        throw new DebuggerException("The part of .NET that debugs programs (dbgshim) is missing for this system.");
    });

    protected override DebugCopy? CopyOf(string path)
    {
        if (files is not null) return SamePath(Path.GetDirectoryName(path) ?? "", files.Folder) ? files.Copies.FirstOrDefault(c => SamePath(c.Name, Path.GetFileNameWithoutExtension(path))) : null;
        lock (copies)
        {
            if (copies.TryGetValue(path, out var known)) return known;
            if (!wanted(path) || !File.Exists(path)) return null;
            return copies[path] = DebugCopy.For(path, () => Say($"Decompiling {Path.GetFileName(path)}. This is only needed once..."));
        }
    }

    protected override (string Path, uint Method, int Offset)? EntryPoint()
    {
        if (files is null || files.Copies[0] is not { Metadata.EntryPoint: { } main } copy) return null;
        // An async Main is called by a generated one, which has no lines
        var start = copy.Start(main.MDToken.Raw) ?? main.Body?.Instructions.Select(i => i.Operand).OfType<MethodDef>().Select(m => copy.Start(m.MDToken.Raw)).FirstOrDefault(s => s is not null);
        return start is { } s ? (Path.Combine(files.Folder, copy.Name + ".dll"), s.Method, s.Offset) : null;
    }

    // ---------- starting and ending ----------

    protected override void Begin()
    {
        if (files is not null) Start(); else AttachNow();
    }

    void Start()
    {
        runFolder = files!.MakeRunFolder();
        Action go;
        lock (sync)
        {
            if (disposed) throw new DebuggerException("Debugging was stopped.");
            // It has to wait, so that the runtime can't start before we listen for it
            if (OperatingSystem.IsWindows())
            {
                var (exe, first) = files.Start(runFolder);
                (child, go) = Windows.StartWaiting(exe, first + arguments, StartFolder, pipes!);
            }
            else
            {
                child = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", $"read x; exec {pipes!.Redirections}; {(StartFolder is null ? "" : $"cd {Shell.Quote(StartFolder)} && ")}exec {files.Command(runFolder)} {arguments}"]) { RedirectStandardInput = true })!;
                go = () => { child.StandardInput.WriteLine(); child.StandardInput.Flush(); };
            }
            (Alive, running) = (true, true);
        }
        var token = Shim.Value.RegisterForRuntimeStartup(child.Id, startup!, 0);
        go();
        _ = Task.Run(async () =>
        {
            await child.WaitForExitAsync();
            try { Shim.Value.UnregisterForRuntimeStartup(token); } catch (DebugException) { }
            await Task.Delay(process is null ? 0 : 1000); // the runtime tells it too, after everything else
            happenings.Add(new Happening.Exited(child.ExitCode));
        });
    }

    void OnStartup(CorDebug found, nint parameter, HRESULT result)
    {
        try
        {
            if (result != HRESULT.S_OK) throw new DebuggerException($"The .NET runtime could not be debugged ({result}).");
            Listen(found, child!.Id);
        }
        catch (Exception e)
        {
            Say(e.Message);
            child!.Kill();
        }
    }

    void AttachNow()
    {
        if (target == Environment.ProcessId) throw new DebuggerException("Cilantro can't debug itself.");
        try
        {
            var runtimes = Shim.Value.EnumerateCLRs(target).Items;
            if (runtimes.Length == 0) throw new DebuggerException("This program doesn't run on modern .NET.");
            var version = Shim.Value.CreateVersionStringFromModule(target, runtimes[0].Path);
            Listen(Shim.Value.CreateDebuggingInterfaceFromVersionEx(CorDebugInterfaceVersion.CorDebugVersion_4_0, version), target);
            Alive = true;
        }
        catch (DebugException e) { throw new DebuggerException($"Could not attach to the program ({e.HResult}). It may have ended, be debugged already, or belong to another user.".Replace($"({e.HResult})", $"({e.Message})")); }
    }

    void Listen(CorDebug found, int id)
    {
        found.Initialize();
        handler = new CorDebugManagedCallback();
        handler.OnAnyEvent += (_, e) => On(e);
        found.SetManagedHandler(handler);
        lock (sync) running = true;
        debug = found;
        process = found.DebugActiveProcess(id, false);
    }

    /// <summary>Ends a program it started. One it attached to goes on.</summary>
    public override void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
        }
        try
        {
            if (child is not null)
            {
                if (!child.HasExited) child.Kill();
                child.WaitForExit(3000);
            }
            else if (process is not null && Alive) Detach();
        }
        catch (Exception e) when (e is DebugException or InvalidOperationException or COMException) { }
        Alive = false;
        happenings.Add(new Happening.Exited(null));
        try { debug?.Terminate(); } catch (Exception e) when (e is DebugException or COMException) { }
        ProgramFiles.Remove(runFolder);
    }

    void Detach()
    {
        lock (sync)
        {
            if (running) process!.Stop(0);
            CancelStep();
            lock (active)
            {
                foreach (var b in active) try { b.Activate(false); } catch (DebugException) { }
                active.Clear();
            }
            foreach (var h in kept) try { h.Dispose(); } catch (DebugException) { }
            kept.Clear();
            // It can't be let go while the runtime still has something to tell
            for (int i = 0; i < 200 && process!.HasQueuedCallbacks(null); i++)
            {
                process.Continue(false);
                Thread.Sleep(5);
                process.Stop(0);
            }
            process!.Detach();
        }
    }

    // ---------- what the runtime tells ----------

    void On(CorDebugManagedCallbackEventArgs e)
    {
        inCallback = true;
        bool go = true;
        try
        {
            if (e is LoadModuleCorDebugManagedCallbackEventArgs load) Load(load.Module);
            else if (e is UnloadModuleCorDebugManagedCallbackEventArgs unload) { if (FileWith((long)unload.Module.BaseAddress) is { } gone) Remove(gone); modules.TryRemove(unload.Module.BaseAddress, out _); }
            else lock (sync) go = disposed || Handle(e);
        }
        catch (Exception x) when (x is DebugException or InvalidCastException or COMException or DebuggerException) { }
        finally { inCallback = false; }
        if (go && e.Kind != CorDebugManagedCallbackKind.ExitProcess) try { e.Controller.Continue(false); } catch (DebugException) { }
    }

    void Load(CorDebugModule module)
    {
        long id = module.BaseAddress;
        modules[id] = module;
        var path = module.IsInMemory || module.IsDynamic ? "" : module.Name;
        if (runFolder is not null && SamePath(Path.GetDirectoryName(path) ?? "", runFolder)) path = Path.Combine(files!.Folder, Path.GetFileName(path));
        Guid? version = null;
        if (files is null) try { version = module.GetMetaDataInterface<MetaDataImport>().ScopeProps.pmvid; } catch (Exception e) when (e is DebugException or InvalidCastException) { }
        var file = new LoadedFile { Path = path, Handle = id, Version = version };
        if (files is not null && path != "" && CopyOf(path) is { } copy)
        {
            file.Copy = copy;
            try { module.JITCompilerFlags = CorDebugJITCompilerFlags.CORDEBUG_JIT_DISABLE_OPTIMIZATION; } catch (DebugException) { }
        }
        Add(file);
    }

    /// <returns>Whether the program should go on at once.</returns>
    bool Handle(CorDebugManagedCallbackEventArgs e)
    {
        switch (e)
        {
            case EvalCompleteCorDebugManagedCallbackEventArgs or EvalExceptionCorDebugManagedCallbackEventArgs when calling:
                threw = e is EvalExceptionCorDebugManagedCallbackEventArgs;
                running = false;
                called.Set();
                return false;
            case ExitProcessCorDebugManagedCallbackEventArgs:
                running = false;
                int? code = null;
                if (child is not null && child.WaitForExit(3000)) code = child.ExitCode;
                happenings.Add(new Happening.Exited(code));
                called.Set();
                return true;
        }
        if (calling || !running) return true; // what the called method does is not what the user waits for
        switch (e)
        {
            case BreakpointCorDebugManagedCallbackEventArgs { Breakpoint: CorDebugFunctionBreakpoint b } hit:
                var (module, method) = ((long)b.Function.Module.BaseAddress, (uint)b.Function.Token);
                var here = (Id(hit.Thread), module, method, b.Offset);
                bool again = ignore == here;
                ignore = null;
                if (again || FileWith(module) is not { } file) return true;
                return Stop(new Happening.Hit(Id(hit.Thread), file, method, b.Offset));
            case StepCompleteCorDebugManagedCallbackEventArgs step:
                if (stepper is null || stepper.IsActive) return true; // an older one
                stepper = null;
                return Stop(new Happening.Stepped(Id(step.Thread)));
            case BreakCorDebugManagedCallbackEventArgs asked: return Stop(new Happening.AskedToStop(Id(asked.Thread)));
            case Exception2CorDebugManagedCallbackEventArgs x:
                bool unhandled = x.EventType == CorDebugExceptionCallbackType.DEBUG_EXCEPTION_UNHANDLED;
                if (!unhandled && (x.EventType != CorDebugExceptionCallbackType.DEBUG_EXCEPTION_FIRST_CHANCE || Catches.Count == 0)) return true;
                var thread = x.Thread;
                var thrown = Make(() => thread.CurrentException);
                var name = thrown.Type?.Def?.ReflectionFullName ?? thrown.TypeName;
                return unhandled || Wants(name) ? Stop(new Happening.Threw(Id(thread), name, MessageOf(thrown), unhandled)) : true;
        }
        return true;
    }

    bool Stop(Happening h)
    {
        running = false;
        happenings.Add(h);
        return false;
    }

    static string Id(CorDebugThread t) => t.Id.ToString();

    // ---------- moving ----------

    protected override Happening Next() => happenings.Take();

    protected override void Resume() => Safe(() =>
    {
        lock (sync)
        {
            if (disposed || !Alive || running || process is null) return;
            var top = Walk(lastThread).FirstOrDefault();
            ignore = top?.File is { } f && ThreadWith(lastThread) is { } t && process.HasQueuedCallbacks(t.Raw) ? (lastThread, (long)f.Handle, top.Method, top.Offset) : null;
            foreach (var h in kept) try { h.Dispose(); } catch (DebugException) { }
            kept.Clear();
            generation++;
            running = true;
            process.Continue(false);
        }
    });

    protected override void Suspend() => Safe(() =>
    {
        for (int i = 0; ; i++)
        {
            lock (sync)
            {
                if (disposed || !running || process is null) return;
                process.Stop(0);
                // Right after attaching there is a lot to be told first: the threads and files that were there already
                if (!process.HasQueuedCallbacks(null) || i > 200)
                {
                    running = false;
                    generation++;
                    var threads = process.Threads;
                    var shown = threads.FirstOrDefault(t => { try { return Walk(Id(t)).Any(s => s.File is { Path: not "" } f && CopyOf(f.Path) is not null); } catch (DebuggerException) { return false; } });
                    happenings.Add(new Happening.Paused((shown ?? threads.FirstOrDefault()) is { } t ? Id(t) : ""));
                    return;
                }
                process.Continue(false);
            }
            Thread.Sleep(10);
        }
    });

    protected override void StepOnce(string thread, Step step, int from, int to)
    {
        Safe(() =>
        {
            var made = (ThreadWith(thread) ?? throw new DebuggerException("The thread has ended.")).CreateStepper();
            made.SetUnmappedStopMask(CorDebugUnmappedStop.STOP_NONE);
            made.SetInterceptMask(CorDebugIntercept.INTERCEPT_NONE);
            if (step == Step.Out) made.StepOut();
            else made.StepRange(step == Step.Into, [new() { startOffset = from, endOffset = to }], 1);
            lock (sync) stepper = made;
        });
        Resume();
    }

    protected override void CancelStep()
    {
        lock (sync)
        {
            try { if (stepper is { IsActive: true }) stepper.Deactivate(); } catch (DebugException) { }
            stepper = null;
        }
    }

    protected override void Jump(string thread, Spot spot, int offset) => Safe(() =>
    {
        try { ((CorDebugILFrame)spot.Handle).SetIP(offset); }
        catch (DebugException e) when ((int)e.HResult >= 0) { } // done, with a remark
        catch (DebugException e) { throw new DebuggerException($"The runtime can't go on from there ({e.Message}). Places inside another try, catch or finally are out of reach."); }
        generation++;
    });

    // ---------- breakpoints ----------

    /// <summary>Does something that needs the program to stand still.</summary>
    void Held(Action action) => Safe(() =>
    {
        if (inCallback) { action(); return; }
        lock (sync)
        {
            bool stop = running && !disposed && process is not null;
            if (stop) process!.Stop(0);
            try { action(); }
            finally { if (stop) process!.Continue(false); }
        }
    });

    protected override object Plant(LoadedFile file, uint method, int offset)
    {
        CorDebugBreakpoint? made = null;
        Held(() =>
        {
            made = modules[(long)file.Handle].GetFunctionFromToken((mdMethodDef)method).ILCode.CreateBreakpoint(offset);
            made.Activate(true);
            lock (active) active.Add(made);
        });
        return made!;
    }

    protected override void Unplant(object planted)
    {
        var b = (CorDebugBreakpoint)planted;
        lock (active) if (!active.Remove(b)) return;
        try { Held(() => b.Activate(false)); } catch (DebuggerException) { } // its file is gone
    }

    // ---------- errors ----------

    static void Safe(Action action) => Safe(() => { action(); return true; });

    static T Safe<T>(Func<T> read)
    {
        try { return read(); }
        catch (DebugException e) { throw new DebuggerException(Explain(e)); }
        catch (Exception e) when (e is InvalidCastException or COMException) { throw new DebuggerException("The runtime can't tell."); }
    }

    static string Explain(DebugException e) => e.HResult switch
    {
        HRESULT.CORDBG_E_IL_VAR_NOT_AVAILABLE => "optimized away",
        HRESULT.CORDBG_E_STATIC_VAR_NOT_AVAILABLE or HRESULT.CORDBG_E_CLASS_NOT_LOADED or HRESULT.CORDBG_E_VARIABLE_IS_ACTUALLY_LITERAL => "not there yet, nothing has used its type",
        HRESULT.CORDBG_E_FUNC_EVAL_BAD_START_POINT or HRESULT.CORDBG_E_ILLEGAL_AT_GC_UNSAFE_POINT or HRESULT.CORDBG_E_ILLEGAL_IN_NATIVE_CODE or HRESULT.CORDBG_E_ILLEGAL_IN_OPTIMIZED_CODE or HRESULT.CORDBG_E_ILLEGAL_IN_PROLOG => "can't run code of the program at this point",
        HRESULT.CORDBG_E_PROCESS_TERMINATED => "The program has ended.",
        HRESULT.CORDBG_E_PROCESS_NOT_SYNCHRONIZED => "The program is running.",
        _ => $"The runtime says {e.HResult}.",
    };
}
