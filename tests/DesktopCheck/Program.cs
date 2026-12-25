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

static void ClickText(Window w, TextEditor editor, int offset)
{
    w.UpdateLayout();
    var view = editor.TextArea.TextView;
    view.EnsureVisualLines();
    var at = view.GetVisualPosition(new TextViewPosition(editor.Document.GetLocation(offset)), AvaloniaEdit.Rendering.VisualYPosition.LineMiddle);
    var p = view.TranslatePoint(at - view.ScrollOffset + new Vector(2, 0), w)!.Value;
    w.MouseMove(p);
    w.MouseDown(p, MouseButton.Left);
    w.MouseUp(p, MouseButton.Left);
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
