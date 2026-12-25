using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ilforge.Core;

namespace Ilforge.Desktop;

sealed record ILRow(ILLine Line, bool IsLink)
{
    public int Index => Line.Index;
    public string Label => $"IL_{Line.Offset:X4}";
    public string OpCode => Line.OpCode;
    public string Operand => Line.Operand;
    public bool IsString => Line.Operand.StartsWith('"');
}

/// <summary>Something to jump to. Line is an IL instruction number.</summary>
sealed record Place(OpenModule Module, uint Token, int? Line = null);

sealed record ResultRow(Place Place, string Name, string Text);

public sealed partial class MainWindow : Window
{
    const int MaxResults = 1000;

    readonly IEngine engine = new Engine.Engine();
    readonly List<OpenModule> modules = [];
    readonly AvaloniaList<TreeItem> rows = [];
    readonly CSharpText csharp;
    readonly List<Place> past = [], future = [];
    Place? current;
    int loadNumber;       // so a slow result can't replace a newer one
    bool selecting;       // the code is changing the selection, not the user
    bool closeConfirmed;
    Point pressedAt;

    public MainWindow()
    {
        InitializeComponent();
        Tree.ItemsSource = rows;
        csharp = new CSharpText(this);
        Code.TextArea.TextView.LineTransformers.Add(csharp);
        Code.Options.EnableHyperlinks = Code.Options.EnableEmailHyperlinks = false;
        AvaloniaEdit.Search.SearchPanel.Install(Code);
        ActualThemeVariantChanged += (_, _) => Code.TextArea.TextView.Redraw();

        On(OpenButton, PickFiles);
        On(SaveButton, PickSave);
        On(BackButton, () => Step(past, future));
        On(ForwardButton, () => Step(future, past));
        On(EditButton, EditMethod);
        On(RefsButton, FindReferences);
        CloseResults.Click += (_, _) => ShowResults(null, []);
        CSharpTab.IsCheckedChanged += (_, _) => { if (!selecting) Run(Render); };
        SearchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Run(Search); } };

        Tree.SelectionChanged += (_, _) =>
        {
            if (!selecting && Tree.SelectedItem is TreeItem { Token: uint token } item) Run(() => Go(new Place(item.Module, token)));
        };
        Tree.AddHandler(PointerPressedEvent, TreePressed, RoutingStrategies.Tunnel);
        Tree.DoubleTapped += (_, e) => { if (ItemAt<TreeItem>(e.Source) is { } i && !IsTagged(e.Source, "arrow")) Toggle(i); };
        Tree.AddHandler(KeyDownEvent, TreeKey, RoutingStrategies.Tunnel);
        var close = new MenuItem { Header = "Close assembly" };
        close.Click += (_, _) => Run(() => Tree.SelectedItem is TreeItem i ? CloseModule(i.Module) : Task.CompletedTask);
        Tree.ContextMenu = new ContextMenu { ItemsSource = new[] { close } };

        IL.AddHandler(PointerPressedEvent, ILPressed, RoutingStrategies.Tunnel);
        IL.DoubleTapped += (_, e) => { if (ItemAt<ILRow>(e.Source) is { } r && !(r.IsLink && IsTagged(e.Source, "operand"))) Run(() => EditInstruction(r.Line)); };
        IL.KeyDown += (_, e) => { if (e.Key == Key.Enter && IL.SelectedItem is ILRow r) { e.Handled = true; Run(() => EditInstruction(r.Line)); } };

        ResultList.Tapped += (_, e) => { if (ItemAt<ResultRow>(e.Source) is { } r) Run(() => Go(r.Place)); };
        ResultList.KeyDown += (_, e) => { if (e.Key == Key.Enter && ResultList.SelectedItem is ResultRow r) { e.Handled = true; Run(() => Go(r.Place)); } };

        var view = Code.TextArea.TextView;
        // On the text area, not the view: the area captures the mouse, so the view never sees the release
        Code.TextArea.AddHandler(PointerPressedEvent, (_, e) => pressedAt = e.GetPosition(view), RoutingStrategies.Tunnel, true);
        Code.TextArea.AddHandler(PointerReleasedEvent, CodeReleased, RoutingStrategies.Tunnel, true);
        view.PointerMoved += (_, e) => view.Cursor = new Cursor(LinkAt(e) is null ? StandardCursorType.Ibeam : StandardCursorType.Hand);

        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (files is { Count: > 0 }) Run(() => OpenFiles(files));
        });
    }

    // ---------- helpers ----------

    void On(Button button, Func<Task> action) => button.Click += (_, _) => Run(action);

    /// <summary>Every action goes through here, so a failure ends up in the status bar.</summary>
    async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { Say(e.Message, true); }
    }

    void Say(string text, bool error = false)
    {
        Status.Text = text.ReplaceLineEndings(" ");
        Status.Classes.Set("error", error);
    }

    static T? ItemAt<T>(object? source) where T : class =>
        (source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as T;

    static bool IsTagged(object? source, string tag) => source is Control { Tag: string t } && t == tag;

    Entry? CurrentEntry => current is { } c ? c.Module.Entries.GetValueOrDefault(c.Token) : null;

    // ---------- files ----------

    static readonly FilePickerFileType Assemblies = new(".NET assemblies") { Patterns = ["*.dll", "*.exe", "*.netmodule"] };

    async Task PickFiles()
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Open .NET assemblies", AllowMultiple = true, FileTypeFilter = [Assemblies, FilePickerFileTypes.All],
        });
        await OpenFiles(picked.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    internal async Task OpenFiles(IEnumerable<string> paths)
    {
        var errors = new List<string>();
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            Say($"Opening {Path.GetFileName(path)}...");
            try
            {
                var m = await Task.Run(() => new OpenModule(path, engine.Open(path)));
                modules.Add(m);
                rows.Add(m.Root);
                rows.AddRange(m.Root.VisibleChildren());
                Say($"Opened {m.Info.Name}, {m.Info.Runtime}, {m.Info.Architecture}");
                if (m.Info.EntryPoint is uint main && m.Entries.ContainsKey(main)) await Go(new Place(m, main));
            }
            catch (BadImageFormatException)
            {
                errors.Add($"{Path.GetFileName(path)} is not a .NET assembly. For a modern .NET app, open the .dll next to the program.");
            }
            catch (Exception e) { errors.Add($"{Path.GetFileName(path)}: {e.Message}"); }
        }
        if (errors.Count > 0) Say(string.Join("  ", errors), true);
    }

    async Task PickSave()
    {
        if (current?.Module is not { } m) return;
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Save patched copy", FileTypeChoices = [Assemblies],
            SuggestedFileName = $"{Path.GetFileNameWithoutExtension(m.Path)}.patched{Path.GetExtension(m.Path)}",
        });
        if (file?.TryGetLocalPath() is { } path) await SaveTo(m, path);
    }

    internal async Task SaveTo(OpenModule m, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(path), m.Path, comparison))
            throw new IOException("That is the original file. Pick another name, so you can always go back.");
        await Task.Run(() =>
        {
            var ms = new MemoryStream(); // so a failed save leaves no half-written file
            m.Engine.Save(ms);
            File.WriteAllBytes(path, ms.ToArray());
        });
        m.SetPatched(false);
        Say($"Saved {path}");
    }

    async Task CloseModule(OpenModule m)
    {
        if (m.Patched && !await Dialogs.Confirm(this, $"{m.Info.Name} has unsaved patches. Close it anyway?", "Close")) return;
        modules.Remove(m);
        selecting = true;
        rows.RemoveAll(rows.Where(r => r.Module == m).ToList());
        selecting = false;
        past.RemoveAll(p => p.Module == m);
        future.RemoveAll(p => p.Module == m);
        if (current?.Module == m) current = null;
        ShowResults(null, []);
        await Render();
        Say("Ready");
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!closeConfirmed && modules.Any(m => m.Patched))
        {
            e.Cancel = true;
            Run(async () =>
            {
                if (!await Dialogs.Confirm(this, "There are unsaved patches. Quit anyway?", "Quit")) return;
                closeConfirmed = true;
                Close();
            });
        }
        base.OnClosing(e);
    }

    // ---------- tree ----------

    void TreePressed(object? sender, PointerPressedEventArgs e)
    {
        if (ItemAt<TreeItem>(e.Source) is not { } item || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (IsTagged(e.Source, "arrow")) { Toggle(item); Tree.ContainerFromItem(item)?.Focus(); e.Handled = true; }
    }

    void TreeKey(object? sender, KeyEventArgs e)
    {
        if (Tree.SelectedItem is not TreeItem item || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key is Key.Enter or Key.Space) Toggle(item);
        else if (e.Key == Key.Right && !item.IsExpanded) Toggle(item);
        else if (e.Key == Key.Left && item.IsExpanded) Toggle(item);
        else if (e.Key == Key.Left && item.Parent is { } parent) Tree.SelectedItem = parent;
        else return;
        if (Tree.SelectedItem is { } now) Tree.ContainerFromItem(now)?.Focus();
        e.Handled = true;
    }

    void Toggle(TreeItem item)
    {
        if (item.Children.Count == 0) return;
        int at = rows.IndexOf(item) + 1;
        if (item.IsExpanded)
        {
            var hidden = item.VisibleChildren().ToList();
            item.SetExpanded(false);
            if (at > 0)
            {
                // Don't let the selection and the keyboard focus disappear with the rows
                if (Tree.SelectedItem is TreeItem s && hidden.Contains(s))
                {
                    selecting = true;
                    Tree.SelectedItem = item;
                    selecting = false;
                }
                rows.RemoveRange(at, hidden.Count);
            }
        }
        else
        {
            item.SetExpanded(true);
            if (at > 0) rows.InsertRange(at, item.VisibleChildren().ToList());
        }
    }

    void Reveal(Place place)
    {
        if (place.Module.ItemFor(place.Token) is not { } item) return;
        var parents = new Stack<TreeItem>();
        for (var p = item.Parent; p is not null; p = p.Parent) parents.Push(p);
        foreach (var p in parents) if (!p.IsExpanded) Toggle(p);
        selecting = true;
        Tree.SelectedItem = item;
        selecting = false;
        Tree.ScrollIntoView(item);
    }

    void RebuildTree(OpenModule m, IReadOnlyList<TypeNode> types)
    {
        selecting = true;
        int at = rows.IndexOf(m.Root);
        rows.RemoveRange(at, rows.Count(r => r.Module == m));
        m.Rebuild(types);
        rows.Insert(at, m.Root);
        if (m.Root.IsExpanded) rows.InsertRange(at + 1, m.Root.VisibleChildren().ToList());
        selecting = false;
    }

    // ---------- navigation ----------

    internal async Task Go(Place place)
    {
        if (!place.Module.Entries.ContainsKey(place.Token)) return;
        if (current is not null && current != place) past.Add(current);
        future.Clear();
        await Show(place);
    }

    async Task Step(List<Place> from, List<Place> to)
    {
        if (from.Count == 0) return;
        if (current is not null) to.Add(current);
        var place = from[^1];
        from.RemoveAt(from.Count - 1);
        await Show(place);
    }

    Task Show(Place place)
    {
        current = place;
        if (place.Line is not null) SetView(il: true);
        Reveal(place);
        return Render();
    }

    void SetView(bool il)
    {
        selecting = true;
        ILTab.IsChecked = il;
        CSharpTab.IsChecked = !il;
        selecting = false;
    }

    // ---------- code ----------

    internal async Task Render()
    {
        int number = ++loadNumber;
        var entry = CurrentEntry;
        bool il = ILTab.IsChecked == true;
        BackButton.IsEnabled = past.Count > 0;
        ForwardButton.IsEnabled = future.Count > 0;
        SaveButton.IsEnabled = RefsButton.IsEnabled = entry is not null;
        EditButton.IsEnabled = entry?.Kind == "method";
        Heading.Text = entry is null ? "" : $"{entry.FullName}   0x{entry.Token:X8}";
        if (entry is null || current is not { } place)
        {
            ShowMessage("Open a .NET assembly", "Drop a .dll or .exe here, or press Ctrl+O.");
            return;
        }
        if (il && entry.Kind != "method") { ShowMessage("No IL here", "Select a method to see its IL."); return; }

        var module = place.Module;
        try
        {
            if (il)
            {
                var lines = await Task.Run(() => module.Engine.GetIL(place.Token));
                if (number != loadNumber) return;
                if (lines.Count == 0) { ShowMessage("No body", "This method is abstract or external."); return; }
                var list = lines.Select(l => new ILRow(l, Target(module, l) is not null || BranchTarget(l) is not null)).ToList();
                IL.ItemsSource = list;
                Only(IL);
                if (place.Line is int n && n < list.Count) SelectIL(list[n]);
            }
            else
            {
                var work = Task.Run(() => module.Engine.Decompile(place.Token));
                if (await Task.WhenAny(work, Task.Delay(400)) != work && number == loadNumber)
                    ShowMessage("Decompiling...", "Very large types can take a while the first time.");
                var text = await work;
                if (number != loadNumber) return;
                csharp.Read(text, module, place.Token);
                Code.Text = text;
                Code.ScrollToHome();
                Only(Code);
            }
        }
        catch (Exception e) when (number == loadNumber) { ShowMessage("Could not show this", e.Message); }
        catch (Exception) { /* the user has moved on */ }
    }

    void SelectIL(ILRow row)
    {
        IL.SelectedItem = row;
        Dispatcher.UIThread.Post(() => IL.ScrollIntoView(row), DispatcherPriority.Loaded); // once the list has a size
    }

    void Only(Control shown)
    {
        Code.IsVisible = shown == Code;
        IL.IsVisible = shown == IL;
        Message.IsVisible = shown == Message;
    }

    void ShowMessage(string title, string text)
    {
        MessageTitle.Text = title;
        MessageText.Text = text;
        Only(Message);
    }

    static uint? Target(OpenModule m, ILLine l) => l.OperandToken is uint t && m.Entries.ContainsKey(t) ? t : null;

    static uint? BranchTarget(ILLine l) =>
        l.Operand.StartsWith("IL_") && uint.TryParse(l.Operand.AsSpan(3), System.Globalization.NumberStyles.HexNumber, null, out var offset) ? offset : null;

    void ILPressed(object? sender, PointerPressedEventArgs e)
    {
        if (current is not { } place || !IsTagged(e.Source, "operand") || ItemAt<ILRow>(e.Source) is not { IsLink: true } row
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (Target(place.Module, row.Line) is uint token) Run(() => Go(new Place(place.Module, token)));
        else if (IL.Items.OfType<ILRow>().FirstOrDefault(r => r.Line.Offset == BranchTarget(row.Line)) is { } target) SelectIL(target);
    }

    uint? LinkAt(PointerEventArgs e)
    {
        var view = Code.TextArea.TextView;
        return view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset) is { } at && !at.IsAtEndOfLine
            ? csharp.TargetAt(Code.Document.GetOffset(at.Location)) : null;
    }

    void CodeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || current is not { } place) return;
        var moved = e.GetPosition(Code.TextArea.TextView) - pressedAt;
        if (e.GetPosition(Code.TextArea.TextView).X < 0) return; // line numbers
        if (Math.Abs(moved.X) + Math.Abs(moved.Y) > 4) return; // selecting text
        if (LinkAt(e) is uint token) Run(() => Go(new Place(place.Module, token)));
    }

    // ---------- search and references ----------

    internal async Task Search()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        if (query.Length == 0) return;
        Say("Searching...");
        var searched = modules.ToList();
        var found = await Task.Run(() => searched.SelectMany(m =>
            m.Entries.Values
                .Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || $"0x{e.Token:X8}".Equals(query, StringComparison.OrdinalIgnoreCase))
                .Select(e => new ResultRow(new(m, e.Token), e.FullName, e.Kind))
                .Concat(m.Engine.FindStrings(query).Select(r => ToRow(m, r)))).ToList());
        ShowResults($"Search: {query}", found);
        Say("Ready");
    }

    internal async Task FindReferences()
    {
        if (current is not { } place || CurrentEntry is not { } entry) return;
        var found = await Task.Run(() => place.Module.Engine.FindReferences(place.Token).Select(r => ToRow(place.Module, r)).ToList());
        ShowResults($"References to {entry.Name}", found);
    }

    static ResultRow ToRow(OpenModule m, Reference r) => new(new(m, r.MethodToken, r.Index), r.Method, r.Text);

    void ShowResults(string? title, IReadOnlyList<ResultRow> found)
    {
        bool show = title is not null;
        if (show != Results.IsVisible) Right.RowDefinitions[3].Height = new GridLength(show ? 200 : 0);
        Results.IsVisible = ResultsSplitter.IsVisible = show;
        ResultsTitle.Text = found.Count > MaxResults ? $"{title} (first {MaxResults} of {found.Count})" : $"{title} ({found.Count})";
        ResultList.ItemsSource = found.Take(MaxResults).ToList();
    }

    // ---------- editing ----------

    async Task EditInstruction(ILLine line)
    {
        if (current is not { } place) return;
        var operand = line.OperandToken is uint t ? $"0x{t:X8}" : line.Operand;
        if (await Dialogs.EditInstruction(this, line.OpCode, operand, (op, value) => Patch(place, line.Index, op, value)))
            Say($"Patched instruction {line.Index}");
    }

    internal async Task Patch(Place place, int index, string opCode, string operand)
    {
        await Task.Run(() => place.Module.Engine.PatchInstruction(place.Token, index, opCode, operand));
        place.Module.SetPatched(true);
        if (current?.Module == place.Module)
        {
            if (current.Token == place.Token) current = place with { Line = index };
            await Render();
        }
    }

    async Task EditMethod()
    {
        if (current is not { } place || CurrentEntry is not { Kind: "method" } entry) return;
        string text = "", note = "";
        try { text = CSharpText.BodyOf(await Task.Run(() => place.Module.Engine.Decompile(place.Token))); }
        catch (Exception e) { note = e.Message; }
        if (await Dialogs.EditMethod(this, entry.Display, text, note, body => Compile(place, body)))
            Say($"Compiled {entry.Name}");
    }

    /// <summary>Returns the errors, or nothing if it worked.</summary>
    internal async Task<IReadOnlyList<string>> Compile(Place place, string body)
    {
        var m = place.Module;
        var (result, types) = await Task.Run(() =>
        {
            var r = m.Engine.ReplaceBody(place.Token, body);
            return (r, r.Ok ? m.Engine.GetTypes() : []);
        });
        if (!result.Ok) return result.Errors;
        RebuildTree(m, types);
        m.SetPatched(true);
        if (current is not null)
        {
            if (current == place) current = place with { Line = null };
            Reveal(current);
        }
        await Render();
        return [];
    }

    // ---------- keyboard ----------

    void Shortcut(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta, alt = e.KeyModifiers == KeyModifiers.Alt;
        bool typing = e.Source is Visual v && v.FindAncestorOfType<TextBox>(true) is not null;
        Func<Task>? action = e.Key switch
        {
            Key.O when ctrl => PickFiles,
            Key.S when ctrl => PickSave,
            Key.E when ctrl => EditMethod,
            Key.K when ctrl => () => { SearchBox.Focus(); SearchBox.SelectAll(); return Task.CompletedTask; },
            Key.Left when alt => () => Step(past, future),
            Key.Right when alt => () => Step(future, past),
            Key.X when e.KeyModifiers == KeyModifiers.None && !typing => FindReferences,
            Key.Escape when Results.IsVisible && !typing => () => { ShowResults(null, []); return Task.CompletedTask; },
            _ => null,
        };
        if (action is null) return;
        e.Handled = true;
        Run(action);
    }
}
