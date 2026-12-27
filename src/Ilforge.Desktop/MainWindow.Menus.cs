using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Ilforge.Core;

namespace Ilforge.Desktop;

public sealed partial class MainWindow
{
    /// <summary>A line in a menu. Null is a separator.</summary>
    sealed record Command(Func<string> Text, Func<Task> Action, Func<bool>? When = null, string Keys = "")
    {
        public Command(string text, Func<Task> action, Func<bool>? when = null, string keys = "") : this(() => text, action, when, keys) { }
    }

    Entry? Of(Place? place) => place is { } p ? p.Module.Entries.GetValueOrDefault(p.Token) : null;
    static Task Do(Action action) { action(); return Task.CompletedTask; }

    /// <summary>Makes the lines, and a function that brings them up to date when the menu opens.</summary>
    /// <param name="hide">Leave out what can't be done now. Otherwise it is greyed out.</param>
    Action Fill(ItemsControl menu, bool hide, params IEnumerable<Command?> commands)
    {
        var lines = commands.Select(c =>
        {
            if (c is null) return (Command: c, Control: (Control)new Separator());
            var item = new MenuItem { Header = c.Text(), InputGesture = c.Keys == "" ? null : KeyGesture.Parse(c.Keys) };
            item.Click += (_, _) => Run(c.Action);
            return (Command: c, Control: item);
        }).ToList();
        menu.ItemsSource = lines.Select(l => l.Control).ToList();
        void Refresh()
        {
            Control? separator = null;
            bool any = false; // a separator only goes between lines
            foreach (var (command, control) in lines)
            {
                if (command is null) { control.IsVisible = false; if (any) separator = control; continue; }
                bool can = command.When?.Invoke() ?? true;
                ((MenuItem)control).Header = command.Text();
                control.IsEnabled = can;
                control.IsVisible = can || !hide;
                if (!control.IsVisible) continue;
                if (separator is not null) separator.IsVisible = true;
                separator = null;
                any = true;
            }
        }
        Refresh();
        return Refresh;
    }

    /// <summary>What can be changed about something.</summary>
    IEnumerable<Command?> Editing(Func<Place?> at)
    {
        Entry? E() => Of(at());
        Command One(string text, Func<Place, Task> action, Func<Entry, bool> when, string keys = "") => new(text, () => action(at()!), () => E() is { } e && when(e), keys);
        return
        [
            One("Edit method in C#...", EditCSharp, e => e.Kind == "method", "Ctrl+E"),
            One("Edit type in C#...", EditCSharp, e => e.IsType && e.Kind != "delegate", "Ctrl+E"),
            One("Edit its type in C#...", EditCSharp, e => e.IsCode && !e.IsType && e.Kind != "method", "Ctrl+E"),
            One("Edit method in IL...", EditBody, e => e.Kind == "method", "Ctrl+Shift+E"),
            One("Properties...", EditProperties, e => e.IsCode || e.Kind == "module", "Alt+Enter"),
            One("Rename...", Rename, e => e.IsCode, "F2"),
            One("Attributes...", EditAttributes, e => e.IsCode || e.Kind == "module"),
            One("Add members...", AddMembers, e => e.IsType && e.Kind != "delegate"),
            One("Replace with a file...", PickReplacement, e => e.Kind == "resource"),
            One("Delete", Delete, e => e.IsCode || e.Kind == "resource", "Delete"),
        ];
    }

    IEnumerable<Command?> Finding(Func<Place?> at)
    {
        bool Code() => Of(at()) is { IsCode: true };
        return
        [
            new("Analyze", () => Analyze(at()!), Code, "Ctrl+R"), new("Find references", () => FindReferences(at()!), Code, "X"),
        ];
    }

    void SetUpMenus()
    {
        bool Any() => tab.Current is not null;
        OpenModule Here() => tab.Current!.Module;
        Place? Current() => tab.Current;
        var top = new List<MenuItem>();
        void Top(string text, params IEnumerable<Command?> commands)
        {
            var item = new MenuItem { Header = text };
            var refresh = Fill(item, false, commands);
            item.SubmenuOpened += (_, _) => refresh();
            top.Add(item);
        }
        Top("_File",
        [
            new("Open...", PickFiles, null, "Ctrl+O"), null,
            new("Save patched copy...", PickSave, Any, "Ctrl+S"), new("Save all patched copies...", PickSaveAll, () => modules.Any(m => m.Patched)),
            new("Save the code on screen...", PickSaveCode, () => ShownText != ""), new("Export C# project...", PickExport, Any), null,
            new("Close assembly", () => CloseModule(Here()), Any), new("Close all", CloseAll, () => modules.Count > 0),
            new(() => preferences.Reopen ? "✓ Reopen files next time" : "Reopen files next time", () => Do(() => { preferences.Reopen = !preferences.Reopen; preferences.Save(); })), null,
            new("Quit", () => Do(Close)),
        ]);
        Top("_Edit",
        [
            new(() => tab.Current?.Module.Engine.UndoName is { } n ? $"Undo: {n}" : "Undo", () => Undo(), () => tab.Current?.Module.Engine.UndoName is not null, "Ctrl+Z"),
            new(() => tab.Current?.Module.Engine.RedoName is { } n ? $"Redo: {n}" : "Redo", () => Undo(true), () => tab.Current?.Module.Engine.RedoName is not null, "Ctrl+Y"), null,
            .. Editing(Current), null,
            new("Add types...", () => AddTypes(Here(), null), Any), new("Add resource...", () => PickNewResource(Here()), Any), null,
            new("Edit bytes...", EditBytes, () => Hex.IsVisible && Hex.SelectedItem is not null), null,
            new("C# script...", () => Do(OpenScripts), null, "Ctrl+Alt+S"),
        ]);
        Command Theme(string text, string name) => new(() => preferences.Theme == name ? "✓ " + text : text, () => Do(() => { SetTheme(name); preferences.Save(); }));
        Top("_View",
        [
            new("C#", () => Do(() => CSharpTab.IsChecked = true)), new("Visual Basic", () => Do(() => BasicTab.IsChecked = true)), new("IL", () => Do(() => ILTab.IsChecked = true)), new("Hex", () => Do(() => HexTab.IsChecked = true)), null,
            new("Decompiler options...", PickOptions), null, Theme("System colors", ""), Theme("Light", "Light"), Theme("Dark", "Dark"),
        ]);
        Top("_Go",
        [
            new("Back", () => Step(tab.Past, tab.Future), () => tab.Past.Count > 0, "Alt+Left"), new("Forward", () => Step(tab.Future, tab.Past), () => tab.Future.Count > 0, "Alt+Right"), null,
            .. Finding(Current), new("Search", () => Do(() => { SearchBox.Focus(); SearchBox.SelectAll(); }), null, "Ctrl+K"), new("Find bytes...", FindBytes, () => Hex.IsVisible), null,
            new("Entry point", GoToEntryPoint, Any), new("Token...", PickToken, Any, "Ctrl+G"), null,
            new("Set or remove bookmark", ToggleBookmark, Any, "Ctrl+B"), new("Bookmarks", () => Do(ShowBookmarks), null, "Ctrl+Shift+B"),
        ]);
        bool Paused() => debugger.State == RunState.Paused;
        bool On() => debugger.State != RunState.Off;
        Top("_Debug",
        [
            new("Start...", StartDebugging, () => !On() && Any(), "F5"), new("Attach to a running program...", PickAttach, () => !On(), "Ctrl+Alt+P"), new("Connect to Mono or Unity...", PickConnect, () => !On(), "Ctrl+Alt+Shift+P"), new("Continue", debugger.Continue, Paused, "F5"), new("Pause", debugger.Pause, () => debugger.State == RunState.Running, "F6"),
            new("Stop", StopDebugging, On, "Shift+F5"), new("Restart", Restart, () => On() && !debugger.IsAttached, "Ctrl+Shift+F5"), null,
            new("Step over", () => debugger.Take(Debug.Step.Over), Paused, "F10"), new("Step into", () => debugger.Take(Debug.Step.Into), Paused, "F11"),
            new("Step out", () => debugger.Take(Debug.Step.Out), Paused, "Shift+F11"), new("Run to cursor", RunToCursor, Paused, "Ctrl+F10"), new("Set next statement", SetNext, Paused, "Ctrl+Shift+F10"), null,
            new("Set or remove breakpoint", ToggleBreakpoint, null, "F9"), new("Remove all breakpoints", RemoveBreakpoints, () => debugger.Breakpoints.Count > 0),
            new("Show the debugging panel", () => Do(() => ShowDebugPanel(!DebugPanel.IsVisible))),
        ]);
        MainMenu.ItemsSource = top;

        void Context(Control on, Action refresh, ContextMenu menu) { menu.Opening += (_, _) => refresh(); on.ContextMenu = menu; }

        TreeItem? asked = null; // the row the menu was opened on, which need not be the selected one
        Tree.AddHandler(ContextRequestedEvent, (_, e) => asked = ItemAt<TreeItem>(e.Source) ?? Tree.SelectedItem as TreeItem, RoutingStrategies.Tunnel);
        Place? Asked() => asked is { Token: uint t } i ? new(i.Module, t) : null;
        string? Space() { for (var i = asked; i is not null; i = i.Parent) if (i.Kind == "namespace") return i.Text == "-" ? "" : i.Text; return null; }
        var menu = new ContextMenu();
        Context(Tree, Fill(menu, true,
        [
            new("Open in new tab", () => OpenTab(Asked()!), () => Asked() is not null),
            new("Open this file", () => OpenAssembly(Asked()!), () => asked?.Kind == "assembly"), null,
            .. Finding(Asked), null, .. Editing(Asked),
            new("Add types...", () => AddTypes(asked!.Module, Space()), () => asked is { Kind: "module" or "namespace" }),
            new("Add resource...", () => PickNewResource(asked!.Module), () => asked is { Kind: "module" } or { Key: "resources" }), null,
            new("Copy full name", () => Copy(Of(Asked())!.FullName), () => Asked() is not null), new("Copy token", () => Copy($"0x{asked!.Token:X8}"), () => Of(Asked()) is { IsCode: true }), null,
            new("Export C# project", () => PickExport(asked!.Module), () => asked is not null), new("Close assembly", () => CloseModule(asked!.Module), () => asked is not null),
        ]), menu);

        menu = new ContextMenu();
        ILRow? Row() => IL.SelectedItem as ILRow;
        Context(IL, Fill(menu, true,
        [
            new("Edit...", () => EditInstruction(Row()!.Line), () => Row() is not null, "Enter"),
            new("Insert before...", () => InsertInstruction(Row()!.Index), () => Row() is not null, "Insert"), new("Insert after...", () => InsertInstruction(Row()!.Index + 1), () => Row() is not null),
            new("Replace with nop", NopIL, () => Row() is not null, "N"), new("Remove", RemoveIL, () => Row() is not null, "Delete"),
            new("Reverse the branch", () => { int at = Row()!.Index; return Change(tab.Current!.Module, e => e.InvertBranch(tab.Current!.Token, at), at); }, () => Row() is { } r && BranchTarget(r.Line) is not null && r.OpCode is not ("br" or "br.s" or "leave" or "leave.s")),
            new("Edit the whole method...", () => EditBody(tab.Current!), Any, "Ctrl+Shift+E"), null,
            new("Set or remove breakpoint", ToggleBreakpoint, () => Row() is not null, "F9"), new("Run to here", RunToCursor, Paused, "Ctrl+F10"), new("Bookmark", ToggleBookmark, null, "Ctrl+B"), null,
            new("Copy", CopyIL, () => Row() is not null, "Ctrl+C"),
        ]), menu);

        CodeLink? link = null; // the name the menu was opened on
        Code.TextArea.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            var view = Code.TextArea.TextView;
            link = !e.TryGetPosition(view, out var p) ? LinkAtCaret()
                : view.GetPositionFloor(p + view.ScrollOffset) is { IsAtEndOfLine: false } at ? csharp.LinkAt(Code.Document.GetOffset(at.Location)) : null;
        }, RoutingStrategies.Tunnel);
        Place? Meant() => tab.Current is { } c && link is { File: null, Token: not 0 } l && c.Module.Entries.ContainsKey(l.Token) ? new(c.Module, l.Token) : tab.Current;
        menu = new ContextMenu();
        Context(Code.TextArea, Fill(menu, true,
        [
            new("Go to definition", () => Follow(link!), () => link is { Token: not 0 }, "F12"), new("Open in new tab", () => Follow(link!, true), () => link is { Token: not 0 }),
            .. Finding(Meant), null, .. Editing(Meant), null,
            new("Set or remove breakpoint", ToggleBreakpoint, () => source is not null, "F9"), new("Run to cursor", RunToCursor, Paused, "Ctrl+F10"),
            new("Watch", () => { WatchBox.Text = Code.SelectedText is { Length: > 0 } s ? s : Code.Document.GetText(link!.Start, link.Length); return AddWatch(); }, () => On() && (Code.SelectionLength > 0 || link is { Kind: "local" or "field" })),
            new("Bookmark", ToggleBookmark, () => Any(), "Ctrl+B"), null,
            new("Copy", () => Do(Code.Copy), () => Code.SelectionLength > 0, "Ctrl+C"),
        ]), menu);

        menu = new ContextMenu();
        Context(Hex, Fill(menu, true,
        [
            new("Edit bytes...", EditBytes, () => Hex.SelectedItem is not null, "Enter"), new("Find bytes...", FindBytes, null, "Ctrl+F"),
            new("Copy", CopyHex, () => Hex.SelectedItem is not null, "Ctrl+C"),
        ]), menu);
    }

    Task NopIL() => ChangeSelectedIL("Replaced", (e, method, at) => e.NopInstructions(method, at));
    Task RemoveIL() => ChangeSelectedIL("Removed", (e, method, at) => e.RemoveInstructions(method, at));
    Task CopyIL() => Copy(ILText(IL.SelectedItems!.OfType<ILRow>().OrderBy(r => r.Index)));

    async Task CloseAll()
    {
        foreach (var m in modules.ToList()) await CloseModule(m);
    }

    /// <summary>One of the References in the tree.</summary>
    internal async Task OpenAssembly(Place place)
    {
        var wanted = place.Module.Assemblies.First(a => a.Token == place.Token);
        var m = await AddFile(wanted.File ?? throw new FileNotFoundException($"{wanted.Name} was not found. Open its file with Ctrl+O."));
        await Go(new(m, OpenModule.ModuleToken));
    }
}
