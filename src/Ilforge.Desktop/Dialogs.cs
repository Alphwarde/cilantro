using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using Ilforge.Core;
using Ilforge.Live;

namespace Ilforge.Desktop;

static class Dialogs
{
    public static Task<bool> Confirm(Window owner, string question, string yes) =>
        Show(owner, "Cilantro", new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 }, yes, null, () => Task.FromResult(""));

    public static Task<bool> EditInstruction(Window owner, string title, string opCode, string operand, Func<string, string, Task> apply)
    {
        var op = new TextBox { Text = opCode };
        var value = new TextBox { Text = operand };
        var panel = new StackPanel
        {
            Spacing = 6, Width = 460,
            Children =
            {
                new TextBlock { Text = "Opcode" }, op, new TextBlock { Text = "Operand" }, value,
                new TextBlock { Text = "\"text\", 42, IL_001A, a token such as 0x06000003, or a name such as System.Console::WriteLine(string). Leave empty for none.", Classes = { "dim" }, TextWrapping = TextWrapping.Wrap },
            },
        };
        return Show(owner, title, panel, "Apply", op, async () =>
        {
            await apply(op.Text?.Trim() ?? "", value.Text?.Trim() ?? "");
            return "";
        });
    }

    /// <summary>One value to type. The action gets it, and can throw to say what is wrong.</summary>
    public static Task<bool> EditText(Window owner, string title, string label, string text, Func<string, Task> apply)
    {
        var box = new TextBox { Text = text };
        var panel = new StackPanel { Spacing = 6, Width = 420, Children = { new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, box } };
        return Show(owner, title, panel, "Apply", box, async () => { await apply(box.Text ?? ""); return ""; });
    }

    /// <summary>Asks before anything is run. Null if the user would rather not.</summary>
    public static async Task<StartOptions?> StartProgram(Window owner, string name, StartOptions last)
    {
        var arguments = new TextBox { Text = last.Arguments };
        var atStart = new CheckBox { Content = "Stop at the first line", IsChecked = last.StopAtStart };
        var exceptions = new CheckBox { Content = "Stop when an exception is thrown, even a handled one", IsChecked = last.StopAtExceptions };
        var names = new TextBox { Text = last.Exceptions, PlaceholderText = "All, or full names like System.FormatException" };
        names[!InputElement.IsEnabledProperty] = exceptions[!CheckBox.IsCheckedProperty];
        var panel = new StackPanel
        {
            Spacing = 6, Width = 460,
            Children =
            {
                new TextBlock { Text = $"This runs {name} for real, on this computer. If you don't trust it, do this in a virtual machine.", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) },
                new TextBlock { Text = "Arguments, as you would type them in a terminal" }, arguments, atStart, exceptions, names,
            },
        };
        return await Show(owner, "Debug", panel, "Run", arguments, () => Task.FromResult(""))
            ? new(arguments.Text?.Trim() ?? "", atStart.IsChecked == true, exceptions.IsChecked == true, names.Text?.Trim() ?? "") : null;
    }

    /// <summary>The .NET programs that run now, to attach to one of them.</summary>
    public static async Task<(RunningProgram Program, StartOptions Options)?> PickProgram(Window owner)
    {
        var list = new ListBox { Height = 260, BorderThickness = new(1) };
        list[!TemplatedControl.BorderBrushProperty] = owner.GetResourceObservable("Line").ToBinding();
        list.ItemTemplate = new FuncDataTemplate<RunningProgram>((p, _) => p is null ? null : new StackPanel
        {
            Children =
            {
                new TextBlock { Text = $"{p.Name}  ({p.Id}){(p.Port is null ? "" : "  Mono")}" },
                new TextBlock { Text = p.Command, Classes = { "dim" }, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        async Task Fill()
        {
            var found = await Task.Run(RunningProgram.List);
            list.ItemsSource = found;
            list.SelectedIndex = found.Count > 0 ? 0 : -1;
        }
        await Fill();
        var refresh = new Button { Content = "Look again" };
        refresh.Click += async (_, _) => await Fill();
        var now = new CheckBox { Content = "Pause it right away" };
        var exceptions = new CheckBox { Content = "Stop when an exception is thrown, even a handled one" };
        var names = new TextBox { PlaceholderText = "All, or full names like System.FormatException" };
        names[!InputElement.IsEnabledProperty] = exceptions[!CheckBox.IsCheckedProperty];
        var panel = new StackPanel
        {
            Spacing = 6, Width = 560,
            Children = { new TextBlock { Text = "Running .NET programs. The program goes on when you stop debugging.", TextWrapping = TextWrapping.Wrap }, list, refresh, now, exceptions, names },
        };
        RunningProgram? picked = null;
        return await Show(owner, "Attach", panel, "Attach", list, () => Task.FromResult((picked = list.SelectedItem as RunningProgram) is null ? "Select a program first." : ""))
            ? (picked!, new("", now.IsChecked == true, exceptions.IsChecked == true, names.Text?.Trim() ?? "")) : null;
    }

    /// <summary>Where a Mono program waits for a debugger.</summary>
    public static async Task<(string Host, int Port, StartOptions Options)?> PickAddress(Window owner)
    {
        var address = new TextBox { Text = "127.0.0.1:55555" };
        var now = new CheckBox { Content = "Pause it right away" };
        var exceptions = new CheckBox { Content = "Stop when an exception is thrown, even a handled one" };
        var names = new TextBox { PlaceholderText = "All, or full names like System.FormatException" };
        names[!InputElement.IsEnabledProperty] = exceptions[!CheckBox.IsCheckedProperty];
        var panel = new StackPanel
        {
            Spacing = 6, Width = 560,
            Children =
            {
                new TextBlock { Text = "Address and port" }, address,
                new SelectableTextBlock
                {
                    Text = "Start a Mono program so that it waits there:\nmono --debug --debugger-agent=transport=dt_socket,server=y,address=127.0.0.1:55555 program.exe\n\nUnity games have to be development builds with script debugging. They write their port, 56000 or more, into their log. The Unity editor uses 56000 + its process id % 1000.",
                    Classes = { "dim" }, TextWrapping = TextWrapping.Wrap,
                },
                now, exceptions, names,
            },
        };
        (string Host, int Port) found = ("", 0);
        string Check()
        {
            var text = address.Text?.Trim() ?? "";
            int colon = text.LastIndexOf(':');
            if (!int.TryParse(text[(colon + 1)..], out int port) || port is < 1 or > 65535) return "Write it like 127.0.0.1:55555.";
            found = (colon <= 0 ? "127.0.0.1" : text[..colon].Trim('[', ']')!, port);
            return "";
        }
        return await Show(owner, "Connect to Mono or Unity", panel, "Connect", address, () => Task.FromResult(Check()))
            ? (found.Host, found.Port, new("", now.IsChecked == true, exceptions.IsChecked == true, names.Text?.Trim() ?? "")) : null;
    }

    /// <summary>A form made from what can be set. The action gets only what was changed.</summary>
    public static Task<bool> Properties(Window owner, string title, IReadOnlyList<Setting> settings, Func<Dictionary<string, string>, Task> apply)
    {
        var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, RowSpacing = 6, Width = 520, Margin = new(0, 0, 12, 0) };
        var read = new List<(Setting Setting, Func<string> Value)>();
        InputElement? first = null;
        foreach (var s in settings)
        {
            Control box;
            if (s.Kind == "flag") { var c = new CheckBox { IsChecked = s.Value == "true" }; box = c; read.Add((s, () => c.IsChecked == true ? "true" : "false")); }
            else if (s.Kind == "choice") { var c = new ComboBox { ItemsSource = s.Choices, SelectedItem = s.Value, HorizontalAlignment = HorizontalAlignment.Stretch }; box = c; read.Add((s, () => c.SelectedItem as string ?? s.Value)); }
            else { var c = new TextBox { Text = s.Value }; box = c; first ??= c; read.Add((s, () => c.Text ?? "")); }
            var label = new TextBlock { Text = s.Name, VerticalAlignment = VerticalAlignment.Center };
            Avalonia.Automation.AutomationProperties.SetName(box, s.Name);
            if (s.Tip != "") { ToolTip.SetTip(label, s.Tip); ToolTip.SetTip(box, s.Tip); }
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new(GridLength.Auto));
            foreach (var (control, column) in new (Control, int)[] { (label, 0), (box, 1) })
            {
                Grid.SetRow(control, row);
                Grid.SetColumn(control, column);
                grid.Children.Add(control);
            }
        }
        return Show(owner, title, new ScrollViewer { Content = grid, MaxHeight = 520 }, "Apply", first, async () =>
        {
            var changed = read.Where(r => r.Value() != r.Setting.Value).ToDictionary(r => r.Setting.Name, r => r.Value());
            if (changed.Count > 0) await apply(changed);
            return "";
        });
    }

    public static Task<bool> EditMethod(Window owner, string signature, string body, string note, Func<string, Task<IReadOnlyList<string>>> compile) =>
        EditCode(owner, "Edit method", signature, body, note, "Compile", compile);

    /// <summary>A small code editor. The action returns what is wrong, or nothing.</summary>
    public static Task<bool> EditCode(Window owner, string title, string signature, string body, string note, string yes, Func<string, Task<IReadOnlyList<string>>> compile, double height = 340, string find = "")
    {
        var editor = new TextEditor
        {
            Text = body, ShowLineNumbers = true, FontSize = 13, Height = Math.Min(height, Math.Max(200, owner.Bounds.Height - 160)), MinWidth = 720,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(1),
        };
        if (owner.TryFindResource("Mono", out var mono) && mono is FontFamily font) editor.FontFamily = font;
        editor[!TextEditor.BorderBrushProperty] = editor.GetResourceObservable("Line").ToBinding();
        editor[!TextEditor.ForegroundProperty] = editor.GetResourceObservable("Text").ToBinding();
        var colors = new CSharpText(owner);
        colors.Read(body);
        editor.TextArea.TextView.LineTransformers.Add(colors);
        editor.TextChanged += (_, _) => { colors.Read(editor.Text); editor.TextArea.TextView.Redraw(); };
        if (find != "" && System.Text.RegularExpressions.Regex.Match(body, $@"\b{System.Text.RegularExpressions.Regex.Escape(find)}\b(?=\s*([;=({{,]|$))") is { Success: true } m)
        {
            editor.CaretOffset = m.Index;
            editor.TextArea.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => editor.ScrollTo(editor.TextArea.Caret.Line, 1), Avalonia.Threading.DispatcherPriority.Loaded);
        }
        var panel = new DockPanel { Children = { Docked(new TextBlock { Text = signature, TextWrapping = TextWrapping.Wrap, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left, Classes = { "dim", "mono" }, Margin = new(0, 0, 0, 6) }), editor } };
        return Show(owner, title, panel, yes, editor.TextArea,
            async () => string.Join("\n", await compile(editor.Text)), note, resizable: true);

        static Control Docked(Control c) { DockPanel.SetDock(c, Dock.Top); return c; }
    }

    /// <summary>Stays open until the action works. The action returns an error message, or nothing.</summary>
    static async Task<bool> Show(Window owner, string title, Control content, string yes, InputElement? focus,
        Func<Task<string>> action, string note = "", bool resizable = false)
    {
        var error = new SelectableTextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Classes = { "error", "mono" }, MaxHeight = 160 };
        var ok = new Button { Content = yes, IsDefault = focus is not AvaloniaEdit.Editing.TextArea, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } };
        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(error, Dock.Bottom);
        error.Margin = buttons.Margin = new Thickness(0, 10, 0, 0);
        layout.Children.AddRange([buttons, error, content]);
        var window = new Window
        {
            Title = title, Content = layout, SizeToContent = SizeToContent.WidthAndHeight, CanResize = resizable,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        cancel.Click += (_, _) => window.Close(false);
        ok.Click += async (_, _) =>
        {
            ok.IsEnabled = false;
            error.Text = "";
            try
            {
                var problem = await action();
                if (problem.Length == 0) window.Close(true); else error.Text = problem;
            }
            catch (Exception e) { error.Text = e.Message; }
            ok.IsEnabled = true;
        };
        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Control || !ok.IsEnabled) return;
            e.Handled = true;
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, RoutingStrategies.Tunnel);
        window.Opened += (_, _) => { focus?.Focus(); if (focus is TextBox t) t.SelectAll(); };
        return await window.ShowDialog<bool>(owner);
    }
}
