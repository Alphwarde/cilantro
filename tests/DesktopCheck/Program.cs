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
var shapes = Path.Combine(root, "samples", "Shapes", "bin", config, "net10.0", "Shapes.dll");
var ticker = Path.Combine(root, "samples", "Ticker", "bin", config, "net10.0", "Ticker.dll");
var shots = args.FirstOrDefault();
if (shots is not null) Directory.CreateDirectory(shots);

// Copies made for debugging go here, not into the real cache
var cache = Directory.CreateTempSubdirectory("cilantro-cache").FullName;
Environment.SetEnvironmentVariable("XDG_CACHE_HOME", cache);
Environment.SetEnvironmentVariable("TMPDIR", cache);
if (OperatingSystem.IsLinux()) _ = setenv("TMPDIR", cache, 1); // the debugger's native part has to agree
[System.Runtime.InteropServices.DllImport("libc")] static extern int setenv(string name, string value, int overwrite);

int failed = 0;
MainWindow? window = null;
using var session = HeadlessUnitTestSession.StartNew(typeof(TestApp));
// Not awaited: the rest would then run on the window's own thread, which Dispose waits for
session.Dispatch(async () => { await Checks(); return 0; }, default).GetAwaiter().GetResult();
Directory.Delete(cache, true);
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
        await w.Go(((ResultRow)results.Items[0]!).Place!);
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
    await ToolChecks(w);
    if (OperatingSystem.IsLinux()) await DebuggingChecks(w);
    else Console.WriteLine("Starting programs needs Linux, so those checks were skipped.");
    await AttachChecks(w);
    if (Environment.GetEnvironmentVariable("CILANTRO_MONO") is { Length: > 0 } mono) await MonoChecks(w, mono.Split(':')[0]);
    await Check("a file that is not .NET gives a clear message", async () =>
    {
        await w.OpenFiles([Path.Combine(root, "README.md")]);
        Assert(status.Text!.Contains("is not a .NET assembly"), $"status was: {status.Text}");
    });
}

async Task ToolChecks(MainWindow w)
{
    T Get<T>(string name) where T : Control => w.FindControl<T>(name)!;
    var (tree, il, code, status, hex) = (Get<ListBox>("Tree"), Get<ListBox>("IL"), Get<TextEditor>("Code"), Get<TextBlock>("Status"), Get<ListBox>("Hex"));
    var results = Get<ListBox>("ResultList");
    OpenModule Module(string name) => tree.Items.OfType<TreeItem>().First(i => i.IsModule && i.Text.StartsWith(name)).Module;
    Place At(string fullName) { var m = Module("Shapes"); return new(m, m.Entries.Values.First(e => e.FullName == fullName).Token); }
    bool Has(string fullName) => Module("Shapes").Entries.Values.Any(e => e.FullName == fullName);
    ILRow IL(int index) => il.Items.OfType<ILRow>().ElementAt(index);
    IEnumerable<string> Found() => results.Items.OfType<ResultRow>().Select(r => r.Name);
    void Key_(Key key, RawInputModifiers with = RawInputModifiers.None) => w.KeyPress(key, with, PhysicalKey.None, null);
    static IEnumerable<T> In<T>(Window d) where T : Control => d.GetVisualDescendants().OfType<T>();
    static void Answer(Window d, string button) => Press(In<Button>(d).Single(b => b.Content as string == button));
    // Opens the menu the way a right click does, and picks a line of it
    async Task Menu(Control on, Control at, string text)
    {
        w.UpdateLayout();
        var p = Center(w, at);
        w.MouseDown(p, MouseButton.Right);
        w.MouseUp(p, MouseButton.Right);
        await Until(() => on.ContextMenu!.IsOpen);
        var item = on.ContextMenu!.Items.OfType<MenuItem>().Single(i => i.Header as string == text && i.IsVisible);
        Assert(item.IsEnabled, $"{text} should be possible");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        on.ContextMenu.Close();
    }
    async Task TreeMenu(string row, string text) => await Menu(tree, Row(tree, tree.Items.OfType<TreeItem>().Last(i => i.Text.StartsWith(row))), text);

    await Check("undo and redo with the keyboard", async () =>
    {
        foreach (var m in tree.Items.OfType<TreeItem>().Where(i => i.IsModule).Select(i => i.Module).ToList()) await w.CloseModule(m, ask: false);
        await w.OpenFiles([shapes]);
        Get<RadioButton>("CSharpTab").IsChecked = true;
        await w.Go(At("Shapes.Program.Safe"));
        await w.Compile(At("Shapes.Program.Safe"), "return text.Length;");
        await Until(() => code.Text.Contains("text.Length"));
        Assert(tree.Items.OfType<TreeItem>().First().Text.EndsWith("*"), "marked as changed");
        Key_(Key.Z, RawInputModifiers.Control);
        await Until(() => code.Text.Contains("int.Parse") && status.Text!.StartsWith("Undone"));
        Assert(!tree.Items.OfType<TreeItem>().First().Text.EndsWith("*"), "not changed any more");
        Key_(Key.Y, RawInputModifiers.Control);
        await Until(() => code.Text.Contains("text.Length"));
        Key_(Key.Z, RawInputModifiers.Control);
        await Until(() => code.Text.Contains("int.Parse"));
    });
    await Check("IL: insert, nop, remove, reverse and edit everything as text", async () =>
    {
        Get<RadioButton>("ILTab").IsChecked = true;
        await Until(() => il.IsVisible);
        int count = il.ItemCount;
        Click(w, Row(il, IL(0)));
        Key_(Key.Insert);
        var dialog = await Dialog(w);
        In<TextBox>(dialog).First().Text = "ldstr";
        In<TextBox>(dialog).ElementAt(1).Text = "\"hi\"";
        Answer(dialog, "Apply");
        await Until(() => il.ItemCount == count + 1 && IL(0).Operand == "\"hi\"");
        await Menu(il, Row(il, IL(0)), "Insert after...");
        dialog = await Dialog(w);
        In<TextBox>(dialog).First().Text = "call";
        In<TextBox>(dialog).ElementAt(1).Text = "System.Console::WriteLine(string)";
        Answer(dialog, "Apply");
        await Until(() => il.ItemCount == count + 2 && IL(1).OpCode == "call");
        var here = Center(w, Row(il, IL(0)));
        w.MouseDown(here, MouseButton.Left, RawInputModifiers.Control); w.MouseUp(here, MouseButton.Left, RawInputModifiers.Control);
        Assert(il.SelectedItems!.Count == 2, "two lines should be selected");
        await Menu(il, Row(il, IL(1)), "Remove");
        await Until(() => il.ItemCount == count);
        Key_(Key.E, RawInputModifiers.Control | RawInputModifiers.Shift);
        dialog = await Dialog(w);
        var editor = In<TextEditor>(dialog).Single();
        Assert(editor.Text.Contains(".handlers"), $"the text should have everything: {editor.Text}");
        Shot(dialog, "13-edit-il-text");
        editor.Text = ".code\nldc.i4 5\nbroken";
        Answer(dialog, "Apply");
        await Until(() => In<TextBlock>(dialog).Any(t => t.Text?.Contains("Line 3") == true));
        editor.Text = ".code\nldc.i4 5\nret";
        Answer(dialog, "Apply");
        await Until(() => il.ItemCount == 2);
        await w.Undo(); await w.Undo(); await w.Undo(); await w.Undo();
        Assert(!Module("Shapes").Patched && il.ItemCount == count, "all undone");
    });
    await Check("rename, properties and attributes", async () =>
    {
        Get<RadioButton>("CSharpTab").IsChecked = true;
        await w.Go(At("Shapes.Program.Main"));
        await Until(() => code.Text.Contains("Raise()"));
        // On the name in the code, not on the method that is on screen
        code.TextArea.Focus();
        code.CaretOffset = code.Text.IndexOf("Raise()", StringComparison.Ordinal);
        Key_(Key.F2);
        var dialog = await Dialog(w);
        Assert(In<TextBox>(dialog).Single().Text == "Raise", "the name under the caret should be the one to change");
        In<TextBox>(dialog).Single().Text = "Lift";
        Answer(dialog, "Apply");
        await Until(() => code.Text.Contains("counter.Lift()") && Has("Shapes.Counter.Lift"));
        await w.Go(At("Shapes.Counter"));
        await TreeMenu("Counter", "Properties...");
        dialog = await Dialog(w);
        Shot(dialog, "14-properties");
        In<ComboBox>(dialog).First(c => c.ItemsSource!.Cast<string>().Contains("internal")).SelectedItem = "internal";
        Answer(dialog, "Apply");
        await Until(() => code.Text.Contains("internal class Counter"));
        await TreeMenu("Counter", "Attributes...");
        dialog = await Dialog(w);
        In<TextEditor>(dialog).Single().Text = "[Obsolete(\"no more\")]";
        Answer(dialog, "Compile");
        await Until(() => code.Text.Contains("no more"));
    });
    await Check("adding and deleting types and members", async () =>
    {
        await TreeMenu("Shapes", "Add types...");
        var dialog = await Dialog(w);
        In<TextEditor>(dialog).Single().Text = "namespace New; public class Fresh { public int Two => 2; }";
        Answer(dialog, "Compile");
        await Until(() => code.Text.Contains("class Fresh") && Has("New.Fresh"));
        await TreeMenu("Fresh", "Add members...");
        dialog = await Dialog(w);
        In<TextEditor>(dialog).Single().Text = "public string Name() => new[] { 1, 2 }.Sum(x => x * Two).ToString();";
        Answer(dialog, "Compile");
        await Until(() => code.Text.Contains("Name()") && Has("New.Fresh.Name"));
        await w.Go(At("New.Fresh.Two"));
        tree.ContainerFromItem(tree.SelectedItem!)!.Focus();
        Key_(Key.Delete);
        dialog = await Dialog(w);
        Answer(dialog, "Delete");
        await Until(() => status.Text!.Contains("still used"));
        await w.Go(At("Shapes.Pair`1"));
        await w.Go(At("New.Fresh.Name"));
        await w.OpenTab(At("New.Fresh"));
        await TreeMenu("Fresh", "Delete");
        dialog = await Dialog(w);
        Answer(dialog, "Delete");
        await Until(() => !Has("New.Fresh"));
        Assert(w.Undo() is { } undo && await Task.WhenAny(undo, Task.Delay(5000)) == undo && Has("New.Fresh.Name"), "and back");
        for (int i = 0; i < 6 && Module("Shapes").Patched; i++) await w.Undo();
        Assert(!Module("Shapes").Patched && !Has("New.Fresh"), "everything can be undone");
        Key_(Key.W, RawInputModifiers.Control);
    });
    await Check("a whole class is edited as one text", async () =>
    {
        await w.Go(At("Shapes.Counter"));
        await Until(() => code.Text.Contains("count++"));
        Press(Get<Button>("EditButton"));
        var dialog = await Dialog(w);
        var editor = In<TextEditor>(dialog).Single();
        editor.Text = editor.Text.Replace("count++;", "count += Two(");
        Answer(dialog, "Compile");
        await Until(() => In<SelectableTextBlock>(dialog).Any(t => t.Text?.Contains("error CS") == true));
        Shot(dialog, "19-edit-class");
        editor.Text = editor.Text.Replace("count += Two(", "count += Two();").Replace("private int count;", "private int count;\n\tstatic int Two() => 2;");
        Answer(dialog, "Compile");
        await Until(() => !dialog.IsVisible && code.Text.Contains("count += Two()") && Has("Shapes.Counter.Two"));
        await w.Go(At("Shapes.Counter.count"));
        Key_(Key.E, RawInputModifiers.Control);
        dialog = await Dialog(w);
        editor = In<TextEditor>(dialog).Single();
        Assert(editor.Text.Contains("class Counter") && editor.Text[editor.CaretOffset..].StartsWith("count;"), "a field opens its class, at the field");
        Answer(dialog, "Cancel");
        await Until(() => !dialog.IsVisible);
        await w.Undo();
        Assert(!Module("Shapes").Patched && !Has("Shapes.Counter.Two"), "one step back");
    });
    await Check("Visual Basic", async () =>
    {
        await w.Go(At("Shapes.Counter"));
        Get<RadioButton>("BasicTab").IsChecked = true;
        await Until(() => code.IsVisible && code.Text.Contains("RaiseEvent Changed(count)"));
        w.UpdateLayout();
        Shot(w, "20-visual-basic");
        await w.Go(new(Module("Shapes"), Module("Shapes").Entries.Values.Single(e => e.Name == "02 TypeDef").Token));
        await Until(() => code.IsVisible && code.Text.Contains("\"Square\""));
        Assert(!Get<RadioButton>("BasicTab").IsVisible && Get<RadioButton>("CSharpTab").IsChecked == true, "only where there is code");
        await w.Go(At("Shapes.Program.Main"));
        await Until(() => code.IsVisible && code.Text.Contains("static void Main"));
    });
    await Check("scripts", async () =>
    {
        Key_(Key.S, RawInputModifiers.Control | RawInputModifiers.Alt);
        var scripts = await Dialog(w);
        var (editor, output) = (In<TextEditor>(scripts).First(), In<TextEditor>(scripts).Last());
        Answer(scripts, "Run");
        await Until(() => output.Text.Contains("Shapes.Counter, "));
        editor.Text = "var c = Types().First(t => t.Name == \"Counter\");\nPrint(File.AddMembers(c.Token, \"public int One() => 1;\").Ok);\nFile.Rename(c.Token, \"Meter\");\nShow(c.Token);";
        Answer(scripts, "Run");
        await Until(() => output.Text.Contains("True") && Has("Shapes.Meter.One") && code.Text.Contains("class Meter"));
        scripts.UpdateLayout();
        Shot(scripts, "21-script");
        editor.Text = "Print(Open(@\"" + sample + "\").Info.Name + Files.Count); while (true) { }";
        Answer(scripts, "Run");
        await Until(() => output.Text.Contains("CrackMe"));
        Assert(!In<Button>(scripts).Single(b => b.Content as string == "Run").IsEnabled, "one at a time");
        Answer(scripts, "Stop");
        await Until(() => output.Text.Contains("Stopped.") && In<Button>(scripts).Single(b => b.Content as string == "Run").IsEnabled);
        scripts.Close();
        await w.Go(At("Shapes.Meter"));
        await w.Undo();
        Assert(!Module("Shapes").Patched && Has("Shapes.Counter") && !Has("Shapes.Counter.One"), "all of a script is one step back");
        await w.Go(At("Shapes.Program.Main"));
    });
    await Check("analysis goes from use to use", async () =>
    {
        await w.Go(At("Shapes.Square"));
        await TreeMenu("Square", "Analyze");
        await Until(() => Found().Contains("Shapes.Circle"));
        w.UpdateLayout();
        Shot(w, "15-analyze");
        var main = results.Items.OfType<ResultRow>().First(r => r.Name == "Shapes.Program.Main");
        int before = results.ItemCount;
        Click(w, Row(results, main).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "arrow")));
        await Until(() => results.ItemCount > before && Found().Any(n => n.StartsWith("Uses (")));
        Click(w, Row(results, main).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "arrow")));
        await Until(() => results.ItemCount == before);
        await w.Open(main);
        await Until(() => code.IsVisible && code.Text.Contains("static void Main"));
        Assert(code.Document.GetText(code.Document.GetLineByNumber(code.TextArea.Caret.Line)).Contains("IShape[] array ="), "it should go to the line that uses it");
    });
    await Check("names lead into other files, and their uses are found from there", async () =>
    {
        await Bring(w, code, code.Text.IndexOf("Triple(", StringComparison.Ordinal));
        ClickText(w, code, code.Text.IndexOf("Triple(", StringComparison.Ordinal) + 1);
        await Until(() => code.Text.Contains("* 3") && tree.Items.OfType<TreeItem>().Any(i => i.IsModule && i.Text.StartsWith("Lib")));
        w.Focus();
        Key_(Key.X);
        await Until(() => Found().Contains("Shapes.Program.Main"));
        await w.Go(At("Shapes.Program.Main"));
        Get<RadioButton>("ILTab").IsChecked = true;
        await Until(() => il.IsVisible);
        var call = il.Items.OfType<ILRow>().First(r => r.Operand.Contains("Triple"));
        Click(w, Row(il, call).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "operand")));
        await Until(() => il.Items.OfType<ILRow>().Any(r => r.OpCode == "mul"));
        await w.CloseModule(Module("Lib"), ask: false);
        Get<RadioButton>("CSharpTab").IsChecked = true;
        // From the list of references too
        var folder = tree.Items.OfType<TreeItem>().First(i => i.Text == "References");
        Click(w, Row(tree, folder).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "arrow")));
        await TreeMenu("Lib", "Open this file");
        await Until(() => code.IsVisible && code.Text.Contains("AssemblyTitle(\"Lib\")"));
        await w.CloseModule(Module("Lib"), ask: false);
    });
    await Check("the same name is marked everywhere, and says what it is", async () =>
    {
        await w.Go(At("Shapes.Program.Main"));
        await Until(() => code.IsVisible && code.Text.Contains("point.Move"));
        code.CaretOffset = code.Text.IndexOf("point.Move", StringComparison.Ordinal);
        await Bring(w, code, code.CaretOffset);
        Shot(w, "16-same-name");
        var view = code.TextArea.TextView;
        var at = view.GetVisualPosition(new TextViewPosition(code.Document.GetLocation(code.CaretOffset + 2)), AvaloniaEdit.Rendering.VisualYPosition.LineMiddle);
        w.MouseMove(view.TranslatePoint(at - view.ScrollOffset, w)!.Value);
        await Until(() => ToolTip.GetTip(view) as string == "Point point");
        w.MouseMove(new(5, 5));
        await Until(() => ToolTip.GetTip(view) is null);
    });
    await Check("IL of a whole type, and the structure of the file", async () =>
    {
        await w.Go(At("Shapes.Square"));
        Get<RadioButton>("ILTab").IsChecked = true;
        await Until(() => code.IsVisible && code.Text.Contains(".class /*"));
        Get<RadioButton>("CSharpTab").IsChecked = true;
        var table = Module("Shapes").Entries.Values.Single(e => e.Name == "02 TypeDef");
        await w.Go(new(Module("Shapes"), table.Token));
        await Until(() => code.IsVisible && code.Text.Contains("\"Square\""));
        w.UpdateLayout();
        Shot(w, "17-structure");
        Get<RadioButton>("HexTab").IsChecked = true;
        await Until(() => hex.IsVisible);
        Get<RadioButton>("CSharpTab").IsChecked = true;
    });
    await Check("search by kind and by pattern", async () =>
    {
        async Task<List<string>> For(string kind, string text) { Get<ComboBox>("SearchKind").SelectedItem = kind; Get<TextBox>("SearchBox").Text = text; await w.Search(); return [.. Found()]; }
        Assert((await For("Types", "square")).SequenceEqual(["Shapes.Square"]), "only the type");
        Assert((await For("Methods", "/^get_.*a$/")).Count == 3, "a regular expression");
        Assert((await For("Numbers", "42")).SequenceEqual(["Program.Main"]), "a number: " + string.Join(", ", Found()));
        Assert((await For("Strings", "/^ldstr.*cha.*/")).Count > 0 || (await For("Strings", "/changed/")).Count == 1, "strings by pattern");
        Assert((await For("Everything", "Shapes.Point.Mo")).Contains("Shapes.Point.Move"), "part of a full name");
        try { await For("Everything", "/(/"); Assert(false, "a broken pattern should be refused"); }
        catch (ArgumentException) { }
    });
    await Check("changing and finding bytes", async () =>
    {
        w.OwnedWindows.ToList().ForEach(d => d.Close());
        await w.Go(At("Shapes.Program.Main"));
        Get<RadioButton>("HexTab").IsChecked = true;
        await Until(() => hex.IsVisible);
        hex.Focus();
        Key_(Key.F, RawInputModifiers.Control);
        var dialog = await Dialog(w);
        In<TextBox>(dialog).Single().Text = "\"changed \"";
        Answer(dialog, "Apply");
        await Until(() => !dialog.IsVisible && status.Text!.StartsWith("Found at"));
        int at = Convert.ToInt32(status.Text!.Split(' ')[^1], 16);
        w.UpdateLayout();
        Shot(w, "18-find-bytes");
        await w.SetBytes(At("Shapes.Program.Main"), at, [(byte)'C']);
        Get<TextBox>("SearchBox").Text = "Changed ";
        Get<ComboBox>("SearchKind").SelectedItem = "Strings";
        await w.Search();
        Assert(results.Items.OfType<ResultRow>().Any(r => r.Text.Contains("\"Changed ")), "the string in the program should be different");
        await w.Undo();
        Get<RadioButton>("CSharpTab").IsChecked = true;
        Get<ComboBox>("SearchKind").SelectedIndex = 0;
    });
    await Check("resources can be replaced", async () =>
    {
        await w.OpenFiles([withLibrary]);
        var m = Module("App");
        var note = new Place(m, m.Entries.Values.Single(e => e.Name == "App.note.txt").Token);
        await w.Go(note);
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "another note");
            await w.ReplaceResource(note, file);
            await Until(() => code.IsVisible && code.Text == "another note" && m.Patched);
            await w.SetBytes(note, 0, "A"u8.ToArray());
            await Until(() => code.Text == "Another note");
        }
        finally { File.Delete(file); }
        await w.CloseModule(m, ask: false);
    });
    await Check("bookmarks, and going to a token", async () =>
    {
        await w.Go(At("Shapes.Program.Main"));
        await Until(() => code.IsVisible && code.Text.Contains("point.Move"));
        code.TextArea.Caret.Line = code.Document.GetLineByOffset(code.Text.IndexOf("point.Move", StringComparison.Ordinal)).LineNumber;
        await w.ToggleBookmark();
        Assert(results.Items.OfType<ResultRow>().Single() is { Name: "Shapes.Program.Main", Text: "point.Move(10);" }, "the bookmark should be listed");
        Key_(Key.G, RawInputModifiers.Control);
        var dialog = await Dialog(w);
        In<TextBox>(dialog).Single().Text = $"{At("Shapes.Counter").Token:X8}";
        Answer(dialog, "Apply");
        await Until(() => code.Text.Contains("class Counter"));
        await w.Open((ResultRow)results.Items[0]!);
        await Until(() => code.Text.Contains("point.Move"));
        Assert(code.Document.GetText(code.Document.GetLineByNumber(code.TextArea.Caret.Line)).Contains("point.Move"), "at the same line");
        await w.ToggleBookmark();
        Assert(results.ItemCount == 0, "again takes it away");
    });
    await Check("decompiler options and the menus", async () =>
    {
        var bar = Get<Menu>("MainMenu");
        var view = bar.Items.OfType<MenuItem>().Single(i => i.Header as string == "_View");
        Click(w, bar.Items.OfType<MenuItem>().Single(i => i.Header as string == "_Edit"));
        await Task.Delay(100);
        w.UpdateLayout();
        Shot(w, "19-menu");
        bar.Close();
        await w.Go(At("Shapes.Program.Main"));
        async Task Set(string option, bool on)
        {
            view.Items.OfType<MenuItem>().Single(i => i.Header as string == "Decompiler options...").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var dialog = await Dialog(w);
            In<CheckBox>(dialog).Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == option).IsChecked = on;
            if (!on) Shot(dialog, "20-options");
            Answer(dialog, "Apply");
        }
        await Set("foreach", false);
        await Until(() => code.IsVisible && !code.Text.Contains("foreach") && code.Text.Contains("static void Main"));
        await Set("foreach", true);
        await Until(() => code.Text.Contains("foreach"));
    });
    await Check("settings are kept, and the files open again", async () =>
    {
        var file = Path.Combine(cache, "settings.json");
        var first = new MainWindow(Preferences.Load(file));
        first.Show();
        await first.OpenFiles([sample, withLibrary]);
        first.Close();
        var kept = Preferences.Load(file);
        Assert(kept.Files.SequenceEqual([sample, withLibrary]), "both files should be remembered");
        var second = new MainWindow(kept);
        second.Show();
        await second.Reopen();
        Assert(second.FindControl<ListBox>("Tree")!.Items.OfType<TreeItem>().Count(i => i.IsModule) == 2, "and open again");
        second.Close();
        File.WriteAllText(file, "{ broken");
        Assert(Preferences.Load(file).Files.Count == 0, "a broken file is no problem");
    });
}

async Task AttachChecks(MainWindow w)
{
    T Get<T>(string name) where T : Control => w.FindControl<T>(name)!;
    var (tree, code, status, state, values) = (Get<ListBox>("Tree"), Get<TextEditor>("Code"), Get<TextBlock>("Status"), Get<TextBlock>("DebugStatus"), Get<ListBox>("Values"));
    var margin = code.TextArea.LeftMargins.OfType<MarkMargin>().Single();
    void Key_(Key key, RawInputModifiers with = RawInputModifiers.None) => w.KeyPress(key, with, PhysicalKey.None, null);
    int LineWith(string text) => code.Document.GetLineByOffset(code.Text.IndexOf(text, StringComparison.Ordinal)).LineNumber;
    string Current() => margin.Marks.Current is > 0 and var n ? code.Document.GetText(code.Document.GetLineByNumber(n)).Trim() : "";
    bool Paused() => Get<Button>("OverButton").IsEffectivelyEnabled && values.ItemCount > 0;
    await Check("debugging: attaching to a program that runs already, and letting it go", async () =>
    {
        foreach (var m in tree.Items.OfType<TreeItem>().Where(i => i.IsModule).Select(i => i.Module).ToList()) await w.CloseModule(m, ask: false);
        Get<RadioButton>("CSharpTab").IsChecked = true;
        using var program = Process.Start(new ProcessStartInfo("dotnet", [ticker]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = program.StandardError.ReadToEndAsync();
        try
        {
            Assert((await program.StandardOutput.ReadLineAsync())!.StartsWith("ready"), "it should run");
            w.Focus();
            Key_(Key.P, RawInputModifiers.Control | RawInputModifiers.Alt);
            var dialog = await Dialog(w);
            var list = dialog.GetVisualDescendants().OfType<ListBox>().Single();
            await Until(() => list.ItemCount > 0);
            list.SelectedItem = list.Items.OfType<Ilforge.Live.RunningProgram>().Single(p => p.Id == program.Id);
            dialog.UpdateLayout();
            Shot(dialog, "22-attach");
            Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Attach"));
            await Until(() => tree.Items.OfType<TreeItem>().Any(i => i.IsModule && i.Text.StartsWith("Ticker")) && Get<Button>("PauseButton").IsEffectivelyEnabled);
            var module = tree.Items.OfType<TreeItem>().Single(i => i.IsModule).Module;
            await w.Go(new(module, module.Unique["Tick"]!.Value));
            await Until(() => code.Text.Contains("Twice("));
            await w.ToggleBreakpoint(LineWith("Twice("));
            await Until(Paused);
            Assert(Current().Contains("Twice("), $"stopped at: {Current()}, {status.Text}");
            Assert(!Get<Button>("RestartButton").IsEffectivelyEnabled && !Get<TextBox>("InputBox").IsEffectivelyEnabled, "it was not started here");
            w.UpdateLayout();
            Shot(w, "23-attached");
            Key_(Key.F10);
            await Until(() => Paused() && !Current().Contains("Twice("));
            code.TextArea.Caret.Line = LineWith("Twice(");
            Key_(Key.F10, RawInputModifiers.Control | RawInputModifiers.Shift);
            await Until(() => Paused() && Current().Contains("Twice("));
            foreach (var x in w.Debugger.Breakpoints.ToList()) await w.Debugger.Remove(x);
            Key_(Key.F5);
            await Until(() => Get<Button>("PauseButton").IsEffectivelyEnabled);
            Key_(Key.F6);
            await Until(() => Get<Button>("OverButton").IsEffectivelyEnabled && state.Text == "Paused");
            Key_(Key.F5, RawInputModifiers.Shift);
            await Until(() => status.Text!.StartsWith("Let go"));
            await Task.Delay(300);
            Assert(!program.HasExited, "it should run on");
        }
        catch when (program.HasExited) { throw new Exception($"it ended with {program.ExitCode}: {await errors}"); }
        finally { program.Kill(); }
    });
}

async Task MonoChecks(MainWindow w, string build)
{
    T Get<T>(string name) where T : Control => w.FindControl<T>(name)!;
    var (tree, code, status, values) = (Get<ListBox>("Tree"), Get<TextEditor>("Code"), Get<TextBlock>("Status"), Get<ListBox>("Values"));
    var margin = code.TextArea.LeftMargins.OfType<MarkMargin>().Single();
    int LineWith(string text) => code.Document.GetLineByOffset(code.Text.IndexOf(text, StringComparison.Ordinal)).LineNumber;
    await Check("debugging: a Mono program", async () =>
    {
        foreach (var m in tree.Items.OfType<TreeItem>().Where(i => i.IsModule).Select(i => i.Module).ToList()) await w.CloseModule(m, ask: false);
        var start = new ProcessStartInfo(build) { RedirectStandardInput = true, RedirectStandardOutput = true };
        start.Environment["MONO_ENV_OPTIONS"] = "--debugger-agent=transport=dt_socket,address=127.0.0.1:56131,server=y,suspend=n";
        using var program = Process.Start(start)!;
        try
        {
            Assert((await program.StandardOutput.ReadLineAsync())!.StartsWith("ready"), "it should run");
            _ = program.StandardOutput.ReadToEndAsync();
            Assert(Ilforge.Live.RunningProgram.List().Any(p => p.Id == program.Id && p.Port == 56131 && p.File == build + ".dll"), "it should be offered for attaching too");
            w.Focus();
            w.KeyPress(Key.P, RawInputModifiers.Control | RawInputModifiers.Alt | RawInputModifiers.Shift, PhysicalKey.None, null);
            var dialog = await Dialog(w);
            dialog.GetVisualDescendants().OfType<TextBox>().First().Text = "127.0.0.1:56131";
            dialog.UpdateLayout();
            Shot(dialog, "24-connect");
            Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Connect"));
            await Until(() => tree.Items.OfType<TreeItem>().Any(i => i.IsModule && i.Text.StartsWith("Ticker")) && Get<Button>("PauseButton").IsEffectivelyEnabled);
            var module = tree.Items.OfType<TreeItem>().Single(i => i.IsModule).Module;
            await w.Go(new(module, module.Unique["Tick"]!.Value));
            await Until(() => code.Text.Contains("Twice("));
            await w.ToggleBreakpoint(LineWith("Twice("));
            await Until(() => Get<Button>("OverButton").IsEffectivelyEnabled && values.ItemCount > 0);
            Assert(margin.Marks.Current == LineWith("Twice("), $"stopped at line {margin.Marks.Current}");
            w.UpdateLayout();
            Shot(w, "25-mono");
            w.KeyPress(Key.F5, RawInputModifiers.Shift, PhysicalKey.None, null);
            await Until(() => status.Text!.StartsWith("Let go"));
            foreach (var x in w.Debugger.Breakpoints.ToList()) await w.Debugger.Remove(x);
            await Task.Delay(300);
            Assert(!program.HasExited, "it should run on");
        }
        finally { program.Kill(); }
    });
}

async Task DebuggingChecks(MainWindow w)
{
    T Get<T>(string name) where T : Control => w.FindControl<T>(name)!;
    var (tree, il, code, status, output, state) = (Get<ListBox>("Tree"), Get<ListBox>("IL"), Get<TextEditor>("Code"), Get<TextBlock>("Status"), Get<TextBox>("Output"), Get<TextBlock>("DebugStatus"));
    var (values, stack, threads, breakpoints) = (Get<ListBox>("Values"), Get<ListBox>("Stack"), Get<ListBox>("Threads"), Get<ListBox>("BreakpointList"));
    var margin = code.TextArea.LeftMargins.OfType<MarkMargin>().Single();
    TreeItem Item(string text) => tree.Items.OfType<TreeItem>().Last(i => i.Text.StartsWith(text));
    int LineWith(string text) => code.Document.GetLineByOffset(code.Text.IndexOf(text, StringComparison.Ordinal)).LineNumber;
    ValueRow Value(string name) => values.Items.OfType<ValueRow>().First(v => v.Name == name);
    bool Has(string name, string value) => values.Items.OfType<ValueRow>().Any(v => v.Name == name && v.Value == value);
    bool Paused() => Get<Button>("OverButton").IsEffectivelyEnabled && values.ItemCount > 0;
    void Key_(Key key, RawInputModifiers with = RawInputModifiers.None) => w.KeyPress(key, with, PhysicalKey.None, null);
    void ClickMargin(int line)
    {
        w.UpdateLayout();
        code.ScrollTo(line, 1);
        w.UpdateLayout();
        var view = code.TextArea.TextView;
        view.EnsureVisualLines();
        var p = margin.TranslatePoint(new Point(8, view.GetVisualTopByDocumentLine(line) - view.VerticalOffset + view.DefaultLineHeight / 2), w)!.Value;
        w.MouseDown(p, MouseButton.Left);
        w.MouseUp(p, MouseButton.Left);
    }
    string only = "";
    // The line that is marked, read the way the user sees it
    string Current() => margin.Marks.Current is > 0 and var n ? code.Document.GetText(code.Document.GetLineByNumber(n)).Trim() : "";
    async Task Run(string arguments, bool stopAtStart = false, bool exceptions = false)
    {
        w.Focus();
        Key_(Key.F5);
        var dialog = await Dialog(w);
        Assert(dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("for real") == true), "it should say that the program really runs");
        dialog.GetVisualDescendants().OfType<TextBox>().First().Text = arguments;
        var boxes = dialog.GetVisualDescendants().OfType<CheckBox>().ToList();
        (boxes[0].IsChecked, boxes[1].IsChecked) = (stopAtStart, exceptions);
        dialog.GetVisualDescendants().OfType<TextBox>().Last().Text = only;
        Shot(dialog, "9-start");
        Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Run"));
        await Until(() => !dialog.IsVisible);
    }
    async Task Finished(string text) { await Until(() => status.Text!.StartsWith("The program finished")); Assert(status.Text!.EndsWith(text), $"status was: {status.Text}"); }

    await Check("debugging: a click in the margin sets a breakpoint, and the program stops there", async () =>
    {
        foreach (var m in tree.Items.OfType<TreeItem>().Where(i => i.IsModule).Select(i => i.Module).ToList()) await w.CloseModule(m, ask: false);
        await w.OpenFiles([sample]);
        Get<RadioButton>("CSharpTab").IsChecked = true;
        await Until(() => code.Text.Contains("Licensed!"));
        await w.Go(new(Item("Main(").Module, tree.Items.OfType<TreeItem>().First().Module.Unique["Validate"]!.Value));
        await Until(() => code.Text.Contains("for ("));
        ClickMargin(LineWith("!= Secret[i]"));
        await Until(() => margin.Marks.Breakpoints.SetEquals([LineWith("!= Secret[i]")]));
        await Run("ilforgX");
        await Until(Paused);
        Assert(Current().Contains("!= Secret[i]"), $"stopped at: {Current()}");
        Assert(state.Text == "Stopped at a breakpoint" && Has("key", "\"ilforgX\"") && Has("i", "0"), "the variables should be there");
        Assert(stack.Items.OfType<FrameRow>().Take(2).Select(f => f.HasCode).SequenceEqual([true, true]), "the call stack should have both methods");
        w.UpdateLayout();
        Shot(w, "10-debugging");
        w.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        w.UpdateLayout();
        Shot(w, "10-dark");
        w.RequestedThemeVariant = null;
    });
    await Check("debugging: stepping, watching and changing a variable", async () =>
    {
        Key_(Key.F10);
        await Until(() => Paused() && Current().StartsWith("for ("));
        Key_(Key.F10);
        await Until(() => Paused() && Has("i", "1") && Value("i").IsChanged);
        Get<TextBox>("WatchBox").Text = "key.Length + i";
        Get<TextBox>("WatchBox").Focus();
        Key_(Key.Enter);
        await Until(() => Has("key.Length + i", "8"));
        Click(w, Row(values, Value("i")));
        Key_(Key.F2);
        var dialog = await Dialog(w);
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "what";
        Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Apply"));
        await Until(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Classes.Contains("error") && t.Text?.Length > 0));
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "5";
        Press(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Apply"));
        await Until(() => Has("i", "5") && Has("key.Length + i", "12"));
    });
    await Check("debugging: the caller, and code that can't change meanwhile", async () =>
    {
        Click(w, Row(stack, stack.Items[1]!));
        await Until(() => Current().Contains("Validate(") && margin.Marks.IsCaller && Has("args", "{string[1]}"));
        try { await w.Compile(new(Item("Main(").Module, Item("Main(").Token!.Value), "return 3;"); Assert(false, "editing should be refused"); }
        catch (InvalidOperationException) { }
        Click(w, Row(stack, stack.Items[0]!));
        await Until(() => Current().Contains("for (") || Current().Contains("Secret[i]"));
    });
    await Check("debugging: the IL view follows, and takes breakpoints", async () =>
    {
        Get<RadioButton>("ILTab").IsChecked = true;
        await Until(() => il.IsVisible && il.Items.OfType<ILRow>().Any(r => r.IsCurrent) && il.Items.OfType<ILRow>().Any(r => r.Dot != ""));
        w.UpdateLayout();
        await Until(() => il.ContainerFromItem(il.Items.OfType<ILRow>().Single(r => r.IsCurrent)) is not null); // it is on screen
        Shot(w, "11-il");
        var last = il.Items.OfType<ILRow>().Last(r => r.OpCode == "ldc.i4.0"); // return false
        var mark = Row(il, last).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "mark"));
        Click(w, mark);
        await Until(() => breakpoints.ItemCount == 2);
        Click(w, Row(il, il.Items.OfType<ILRow>().First(r => r.Dot != "")).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "mark")));
        await Until(() => breakpoints.ItemCount == 1);
        Key_(Key.F5);
        await Until(() => Paused() && il.Items.OfType<ILRow>().Any(r => r.IsCurrent && r.Dot != ""));
        Get<RadioButton>("CSharpTab").IsChecked = true;
        await Until(() => code.IsVisible && Current() != "");
        Key_(Key.F5);
        await Finished("exit code 1");
        Assert(output.Text!.Trim() == "Nope.", $"output was: {output.Text}");
        Assert(margin.Marks.Current == 0 && values.ItemCount == 0 && !Get<Border>("DebugBar").IsVisible, "nothing should be left of the finished program");
    });
    await Check("debugging: a condition, and restarting", async () =>
    {
        var b = (Breakpoint)breakpoints.Items[0]!;
        await w.Debugger.Remove(b);
        await w.ToggleBreakpoint(LineWith("!= Secret[i]"));
        await w.Debugger.SetCondition((Breakpoint)breakpoints.Items[0]!, "i == 3");
        await Run("ilforgX");
        await Until(() => Paused() && Has("i", "3"));
        Key_(Key.F5, RawInputModifiers.Control | RawInputModifiers.Shift);
        await Until(() => !Paused());
        await Until(() => Paused() && Has("i", "3"));
        Key_(Key.F9); // the caret is somewhere else, so this must not lose the breakpoint
        Key_(Key.F5, RawInputModifiers.Shift);
        await Until(() => status.Text == "Stopped the program");
        foreach (var x in w.Debugger.Breakpoints.ToList()) await w.Debugger.Remove(x);
    });
    await Check("debugging: running to the cursor, and breakpoints that count, print or are off", async () =>
    {
        await w.ToggleBreakpoint(LineWith("!= Secret[i]"));
        var b = (Breakpoint)breakpoints.Items[0]!;
        await w.Debugger.Change(b, () => b.FromHit = 3);
        await Run("ilforgX");
        await Until(() => Paused() && Has("i", "2"));
        Assert(b.Hits == 3 && state.Text == "Stopped at a breakpoint", $"hit {b.Hits} times");
        await w.Debugger.Change(b, () => (b.FromHit, b.Message) = (1, "i is {i}"));
        code.TextArea.Caret.Line = LineWith("return false") is var line && code.Text.LastIndexOf("return false", StringComparison.Ordinal) is var last ? code.Document.GetLineByOffset(last).LineNumber : line;
        Key_(Key.F10, RawInputModifiers.Control);
        await Until(() => Paused() && Current() == "return false;");
        Assert(output.Text!.Contains("i is 3\ni is 4\n") && !output.Text.Contains("i is 2"), $"output was: {output.Text}");
        w.UpdateLayout();
        Shot(w, "21-breakpoints");
        Get<TabControl>("DebugTabs").SelectedIndex = 3;
        w.UpdateLayout();
        var files = Get<ListBox>("LoadedFiles").Items.OfType<FileRow>().ToList();
        Assert(files.Any(f => f.Path == sample) && files.Any(f => f.Name == "System.Private.CoreLib.dll"), "the loaded files: " + string.Join(", ", files));
        Get<TabControl>("DebugTabs").SelectedIndex = 0;
        // What a name is worth, without typing it
        var view = code.TextArea.TextView;
        await Bring(w, code, code.Text.IndexOf("key.Length", StringComparison.Ordinal));
        var at = view.GetVisualPosition(new TextViewPosition(code.Document.GetLocation(code.Text.IndexOf("key.Length", StringComparison.Ordinal) + 1)), AvaloniaEdit.Rendering.VisualYPosition.LineMiddle);
        w.MouseMove(view.TranslatePoint(at - view.ScrollOffset, w)!.Value);
        await Until(() => (ToolTip.GetTip(view) as string)?.StartsWith("key = \"ilforgX\"") == true);
        w.MouseMove(new(5, 5));
        Key_(Key.F5, RawInputModifiers.Shift);
        await Until(() => status.Text == "Stopped the program");
        await w.Debugger.Change(b, () => b.IsEnabled = false);
        await Run("ilforgX");
        await Finished("exit code 1");
        Assert(b.Hits == 0, "a breakpoint that is off does nothing");
        await w.Debugger.Remove(b);
    });
    await Check("debugging: runs with the patches made in the window", async () =>
    {
        var module = ((TreeItem)tree.Items[0]!).Module;
        await w.Compile(new(module, module.Unique["IsLicensed"]!.Value), "string answer = \"patched in\"; Console.WriteLine(answer); return answer.Length > 3;");
        await w.Go(new(module, module.Unique["IsLicensed"]!.Value));
        await Until(() => code.Text.Contains("patched in"));
        await w.ToggleBreakpoint(LineWith("return"));
        await Run("");
        await Until(() => Paused());
        Assert(Current().StartsWith("return") && Current().Contains("patched in"), $"stopped at: {Current()}");
        Key_(Key.F5);
        await Finished("exit code 0");
        Assert(output.Text!.Contains("patched in") && output.Text.Contains("Licensed!"), $"output was: {output.Text}");
        foreach (var x in w.Debugger.Breakpoints.ToList()) await w.Debugger.Remove(x);
    });
    await Check("debugging: into a library that wasn't open, async code and what is inside objects", async () =>
    {
        await w.OpenFiles([withLibrary]);
        await Until(() => code.Text.Contains("Triple"));
        await Run("", stopAtStart: true);
        await Until(() => Paused() && state.Text == "Stopped at the first line");
        for (int i = 0; i < 6 && !Current().Contains("x * 3"); i++) { var was = Current(); Key_(Key.F11); await Until(() => Paused() && Current() != was && Current() != ""); }
        Assert(Current().Contains("x * 3"), $"stopped at: {Current()}");
        Assert(tree.Items.OfType<TreeItem>().Any(i => i.IsModule && i.Text.StartsWith("Lib")), "the library should be in the tree now");
        await w.Go(new(Item("App").Module, Item("App").Module.Unique["Later"]!.Value));
        await Until(() => code.Text.Contains("Task.Delay"));
        await w.ToggleBreakpoint(LineWith("return "));
        Key_(Key.F5);
        await Until(() => Paused() && Current().StartsWith("return "));
        Assert(((TreeItem)tree.SelectedItem!).Text.StartsWith("Later("), "async code should be shown as the method it was written as");
        var box = values.Items.OfType<ValueRow>().First(v => v.Value.Contains("Box") && v.Arrow != "");
        Click(w, Row(values, box).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "arrow")));
        await Until(() => Has("Label", "\"outer\""));
        Click(w, Row(values, Value("Inner")).GetVisualDescendants().OfType<TextBlock>().First(t => Equals(t.Tag, "arrow")));
        await Until(() => Has("Label", "\"inner\""));
        w.UpdateLayout();
        Shot(w, "12-async");
        Key_(Key.F5);
        await Finished("exit code 0");
        Assert(output.Text!.Contains("handled") && output.Text.TrimEnd().EndsWith("43"), $"output was: {output.Text}");
        foreach (var x in w.Debugger.Breakpoints.ToList()) await w.Debugger.Remove(x);
    });
    await Check("debugging: exceptions, pausing and other threads", async () =>
    {
        await Run("", exceptions: true);
        await Until(() => Paused() && state.Text!.Contains("System.FormatException") && Current().Contains("Parse"));
        // Pauses while the main thread sleeps or waits for the other one
        Key_(Key.F5);
        await Until(() => Get<Button>("PauseButton").IsEffectivelyEnabled);
        await Task.Delay(500);
        Key_(Key.F6);
        await Until(() => Get<Button>("OverButton").IsEffectivelyEnabled && threads.ItemCount > 1);
        Get<TabControl>("DebugTabs").SelectedIndex = 1;
        w.UpdateLayout();
        bool found = false;
        foreach (var id in threads.Items.OfType<ThreadRow>().Select(t => t.Thread.Id).ToList())
        {
            Click(w, Row(threads, threads.Items.OfType<ThreadRow>().Single(t => t.Thread.Id == id)));
            await Until(() => threads.Items.OfType<ThreadRow>().Any(t => t.Thread.Id == id && t.Thread.Current));
            for (int i = 0; i < 20 && !found; i++)
            {
                await Task.Delay(100);
                found = values.Items.OfType<ValueRow>().Any(v => v.Value == "77");
            }
        }
        Assert(found, "the worker's variable should be readable");
        Get<TabControl>("DebugTabs").SelectedIndex = 0;
        Key_(Key.F5, RawInputModifiers.Shift);
        await Until(() => status.Text == "Stopped the program");
    });
    await Check("debugging: only some exceptions", async () =>
    {
        only = "System.InvalidCastException";
        await Run("", exceptions: true);
        await Finished("exit code 0");
        only = "System.FormatException";
        await Run("", exceptions: true);
        await Until(() => Paused() && state.Text!.Contains("System.FormatException"));
        only = "";
        Key_(Key.F5, RawInputModifiers.Shift);
        await Until(() => status.Text == "Stopped the program");
    });
    await Check("debugging: a running program can be stopped and gets typed input", async () =>
    {
        if (Environment.GetEnvironmentVariable("CILANTRO_ECHO") is not { } echo) { Console.WriteLine("       (skipped: CILANTRO_ECHO is not set)"); return; }
        await w.OpenFiles([echo]);
        await Run("");
        var input = Get<TextBox>("InputBox");
        await Until(() => output.Text!.Contains("name?") && input.IsEnabled);
        input.Focus();
        input.Text = "Zoë";
        Key_(Key.Enter);
        await Until(() => output.Text!.Contains("hello Zoë"));
        Key_(Key.D, RawInputModifiers.Control);
        await Until(() => output.Text!.Contains("no more"));
        Key_(Key.F5, RawInputModifiers.Shift); // it is in an endless loop now
        await Until(() => status.Text == "Stopped the program");
    });
    await Check("debugging: nothing is left behind", async () =>
    {
        await Until(() => !Directory.EnumerateDirectories(cache, "coriander-*").Any());
        Assert(!Process.GetProcessesByName("netcoredbg").Any(p => File.ReadAllText($"/proc/{p.Id}/status").Contains($"PPid:\t{Environment.ProcessId}\n")), "no debugger should be running");
    });
}

async Task Check(string name, Func<Task> body)
{
    try { await body(); Console.WriteLine($"[pass] {name}"); }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {e.Message}");
        Console.WriteLine("       at " + e.StackTrace?.Split('\n').LastOrDefault(l => l.Contains("Program.cs:line") && !l.Contains("g__Check|"))?.Trim());
        Console.WriteLine($"       status: {window!.FindControl<TextBlock>("Status")!.Text}");
        Shot(window, "failed-" + failed);
        if (name.StartsWith("debugging"))
        {
            string Text(string box) => window!.FindControl<TextBlock>(box)!.Text ?? "";
            Console.WriteLine($"       status: {Text("Status")} | {window!.Debugger.State} | {Text("DebugStatus")} | {Text("Heading")}");
            Console.WriteLine("       variables: " + string.Join(", ", window.FindControl<ListBox>("Values")!.Items.OfType<ValueRow>().Select(v => $"{v.Name} = {v.Value}")));
            await window.Debugger.Stop();
        }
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

static async Task Bring(Window w, TextEditor editor, int offset)
{
    await Task.Delay(100); // the window may still be scrolling to where it was asked to go
    int line = editor.Document.GetLocation(offset).Line;
    var view = editor.TextArea.TextView;
    await Until(() =>
    {
        w.UpdateLayout();
        editor.ScrollTo(line, 1);
        w.UpdateLayout();
        double top = view.GetVisualTopByDocumentLine(line) - view.VerticalOffset;
        return top >= 0 && top + view.DefaultLineHeight < view.Bounds.Height;
    });
}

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
