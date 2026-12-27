// Debugs small programs for real. Linux only; needs gdb, gcc and netcoredbg (./build installs the last one).
//   dotnet run --project tests/DebugCheck
using System.Diagnostics;
using System.Text;
using Ilforge.Debug;

if (!OperatingSystem.IsLinux()) { Console.WriteLine("These checks need Linux. Skipped."); return 0; }

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
    root = Path.GetDirectoryName(root) ?? throw new Exception("Run this from inside the repo.");
var config = AppContext.BaseDirectory.Contains("/Release/") ? "Release" : "Debug";
var crackMe = Path.Combine(root, "samples/CrackMe/bin", config, "net10.0/CrackMe.dll");
var withLibrary = Path.Combine(root, "samples/WithLibrary/App/bin", config, "net10.0/App.dll");
var work = Directory.CreateTempSubdirectory("debugcheck-").FullName;
Environment.SetEnvironmentVariable("XDG_CACHE_HOME", work); // don't use or fill the real cache
Environment.SetEnvironmentVariable("XDG_STATE_HOME", work);

int failed = 0;
try
{
    Task("mi parser", () =>
    {
        var r = MiRecord.TryParse("""12^done,a="x\"\303\251\n",list=[{n="1"},{n="2"}],empty=[],t={k="v"}""")!;
        Assert(r is { Token: 12, Kind: '^', Class: "done" } && r.Values.Get("a") == "x\"é\n", "text should be unescaped");
        Assert(r.Values["list"].Items.Count == 2 && r.Values["list"].Items[1].Value.Get("n") == "2" && r.Values["t"].Get("k") == "v", "lists and groups");
        Assert(MiRecord.TryParse("hello *stopped") is null && MiRecord.TryParse("^done,a=\"x") is null, "other text is not a record");
    });
    Task("pattern", () =>
    {
        Assert(Pattern.Create(20, 8) == "aaaaaaaabaaaaaaacaaa" && Pattern.Create(12, 4) == "aaaabaaacaaa", "the usual order");
        var p = Pattern.Create(5000, 4);
        Assert(Enumerable.Range(0, 4997).Select(i => p.Substring(i, 4)).Distinct().Count() == 4997, "every piece appears once");
        Assert(Pattern.Offset("0x6161616c", 4, true) == 44 && Pattern.Offset("zzzz9", 4, true) == -1, "offsets");
    });
    Task("checksec", () =>
    {
        var weak = new Elf(Gcc("weak", "-O0 -fno-stack-protector -no-pie -z execstack -z norelro"));
        Assert(weak is { Pie: false, Nx: false, Canary: false, Relro: "none", Stripped: false, Bits: 64 }, "unprotected build");
        var strong = new Elf(Gcc("strong", "-O2 -fstack-protector-all -D_FORTIFY_SOURCE=2 -pie -fPIE -s -Wl,-z,relro,-z,now"));
        Assert(strong is { Pie: true, Nx: true, Canary: true, Relro: "full", Stripped: true, Fortified: > 0 }, "protected build");
        Assert(new Elf(Gcc("static", "-static -no-pie")) is { Static: true, Pie: false }, "static build");
    });
    Task("native run", () =>
    {
        using var s = new NativeSession(Gcc("plain", "-g -O0")) { Arguments = "'open sesame'" };
        s.Console("break check");
        var stop = s.Run();
        Assert(stop.Reason == "breakpoint-hit" && s.CurrentFrame() is { Function: "check", Line: 9 }, "should stop in check");
        Assert(s.Evaluate("counter") == "0", "counter before");
        s.Take(Step.Over);
        Assert(s.Frames(5).Select(f => f.Function).First() is "check" or "main", "trace");
        ulong text = s.Address("secret");
        Assert(Encoding.ASCII.GetString(s.Read(text, 11)) == "open sesame" && s.Search("open sesame"u8.ToArray()).Contains(text), "reading and searching memory");
        Assert(s.Canary() is { } c && c != 0 && (c & 0xff) == 0, "canary");
        ulong counter = s.Address("&counter");
        s.Write(counter, [42, 0, 0, 0]);
        Assert(s.Evaluate("counter") == "42", "writing memory");
        stop = s.Continue();
        Assert(stop.Exited && stop.Details.Get("exit-code") == "03", "exit code");
    });
    Task("native stripped", () =>
    {
        foreach (var options in new[] { "-O1 -s", "-O1 -s -no-pie" })
        {
            using var s = new NativeSession(Gcc("stripped", options)) { Arguments = "x" };
            s.Start();
            var registers = s.Registers().ToDictionary(r => r.Name, r => r.Value);
            if (s.Elf!.Machine == "x86-64") Assert(registers["rdi"] == 2 && registers["rip"] >= s.LoadAddress(), "should be at main, with argc 2");
            Assert(s.Disassemble(s.Address("$pc"), 5).Count == 5, "disassembly without symbols");
            var before = registers["rip"];
            s.Take(Step.Over);
            Assert(s.Address("$pc") != before, "n should step an instruction without source");
        }
    });
    Task("native crash", () =>
    {
        File.WriteAllText(Path.Combine(work, "input"), Pattern.Create(200, 8));
        using var s = new NativeSession(Gcc("weak", "-O0 -fno-stack-protector -no-pie")) { Arguments = $"crash < {work}/input" };
        var stop = s.Run();
        Assert(stop.Details.Get("signal-name") == "SIGSEGV", "should crash");
        if (s.Elf!.Machine == "x86-64") Assert(Pattern.Offset($"0x{s.ReadPointer(s.Address("$rsp")):x}", 8, true) is 72 or 88, "offset of the return address");
    });
    Task("native pause", () =>
    {
        using var s = new NativeSession(Gcc("plain", "-g -O0")) { Arguments = "loop" };
        _ = System.Threading.Tasks.Task.Delay(700).ContinueWith(_ => s.Interrupt());
        Assert(s.Run().Details.Get("signal-name") == "SIGINT" && s.Alive, "should pause");
        Assert(int.Parse(s.Evaluate("counter")) > 1, "should have been running");
        s.Kill();
        Assert(!s.Alive, "should be gone");
    });
    Task(".net run", () =>
    {
        var before = File.ReadAllBytes(crackMe);
        using var s = new DotNetSession(crackMe) { Arguments = "abcdefg" };
        s.Break("Validate", null);
        Assert(s.Run(false).Reason == "breakpoint-hit", "should stop in Validate");
        var f = s.Frames(5)[0];
        Assert(s.Copy.Source(f.File)![f.Line - 1].Contains("key.Length != Secret.Length"), "at the first line of the decompiled code");
        Assert(s.Locals().Any(v => v is { Name: "key", Value: "\"abcdefg\"" }), "variables");
        Assert(s.Evaluate("key.Length + 1").Value.Value == "8" && s.Evaluate("key[1] ^ 0x42").Value.Value == "32" && s.Evaluate("Secret").Children.Count == 7, "expressions");
        Assert(s.Copy.IL(f.Token, f.ILOffset, 0, 3).Lines.Count == 4, "IL");
        var lines = new List<string>();
        for (int i = 0; i < 4; i++) { s.Take(Step.Over); var at = s.Frames(1)[0]; lines.Add(s.Copy.Source(at.File)![at.Line - 1].Trim()); }
        Assert(lines[0].StartsWith("for") && lines[1].StartsWith("for") && lines[2].StartsWith("if ((key[i]") && lines[3] == "return false;", "steps should follow what really runs: " + string.Join(" | ", lines));
        var stop = s.Continue();
        Assert(stop.Exited && stop.Details.Get("exit-code") == "1", "exit code");
        Assert(before.SequenceEqual(File.ReadAllBytes(crackMe)), "the original must not change");
    });
    Task(".net condition", () =>
    {
        using var s = new DotNetSession(crackMe) { Arguments = "ilforgX" };
        s.Break("KeyChecker.cs:" + (Array.FindIndex(s.Copy.Source(s.Copy.Files.Single(f => f.EndsWith("KeyChecker.cs")))!, l => l.Contains("(key[i]")) + 1), "i == 3");
        s.Run(false);
        Assert(s.Evaluate("i").Value.Value == "3", "should stop only when i is 3");
        s.Assign("i", "6");
        Assert(s.Evaluate("i").Value.Value == "6", "changing a variable");
        Assert(s.Delete(1) && !s.Delete(1) && s.Continue().Exited, "without the breakpoint it should finish");
    });
    Task(".net library", () =>
    {
        using var s = new DotNetSession(withLibrary);
        Assert(s.Copies.Select(c => c.Name).SequenceEqual(["App", "Lib"]), "the program's own library should be decompiled too");
        Assert(s.Break("Lib!Triple", null)[0].Module == "Lib", "a breakpoint in the library");
        s.Run(false);
        var f = s.Frames(5);
        Assert(f[0].Module == "Lib" && f[1].Module == "App" && s.CopyOf(f[0])!.Source(f[0].File)![f[0].Line - 1].Contains("x * 3"), "should stop in the library's code");
        s.Take(Step.Out);
        Assert(s.Frames(1)[0].Module == "App", "and come back");
    });
    Task(".net exceptions", () =>
    {
        using var s = new DotNetSession(withLibrary);
        s.Catch("System.FormatException");
        var stop = s.Run(false);
        Assert(stop.Reason == "exception-received" && stop.Details.Get("exception-name") == "System.FormatException", "should stop at a handled exception");
        Assert(s.Continue().Exited, "and only there");
    });
    Task(".net threads", () =>
    {
        using var s = new DotNetSession(withLibrary);
        s.Break("Meet", null);
        s.Run(false);
        var threads = s.Threads();
        Assert(threads.Count(t => t.Current) == 1, "one thread is the current one");
        bool found = false;
        foreach (var t in threads.Where(t => !t.Current))
        {
            s.SelectThread(t.Id);
            if (s.Frames(20).FirstOrDefault(f => f.Function.Contains("Work")) is not { } f) continue;
            found |= s.Locals(f.Level).FirstOrDefault(v => v.Value == "77") is { } inside && s.Evaluate(inside.Name, f.Level).Value.Value == "77";
        }
        Assert(found, "the other thread's variables should be readable");
        Assert(s.Continue().Exited, "should finish");
    });
    Task("save and restore", () =>
    {
        Coriander("-e", "b Validate if key.Length > 3", "-e", "display key", "-e", "catch System.FormatException", "-e", "save", crackMe);
        var text = Coriander("-e", "restore", "-e", "run", crackMe, "abcdefg");
        foreach (var part in new[] { "There are saved breakpoints", "if key.Length > 3", "── display", "Breakpoint" }) Assert(text.Contains(part), $".NET should show {part}");
        var plain = Gcc("plain", "-g -O0");
        Coriander("-e", "b check if counter == 0", "-e", "display counter", "-e", "save", plain);
        text = Coriander("-e", "restore", "-e", "run", plain);
        foreach (var part in new[] { "── display", "counter = 0", "Breakpoint 1\n" }) Assert(text.Contains(part), $"native should show {part}");
    });
    Task("terminal", () =>
    {
        var text = Coriander("-e", "b check", "-e", "run", "-e", "p counter", "-e", "nonsense", "-e", "c", Gcc("plain", "-g -O0"), "open sesame");
        foreach (var part in new[] { "── registers", "▶", "<check+", "Breakpoint 1", "Undefined command", "yes", "exit code 3" }) Assert(text.Contains(part), $"native view should show {part}");
        text = Coriander("-e", "b IsLicensed", "-e", "run", "-e", "c", crackMe);
        foreach (var part in new[] { "return false;", "ldc.i4.0", "── variables", "Nope.", "exit code 1" }) Assert(text.Contains(part), $".NET view should show {part}");
    });
}
finally { Directory.Delete(work, true); }

Console.WriteLine(failed == 0 ? "Everything passes." : $"{failed} failed.");
return failed == 0 ? 0 : 1;

string Gcc(string name, string options)
{
    var output = Path.Combine(work, name + (uint)options.GetHashCode());
    if (!File.Exists(output)) Run("gcc", [.. options.Split(' '), "-w", Path.Combine(AppContext.BaseDirectory, "target.c"), "-o", output]);
    return output;
}

string Coriander(params string[] arguments) => Run("dotnet", [Path.Combine(AppContext.BaseDirectory, "coriander.dll"), "--batch", .. arguments]);

static string Run(string file, string[] arguments)
{
    using var p = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    var errors = p.StandardError.ReadToEndAsync();
    var text = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return p.ExitCode == 0 ? text : throw new Exception($"{file} failed: {errors.Result}");
}

void Task(string name, Action check)
{
    try { check(); Console.WriteLine($"[pass] {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"[FAIL] {name}: {e.Message}"); }
}

static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
