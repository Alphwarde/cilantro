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

void Task(string name, Action body)
{
    try { body(); Console.WriteLine($"[pass] {name}"); }
    catch (NotImplementedException) { failed++; Console.WriteLine($"[todo] {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"[FAIL] {name}: {e.Message}"); }
}

static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
