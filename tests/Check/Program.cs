// Progress checker. Runs your engine against samples/CrackMe and reports each task.
//   dotnet run --project tests/Check
using System.Diagnostics;
using Ilforge.Core;
using Ilforge.Engine;

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
    root = Path.GetDirectoryName(root) ?? throw new Exception("Run this from inside the repo.");
var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
var sample = Path.Combine(root, "samples", "CrackMe", "bin", config, "net10.0", "CrackMe.dll");

var withLibrary = Path.Combine(root, "samples", "WithLibrary", "App", "bin", config, "net10.0", "App.dll");

int failed = 0;
Task("1 load", () =>
{
    var m = Open();
    Assert(m.Info.Name.StartsWith("CrackMe"), "Info.Name should be CrackMe or CrackMe.dll");
    Assert(m.Info.EntryPoint == Method(m, "Main"), "Info.EntryPoint should be the token of Main");
    Assert(m.GetTypes().Any(t => t is { Name: "KeyChecker", Namespace: "CrackMe", Kind: "class" }), "class CrackMe.KeyChecker is missing");
    Assert(m.GetTypes().SelectMany(t => t.Members).Any(x => x is { Name: "Secret", Kind: "field" }), "field Secret is missing");
});
Task("1 save", () => Assert(Run(Open()) == "Nope.", "a saved, unpatched copy should still print Nope."));
Task("2 IL", () =>
{
    var m = Open();
    var il = m.GetIL(Method(m, "IsLicensed"));
    Assert(il.Select(l => l.OpCode).SequenceEqual(["ldc.i4.0", "ret"]), "IsLicensed should be ldc.i4.0, ret");
    var main = m.GetIL(Method(m, "Main"));
    Assert(main.Any(l => l.Operand == "\"Nope.\""), "ldstr operands should be shown in quotes");
    Assert(main.Any(l => l.OperandToken == Method(m, "Validate")), "the call to Validate should set OperandToken");
    Assert(main.Any(l => l.Operand.StartsWith("IL_")), "branch operands should look like IL_001A");
});
Task("3 strings", () =>
{
    var m = Open();
    var hits = m.FindStrings("nope");
    Assert(hits.Count == 1 && hits[0].MethodToken == Method(m, "Main"), "\"nope\" should match once, in Main");
});
Task("3 xrefs", () =>
{
    var m = Open();
    var refs = m.FindReferences(Method(m, "Validate"));
    Assert(refs.Count == 1 && refs[0].MethodToken == Method(m, "Main"), "Validate should be used once, in Main");
});
Task("5 source positions", () =>
{
    var m = Open();
    uint validate = Method(m, "Validate");
    var code = m.GetSource(validate);
    Assert(code.Text == m.Decompile(validate), "the text should be the same as without positions");
    var lines = code.Text.Split('\n');
    string LineAt(int offset) => lines[code.Points.Where(p => p.Method == validate && p.Start <= offset).MaxBy(p => p.Start)!.Line - 1];
    Assert(LineAt(0).Contains("Secret.Length"), "the method starts at its first statement");
    var il = m.GetIL(validate);
    Assert(LineAt((int)il.First(l => l.OpCode == "xor").Offset).Contains("0x42") || LineAt((int)il.First(l => l.OpCode == "xor").Offset).Contains("66"), "the xor belongs to the line that has it");
    var inside = code.Points.Single(p => p.Method == validate && lines[p.Line - 1].Contains("Secret[i]"));
    Assert(il.Single(l => l.Offset == inside.Start).OpCode.StartsWith("ldarg"), "a line in a loop starts after the jump to its condition");
    m = new Ilforge.Engine.Engine().Open(withLibrary);
    uint later = Method(m, "Later");
    var points = m.GetSource(later).Points;
    Assert(points.Select(p => p.Method).Distinct().Count() == 2 && points.All(p => m.GetOwner(p.Method) == later), "an async method's code and its lambda belong to it");
    var all = m.GetTypes().SelectMany(Everything).Where(x => x.Kind == "method").ToList();
    Assert(all.Any(x => x.Name.StartsWith('<')) && all.All(x => all.Single(y => y.Token == m.GetOwner(x.Token)).Name[0] != '<'), "nothing generated should be left without an owner");
    IEnumerable<MemberNode> Everything(TypeNode t) => t.Members.Concat(t.Nested.SelectMany(Everything));
});
Task("4 patch", () =>
{
    var m = Open();
    m.PatchInstruction(Method(m, "IsLicensed"), 0, "ldc.i4.1", "");
    Assert(Run(m) == "Licensed!", "ldc.i4.0 -> ldc.i4.1 in IsLicensed should print Licensed!");
});
Task("4 patch string", () =>
{
    var m = Open();
    var main = Method(m, "Main");
    m.PatchInstruction(main, m.GetIL(main).Single(l => l.Operand == "\"Nope.\"").Index, "ldstr", "\"patched\"");
    Assert(Run(m) == "patched", "the replaced string should be printed");
});
Task("5 decompile", () =>
{
    var m = Open();
    var token = Method(m, "IsLicensed");
    Assert(m.Decompile(token).Contains("return false"), "IsLicensed should contain return false");
    m.PatchInstruction(token, 0, "ldc.i4.1", "");
    Assert(m.Decompile(token).Contains("return true"), "after a patch it should contain return true");
});
Task("6 compile", () =>
{
    var m = Open();
    var token = Method(m, "IsLicensed");
    var bad = m.ReplaceBody(token, "return 1 +;");
    Assert(!bad.Ok && bad.Errors.Count > 0, "a syntax error should come back in Errors");
    var good = m.ReplaceBody(token, "return 1 + 1 == 2;");
    Assert(good.Ok, "a valid body should compile: " + string.Join("; ", good.Errors));
    Assert(Run(m) == "Licensed!", "the new body should run");
});
Task("7 resources", () =>
{
    var m = new Engine().Open(withLibrary);
    var all = m.GetResources();
    ResourceContent Content(ResourceNode r) => m.GetResource(r.Id);
    Assert(Content(all.Single(r => r.Name == "App.note.txt")).Text!.StartsWith("A note"), "text should be readable");
    var logo = Content(all.Single(r => r.Name == "App.logo.png"));
    Assert(logo.Text is null && logo.Data.SequenceEqual(File.ReadAllBytes(Path.Combine(root, "samples/WithLibrary/App/logo.png"))), "the image should be the same file");
    var texts = all.Single(r => r.Name == "App.Texts.resources");
    Assert(Content(texts.Entries.Single(e => e.Name == "Greeting")).Text == "Hello from a resource", "entries of a .resources file");
    Assert(Content(texts.Entries.Single(e => e.Name == "Logo")).Data.SequenceEqual(logo.Data), "binary entries");
    Assert(Content(texts).Text!.Contains("Greeting  (String) = Hello"), "the .resources file should list its entries");
    Assert(m.Decompile(1).Contains("AssemblyCompany"), "the module should show the assembly attributes");
});
Task("8 bytes", () =>
{
    var m = Open();
    var file = m.GetBytes(Method(m, "IsLicensed"));
    Assert(file.Data.SequenceEqual(File.ReadAllBytes(sample)), "unpatched bytes should be the file itself");
    Assert(file.Data.AsSpan(file.Start, file.Length).SequenceEqual(new byte[] { 0x0A, 0x16, 0x2A }), "IsLicensed is a tiny header, ldc.i4.0, ret");
    var type = m.GetTypes().First(t => t.Name == "KeyChecker").Token;
    Assert(m.GetBytes(type) is { Length: > 0, Start: > 0 }, "a type should point at its metadata row");
    Assert(m.GetBytes(1).Length == 0, "the module has nothing to point at");
    m.PatchInstruction(Method(m, "IsLicensed"), 0, "ldc.i4.1", "");
    file = m.GetBytes(Method(m, "IsLicensed"));
    Assert(file.Data.AsSpan(file.Start, file.Length).SequenceEqual(new byte[] { 0x0A, 0x17, 0x2A }), "a patch should show in the bytes");
});
Task("9 export", () =>
{
    var folder = Directory.CreateTempSubdirectory("ilforge-export").FullName;
    try
    {
        var m = Open();
        m.PatchInstruction(Method(m, "IsLicensed"), 0, "ldc.i4.1", "");
        int seen = 0;
        Assert(m.ExportProject(folder, (_, _) => Interlocked.Increment(ref seen)) == 0 && seen > 0, "everything should be decompiled");
        Assert(DotNet("build", folder, "-o", Path.Combine(folder, "out")).Contains("0 Error(s)"), "the exported project should build");
        Assert(!File.ReadAllText(Path.Combine(folder, "CrackMe.csproj")).Contains("HintPath"), "the project should not point at this computer's copy of .NET");
        Assert(DotNet(Path.Combine(folder, "out", "CrackMe.dll")).Trim() == "Licensed!", "and run, with the patch");
        try { m.ExportProject(folder); Assert(false, "a folder with files in it should be refused"); }
        catch (IOException) { }
    }
    finally { Directory.Delete(folder, true); }
});
Console.WriteLine(failed == 0 ? "\nEverything passes." : $"\n{failed} left.");
return failed == 0 ? 0 : 1;

IModule Open() => new Engine().Open(sample);

uint Method(IModule m, string name) =>
    m.GetTypes().SelectMany(t => t.Members).Single(x => x.Kind == "method" && x.Name == name).Token;

// Saves the module next to a runtimeconfig in a temp folder, runs it, returns stdout.
string Run(IModule m)
{
    var dir = Directory.CreateTempSubdirectory("ilforge-check").FullName;
    try
    {
        var dll = Path.Combine(dir, "CrackMe.dll");
        using (var f = File.Create(dll)) m.Save(f);
        File.Copy(Path.ChangeExtension(sample, ".runtimeconfig.json"), Path.Combine(dir, "CrackMe.runtimeconfig.json"));
        using var p = Process.Start(new ProcessStartInfo("dotnet", [dll]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return text.Length > 0 ? text : err.Result.Trim();
    }
    finally { Directory.Delete(dir, true); }
}

string DotNet(params string[] arguments)
{
    using var p = Process.Start(new ProcessStartInfo("dotnet", arguments) { RedirectStandardOutput = true, Environment = { ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["MSBUILDDISABLENODEREUSE"] = "1" } })!;
    var text = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return text;
}

void Task(string name, Action body)
{
    try { body(); Console.WriteLine($"[pass] {name}"); }
    catch (NotImplementedException) { failed++; Console.WriteLine($"[todo] {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"[FAIL] {name}: {e.Message}"); }
}

static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
