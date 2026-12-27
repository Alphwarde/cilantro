using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ilforge.Core;

namespace Ilforge.Desktop;

sealed class ILRow(ILLine line, bool isLink) : System.ComponentModel.INotifyPropertyChanged
{
    public ILLine Line => line;
    public bool IsLink => isLink;
    public string Dot { get; private set; } = "";
    public string Arrow { get; private set; } = "";
    public bool IsCurrent => Arrow != "";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public void Mark(string dot, string arrow)
    {
        if (dot == Dot && arrow == Arrow) return;
        (Dot, Arrow) = (dot, arrow);
        foreach (var name in new[] { nameof(Dot), nameof(Arrow), nameof(IsCurrent) }) PropertyChanged?.Invoke(this, new(name));
    }

    public int Index => Line.Index;
    public string Label => $"IL_{Line.Offset:X4}";
    public string OpCode => Line.OpCode;
    public string Operand => Line.Operand;
    public bool IsString => Line.Operand.StartsWith('"');
}

/// <summary>Something to jump to. Line is an IL instruction number.</summary>
sealed record Place(OpenModule Module, uint Token, int? Line = null);

public sealed partial class MainWindow : Window
{
    const int MaxResults = 1000;

    readonly IEngine engine = new Engine.Engine();
    readonly List<OpenModule> modules = [];
    readonly AvaloniaList<TreeItem> rows = [];
    readonly CSharpText csharp;
    readonly AvaloniaList<Tab> tabs = [];
    Tab tab = new(); // the one on screen
    int loadNumber;       // so a slow result can't replace a newer one
    bool selecting;       // the code is changing the selection, not the user
    bool closeConfirmed;
    Point pressedAt;

    public MainWindow() : this(new Preferences()) { }

    internal MainWindow(Preferences preferences)
    {
        this.preferences = preferences;
        InitializeComponent();
        Tree.ItemsSource = rows;
        tabs.Add(tab);
        Tabs.ItemsSource = tabs;
        Tabs.SelectedItem = tab;
        csharp = new CSharpText(this);
        Code.TextArea.TextView.LineTransformers.Add(csharp);
        Code.Options.EnableHyperlinks = Code.Options.EnableEmailHyperlinks = false;
        AvaloniaEdit.Search.SearchPanel.Install(Code);
        ActualThemeVariantChanged += (_, _) => Code.TextArea.TextView.Redraw();

        On(OpenButton, PickFiles);
        On(SaveButton, PickSave);
        On(ExportButton, PickExport);
        On(ResourceButton, PickResource);
        On(BackButton, () => Step(tab.Past, tab.Future));
        On(ForwardButton, () => Step(tab.Future, tab.Past));
        On(EditButton, () => tab.Current is { } p ? EditCSharp(p) : Task.CompletedTask);
        On(RefsButton, FindReferences);
        CloseResults.Click += (_, _) => ShowResults(null, []);
        foreach (var (button, shows) in new[] { (CSharpTab, View.CSharp), (BasicTab, View.VisualBasic), (ILTab, View.IL), (HexTab, View.Hex) })
            button.IsCheckedChanged += (_, _) =>
            {
                if (selecting || button.IsChecked != true) return;
                tab.View = shows;
                Run(Render);
            };
        OffsetBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Run(GoToOffset); } };
        Hex.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta) Run(CopyHex);
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) Run(EditBytes);
            else return;
            e.Handled = true;
        };
        Hex.DoubleTapped += (_, e) => { if (ItemAt<HexRow>(e.Source) is not null) Run(EditBytes); };

        Tabs.SelectionChanged += (_, _) => { if (!selecting && Tabs.SelectedItem is Tab t) Run(() => Switch(t)); };
        Tabs.AddHandler(Button.ClickEvent, (_, e) => { if (e.Source is Button { DataContext: Tab t }) Run(() => CloseTab(t)); });
        Tabs.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed || ItemAt<Tab>(e.Source) is not { } t) return;
            e.Handled = true;
            Run(() => CloseTab(t));
        }, RoutingStrategies.Tunnel);
        SearchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Run(Search); } };

        Tree.SelectionChanged += (_, _) =>
        {
            if (!selecting && Tree.SelectedItem is TreeItem { Token: uint token } item) Run(() => Go(new Place(item.Module, token)));
        };
        Tree.AddHandler(PointerPressedEvent, TreePressed, RoutingStrategies.Tunnel);
        Tree.DoubleTapped += (_, e) =>
        {
            if (ItemAt<TreeItem>(e.Source) is not { } i || IsTagged(e.Source, "arrow")) return;
            if (i.Kind == "assembly") Run(() => OpenAssembly(new(i.Module, i.Token!.Value))); else Toggle(i);
        };
        Tree.AddHandler(KeyDownEvent, TreeKey, RoutingStrategies.Tunnel);
        IL.AddHandler(PointerPressedEvent, ILPressed, RoutingStrategies.Tunnel);
        IL.DoubleTapped += (_, e) => { if (ItemAt<ILRow>(e.Source) is { } r && !(r.IsLink && IsTagged(e.Source, "operand"))) Run(() => EditInstruction(r.Line)); };
        IL.KeyDown += (_, e) =>
        {
            if (IL.SelectedItem is not ILRow r) return;
            Func<Task>? action = (e.Key, e.KeyModifiers) switch
            {
                (Key.Enter, KeyModifiers.None) => () => EditInstruction(r.Line),
                (Key.Insert, KeyModifiers.None) => () => InsertInstruction(r.Index),
                (Key.N, KeyModifiers.None) => NopIL,
                (Key.Delete, KeyModifiers.None) => RemoveIL,
                (Key.C, KeyModifiers.Control or KeyModifiers.Meta) => CopyIL,
                _ => null,
            };
            if (action is null) return;
            e.Handled = true;
            Run(action);
        };

        var view = Code.TextArea.TextView;
        // On the text area, not the view: the area captures the mouse, so the view never sees the release
        Code.TextArea.AddHandler(PointerPressedEvent, (_, e) => pressedAt = e.GetPosition(view), RoutingStrategies.Tunnel, true);
        Code.TextArea.AddHandler(PointerReleasedEvent, CodeReleased, RoutingStrategies.Tunnel, true);
        view.PointerMoved += (_, e) => view.Cursor = new Cursor(OffsetAt(e) is not int at || csharp.TargetAt(at) is null ? StandardCursorType.Ibeam : StandardCursorType.Hand);

        SetUpExploring();
        SetUpDebugging();
        SetUpMenus();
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
        catch (OperationCanceledException) { } // no longer wanted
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

    Entry? CurrentEntry => tab.Current is { } c ? c.Module.Entries.GetValueOrDefault(c.Token) : null;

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
                var m = await AddFile(path);
                Say($"Opened {m.Info.Name}, {m.Info.Runtime}, {m.Info.Architecture}");
                var start = new Place(m, m.Info.EntryPoint is uint main && m.Entries.ContainsKey(main) ? main : OpenModule.ModuleToken);
                await (tab.Current is null ? Go(start) : OpenTab(start));
            }
            catch (BadImageFormatException)
            {
                errors.Add($"{Path.GetFileName(path)} is not a .NET assembly. For a modern .NET app, open the .dll next to the program.");
            }
            catch (Exception e) { errors.Add($"{Path.GetFileName(path)}: {e.Message}"); }
        }
        if (errors.Count > 0) Say(string.Join("  ", errors), true);
    }

    async Task<OpenModule> AddFile(string path)
    {
        await opening.WaitAsync();
        try
        {
            if (modules.FirstOrDefault(m => SamePath(m.Path, path)) is { } known) return known;
            var options = preferences.Options();
            var m = await Task.Run(() =>
            {
                var opened = engine.Open(path);
                opened.SetOptions(options);
                return new OpenModule(path, opened);
            });
            modules.Add(m);
            rows.Add(m.Root);
            rows.AddRange(m.Root.VisibleChildren());
            return m;
        }
        finally { opening.Release(); }
    }

    async Task PickSave()
    {
        if (tab.Current?.Module is not { } m) return;
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Save patched copy", FileTypeChoices = [Assemblies],
            SuggestedFileName = $"{Path.GetFileNameWithoutExtension(m.Path)}.patched{Path.GetExtension(m.Path)}",
        });
        if (file?.TryGetLocalPath() is { } path) await SaveTo(m, path);
    }

    internal async Task SaveTo(OpenModule m, string path)
    {
        if (modules.Any(o => SamePath(path, o.Path)))
            throw new IOException("That is the original file. Pick another name, so you can always go back.");
        await Task.Run(() =>
        {
            var ms = new MemoryStream(); // so a failed save leaves no half-written file
            m.Engine.Save(ms);
            File.WriteAllBytes(path, ms.ToArray());
            m.Engine.MarkSaved();
        });
        m.SetPatched(m.Engine.IsEdited);
        Say($"Saved {path}");
    }

    Task PickExport() => tab.Current is { } place ? PickExport(place.Module) : Task.CompletedTask;

    async Task PickExport(OpenModule m)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Where should the project folder go?" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) await ExportTo(m, Path.Combine(path, Path.GetFileNameWithoutExtension(m.Path)));
    }

    internal async Task ExportTo(OpenModule m, string folder)
    {
        Say($"Exporting {m.Info.Name}...");
        int failures = await Task.Run(() => m.Engine.ExportProject(folder, (done, total) =>
            Dispatcher.UIThread.Post(() => Say($"Exporting {m.Info.Name}, {done} of {total} files"))));
        if (failures == 0) Say($"Exported to {folder}");
        else Say($"Exported to {folder}. {failures} parts could not be decompiled and are marked in the files.", true);
    }

    async Task PickResource()
    {
        if (tab.Current is not { } place || CurrentEntry is not { Kind: "resource" } entry) return;
        var file = await StorageProvider.SaveFilePickerAsync(new() { Title = "Save resource", SuggestedFileName = Path.GetFileName(entry.Name) });
        if (file?.TryGetLocalPath() is { } path) await SaveResource(place, path);
    }

    internal async Task SaveResource(Place place, string path)
    {
        await Task.Run(() => File.WriteAllBytes(path, place.Module.Engine.GetResource(place.Token).Data));
        Say($"Saved {path}");
    }

    internal async Task CloseModule(OpenModule m, bool ask = true)
    {
        if (ask && m.Patched && !await Dialogs.Confirm(this, $"{m.Info.Name} has unsaved patches. Close it anyway?", "Close")) return;
        foreach (var b in debugger.Breakpoints.Where(b => b.Module == m).ToList()) await debugger.Remove(b);
        modules.Remove(m);
        selecting = true;
        rows.RemoveAll(rows.Where(r => r.Module == m).ToList());
        selecting = false;
        foreach (var t in tabs) t.Forget(m);
        var active = tab.Current is null ? tabs.FirstOrDefault(t => t.Current is not null) ?? tab : tab;
        selecting = true;
        tabs.RemoveAll(tabs.Where(t => t.Current is null && t != active).ToList());
        selecting = false;
        ShowResults(null, []);
        await Activate(active);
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

    protected override void OnClosed(EventArgs e)
    {
        debugger.End();
        preferences.Files = [.. modules.Select(m => m.Path)];
        preferences.Save();
        base.OnClosed(e);
    }

    // ---------- tree ----------

    void TreePressed(object? sender, PointerPressedEventArgs e)
    {
        if (ItemAt<TreeItem>(e.Source) is not { } item) return;
        var buttons = e.GetCurrentPoint(this).Properties;
        if (buttons.IsRightButtonPressed) { e.Handled = true; return; } // the menu should not change what is on screen
        if (buttons.IsMiddleButtonPressed && item.Token is uint wanted)
        {
            e.Handled = true;
            Run(() => OpenTab(new(item.Module, wanted)));
        }
        if (!buttons.IsLeftButtonPressed) return;
        if (e.KeyModifiers == KeyModifiers.Control && item.Token is uint token)
        {
            e.Handled = true;
            Run(() => OpenTab(new(item.Module, token)));
            return;
        }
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

    // ---------- navigation ----------

    internal async Task Go(Place place)
    {
        if (!place.Module.Entries.ContainsKey(place.Token)) return;
        if (tab.Current is not null && tab.Current != place) tab.Past.Add(tab.Current);
        tab.Future.Clear();
        await Show(place);
    }

    async Task Step(List<Place> from, List<Place> to)
    {
        if (from.Count == 0) return;
        if (tab.Current is not null) to.Add(tab.Current);
        var place = from[^1];
        from.RemoveAt(from.Count - 1);
        await Show(place);
    }

    Task Show(Place place)
    {
        tab.Current = place;
        if (place.Line is not null) SetView(View.IL);
        Reveal(place);
        return Render();
    }

    void SetView(View view)
    {
        tab.View = view;
        selecting = true;
        CSharpTab.IsChecked = view == View.CSharp;
        BasicTab.IsChecked = view == View.VisualBasic;
        ILTab.IsChecked = view == View.IL;
        HexTab.IsChecked = view == View.Hex;
        selecting = false;
    }

    // ---------- tabs ----------

    internal async Task OpenTab(Place place)
    {
        if (!place.Module.Entries.ContainsKey(place.Token)) return;
        var t = new Tab { Current = place, View = tab.View };
        tabs.Insert(tabs.IndexOf(tab) + 1, t);
        await Switch(t);
    }

    Task Switch(Tab t)
    {
        if (t == tab) return Task.CompletedTask;
        tab.Scroll = Scroll;
        return Activate(t);
    }

    async Task Activate(Tab t)
    {
        tab = t;
        selecting = true;
        Tabs.SelectedItem = t;
        if (t.Current is null) Tree.SelectedItem = null;
        selecting = false;
        SetView(t.View);
        if (t.Current is { } place) Reveal(place);
        var scroll = t.Scroll;
        await Render();
        if (tab == t && scroll != default) Dispatcher.UIThread.Post(() => { if (tab == t) Scroll = scroll; }, DispatcherPriority.Loaded);
    }

    async Task CloseTab(Tab t)
    {
        int at = tabs.IndexOf(t);
        if (at < 0) return;
        if (tabs.Count == 1) tabs.Add(new Tab()); // there is always one
        selecting = true;
        tabs.RemoveAt(at);
        selecting = false;
        if (t == tab) await Activate(tabs[Math.Min(at, tabs.Count - 1)]);
        else ShowTabs();
    }

    Task NextTab(int step) => Switch(tabs[(tabs.IndexOf(tab) + step + tabs.Count) % tabs.Count]);

    void ShowTabs() => Tabs.IsVisible = tabs.Count > 1 || tab.Current is not null;

    /// <summary>Scroll position of whichever view is on screen.</summary>
    Vector Scroll
    {
        get => Code.IsVisible ? new(Code.HorizontalOffset, Code.VerticalOffset) : ScrollingList?.Scroll?.Offset ?? default;
        set
        {
            UpdateLayout(); // new content has no size yet
            // The editor's own ScrollToVerticalOffset does nothing
            if (Code.IsVisible) ((Avalonia.Controls.Primitives.IScrollable)Code.TextArea).Offset = value;
            else if (ScrollingList?.Scroll is { } s) s.Offset = value;
        }
    }

    ListBox? ScrollingList => IL.IsVisible ? IL : Hex.IsVisible ? Hex : null;

    // ---------- code ----------

    internal async Task Render()
    {
        int number = ++loadNumber;
        var entry = CurrentEntry;
        var view = tab.View;
        bool resource = entry?.Kind == "resource";
        tab.Title = entry?.Name ?? "Empty";
        tab.Tip = entry is null ? "" : $"{entry.FullName}\n{tab.Current!.Module.Path}";
        ShowTabs();
        bool code = entry is null || entry.IsCode || entry.Kind == "module";
        CSharpTab.Content = code ? "C#" : "Content";
        BasicTab.IsVisible = code;
        if (!code && view == View.VisualBasic) SetView(view = View.CSharp);
        ResourceButton.IsVisible = resource;
        OffsetBox.IsVisible = view == View.Hex && entry is not null;
        BackButton.IsEnabled = tab.Past.Count > 0;
        ForwardButton.IsEnabled = tab.Future.Count > 0;
        SaveButton.IsEnabled = ExportButton.IsEnabled = entry is not null;
        ShowDebugButtons();
        RefsButton.IsEnabled = entry?.IsCode == true;
        EditButton.IsEnabled = entry is { IsCode: true, Kind: not "delegate" };
        Heading.Text = entry is null ? "" : entry.IsCode ? $"{entry.FullName}   0x{entry.Token:X8}" : entry.FullName;
        if (entry is null || tab.Current is not { } place)
        {
            ShowMessage("Open a .NET assembly", "Drop a .dll or .exe here, or press Ctrl+O.");
            return;
        }
        if (view == View.IL && !entry.IsCode && entry.Kind != "module") { ShowMessage("No IL here", "Select a type or member to see its IL."); return; }

        var module = place.Module;
        try
        {
            if (resource && view == View.CSharp)
            {
                var content = await Task.Run(() => module.Engine.GetResource(place.Token));
                if (number == loadNumber) ShowResource(content);
            }
            else if (view == View.Hex)
            {
                var file = await Task.Run(() => resource ? new FileBytes(module.Engine.GetResource(place.Token).Data, 0, 0) : module.Engine.GetBytes(entry.IsCode ? place.Token : OpenModule.ModuleToken));
                if (number == loadNumber) ShowHex(file);
            }
            else if (entry.Kind == "assembly")
            {
                var a = module.Assemblies.First(a => a.Token == place.Token);
                ShowPlain($"{a.Name}\nVersion {a.Version}\n{(a.File is null ? "Its file was not found." : $"{a.File}\n\nDouble-click it in the tree to open it.")}");
            }
            else if (entry.Kind == "table" || view == View.IL && entry.Kind != "method")
            {
                var text = await Task.Run(() => entry.Kind == "table" ? module.Engine.GetStructureText(place.Token) : module.Engine.Disassemble(place.Token));
                if (number != loadNumber) return;
                if (entry.Kind == "table") { ShowPlain(text); return; }
                csharp.Read(text);
                ShowText(text);
            }
            else if (view == View.IL)
            {
                var lines = await Task.Run(() => module.Engine.GetIL(place.Token));
                if (number != loadNumber) return;
                if (lines.Count == 0) { ShowMessage("No body", "This method is abstract or external."); return; }
                var list = lines.Select(l => new ILRow(l, Target(module, l) is not null || BranchTarget(l) is not null || l.IsOutside)).ToList();
                IL.ItemsSource = list;
                Only(IL);
                ShowMarks();
                if (place.Line is int n && n < list.Count) SelectIL(list[n]);
                else if (list.FirstOrDefault(r => r.IsCurrent) is { } current) SelectIL(current);
            }
            else if (view == View.VisualBasic)
            {
                var work = Task.Run(() => module.Engine.DecompileToBasic(place.Token));
                if (await Task.WhenAny(work, Task.Delay(400)) != work && number == loadNumber) ShowMessage("Translating...", "The first time takes a few seconds.");
                var text = await work;
                if (number != loadNumber) return;
                csharp.Read(text, basic: true);
                ShowText(text);
            }
            else
            {
                var work = Task.Run(() => module.Engine.GetSource(place.Token));
                if (await Task.WhenAny(work, Task.Delay(400)) != work && number == loadNumber)
                    ShowMessage("Decompiling...", "Very large types can take a while the first time.");
                var found = await work;
                if (number != loadNumber) return;
                csharp.Read(found.Text, found.Links, place.Token);
                ShowText(found.Text);
                source = (module, found);
                ShowMarks();
                if (marks.Current > 0) ScrollTo(marks.Current);
            }
        }
        catch (Exception e) when (number == loadNumber) { ShowMessage("Could not show this", e.Message); }
        catch (Exception) { /* the user has moved on */ }
    }

    void ShowText(string text)
    {
        source = null;
        marks.Breakpoints.Clear();
        marks.Current = 0;
        Code.Text = text;
        Code.ScrollToHome();
        Only(Code);
    }

    void ShowPlain(string text)
    {
        csharp.Read(""); // no colors or links
        ShowText(text);
    }

    void ShowResource(ResourceContent content)
    {
        if (content.Text is { } text)
        {
            ShowPlain(text);
        }
        else if (IsImage(content.Data) && ReadImage(content.Data) is { } image)
        {
            var before = Picture.Source as IDisposable;
            Picture.Source = image;
            before?.Dispose();
            Heading.Text += $"   {image.PixelSize.Width} × {image.PixelSize.Height}";
            Only(Picture);
        }
        else ShowHex(new(content.Data, 0, 0));
    }

    static bool IsImage(byte[] d) => d is [0x89, (byte)'P', (byte)'N', (byte)'G', ..] or [0xFF, 0xD8, 0xFF, ..] or [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..]
        or [(byte)'B', (byte)'M', ..] or [0, 0, 1, 0, ..] or [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..];

    static Bitmap? ReadImage(byte[] data)
    {
        try { return new Bitmap(new MemoryStream(data)); }
        catch (Exception) { return null; } // it only looked like one
    }

    void ShowHex(FileBytes file)
    {
        if (file.Data.Length == 0) { ShowMessage("Empty", "There are no bytes here."); return; }
        Hex.ItemsSource = new HexRows(file);
        Only(Hex);
        if (file.Length > 0) ScrollHex(file.Start + file.Length - 1, select: false); // the end first, so all of it is visible if it fits
        ScrollHex(file.Start, select: false);
    }

    void ScrollHex(int offset, bool select)
    {
        int row = offset / HexRow.Width;
        if (select) Hex.SelectedIndex = row;
        Dispatcher.UIThread.Post(() => Hex.ScrollIntoView(row), DispatcherPriority.Loaded);
    }

    Task GoToOffset()
    {
        if (Hex.ItemsSource is not HexRows shown || !Hex.IsVisible) return Task.CompletedTask;
        var text = OffsetBox.Text?.Trim() ?? "";
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (!int.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var offset) || offset < 0)
            throw new ArgumentException("Type an offset in hex, like 1A0.");
        if (offset >= shown.File.Data.Length) throw new ArgumentException($"The last offset is {shown.File.Data.Length - 1:X}.");
        ScrollHex(offset, select: true);
        return Task.CompletedTask;
    }

    async Task CopyHex()
    {
        if (Clipboard is null || Hex.Selection.Count == 0) return;
        await Clipboard.SetTextAsync(string.Join("\n", Hex.Selection.SelectedIndexes.Order().Select(i => Hex.Items[i])));
        Say($"Copied {Hex.Selection.Count} lines");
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
        Hex.IsVisible = shown == Hex;
        Picture.IsVisible = shown == Picture;
        Message.IsVisible = shown == Message;
    }

    void ShowMessage(string title, string text)
    {
        MessageTitle.Text = title;
        MessageText.Text = text;
        Only(Message);
    }

    static uint? Target(OpenModule m, ILLine l) => l.OperandToken is uint t && m.Entries.ContainsKey(t) ? t : null;

    internal static uint? BranchTarget(ILLine l) =>
        l.Operand.StartsWith("IL_") && uint.TryParse(l.Operand.AsSpan(3), System.Globalization.NumberStyles.HexNumber, null, out var offset) ? offset : null;

    void ILPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsTagged(e.Source, "mark") && ItemAt<ILRow>(e.Source) is { } marked && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            Run(() => ToggleBreakpoint(marked));
            return;
        }
        if (tab.Current is not { } place || !IsTagged(e.Source, "operand") || ItemAt<ILRow>(e.Source) is not { IsLink: true } row
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (Target(place.Module, row.Line) is uint token) Run(() => Go(new Place(place.Module, token)));
        else if (row.Line.IsOutside) Run(async () =>
            await GoOutside(await Task.Run(() => place.Module.Engine.Locate(place.Token, row.Index)) ?? throw new FileNotFoundException("The file this is in was not found. Open it with Ctrl+O.")));
        else if (IL.Items.OfType<ILRow>().FirstOrDefault(r => r.Line.Offset == BranchTarget(row.Line)) is { } target) SelectIL(target);
    }

    void CodeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton is not (MouseButton.Left or MouseButton.Middle) || tab.Current is null) return;
        var moved = e.GetPosition(Code.TextArea.TextView) - pressedAt;
        if (e.GetPosition(Code.TextArea.TextView).X < 0) return; // line numbers
        if (Math.Abs(moved.X) + Math.Abs(moved.Y) > 4) return; // selecting text
        bool newTab = e.InitialPressMouseButton == MouseButton.Middle || e.KeyModifiers == KeyModifiers.Control;
        if (OffsetAt(e) is int at && csharp.TargetAt(at) is { } link) Run(() => Follow(link, newTab));
    }

    // ---------- keyboard ----------

    void Shortcut(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta, alt = e.KeyModifiers == KeyModifiers.Alt;
        bool typing = e.Source is Visual v && v.FindAncestorOfType<TextBox>(true) is not null;
        bool plain = e.KeyModifiers == KeyModifiers.None && !typing, both = e.KeyModifiers is (KeyModifiers.Control | KeyModifiers.Shift);
        bool In(Control list) => e.Source is Visual x && (x == list || list.IsVisualAncestorOf(x));
        Func<Task>? action = e.Key switch
        {
            Key.Z when ctrl && !typing => () => Undo(),
            Key.Y when ctrl && !typing => () => Undo(true),
            Key.Z when both && !typing => () => Undo(true),
            Key.E when both && tab.Current is { } p => () => EditBody(p),
            Key.F2 when plain && !In(Values) && Subject is { } p => () => Rename(p),
            Key.Enter when alt && Subject is { } p => () => EditProperties(p),
            Key.Delete when plain && In(Tree) && tab.Current is { } p => () => Delete(p),
            Key.F12 when plain && LinkAtCaret() is { } link => () => Follow(link),
            Key.R when ctrl && Subject is { } p => () => Analyze(p),
            Key.G when ctrl => PickToken,
            Key.B when ctrl && !typing => ToggleBookmark,
            Key.B when both => () => { ShowBookmarks(); return Task.CompletedTask; },
            Key.F when ctrl && Hex.IsVisible => FindBytes,
            Key.F3 when plain && Hex.IsVisible && findAgain is { } again => again,
            Key.F10 when e.KeyModifiers == KeyModifiers.Control => RunToCursor,
            Key.O when ctrl => PickFiles,
            Key.S when ctrl => PickSave,
            Key.E when ctrl && tab.Current is { } p => () => EditCSharp(p),
            Key.S when e.KeyModifiers is (KeyModifiers.Control | KeyModifiers.Alt) => () => { OpenScripts(); return Task.CompletedTask; },
            Key.K when ctrl => () => { SearchBox.Focus(); SearchBox.SelectAll(); return Task.CompletedTask; },
            Key.W when ctrl => () => CloseTab(tab),
            Key.T when ctrl && tab.Current is { } place => () => OpenTab(place),
            Key.Tab when e.KeyModifiers == KeyModifiers.Control => () => NextTab(1),
            Key.Tab when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) => () => NextTab(-1),
            Key.Left when alt => () => Step(tab.Past, tab.Future),
            Key.Right when alt => () => Step(tab.Future, tab.Past),
            Key.X when e.KeyModifiers == KeyModifiers.None && !typing => FindReferences,
            Key.P or >= Key.F5 and <= Key.F11 when DebugKey(e.Key, e.KeyModifiers) is { } debug => debug,
            Key.Escape when Results.IsVisible && !typing => () => { ShowResults(null, []); return Task.CompletedTask; },
            _ => null,
        };
        if (action is null) return;
        e.Handled = true;
        Run(action);
    }
}
