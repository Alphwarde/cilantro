using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ilforge.Core;
using Ilforge.Debug;
using Ilforge.Live;

namespace Ilforge.Desktop;

// Debugging. The program runs from a copy with debug information made from the same decompiled code as is on screen.
public sealed partial class MainWindow
{
    const int MostParts = 200, MostOutput = 400_000;

    Debugger debugger = null!;
    internal Debugger Debugger => debugger;
    readonly Marks marks = new();
    readonly AvaloniaList<ValueRow> values = [];
    readonly List<string> watches = [];
    readonly HashSet<string> opened = [];            // variables, by path
    readonly Dictionary<string, string> before = []; // their values at the stop before this one
    (OpenModule Module, SourceCode Code)? source;    // what the C# view shows
    (string Path, StartOptions Options)? started; // null while attached
    FrameRow? frame;                                 // the one being looked at
    bool filling;                                    // the code is changing a selection, not the user

    void SetUpDebugging()
    {
        debugger = new Debugger(path => modules.ToArray().FirstOrDefault(m => m.Path == path)?.Engine.GetBytes(OpenModule.ModuleToken).Data);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => debugger.End();
        debugger.Changed += () => { ShowDebugButtons(); ShowMarks(); };
        debugger.Said += text => Say(text);
        debugger.Wrote += Print;
        debugger.Stopped += stop => Run(() => ShowStop(stop));

        var view = Code.TextArea.TextView;
        Code.TextArea.LeftMargins.Insert(0, new MarkMargin(marks, line => Run(() => ToggleBreakpoint(line))));
        view.BackgroundRenderers.Add(new CurrentLine(this, marks));

        On(DebugButton, StartDebugging);
        On(ContinueButton, debugger.Continue);
        On(PauseButton, debugger.Pause);
        On(StopButton, StopDebugging);
        On(RestartButton, Restart);
        On(OverButton, () => debugger.Take(Debug.Step.Over));
        On(IntoButton, () => debugger.Take(Debug.Step.Into));
        On(OutButton, () => debugger.Take(Debug.Step.Out));
        CloseDebug.Click += (_, _) => ShowDebugPanel(false);

        Values.ItemsSource = values;
        Values.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!IsTagged(e.Source, "arrow") || ItemAt<ValueRow>(e.Source) is not { } row) return;
            e.Handled = true;
            Run(() => Toggle(row));
        }, RoutingStrategies.Tunnel);
        Values.DoubleTapped += (_, e) => { if (!IsTagged(e.Source, "arrow") && ItemAt<ValueRow>(e.Source) is { } row) Run(() => ChangeValue(row)); };
        Values.AddHandler(KeyDownEvent, ValueKey, RoutingStrategies.Tunnel);
        WatchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Run(AddWatch); } };

        Stack.SelectionChanged += (_, _) => { if (!filling && Stack.SelectedItem is FrameRow f) Run(() => ShowFrame(f)); };
        Threads.Tapped += (_, e) => { if (ItemAt<ThreadRow>(e.Source) is { } t) Run(() => ShowThread(t.Thread.Id)); };
        Threads.KeyDown += (_, e) => { if (e.Key == Key.Enter && Threads.SelectedItem is ThreadRow t) { e.Handled = true; Run(() => ShowThread(t.Thread.Id)); } };

        BreakpointList.AddHandler(Button.ClickEvent, (_, e) => { if (e.Source is CheckBox { DataContext: Breakpoint b }) Run(() => Switch(b)); });
        LoadedFiles.DoubleTapped += (_, e) =>
        {
            if (ItemAt<FileRow>(e.Source) is { } f) Run(async () => await Go(new(await AddFile(f.Path), OpenModule.ModuleToken)));
        };
        BreakpointList.Tapped += (_, e) => { if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<CheckBox>(true) is null && ItemAt<Breakpoint>(e.Source) is { } b) Run(() => ShowCode(b.Module, b.Method, b.Start)); };
        BreakpointList.KeyDown += (_, e) => { if (e.Key == Key.Delete && BreakpointList.SelectedItem is Breakpoint b) { e.Handled = true; Run(() => debugger.Remove(b)); } };
        Breakpoint? asked = null;
        BreakpointList.AddHandler(ContextRequestedEvent, (_, e) => asked = ItemAt<Breakpoint>(e.Source) ?? BreakpointList.SelectedItem as Breakpoint, RoutingStrategies.Tunnel);
        MenuItem Menu(string text, Func<Breakpoint, Task> action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => Run(() => asked is { } b ? action(b) : Task.CompletedTask);
            return item;
        }
        BreakpointList.ContextMenu = new ContextMenu { ItemsSource = new[] { Menu("Settings...", EditBreakpoint), Menu("Switch on or off", Switch), Menu("Remove", debugger.Remove) } };

        InputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                var text = InputBox.Text + "\n";
                InputBox.Text = "";
                Print(text); // a terminal would show it too
                Run(() => debugger.Write(text));
            }
            else if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; debugger.CloseInput(); InputBox.IsEnabled = false; }
        };
        ShowDebugButtons();
    }

    // ---------- running ----------

    Func<Task>? DebugKey(Key key, KeyModifiers with) => (key, with) switch
    {
        (Key.F5, KeyModifiers.None) => debugger.State == RunState.Off ? StartDebugging : debugger.Continue,
        (Key.F5, KeyModifiers.Shift) => StopDebugging,
        (Key.F5, KeyModifiers.Control | KeyModifiers.Shift) => Restart,
        (Key.F6, KeyModifiers.None) => debugger.Pause,
        (Key.P, KeyModifiers.Control | KeyModifiers.Alt) => PickAttach,
        (Key.P, KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift) => PickConnect,
        (Key.F9, KeyModifiers.None) => ToggleBreakpoint,
        (Key.F10, KeyModifiers.Control | KeyModifiers.Shift) => SetNext,
        (Key.F10, KeyModifiers.None) => () => debugger.Take(Debug.Step.Over),
        (Key.F11, KeyModifiers.None) => () => debugger.Take(Debug.Step.Into),
        (Key.F11, KeyModifiers.Shift) => () => debugger.Take(Debug.Step.Out),
        _ => null,
    };

    async Task StartDebugging()
    {
        if (debugger.State != RunState.Off || tab.Current is null) return;
        if (!OperatingSystem.IsLinux()) throw new DebuggerException("Starting programs needs Linux for now. Start it yourself, then use Attach in the Debug menu.");
        var program = Program();
        var last = started is { } s && s.Path == program ? s.Options : new("", !debugger.Breakpoints.Any(), false);
        if (await Dialogs.StartProgram(this, Path.GetFileName(program), last) is { } options) await Start(program, options);
    }

    /// <summary>The file on screen if it can run, or else the one that ran last, or the only open one that can.</summary>
    string Program()
    {
        if (ProgramFiles.FindDll(tab.Current!.Module.Path) is { } here) return here;
        return modules.Select(m => ProgramFiles.FindDll(m.Path)).OfType<string>().Distinct().ToList() switch
        {
            [var only] => only,
            var several when started is { } s && several.Contains(s.Path) => s.Path,
            [] => throw new DebuggerException("This can't be run. Open the .dll of a modern .NET program, one with a .runtimeconfig.json file next to it."),
            _ => throw new DebuggerException("This is a library. Select the program to debug in the tree first."),
        };
    }

    internal async Task Start(string program, StartOptions options)
    {
        started = (program, options);
        before.Clear();
        ClearStop();
        Output.Text = "";
        ShowDebugPanel(true);
        Say($"Starting {Path.GetFileName(program)}...");
        await debugger.Start(program, options, [.. modules.Select(m => m.Path)]);
    }

    async Task PickAttach()
    {
        if (debugger.State != RunState.Off) throw new DebuggerException("Stop debugging the other program first.");
        if (await Dialogs.PickProgram(this) is not { } picked) return;
        var program = picked.Program;
        await Follow(program.File, picked.Options, (wanted, say) => program.Port is { } port ? MonoSession.Connect("127.0.0.1", port, wanted, OpenFile, say) : ClrSession.Attach(program.Id, wanted, say));
    }

    /// <summary>For Mono programs and Unity games that wait for a debugger, also on another computer.</summary>
    async Task PickConnect()
    {
        if (debugger.State != RunState.Off) throw new DebuggerException("Stop debugging the other program first.");
        if (await Dialogs.PickAddress(this) is not { } picked) return;
        await Follow(null, picked.Options, (wanted, say) => MonoSession.Connect(picked.Host, picked.Port, wanted, OpenFile, say));
    }

    /// <summary>A program that runs from somewhere else is shown with the file of the same name that is open here.</summary>
    string? OpenFile(string name) => modules.ToArray().FirstOrDefault(m => Path.GetFileName(m.Path).Equals(name, StringComparison.OrdinalIgnoreCase))?.Path;

    async Task Follow(string? known, StartOptions options, Func<Func<string, bool>, Action<string>, LiveSession> make)
    {
        started = null;
        before.Clear();
        ClearStop();
        Output.Text = "What it prints stays where\nit was started.\n";
        if (known is { } file && File.Exists(file)) await Go(new(await AddFile(file), OpenModule.ModuleToken));
        foreach (var m in modules.Where(m => m.Patched)) Say($"{Path.GetFileName(m.Path)} has changes that the running program doesn't have, so its code can't be followed.");
        ShowDebugPanel(true);
        // The code of files that are open can be followed, also of those that are opened later
        bool Wanted(string path) => modules.ToArray().Any(m => !m.Patched && m.Path == path);
        var running = debugger.Attach(options, say => make(Wanted, say));
        if (known is null && await debugger.MainFile() is { } main) await Go(new(await AddFile(main), OpenModule.ModuleToken));
        await running;
    }

    async Task StopDebugging()
    {
        if (debugger.State == RunState.Off) return;
        bool attached = debugger.IsAttached;
        ClearStop();
        await debugger.Stop();
        Say(attached ? "Let go of the program. It runs on" : "Stopped the program");
    }

    /// <summary>Goes on from the line under the caret, without running what is between.</summary>
    internal async Task SetNext()
    {
        if (debugger.State != RunState.Paused) return;
        var to = Code.IsVisible ? await PlaceAt(Code.TextArea.Caret.Line) : IL.IsVisible && IL.SelectedItem is ILRow row ? await PlaceAt(row) : null;
        if (to is null) return;
        await debugger.Ask(s => { s.SetNext(to.Module.Path, to.Method, to.Start, to.End); return true; });
        await ShowThread(null);
        Say("The program goes on from here");
    }

    Task Restart() => debugger.State != RunState.Off && started is { } s ? Start(s.Path, s.Options) : Task.CompletedTask;

    /// <summary>The running copy would no longer match what is on screen.</summary>
    void RefuseWhileDebugging()
    {
        if (debugger.State != RunState.Off) throw new InvalidOperationException("Stop the program before changing its code.");
    }

    void ShowDebugButtons()
    {
        var state = debugger.State;
        DebugButton.IsEnabled = state == RunState.Off && tab.Current is not null;
        DebugBar.IsVisible = state != RunState.Off;
        PauseButton.IsEnabled = state == RunState.Running;
        ContinueButton.IsEnabled = OverButton.IsEnabled = IntoButton.IsEnabled = OutButton.IsEnabled = state == RunState.Paused;
        RestartButton.IsEnabled = !debugger.IsAttached;
        InputBox.IsEnabled = state is RunState.Running or RunState.Paused && debugger.HasInput;
        BreakpointList.ItemsSource = debugger.Breakpoints.ToList();
        if (state is not (RunState.Starting or RunState.Running)) return;
        DebugStatus.Text = state == RunState.Starting ? "Starting..." : "Running";
        DebugStatus.Classes.Set("error", false);
        // A step is over in a moment. Clearing everything for it would only flicker
        var old = frame;
        if (old is not null) DispatcherTimer.RunOnce(() => { if (frame == old && debugger.State == RunState.Running) ClearStop(); }, TimeSpan.FromMilliseconds(300));
    }

    void ShowDebugPanel(bool show)
    {
        if (show != DebugPanel.IsVisible) Right.RowDefinitions[5].Height = new GridLength(show ? 230 : 0);
        DebugPanel.IsVisible = DebugSplitter.IsVisible = show;
    }

    void Print(string text)
    {
        var all = Output.Text + text;
        Output.Text = all.Length > MostOutput ? all[^MostOutput..] : all;
        Output.CaretIndex = Output.Text.Length; // which scrolls there
    }

    void ClearStop()
    {
        frame = null;
        filling = true;
        Stack.ItemsSource = Threads.ItemsSource = LoadedFiles.ItemsSource = null;
        filling = false;
        values.Clear();
        ShowMarks();
    }

    // ---------- where it stopped ----------

    async Task ShowStop(Stop stop)
    {
        var d = stop.Details;
        if (stop.Exited)
        {
            ClearStop();
            Say("The program finished" + (d.Get("exit-code") is { Length: > 0 } code ? $" with exit code {code}" : ""));
            return;
        }
        bool exception = stop.Reason == "exception-received";
        DebugStatus.Text = stop.Reason switch
        {
            "exception-received" => $"{(d.Get("exception-stage") == "unhandled" ? "Unhandled " : "")}{d.Get("exception-name")}: {d.Get("exception")}".ReplaceLineEndings(" "),
            "breakpoint-hit" => "Stopped at a breakpoint",
            "entry-point-hit" => "Stopped at the first line",
            "break-statement" => "The program asked to stop here",
            _ => "Paused",
        };
        DebugStatus.Classes.Set("error", exception);
        Say("Ready");
        ShowDebugPanel(true);
        await ShowThread(null);
    }

    /// <param name="id">Null for the thread that stopped.</param>
    async Task ShowThread(string? id)
    {
        var (frames, threads, files) = await debugger.Ask(s =>
        {
            if (id is not null) s.SelectThread(id);
            return (s.Frames(200).Select(f => new FrameRow(f, f.Line > 0)).ToList(), s.Threads().Select(t => new ThreadRow(t)).ToList(), s.Loaded().Select(f => new FileRow(f)).ToList());
        });
        filling = true;
        Threads.ItemsSource = threads;
        LoadedFiles.ItemsSource = files;
        Stack.ItemsSource = frames;
        // Exceptions and pauses are often deep inside .NET. Show the program's own code that led there
        var shown = frames.FirstOrDefault(f => f.HasCode) ?? frames.FirstOrDefault();
        Stack.SelectedItem = shown;
        filling = false;
        if (shown is not null) await ShowFrame(shown);
    }

    async Task ShowFrame(FrameRow f)
    {
        frame = f;
        if (f.HasCode)
        {
            if (f.Frame.Path is not { } path) return;
            await AddFile(path); // which may be a library that wasn't open yet
            if (frame != f || modules.FirstOrDefault(m => m.Path == path) is not { } module) return;
            await ShowCode(module, f.Frame.Token, f.Frame.ILOffset);
        }
        else { ShowMarks(); Say("This is outside the program's own code, so there is nothing to show. Step out returns to it."); }
        if (frame == f) await ShowValues();
    }

    /// <summary>Goes to a piece of IL, in whichever of the C# and IL views is on screen.</summary>
    async Task ShowCode(OpenModule module, uint method, int offset)
    {
        bool il = tab.View == View.IL;
        if (tab.View is View.Hex or View.VisualBasic) SetView(View.CSharp);
        // A type that is on screen can contain the method, and then nothing has to move
        bool here = tab.Current?.Module == module && (il ? tab.Current.Token == method && IL.IsVisible : Code.IsVisible && source is { } s && s.Module == module && s.Code.Points.Any(p => p.Method == method));
        if (!here) await Go(new(module, il ? method : await Task.Run(() => module.Engine.GetOwner(method))));
        ShowMarks();
        if (il)
        {
            if (IL.IsVisible && RowAt(offset) is { } row) SelectIL(row);
        }
        else if (Code.IsVisible && LineOf(module, method, offset) is > 0 and var line)
        {
            Code.TextArea.Caret.Position = new(line, Code.Document.GetLineByNumber(line) is var l ? Code.Document.GetText(l).TakeWhile(char.IsWhiteSpace).Count() + 1 : 1);
            ScrollTo(line);
        }
    }

    void ScrollTo(int line) => Dispatcher.UIThread.Post(() =>
    {
        if (!Code.IsVisible || line > Code.Document.LineCount) return;
        UpdateLayout(); // new text has no size yet
        var view = Code.TextArea.TextView;
        double top = view.GetVisualTopByDocumentLine(line), room = view.Bounds.Height, edge = view.DefaultLineHeight * 2;
        if (top < view.VerticalOffset + edge || top > view.VerticalOffset + room - edge)
            ((Avalonia.Controls.Primitives.IScrollable)Code.TextArea).Offset = new(0, Math.Max(0, top - room / 3));
    }, DispatcherPriority.Loaded);

    // ---------- marks ----------

    /// <summary>The line in the C# view that a piece of IL belongs to, or 0.</summary>
    int LineOf(OpenModule module, uint method, int offset)
    {
        if (source is not { } s || s.Module != module) return 0;
        CodePoint? best = null;
        foreach (var p in s.Code.Points)
            if (p.Method == method && (best is null || p.Start <= offset && (best.Start > offset || p.Start > best.Start) || p.Start < best.Start && best.Start > offset)) best = p;
        return best?.Line ?? 0;
    }

    ILRow? RowAt(int offset) => (IL.ItemsSource as List<ILRow>)?.LastOrDefault(r => r.Line.Offset <= offset);

    /// <summary>Draws breakpoints and the current line in the view on screen.</summary>
    void ShowMarks()
    {
        var at = frame is { HasCode: true } f ? f.Frame : null;
        var stopped = at is null ? null : modules.FirstOrDefault(m => m.Path == at.Path);
        marks.Breakpoints.Clear();
        marks.Breakpoints.UnionWith(debugger.Breakpoints.Select(b => LineOf(b.Module, b.Method, b.Start)));
        marks.Off.Clear();
        marks.Off.UnionWith(debugger.Breakpoints.Where(b => !b.IsEnabled).Select(b => LineOf(b.Module, b.Method, b.Start)));
        marks.Off.ExceptWith(debugger.Breakpoints.Where(b => b.IsEnabled).Select(b => LineOf(b.Module, b.Method, b.Start)));
        marks.Current = stopped is null ? 0 : LineOf(stopped, at!.Token, at.ILOffset);
        marks.IsCaller = at is { Level: > 0 };
        Code.TextArea.TextView.Redraw();
        foreach (var margin in Code.TextArea.LeftMargins) margin.InvalidateVisual();

        if (IL.ItemsSource is not List<ILRow> list || tab.Current is not { } place) return;
        var dots = debugger.Breakpoints.Where(b => b.Module == place.Module && b.Method == place.Token).GroupBy(b => RowAt(b.Start)).Where(g => g.Key is not null).ToDictionary(g => g.Key!, g => g.Any(b => b.IsEnabled) ? "●" : "○");
        var current = stopped == place.Module && at!.Token == place.Token ? RowAt(at.ILOffset) : null;
        foreach (var row in list) row.Mark(dots.GetValueOrDefault(row, ""), row == current ? marks.IsCaller ? "▷" : "▶" : "");
    }

    // ---------- breakpoints ----------

    Task ToggleBreakpoint() =>
        Code.IsVisible ? ToggleBreakpoint(Code.TextArea.Caret.Line) : IL.IsVisible && IL.SelectedItem is ILRow row ? ToggleBreakpoint(row) : Task.CompletedTask;

    internal async Task ToggleBreakpoint(int line)
    {
        if (source is null) return;
        var here = debugger.Breakpoints.Where(b => LineOf(b.Module, b.Method, b.Start) == line).ToList();
        foreach (var b in here) await debugger.Remove(b);
        if (here.Count == 0) await debugger.Add(await PlaceAt(line));
    }

    async Task ToggleBreakpoint(ILRow row)
    {
        if (tab.Current is not { } place || !IL.IsVisible) return;
        var here = debugger.Breakpoints.Where(b => b.Module == place.Module && b.Method == place.Token && RowAt(b.Start) == row).ToList();
        foreach (var b in here) await debugger.Remove(b);
        if (here.Count > 0) return;
        var made = await PlaceAt(row);
        if (!debugger.Breakpoints.Any(b => b.Module == made.Module && b.Method == made.Method && b.Start == made.Start)) await debugger.Add(made);
    }

    /// <summary>Where the program can stop on a line of C#.</summary>
    Task<Breakpoint> PlaceAt(int line)
    {
        // The code that starts on this line, or that goes on over it
        if (source is not { } s || (s.Code.Points.Where(p => p.Line == line).OrderBy(p => p.Column).ThenBy(p => p.Start).FirstOrDefault()
            ?? s.Code.Points.Where(p => p.Line < line && p.EndLine >= line).MaxBy(p => p.Line)) is not { } point)
            throw new DebuggerException("There is no code to stop at on this line.");
        return Make(s.Module, point, Code.Document.GetText(Code.Document.GetLineByNumber(point.Line)).Trim());
    }

    async Task<Breakpoint> PlaceAt(ILRow row)
    {
        var place = tab.Current!;
        // Programs stop between lines of C#, so use the start of the one this instruction is in
        int offset = (int)row.Line.Offset;
        var code = await Task.Run(() => place.Module.Engine.GetSource(place.Module.Engine.GetOwner(place.Token)));
        var own = code.Points.Where(p => p.Method == place.Token).OrderBy(p => p.Start).ToList();
        var point = own.LastOrDefault(p => p.Start <= offset) ?? own.FirstOrDefault() ?? throw new DebuggerException("There is no code to stop at here.");
        return await Make(place.Module, point, code.Text.Split('\n')[point.Line - 1].Trim());
    }

    static async Task<Breakpoint> Make(OpenModule module, CodePoint point, string text)
    {
        var owner = await Task.Run(() => module.Engine.GetOwner(point.Method));
        return new(module, point.Method, point.Start, point.End, module.Entries.GetValueOrDefault(owner)?.FullName ?? $"0x{point.Method:X8}", text);
    }

    internal async Task RunToCursor()
    {
        if (debugger.State != RunState.Paused) return;
        if (Code.IsVisible) await debugger.RunTo(await PlaceAt(Code.TextArea.Caret.Line));
        else if (IL.IsVisible && IL.SelectedItem is ILRow row) await debugger.RunTo(await PlaceAt(row));
    }

    async Task RemoveBreakpoints() { foreach (var b in debugger.Breakpoints.ToList()) await debugger.Remove(b); }

    async Task EditBreakpoint(Breakpoint b) =>
        await Dialogs.Properties(this, "Breakpoint",
        [
            new("Condition", "text", b.Condition ?? "", null, "Only stop when this is true, like i == 3"),
            new("Stop from hit", "text", b.FromHit.ToString(), null, "3 goes on the first two times"),
            new("Print instead of stopping", "text", b.Message ?? "", null, "Goes to the output. {name} is replaced with a value, as in i is {i}"),
        ], changed =>
        {
            int from = b.FromHit;
            if (changed.TryGetValue("Stop from hit", out var hit) && (!int.TryParse(hit, out from) || from < 1)) throw new ArgumentException("The hit is a number, from 1.");
            return debugger.Change(b, () =>
            {
                static string? Text(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
                b.FromHit = from;
                if (changed.TryGetValue("Condition", out var condition)) b.Condition = Text(condition);
                if (changed.TryGetValue("Print instead of stopping", out var message)) b.Message = Text(message);
            });
        });

    Task Switch(Breakpoint b) => debugger.Change(b, () => b.IsEnabled = !b.IsEnabled);

    // ---------- variables ----------

    async Task ShowValues()
    {
        if (frame is not { } shown) return;
        var (wanted, old, function) = (watches.ToList(), new Dictionary<string, string>(before), shown.Frame.Function);
        var open = opened.ToHashSet();
        var rows = await debugger.Ask(s =>
        {
            var found = new List<ValueRow>();
            int level = shown.Frame.Level;
            IReadOnlyList<Variable> locals = [];
            try { locals = s.Locals(level); } catch (DebuggerException) { } // code from outside .NET has none
            foreach (var v in locals)
            {
                InspectedValue? inside = null;
                try { inside = s.Inspect(v.Name, level); } catch (DebuggerException) { } // its name can't be written in C#
                Fill(v.Name, v.Name, inside?.Value ?? v.Value, inside?.Type ?? v.Type, 0, inside, null);
            }
            foreach (var w in wanted)
            {
                try
                {
                    try { var v = s.Inspect(w, level); Fill("watch " + w, w, v.Value, v.Type, 0, v, w); }
                    catch (DebuggerException) { var v = s.Evaluate(w, level).Value; Fill("watch " + w, w, v.Value, v.Type, 0, null, w); }
                }
                catch (DebuggerException) { Fill("watch " + w, w, "not available here", "", 0, null, w); }
            }
            return found;

            void Fill(string path, string name, string value, string type, int depth, InspectedValue? inside, string? watch)
            {
                bool changed = old.TryGetValue($"{function} {path}", out var was) && was != value;
                var row = new ValueRow(path, name, value, type, depth, inside, watch, changed);
                found.Add(row);
                if (row.Arrow == "" || !open.Contains(path)) return;
                row.IsExpanded = true;
                foreach (var p in Parts(s, row)) Fill(p.Path, p.Name, p.Value, p.Type, p.Depth, p.Inside, null);
            }
        });
        if (frame != shown) return;
        values.Clear();
        values.AddRange(rows);
        if (shown.Frame.Level > 0) return;
        before.Clear();
        foreach (var r in rows) before[$"{function} {r.Path}"] = r.Value;
    }

    static List<ValueRow> Parts(LiveSession s, ValueRow row)
    {
        var parts = s.Inside(row.Inside!.Id, 0, MostParts).Select((p, i) => new ValueRow($"{row.Path}/{p.Name}", p.Name, p.Value, p.Type, row.Depth + 1, p, null, false)).ToList();
        if (row.Inside.Parts > parts.Count && parts.Count >= MostParts) parts.Add(new($"{row.Path}/...", $"{row.Inside.Parts - parts.Count} more", "", "", row.Depth + 1, null, null, false));
        return parts;
    }

    async Task Toggle(ValueRow row)
    {
        if (row.Arrow == "") return;
        if (row.IsExpanded)
        {
            row.IsExpanded = false;
            opened.Remove(row.Path);
            int at = values.IndexOf(row) + 1;
            values.RemoveRange(at, values.Skip(at).TakeWhile(v => v.Depth > row.Depth).Count());
            return;
        }
        var parts = await debugger.Ask(s => Parts(s, row));
        if (!values.Contains(row) || row.IsExpanded) return;
        row.IsExpanded = true;
        opened.Add(row.Path);
        values.InsertRange(values.IndexOf(row) + 1, parts);
    }

    void ValueKey(object? sender, KeyEventArgs e)
    {
        if (Values.SelectedItem is not ValueRow row || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Right && !row.IsExpanded || e.Key == Key.Left && row.IsExpanded) Run(() => Toggle(row));
        else if (e.Key is Key.Enter or Key.F2) Run(() => ChangeValue(row));
        else if (e.Key == Key.Delete && row.Watch is { } watch) { watches.Remove(watch); Run(ShowValues); }
        else return;
        e.Handled = true;
    }

    async Task ChangeValue(ValueRow row)
    {
        if (row.Inside is not { } inside || row.Value == "") return;
        if (await Dialogs.EditText(this, "Change value", $"New value of {row.Name} ({row.Type})", row.Value, text => debugger.Ask(s => { s.Change(inside, text.Trim()); return true; })))
            await ShowValues();
    }

    async Task AddWatch()
    {
        var text = WatchBox.Text?.Trim() ?? "";
        if (text == "") return;
        if (!watches.Contains(text)) watches.Add(text);
        WatchBox.Text = "";
        if (debugger.State == RunState.Paused) await ShowValues();
    }
}
