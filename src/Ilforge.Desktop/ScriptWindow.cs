using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AvaloniaEdit;

namespace Ilforge.Desktop;

/// <summary>An editor for a script and what it prints.</summary>
sealed class ScriptWindow : Window
{
    const int MaxOutput = 500_000;

    readonly MainWindow main;
    readonly TextEditor editor, output;
    readonly Button run, stop;
    readonly StringBuilder waiting = new(); // printed, but not on screen yet
    CancellationTokenSource? running;

    public string Text { get => editor.Text; set => editor.Text = value; }

    public ScriptWindow(MainWindow main)
    {
        this.main = main;
        Title = "C# script";
        (Width, Height, MinWidth, MinHeight) = (820, 640, 420, 300);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        editor = Editor("Script");
        editor.ShowLineNumbers = true;
        var colors = new CSharpText(this);
        editor.TextArea.TextView.LineTransformers.Add(colors);
        editor.TextChanged += (_, _) => { colors.Read(editor.Text); editor.TextArea.TextView.Redraw(); };
        output = Editor("Output");
        output.IsReadOnly = true;

        run = Command("Run", "Ctrl+Enter or F5", RunScript);
        run.Classes.Add("accent");
        stop = Command("Stop", "Shift+F5", () => { running?.Cancel(); return Task.CompletedTask; });
        stop.IsEnabled = false;
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, Margin = new(6, 4),
            Children =
            {
                run, stop, Command("Open...", "Read a script from a file", OpenFile), Command("Save...", "Write this script to a file", SaveFile),
                Command("Clear output", "", () => { output.Text = ""; return Task.CompletedTask; }),
                Command("Start over", "Forget the variables of earlier runs", () => { main.ForgetScript(); Print("Variables are gone.\n"); return Task.CompletedTask; }),
            },
        };
        var splitter = new GridSplitter { Height = 4 };
        splitter[!BackgroundProperty] = this.GetResourceObservable("Line").ToBinding();
        var grid = new Grid { RowDefinitions = new("Auto,3*,4,2*"), Children = { bar, editor, splitter, output } };
        foreach (var (control, row) in new (Control, int)[] { (bar, 0), (editor, 1), (splitter, 2), (output, 3) }) Grid.SetRow(control, row);
        Content = grid;

        AddHandler(KeyDownEvent, (_, e) =>
        {
            Func<Task>? action = (e.Key, e.KeyModifiers) switch
            {
                (Key.Enter, KeyModifiers.Control) or (Key.F5, KeyModifiers.None) => RunScript,
                (Key.F5, KeyModifiers.Shift) => () => { running?.Cancel(); return Task.CompletedTask; },
                _ => null,
            };
            if (action is null) return;
            e.Handled = true;
            Do(action);
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) => editor.TextArea.Focus();
        Closed += (_, _) => running?.Cancel();
    }

    TextEditor Editor(string name)
    {
        var made = new TextEditor { FontSize = 13, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Padding = new(4) };
        if (main.TryFindResource("Mono", out var mono) && mono is FontFamily font) made.FontFamily = font;
        made[!TextEditor.ForegroundProperty] = this.GetResourceObservable("Text").ToBinding();
        made[!TextEditor.LineNumbersForegroundProperty] = this.GetResourceObservable("Dim").ToBinding();
        made.Options.EnableHyperlinks = made.Options.EnableEmailHyperlinks = false;
        Avalonia.Automation.AutomationProperties.SetName(made, name);
        return made;
    }

    Button Command(string text, string tip, Func<Task> action)
    {
        var button = new Button { Content = text };
        if (tip != "") ToolTip.SetTip(button, tip);
        button.Click += (_, _) => Do(action);
        return button;
    }

    async void Do(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { Print(e.Message + "\n"); }
    }

    async Task RunScript()
    {
        if (running is not null) return;
        // Only what is selected, if something is
        var code = editor.SelectionLength > 0 ? editor.SelectedText : editor.Text;
        using var source = running = new();
        (run.IsEnabled, stop.IsEnabled) = (false, true);
        try
        {
            var wrong = await main.RunScript(code.ReplaceLineEndings("\n"), Print, source.Token);
            if (wrong != "") Print(wrong + "\n");
        }
        finally
        {
            running = null;
            (run.IsEnabled, stop.IsEnabled) = (true, false);
        }
    }

    /// <summary>From any thread. A script can print faster than a window can draw, so it is collected.</summary>
    void Print(string text)
    {
        lock (waiting)
        {
            bool first = waiting.Length == 0;
            waiting.Append(text);
            if (waiting.Length > MaxOutput) waiting.Remove(0, waiting.Length - MaxOutput);
            if (first) Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
        }
    }

    void Flush()
    {
        string text;
        lock (waiting) { text = waiting.ToString(); waiting.Clear(); }
        output.AppendText(text);
        if (output.Document.TextLength > MaxOutput) output.Document.Remove(0, output.Document.TextLength - MaxOutput);
        output.ScrollToEnd();
    }

    static readonly FilePickerFileType Scripts = new("C# scripts") { Patterns = ["*.csx", "*.cs"] };

    async Task OpenFile()
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new() { Title = "Open script", FileTypeFilter = [Scripts, FilePickerFileTypes.All] });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) editor.Text = await File.ReadAllTextAsync(path);
    }

    async Task SaveFile()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new() { Title = "Save script", SuggestedFileName = "script.csx", FileTypeChoices = [Scripts] });
        if (file?.TryGetLocalPath() is { } path) await File.WriteAllTextAsync(path, editor.Text);
    }
}
