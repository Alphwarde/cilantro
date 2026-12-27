using System.Text.RegularExpressions;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Ilforge.Core;
using Ilforge.Debug;

namespace Ilforge.Desktop;

// Finding things: links to other files, search, analysis, bookmarks and options.
public sealed partial class MainWindow
{
    readonly Preferences preferences;
    readonly AvaloniaList<ResultRow> results = [];
    readonly SemaphoreSlim opening = new(1);
    Func<Task>? findAgain; // F3 in the hex view

    void SetUpExploring()
    {
        var view = Code.TextArea.TextView;
        view.BackgroundRenderers.Add(new SameNames(this, csharp));
        Code.TextArea.Caret.PositionChanged += (_, _) =>
        {
            int now = LinkAtCaret()?.Id ?? 0;
            if (now == csharp.Selected) return;
            csharp.Selected = now;
            view.InvalidateLayer(AvaloniaEdit.Rendering.KnownLayer.Selection);
        };
        view.PointerHover += (_, e) => Run(() => ShowTip(OffsetAt(e) is int at ? csharp.LinkAt(at) : null));
        view.PointerHoverStopped += (_, _) => HideTip();
        view.PointerExited += (_, _) => HideTip();

        ResultList.ItemsSource = results;
        ResultList.AddHandler(PointerPressedEvent, (_, e) => // not Tapped, which leaves out the second of two quick clicks
        {
            if (!IsTagged(e.Source, "arrow") || ItemAt<ResultRow>(e.Source) is not { Arrow: not "" } r || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Run(() => Toggle(r));
        }, RoutingStrategies.Tunnel);
        ResultList.Tapped += (_, e) => { if (ItemAt<ResultRow>(e.Source) is { } r && !(IsTagged(e.Source, "arrow") && r.Arrow != "")) Run(() => Open(r)); };
        ResultList.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (ResultList.SelectedItem is not ResultRow r || e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Enter) Run(() => Open(r));
            else if (e.Key == Key.Right && r.Arrow == "▸" || e.Key == Key.Left && r.Arrow == "▾") Run(() => Toggle(r));
            else if (e.Key == Key.Delete && r.Remove is { } remove) Run(remove);
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        SearchKind.ItemsSource = SearchKinds;
        SearchKind.SelectedIndex = 0;
        if (preferences.Theme != "") SetTheme(preferences.Theme);
    }

    // ---------- names in the C# ----------

    int? OffsetAt(PointerEventArgs e)
    {
        var view = Code.TextArea.TextView;
        return view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset) is { } at && !at.IsAtEndOfLine ? Code.Document.GetOffset(at.Location) : null;
    }

    CodeLink? LinkAtCaret()
    {
        if (!Code.IsVisible) return null;
        int at = Code.CaretOffset;
        return csharp.LinkAt(at) ?? (at > 0 ? csharp.LinkAt(at - 1) : null);
    }

    /// <summary>The name under the caret if the user is in the code, or else what is on screen.</summary>
    Place? Subject => Code.TextArea.IsKeyboardFocusWithin && tab.Current is { } c && LinkAtCaret() is { File: null, Token: not 0 } link && c.Module.Entries.ContainsKey(link.Token)
        ? new(c.Module, link.Token) : tab.Current;

    Task Follow(CodeLink link, bool newTab = false) =>
        tab.Current is not { } place || link.Token == 0 ? Task.CompletedTask
        : link.File is { } file ? GoOutside(new(file, link.Token), newTab)
        : newTab ? OpenTab(new(place.Module, link.Token)) : Go(new(place.Module, link.Token));

    static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison);

    /// <summary>Something defined in another file, which is opened if it isn't yet.</summary>
    internal async Task GoOutside(MemberPlace there, bool newTab = false)
    {
        var m = await AddFile(there.File);
        uint token = there.Token;
        if (!m.Entries.ContainsKey(token) && token >> 24 == 6) token = await Task.Run(() => m.Engine.GetOwner(token));
        if (!m.Entries.ContainsKey(token)) throw new InvalidOperationException($"This is somewhere inside {m.Info.Name} that can't be shown.");
        await (newTab ? OpenTab(new(m, token)) : Go(new(m, token)));
    }

    CodeLink? tipFor;

    async Task ShowTip(CodeLink? link)
    {
        HideTip();
        if (link is null) return;
        tipFor = link;
        var text = link.Tip;
        // Properties can run code, so only what is stored is looked up without being asked
        if (debugger.State == RunState.Paused && frame is { HasCode: true } f && link.Kind is "local" or "field" && Written().Match(Code.Document.GetText(0, link.Start + link.Length)) is { Success: true } m)
            try { text = $"{m.Value} = {await debugger.Ask(s => s.Inspect(m.Value, f.Frame.Level).Value)}\n{text}"; }
            catch (Exception e) when (e is DebuggerException or OperationCanceledException) { } // not a value here
        if (tipFor != link || text == "") return;
        var view = Code.TextArea.TextView;
        ToolTip.SetTip(view, text);
        ToolTip.SetPlacement(view, PlacementMode.Pointer);
        ToolTip.SetIsOpen(view, true);
    }

    void HideTip()
    {
        tipFor = null;
        var view = Code.TextArea.TextView;
        ToolTip.SetIsOpen(view, false);
        ToolTip.SetTip(view, null);
    }

    [GeneratedRegex(@"[\w.]+$", RegexOptions.RightToLeft)] private static partial Regex Written();

    // ---------- results ----------

    void ShowResults(string? title, IReadOnlyList<ResultRow> found, bool count = true)
    {
        bool show = title is not null;
        if (show != Results.IsVisible) Right.RowDefinitions[3].Height = new GridLength(show ? 200 : 0);
        Results.IsVisible = ResultsSplitter.IsVisible = show;
        ResultsTitle.Text = !count ? title : found.Count > MaxResults ? $"{title} (first {MaxResults} of {found.Count})" : $"{title} ({found.Count})";
        results.Clear();
        results.AddRange(found.Take(MaxResults).SelectMany(r => r.WithChildren()));
    }

    internal async Task Open(ResultRow row)
    {
        if (row.Open is { } open) await open();
        else if (row.Place is not { } place) await Toggle(row);
        else if (place.Line is int n && tab.View == View.CSharp)
        {
            var il = await Task.Run(() => place.Module.Engine.GetIL(place.Token));
            if (n < il.Count) await ShowCode(place.Module, place.Token, (int)il[n].Offset); else await Go(place with { Line = null });
        }
        else await Go(place);
    }

    async Task Toggle(ResultRow row)
    {
        if (row.Arrow == "") return;
        int at = results.IndexOf(row) + 1;
        if (row.IsExpanded)
        {
            results.RemoveRange(at, row.WithChildren().Count() - 1);
            row.IsExpanded = false;
            return;
        }
        row.Children ??= await row.Load!();
        at = results.IndexOf(row) + 1; // other rows can have opened in the meantime
        if (at == 0 || row.IsExpanded) return;
        row.IsExpanded = true;
        results.InsertRange(at, row.WithChildren().Skip(1).ToList());
    }

    static ResultRow ToRow(OpenModule m, Reference r) => new(new(m, r.MethodToken, r.Index), r.Method, r.Text);

    // ---------- search and references ----------

    static readonly string[] SearchKinds = ["Everything", "Types", "Methods", "Fields", "Properties", "Events", "Strings", "Numbers", "Resources"];

    internal async Task Search()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        if (query.Length == 0) return;
        Say("Searching...");
        var searched = modules.ToList();
        var kind = SearchKind.SelectedItem as string ?? SearchKinds[0];
        // Between slashes it is a regular expression
        Regex? pattern = null;
        if (query is ['/', _, .., '/'])
            try { pattern = new(query[1..^1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)); }
            catch (ArgumentException e) { throw new ArgumentException("That is not a regular expression: " + e.Message); }
        bool Matches(string text) => pattern?.IsMatch(text) ?? text.Contains(query, StringComparison.OrdinalIgnoreCase);
        bool Wanted(Entry e) => kind switch
        {
            "Everything" => true, "Types" => e.IsType, "Methods" => e.Kind == "method", "Fields" => e.Kind == "field", "Properties" => e.Kind == "property",
            "Events" => e.Kind == "event", "Resources" => e.Kind == "resource", _ => false,
        };
        var found = await Task.Run(() => searched.SelectMany(m =>
            m.Entries.Values
                .Where(e => Wanted(e) && (Matches(e.Name) || pattern is null && query.Contains('.') && e.IsCode && Matches(e.FullName) || e.IsCode && $"0x{e.Token:X8}".Equals(query, StringComparison.OrdinalIgnoreCase)))
                .Select(e => new ResultRow(new(m, e.Token), e.FullName, e.Kind))
                .Concat(kind is not ("Everything" or "Strings") ? [] : m.Engine.FindStrings(pattern is null ? query : "").Where(r => pattern is null || Matches(r.Text)).Select(r => ToRow(m, r)))
                .Concat(kind != "Numbers" ? [] : m.Engine.FindNumbers(query).Select(r => ToRow(m, r)))).ToList());
        ShowResults($"Search: {query}", found);
        Say("Ready");
    }

    Task FindReferences() => Subject is { } place ? FindReferences(place) : Task.CompletedTask;

    async Task FindReferences(Place place)
    {
        if (Of(place) is not { IsCode: true } entry) return;
        var others = modules.Where(m => m != place.Module).ToList();
        var found = await Task.Run(() =>
        {
            var rows = place.Module.Engine.FindReferences(place.Token).Select(r => ToRow(place.Module, r)).ToList();
            if (others.Count > 0 && place.Module.Engine.KeyOf(place.Token) is { } key)
                foreach (var m in others)
                    rows.AddRange(m.Engine.Analyze(key).SelectMany(g => g.Items).Where(i => i is { Token: not 0, Index: not null }).DistinctBy(i => (i.Token, i.Index))
                        .Select(i => new ResultRow(new(m, i.Token, i.Index), i.Name, i.Text)));
            return rows;
        });
        ShowResults($"References to {entry.Name}", found);
    }

    // ---------- analysis ----------

    internal async Task Analyze(Place place)
    {
        if (Of(place) is not { IsCode: true } entry) return;
        Say("Analyzing...");
        ShowResults($"How {entry.Name} is used, and what it uses", await Analysis(place, 0), count: false);
        Say("Ready");
    }

    /// <summary>Groups of what uses a member and what it uses, from all open files. Each of those can be looked into in turn.</summary>
    async Task<List<ResultRow>> Analysis(Place place, int depth)
    {
        var others = modules.Where(m => m != place.Module).ToList();
        var groups = await Task.Run(() =>
        {
            var all = new List<(string Group, OpenModule Module, AnalysisItem Item)>();
            void Take(OpenModule m, IReadOnlyList<AnalysisGroup> from) => all.AddRange(from.SelectMany(g => g.Items.Select(i => (g.Name, m, i))));
            Take(place.Module, place.Module.Engine.Analyze(place.Token));
            if (others.Count > 0 && place.Module.Engine.KeyOf(place.Token) is { } key) foreach (var m in others) Take(m, m.Engine.Analyze(key));
            return all.GroupBy(x => x.Group).ToList();
        });
        return [.. groups.Select(g =>
        {
            var children = g.Select(x => ToRow(x.Module, x.Item, depth + 1)).ToList();
            return new ResultRow(null, $"{g.Key} ({children.Count})", "", depth) { Children = children, IsExpanded = children.Count <= 100 };
        })];
    }

    ResultRow ToRow(OpenModule m, AnalysisItem i, int depth)
    {
        if (i.Outside is { } there) return new(null, i.Name, i.Text, depth) { Open = () => GoOutside(there) };
        if (i.Token == 0) return new(null, i.Name, i.Text, depth) { Open = () => throw new InvalidOperationException($"The file with {i.Name} was not found.") };
        return new(new(m, i.Token, i.Index), i.Name, i.Text, depth) { Load = m.Entries.ContainsKey(i.Token) ? () => Analysis(new(m, i.Token), depth + 1) : null };
    }

    // ---------- going places ----------

    async Task PickToken()
    {
        if (tab.Current?.Module is not { } m) return;
        await Dialogs.EditText(this, "Go to token", $"A token in {m.Info.Name}, like 0x06000001", "0x", async text =>
        {
            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
            if (!uint.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var token)) throw new ArgumentException("Type a token in hex, like 0x06000001.");
            await GoOutside(new(m.Path, token));
        });
    }

    Task GoToEntryPoint() => tab.Current?.Module is { } m
        ? m.Info.EntryPoint is uint main && m.Entries.ContainsKey(main) ? Go(new(m, main)) : throw new InvalidOperationException($"{m.Info.Name} is a library, so it has no entry point.")
        : Task.CompletedTask;

    // ---------- bookmarks ----------

    /// <summary>Marks the line the caret is on, or what is on screen. Again takes it away.</summary>
    internal async Task ToggleBookmark()
    {
        if (tab.Current is not { } place || Of(place) is not { } entry) return;
        var (token, offset, text) = (place.Token, (int?)null, "");
        if (IL.IsVisible && IL.SelectedItem is ILRow row) (offset, text) = ((int)row.Line.Offset, $"{row.Label} {row.OpCode} {row.Operand}");
        else if (Code.IsVisible && source is { } s && s.Code.Points.Where(p => p.Line == Code.TextArea.Caret.Line).MinBy(p => p.Column) is { } point)
            (token, offset, text) = (point.Method, point.Start, Code.Document.GetText(Code.Document.GetLineByNumber(point.Line)).Trim());
        var owner = token == place.Token ? entry : place.Module.Entries.GetValueOrDefault(await Task.Run(() => place.Module.Engine.GetOwner(token))) ?? entry;
        bool had = preferences.Bookmarks.RemoveAll(b => SamePath(b.File, place.Module.Path) && b.Token == token && b.Offset == offset) > 0;
        if (!had) preferences.Bookmarks.Add(new(place.Module.Path, token, offset, owner.FullName, text));
        preferences.Save();
        ShowBookmarks();
        Say(had ? "Removed the bookmark" : $"Bookmarked {owner.Name}");
    }

    void ShowBookmarks() => ShowResults("Bookmarks", [.. preferences.Bookmarks.Select(b => new ResultRow(null, b.FullName, b.Text)
    {
        Open = () => GoToBookmark(b),
        Remove = () => { preferences.Bookmarks.Remove(b); preferences.Save(); ShowBookmarks(); return Task.CompletedTask; },
    })]);

    internal async Task GoToBookmark(Bookmark b)
    {
        if (!File.Exists(b.File)) throw new FileNotFoundException($"{b.File} is gone.");
        var m = await AddFile(b.File);
        var owner = b.Token >> 24 == 6 ? await Task.Run(() => { try { return m.Engine.GetOwner(b.Token); } catch (ArgumentException) { return 0u; } }) : b.Token;
        if (m.Entries.GetValueOrDefault(owner)?.FullName != b.FullName) throw new InvalidOperationException($"{m.Info.Name} has changed, and {b.FullName} is not there any more.");
        await (b.Offset is int offset ? ShowCode(m, b.Token, offset) : Go(new Place(m, b.Token)));
    }

    // ---------- bytes ----------

    async Task FindBytes()
    {
        if (!Hex.IsVisible) return;
        await Dialogs.EditText(this, "Find bytes", "Hex, like 4D 5A ?? 00 where ?? is any byte, or \"text\" in quotes. F3 finds the next one.", "", text =>
        {
            var wanted = text.Trim() is ['"', _, .., '"'] quoted
                ? new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode }.Select(e => e.GetBytes(quoted[1..^1]).Select(b => (byte?)b).ToList()).ToList()
                : [ReadPattern(text)];
            findAgain = () => FindNext(wanted);
            return findAgain();
        });
    }

    async Task FindNext(List<List<byte?>> wanted)
    {
        if (!Hex.IsVisible || Hex.ItemsSource is not HexRows shown) return;
        var data = shown.File.Data;
        // Also from inside what was found last, and around to the start
        int from = shown.Found ? shown.File.Start + 1 : Hex.SelectedItem is HexRow r ? r.Offset : 0;
        var hit = await Task.Run(() =>
        {
            for (int n = 0; n < data.Length; n++)
            {
                int at = (from + n) % data.Length;
                foreach (var w in wanted)
                {
                    int i = 0;
                    if (at + w.Count > data.Length) continue;
                    while (i < w.Count && (w[i] is not byte b || data[at + i] == b)) i++;
                    if (i == w.Count) return (at, w.Count);
                }
            }
            return (-1, 0);
        });
        if (hit.Item1 < 0) throw new ArgumentException("That is not in here.");
        Hex.ItemsSource = new HexRows(new(data, hit.Item1, hit.Item2)) { Found = true };
        ScrollHex(hit.Item1, select: false);
        Say($"Found at {hit.Item1:X}");
    }

    // ---------- options ----------

    async Task PickOptions()
    {
        RefuseWhileDebugging();
        var settings = DecompileOptions.All.Select(o => new Setting(o.Text, "flag", preferences.SwitchedOff.Contains(o.Name) ? "false" : "true"))
            .Prepend(new("C# version", "choice", preferences.CSharpVersion == "" ? "newest" : preferences.CSharpVersion, [.. DecompileOptions.Versions.Select(v => v == "" ? "newest" : v)], "The decompiled code only uses what this version has"));
        await Dialogs.Properties(this, "Decompiler options", [.. settings], async changed =>
        {
            if (changed.TryGetValue("C# version", out var version)) preferences.CSharpVersion = version == "newest" ? "" : version;
            foreach (var (name, text) in DecompileOptions.All)
                if (changed.TryGetValue(text, out var on)) { preferences.SwitchedOff.Remove(name); if (on == "false") preferences.SwitchedOff.Add(name); }
            preferences.Save();
            var (open, options) = (modules.ToList(), preferences.Options());
            await Task.Run(() => open.ForEach(m => m.Engine.SetOptions(options)));
            await Render();
        });
    }

    void SetTheme(string theme)
    {
        preferences.Theme = theme;
        if (Avalonia.Application.Current is { } app) app.RequestedThemeVariant = theme switch { "Dark" => ThemeVariant.Dark, "Light" => ThemeVariant.Light, _ => ThemeVariant.Default };
    }

    /// <summary>The files that were open last time, only in the tree.</summary>
    internal async Task Reopen()
    {
        if (!preferences.Reopen) return;
        foreach (var file in preferences.Files.Where(File.Exists).ToList())
            try { await AddFile(file); }
            catch (Exception e) { Say($"{Path.GetFileName(file)}: {e.Message}", true); }
        if (modules.Count > 0 && tab.Current is null) ShowMessage("Welcome back", "The files from last time are open on the left. Drop another one here, or press Ctrl+O.");
    }

    // ---------- saving text ----------

    string ShownText => Code.IsVisible ? Code.Text : IL.ItemsSource is List<ILRow> list && IL.IsVisible ? ILText(list) : "";
    static string ILText(IEnumerable<ILRow> list) => string.Join("\n", list.Select(r => $"{r.Label}  {r.OpCode,-12} {r.Operand}".TrimEnd()));

    async Task PickSaveCode()
    {
        if (ShownText is not { Length: > 0 } text || CurrentEntry is not { } entry) return;
        var name = string.Concat(entry.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var file = await StorageProvider.SaveFilePickerAsync(new() { Title = "Save code", SuggestedFileName = name + (tab.View == View.IL ? ".il" : tab.View == View.VisualBasic && (entry.IsCode || entry.Kind == "module") ? ".vb" : entry.IsCode || entry.Kind == "module" ? ".cs" : ".txt") });
        if (file?.TryGetLocalPath() is not { } path) return;
        await File.WriteAllTextAsync(path, text);
        Say($"Saved {path}");
    }

    async Task PickSaveAll()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Where should the patched files go?" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        var changed = modules.Where(m => m.Patched).ToList();
        foreach (var m in changed) await SaveTo(m, Path.Combine(folder, Path.GetFileName(m.Path)));
        Say($"Saved {changed.Count} files to {folder}");
    }

    async Task Copy(string text)
    {
        if (Clipboard is null || text == "") return;
        await Clipboard.SetTextAsync(text);
        Say($"Copied {(text.Contains('\n') ? $"{text.Split('\n').Length} lines" : text)}");
    }
}
