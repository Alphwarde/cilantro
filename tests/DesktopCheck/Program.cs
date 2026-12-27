// Drives the desktop app without a screen: real clicks and keys on samples/CrackMe.
//   dotnet run --project tests/DesktopCheck [-- folder for screenshots]
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Ilforge.Desktop;

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
    root = Path.GetDirectoryName(root) ?? throw new Exception("Run this from inside the repo.");
var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
var sample = Path.Combine(root, "samples", "CrackMe", "bin", config, "net10.0", "CrackMe.dll");
var withLibrary = Path.Combine(root, "samples", "WithLibrary", "App", "bin", config, "net10.0", "App.dll");
var shots = args.FirstOrDefault();
if (shots is not null) Directory.CreateDirectory(shots);

int failed = 0;
MainWindow? window = null;
using var session = HeadlessUnitTestSession.StartNew(typeof(TestApp));
// Not awaited: the rest would then run on the window's own thread, which Dispose waits for
session.Dispatch(async () => { await Checks(); return 0; }, default).GetAwaiter().GetResult();
Console.WriteLine(failed == 0 ? "\nEverything passes." : $"\n{failed} failed.");
return failed == 0 ? 0 : 1;

async Task Checks()
{
    var w = window = new MainWindow();
    w.Show();
    T Get<T>(string name) where T : Control => w.FindControl<T>(name)!;
    var (tree, il, code, status) = (Get<ListBox>("Tree"), Get<ListBox>("IL"), Get<TextEditor>("Code"), Get<TextBlock>("Status"));
    var results = Get<ListBox>("ResultList");
    TreeItem Item(string text) => tree.Items.OfType<TreeItem>().Single(i => i.Text.StartsWith(text));

    await Check("opens a file and shows Main", async () =>
    {
        await w.OpenFiles([sample]);
        await Until(() => code.IsVisible && code.Text.Contains("Licensed!"));
        Assert(((TreeItem)tree.SelectedItem!).Text.StartsWith("Main("), "Main should be selected in the tree");
        Shot(w, "1-csharp");
    });
    await Check("a click on a name in C# follows it", async () =>
    {
        ClickText(w, code, code.Text.IndexOf("IsLicensed", StringComparison.Ordinal) + 3);
        await Until(() => code.Text.Contains("return false"));
    });
    await Check("back and forward", async () =>
    {
        w.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
        await Until(() => code.Text.Contains("Licensed!"));
        w.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
        await Until(() => code.Text.Contains("return false"));
    });
    await Check("a bad body shows the error and keeps the dialog open", async () =>
    {
        Press(Get<Button>("EditButton"));
        var dialog = await Dialog(w);
        var editor = dialog.GetVisualDescendants().OfType<TextEditor>().Single();
        Assert(editor.Text == "return false;", $"the editor should start with the body, not: {editor.Text}");
        editor.Text = "return 1 +;";
        Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Compile"));
        await Until(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("CS1525") == true));
        Shot(dialog, "2-edit-method");
        editor.Text = "return new[] { 1, 2 }.Any(x => x > 1);";
        Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Compile"));
        await Until(() => !dialog.IsVisible && code.Text.Contains("Any"));
        Assert(tree.Items.OfType<TreeItem>().First().Text.EndsWith("*"), "the module should be marked as patched");
        Assert(((TreeItem)tree.SelectedItem!).Text.StartsWith("IsLicensed"), "the method should stay selected");
    });
    await Check("IL view, and editing an instruction", async () =>
    {
        Click(w, Row(tree, Item("Main(")));
        await Until(() => code.Text.Contains("Nope."));
        Get<RadioButton>("ILTab").IsChecked = true;
        await Until(() => il.IsVisible && il.ItemCount > 10);
        w.UpdateLayout();
        Shot(w, "3-il");
        var nope = il.Items.OfType<ILRow>().Single(r => r.Operand == "\"Nope.\"");
        il.ScrollIntoView(nope);
        w.UpdateLayout();
        var at = Center(w, Row(il, nope));
        for (int i = 0; i < 2; i++) { w.MouseDown(at, MouseButton.Left); w.MouseUp(at, MouseButton.Left); }
        var dialog = await Dialog(w);
        Shot(dialog, "4-edit-il");
        var boxes = dialog.GetVisualDescendants().OfType<TextBox>().ToList();
        boxes[1].Text = "\"No way.\"";
        Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Apply"));
        await Until(() => il.Items.OfType<ILRow>().Any(r => r.Operand == "\"No way.\""));
    });
    await Check("search and references", async () =>
    {
        Get<TextBox>("SearchBox").Text = "no way";
        await w.Search();
        Assert(results.Items.OfType<ResultRow>().Count(r => r.Text.Contains("No way.")) == 1, "the new string should be found once");
        await w.Go(((ResultRow)results.Items[0]!).Place);
        Assert(il.SelectedItem is ILRow { Operand: "\"No way.\"" }, "opening a result should select the instruction");
        Click(w, Row(tree, Item("IsLicensed")));
        await Until(() => ((TreeItem)tree.SelectedItem!).Text.StartsWith("IsLicensed"));
        w.KeyPress(Key.X, RawInputModifiers.None, PhysicalKey.X, "x");
        await Until(() => results.Items.OfType<ResultRow>().Any(r => r.Text.Contains("IsLicensed")));
        w.UpdateLayout();
        Shot(w, "5-results");
    });
    await Check("tree folds and unfolds", () =>
    {
        int before = tree.ItemCount;
        Click(w, Row(tree, tree.Items[0]!));
        w.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        Assert(tree.ItemCount == 1, "Left should fold the module");
        w.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        Assert(tree.ItemCount == before, "Right should bring the same rows back");
        w.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Assert(tree.SelectedIndex == 1, "Down should move to the next row");
        return Task.CompletedTask;
    });
    await Check("the saved file runs patched, and the original is protected", async () =>
    {
        var module = ((TreeItem)tree.Items[0]!).Module;
        var dir = Directory.CreateTempSubdirectory("cilantro-check").FullName;
        try
        {
            var dll = Path.Combine(dir, "CrackMe.dll");
            await w.SaveTo(module, dll);
            File.Copy(Path.ChangeExtension(sample, ".runtimeconfig.json"), Path.Combine(dir, "CrackMe.runtimeconfig.json"));
            using var p = Process.Start(new ProcessStartInfo("dotnet", [dll]) { RedirectStandardOutput = true })!;
            Assert((await p.StandardOutput.ReadToEndAsync()).Trim() == "Licensed!", "the patched copy should print Licensed!");
        }
        finally { Directory.Delete(dir, true); }
        try { await w.SaveTo(module, sample); Assert(false, "saving over the original should be refused"); }
        catch (IOException) { }
    });
    var (tabs, hex) = (Get<ListBox>("Tabs"), Get<ListBox>("Hex"));
    await Check("another file opens in its own tab", async () =>
    {
        Assert(tabs.ItemCount == 1, "so far there should be one tab"); Get<RadioButton>("CSharpTab").IsChecked = true;
        await w.OpenFiles([withLibrary]);
        await Until(() => code.IsVisible && code.Text.Contains("Triple"));
        Assert(tabs.ItemCount == 2 && tabs.SelectedIndex == 1, "the new tab should be the active one");
    });
    await Check("tabs keep their own place, view and history", async () =>
    {
        var work = Item("Work(");
        w.UpdateLayout();
        var at = Center(w, Row(tree, work));
        w.MouseDown(at, MouseButton.Middle);
        w.MouseUp(at, MouseButton.Middle);
        await Until(() => tabs.ItemCount == 3 && code.Text.Contains("inside") | code.Text.Contains("77"));
        Get<RadioButton>("ILTab").IsChecked = true;
        await Until(() => il.IsVisible);
        w.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab, null);
        await Until(() => tabs.SelectedIndex == 1 && code.IsVisible && code.Text.Contains("Triple"));
        Assert(((TreeItem)tree.SelectedItem!).Text.StartsWith("Main("), "the tree should follow the tab");
        Assert(!Get<Button>("BackButton").IsEnabled, "a new tab has no history of another one");
        Click(w, Row(tabs, tabs.Items[2]!));
        await Until(() => il.IsVisible && ((TreeItem)tree.SelectedItem!).Text.StartsWith("Work("));
        w.UpdateLayout();
        Shot(w, "6-tabs");
        w.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, null);
        await Until(() => tabs.ItemCount == 2 && code.IsVisible);
    });
    await Check("ctrl+click in C# opens a new tab, and a tab comes back where it was", async () =>
    {
        w.Height = 400; // small enough to scroll
        var link = code.Document.GetLocation(code.Text.IndexOf("Meet(", StringComparison.Ordinal));
        await Until(() => { w.UpdateLayout(); code.ScrollTo(link.Line, link.Column); return code.VerticalOffset > 0; });
        double before = code.VerticalOffset;
        ClickText(w, code, code.Text.IndexOf("Meet(", StringComparison.Ordinal) + 1, RawInputModifiers.Control);
        await Until(() => tabs.ItemCount == 3 && ((TreeItem)tree.SelectedItem!).Text.StartsWith("Meet("));
        var close = Row(tabs, tabs.SelectedItem!).GetVisualDescendants().OfType<Button>().Single();
        Click(w, close);
        await Until(() => tabs.ItemCount == 2 && code.Text.Contains("Triple"));
        await Task.Delay(100);
        Assert(Math.Abs(code.VerticalOffset - before) < 1, $"should be back at {before}, not {code.VerticalOffset}");
        w.Height = 780;
        w.UpdateLayout();
    });
    await Check("resources: text, image, entries and saving", async () =>
    {
        async Task Open(string name) { var i = tree.Items.OfType<TreeItem>().Last(i => i.Text == name); Click(w, Row(tree, i)); await Task.Delay(50); }
        void Unfold(string name) { var i = tree.Items.OfType<TreeItem>().Last(i => i.Text == name); if (!i.IsExpanded) { tree.SelectedItem = i; Row(tree, i).Focus(); w.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null); } }
        Unfold("Resources");
        await Open("App.note.txt");
        await Until(() => code.IsVisible && code.Text.StartsWith("A note"));
        await Open("App.logo.png");
        await Until(() => Get<Image>("Picture").IsVisible);
        w.UpdateLayout();
        Shot(w, "7-image");
        await Open("App.Texts.resources");
        await Until(() => code.IsVisible && code.Text.Contains("Greeting  (String) = Hello"));
        Unfold("App.Texts.resources");
        await Open("Greeting");
        await Until(() => code.Text == "Hello from a resource");
        var item = tree.Items.OfType<TreeItem>().Last(i => i.Text == "App.logo.png");
        var path = Path.GetTempFileName();
        try
        {
            await w.SaveResource(new(item.Module, item.Token!.Value), path);
            Assert(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Path.Combine(root, "samples/WithLibrary/App/logo.png"))), "the saved image should be the same");
        }
        finally { File.Delete(path); }
    });
    await Check("hex view marks the method, and jumps to an offset", async () =>
    {
        Click(w, Row(tree, Item("Meet(")));
        await Until(() => code.IsVisible && code.Text.Contains("Meet"));
        Get<RadioButton>("HexTab").IsChecked = true;
        await Until(() => hex.IsVisible);
        w.UpdateLayout();
        await Until(() => hex.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Classes.Contains("marked") && t.Text?.Length > 0));
        Shot(w, "8-hex");
        var box = Get<TextBox>("OffsetBox");
        box.Focus();
        box.Text = "0x0";
        w.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await Until(() => hex.SelectedItem is HexRow { Offset: 0 } r && r.ToString().StartsWith("00000000  4D 5A 90 00") && r.Ascii.StartsWith("MZ"));
        box.Text = "zzz";
        w.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await Until(() => status.Text!.Contains("in hex"));
        Get<RadioButton>("CSharpTab").IsChecked = true;
        await Until(() => code.IsVisible);
    });
    await Check("export writes a project", async () =>
    {
        var dir = Directory.CreateTempSubdirectory("cilantro-export").FullName;
        try
        {
            await w.ExportTo(((TreeItem)tree.SelectedItem!).Module, Path.Combine(dir, "App"));
            Assert(status.Text!.StartsWith("Exported to") && !status.Classes.Contains("error"), $"status was: {status.Text}");
            Assert(Directory.EnumerateFiles(dir, "App.csproj", SearchOption.AllDirectories).Any() && Directory.EnumerateFiles(dir, "App.logo.png", SearchOption.AllDirectories).Any(), "a project file and the resources should be there");
        }
        finally { Directory.Delete(dir, true); }
    });
    await Check("closing the last tab leaves an empty one", async () =>
    {
        while (tabs.IsVisible)
        {
            int count = tabs.ItemCount;
            w.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, null);
            await Until(() => tabs.ItemCount < count || !tabs.IsVisible);
        }
        Assert(Get<StackPanel>("Message").IsVisible, "the start message should be back");
        Click(w, Row(tree, Item("Meet(")));
        await Until(() => code.IsVisible && tabs.ItemCount == 1);
    });
    await Check("a file that is not .NET gives a clear message", async () =>
    {
        await w.OpenFiles([Path.Combine(root, "README.md")]);
        Assert(status.Text!.Contains("is not a .NET assembly"), $"status was: {status.Text}");
    });
}

async Task Check(string name, Func<Task> body)
{
    try { await body(); Console.WriteLine($"[pass] {name}"); }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {e.Message}");
        foreach (var dialog in window!.OwnedWindows.ToList()) dialog.Close(); // so the next check can go on
    }
}

static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }

static async Task Until(Func<bool> done)
{
    for (var clock = Stopwatch.StartNew(); !done(); await Task.Delay(20))
        if (clock.Elapsed.TotalSeconds > 10) throw new Exception("timed out waiting for the window");
    await Task.Delay(20);
}

static async Task<Window> Dialog(Window owner)
{
    await Until(() => owner.OwnedWindows.Count > 0);
    owner.OwnedWindows[0].UpdateLayout();
    return owner.OwnedWindows[0];
}

static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
static Control Row(ListBox list, object item)
{
    list.ScrollIntoView(item);
    list.UpdateLayout();
    return list.ContainerFromItem(item) ?? throw new Exception("the row is not on screen");
}
static Point Center(Window w, Control c) => c.TranslatePoint(new Point(Math.Min(c.Bounds.Width / 2, 150), c.Bounds.Height / 2), w)!.Value;
static void Click(Window w, Control c) { var p = Center(w, c); w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left); }

static void ClickText(Window w, TextEditor editor, int offset, RawInputModifiers keys = RawInputModifiers.None)
{
    w.UpdateLayout();
    var view = editor.TextArea.TextView;
    view.EnsureVisualLines();
    var at = view.GetVisualPosition(new TextViewPosition(editor.Document.GetLocation(offset)), AvaloniaEdit.Rendering.VisualYPosition.LineMiddle);
    var p = view.TranslatePoint(at - view.ScrollOffset + new Vector(2, 0), w)!.Value;
    w.MouseMove(p);
    w.MouseDown(p, MouseButton.Left, keys);
    w.MouseUp(p, MouseButton.Left, keys);
}

void Shot(Window w, string name)
{
    if (shots is not null) w.CaptureRenderedFrame()?.Save(Path.Combine(shots, name + ".png"), new PngBitmapEncoderOptions());
}

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
