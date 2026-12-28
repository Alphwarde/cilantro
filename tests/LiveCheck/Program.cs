// Debugs running .NET programs through Cilantro's own debugger.
//   dotnet run --project tests/LiveCheck
// For Mono, CILANTRO_MONO names builds of samples/Ticker that run on it, separated by ':'.
using System.Diagnostics;
using Ilforge.Debug;
using Ilforge.Live;

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
    root = Path.GetDirectoryName(root) ?? throw new Exception("Run this from inside the repo.");
var config = AppContext.BaseDirectory.Replace('\\', '/').Contains("/Release/") ? "Release" : "Debug";
string Sample(string folder, string name) => Path.GetFullPath(Path.Combine(root, "samples", folder, "bin", config, "net10.0", name + ".dll"));
var (crackMe, ticker, withLibrary) = (Sample("CrackMe", "CrackMe"), Sample("Ticker", "Ticker"), Sample("WithLibrary/App", "App"));
var work = Directory.CreateTempSubdirectory("livecheck-").FullName;
Environment.SetEnvironmentVariable("XDG_CACHE_HOME", work); // don't use or fill the real cache

int failed = 0;
var only = args.FirstOrDefault() ?? "";
try
{
    Task("attach", () =>
    {
        using var program = Running(ticker);
        using (var s = ClrSession.Attach(program.Id, p => p == ticker, Console.WriteLine))
        {
            var copy = DebugCopy.For(ticker);
            var tick = Method(copy, "Tick");
            Assert(s.Break(ticker, tick, Line(copy, tick, "Twice("), Line(copy, tick, "Twice(") + 1, null) is not null, "the breakpoint should fit");
            var stop = s.Run(false);
            Assert(stop.Reason == "breakpoint-hit" && s.NumberOf(stop.Details.Get("bkptno")) == 1, $"stopped for {stop.Reason}");
            Values(s);
            Steps(s, copy, ticker);
            foreach (var n in new[] { 1, 2, 3 }) s.Delete(n);
        }
        program.StandardInput.Close(); // it has to be alive and well
        Assert(program.WaitForExit(5000) && program.ExitCode == 3, "it should go on after debugging");
    });
    Task("attach and pause", () =>
    {
        using var program = Running(ticker);
        using (var s = ClrSession.Attach(program.Id, p => p == ticker, Console.WriteLine))
        {
            Assert(s.Run(true).Reason == "signal-received", "should pause");
            Assert(s.Threads().Count(t => t.Current) == 1 && s.Loaded().Contains(ticker), "threads and files");
            _ = System.Threading.Tasks.Task.Delay(400).ContinueWith(_ => s.Interrupt());
            Assert(s.Continue().Reason == "signal-received", "and again");
            s.Catch("System.FormatException");
            var stop = s.Continue();
            Assert(stop.Details.Get("exception-name") == "System.FormatException" && stop.Details.Get("exception").StartsWith("round "), $"stopped for {stop.Reason} {stop.Details.Get("exception-name")}");
            var own = s.Frames(50).First(f => f.Line > 0);
            Assert(own.Function == "Ticker.Program.Fail(int)", $"thrown in {own.Function}");
            Assert(s.Evaluate("$exception._message").Value.Value.StartsWith("\"round "), "the exception can be looked into");
        }
        Thread.Sleep(300);
        Assert(!program.HasExited, "letting go must not end it");
        program.Kill();
    });
    Task("set the next statement, then go on", () =>
    {
        using var program = Running(ticker);
        var errors = program.StandardError.ReadToEndAsync();
        using (var s = ClrSession.Attach(program.Id, p => p == ticker, Console.WriteLine))
        {
            var copy = DebugCopy.For(ticker);
            var tick = Method(copy, "Tick");
            int at = Line(copy, tick, "Twice("), number = s.Break(ticker, tick, at, at + 1, null)!.Value;
            s.Run(false);
            s.Take(Step.Over);
            s.SetNext(ticker, tick, at, at + 1);
            s.Delete(number);
            _ = System.Threading.Tasks.Task.Delay(500).ContinueWith(_ => s.Interrupt());
            var stop = s.Continue();
            if (stop.Exited) { program.WaitForExit(); throw new Exception($"it ended with {program.ExitCode}: {errors.Result}"); }
        }
        Thread.Sleep(300);
        Assert(!program.HasExited, "it should run on");
        program.Kill();
    });
    Task("attach to nothing", () =>
    {
        using var s = ClrSession.Attach(4, _ => true);
        try { s.Run(false); Assert(false, "should be refused"); } catch (DebuggerException) { }
    });
    {
        Task("start", () =>
        {
            var before = File.ReadAllBytes(crackMe);
            using var s = Launch(crackMe, "ilforgX", out var output);
            var copy = DebugCopy.For(crackMe);
            Assert(s.Run(true).Reason == "entry-point-hit", "should stop at the start");
            Assert(s.Frames(5)[0] is { Function: "CrackMe.Program.Main(string[])", Path: { } path } && path == crackMe, "in Main: " + s.Frames(5)[0]);
            Assert(s.Evaluate("args").Value.Value == "{string[1]}", "arguments");
            var validate = Method(copy, "Validate");
            int number = s.Break(crackMe, validate, Line(copy, validate, "key[i]"), Line(copy, validate, "key[i]") + 1, "i == 3")!.Value;
            Assert(s.Continue().Reason == "breakpoint-hit" && s.Evaluate("i").Value.Value == "3" && s.Evaluate("key.Length + 1").Value.Value == "8" && s.Evaluate("key[1] ^ 0x42").Value.Value == "46" && s.Evaluate("Secret").Children.Count == 7, "expressions");
            var i = s.Inspect("i");
            s.Change(i, "5");
            Assert(s.Evaluate("i").Value.Value == "5", "changing a variable");
            try { s.Change(s.Inspect("i"), "what"); Assert(false, "nonsense should be refused"); } catch (DebuggerException) { }
            Assert(s.Delete(number) && !s.Delete(number), "deleting");
            var stop = s.Continue();
            Assert(stop.Exited && stop.Details.Get("exit-code") == "1", $"exit code {stop.Details.Get("exit-code")}");
            s.Dispose();
            Assert(output().Contains("Nope."), "its output: " + output());
            Assert(before.SequenceEqual(File.ReadAllBytes(crackMe)), "the original must not change");
        });
        Task("start and look around", () =>
        {
            using var s = Launch(ticker, "", out _);
            var copy = DebugCopy.For(ticker);
            var tick = Method(copy, "Tick");
            s.Break(ticker, tick, Line(copy, tick, "Twice("), Line(copy, tick, "Twice(") + 1, null);
            Assert(s.Run(false).Reason == "breakpoint-hit", "should stop");
            Values(s);
            Steps(s, copy, ticker);
        });
        Task("library, async and threads", () =>
        {
            using var s = Launch(withLibrary, "", out _);
            s.Catch("System.FormatException");
            Assert(s.Run(true).Reason == "entry-point-hit", "an async Main");
            var seen = new List<string>();
            for (int i = 0; i < 6 && !seen.Contains("Lib"); i++) { s.Take(Step.Into); seen.Add(s.Frames(1)[0].Module); }
            Assert(seen.Contains("Lib"), "into the library: " + string.Join(" ", seen));
            s.Take(Step.Out);
            Assert(s.Frames(1)[0].Module == "App", "and back");
            var stop = s.Continue();
            Assert(stop.Reason == "exception-received", $"stopped for {stop.Reason}");
            var copy = DebugCopy.For(withLibrary);
            var meet = Method(copy, "Meet");
            s.Break(withLibrary, meet, 0, 1, null);
            Assert(s.Continue().Reason == "breakpoint-hit", "in Meet");
            bool found = false;
            foreach (var t in s.Threads().Where(t => !t.Current).ToList())
            {
                s.SelectThread(t.Id);
                found |= s.Frames(20).Any(f => f.Function.Contains("Work") && s.Locals(f.Level).Any(v => v.Value == "77"));
            }
            Assert(found, "the other thread's variables should be readable");
            Assert(s.Continue().Exited, "should finish");
        });
        Task("nothing next to the program changes", () =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(work, "a folder & more")).FullName;
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(crackMe)!)) File.Copy(f, Path.Combine(folder, Path.GetFileName(f)));
            var (inside, locked) = (Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "data", "deep")).FullName, "keep.txt"), Path.Combine(folder, "locked.txt"));
            File.WriteAllText(inside, "kept");
            File.WriteAllText(locked, "locked");
            File.SetAttributes(locked, FileAttributes.ReadOnly);
            Dictionary<string, (string, FileAttributes)> All() => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))), File.GetAttributes(f)));
            var (before, runs) = (All(), Runs());
            using (var s = Launch(Path.Combine(folder, "CrackMe.dll"), "ilforge", out _))
            {
                Assert(s.Run(true).Reason == "entry-point-hit", "should start");
                var run = Runs().Except(runs).Single();
                Assert(File.ReadAllText(Path.Combine(run, "data", "deep", "keep.txt")) == "kept" && File.ReadAllText(Path.Combine(run, "locked.txt")) == "locked", "the program should find its files");
                Assert(s.Continue().Exited, "should finish");
            }
            Assert(before.OrderBy(p => p.Key).SequenceEqual(All().OrderBy(p => p.Key)), "the files should be as they were");
            Assert(!Runs().Except(runs).Any(), "nothing should be left behind");
            File.SetAttributes(locked, FileAttributes.Normal);

            HashSet<string> Runs() => [.. Directory.GetDirectories(Path.GetTempPath(), "coriander-*").Where(d => !Path.GetFileName(d).StartsWith("coriander-io-"))];
        });
        if (OperatingSystem.IsWindows()) Task("output that is not UTF-8", () =>
        {
            var text = new System.Text.StringBuilder();
            var pipes = new TargetPipes(t => { lock (text) text.Append(t); });
            var old = Ilforge.Debug.Windows.ConsoleEncoding();
            var (letter, both) = (old.GetString([0x82]), System.Text.Encoding.UTF8.GetBytes("سلام ok "));
            using (var end = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(pipes.Handles.Out.DangerousGetHandle(), false), FileAccess.Write, 0))
                foreach (var b in both.Append((byte)0x82).Append((byte)'!')) { end.WriteByte(b); }
            pipes.Dispose();
            Assert(text.ToString() == $"سلام ok {letter}!", text.ToString());
        });
        Task("a program that can't start", () =>
        {
            using var s = Launch(crackMe, "", out _, "/nowhere");
            try { Assert(s.Run(false).Exited, "should end at once"); }
            catch (DebuggerException e) when (OperatingSystem.IsWindows()) { Assert(e.Message.StartsWith("dotnet.exe could not be started"), e.Message); }
        });
    }
    foreach (var build in (Environment.GetEnvironmentVariable("CILANTRO_MONO") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)) Mono(build);
}
finally { Directory.Delete(work, true); }
Console.WriteLine(failed == 0 ? "\nEverything passes." : $"\n{failed} failed.");
return failed;

void Mono(string build)
{
    var dll = build + ".dll";
    var name = "mono " + Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(build)));
    Process Started(int port, bool wait)
    {
        var start = new ProcessStartInfo(build) { RedirectStandardInput = true, RedirectStandardOutput = true };
        start.Environment["MONO_ENV_OPTIONS"] = $"--debugger-agent=transport=dt_socket,address=127.0.0.1:{port},server=y,suspend={(wait ? "y" : "n")}";
        var p = Process.Start(start)!;
        if (!wait) Assert(p.StandardOutput.ReadLine()!.StartsWith("ready"), "the program should run");
        Thread.Sleep(wait ? 700 : 100);
        _ = p.StandardOutput.ReadToEndAsync();
        return p;
    }
    Task(name + ": from the start", () =>
    {
        using var program = Started(56121, true);
        Assert(RunningProgram.List().Any(r => r.Id == program.Id && r.Port == 56121), "it should be listed");
        using (var s = MonoSession.Connect("127.0.0.1", 56121, p => p == dll, null, Console.WriteLine))
        {
            var copy = DebugCopy.For(dll);
            var tick = Method(copy, "Tick");
            Assert(s.Break(dll, tick, Line(copy, tick, "Twice("), Line(copy, tick, "Twice(") + 1, null) is not null, "the breakpoint should fit");
            var stop = s.Run(false);
            Assert(stop.Reason == "breakpoint-hit" && s.NumberOf(stop.Details.Get("bkptno")) == 1 && s.Evaluate("round").Value.Value == "1", $"stopped for {stop.Reason}");
            Values(s);
            Steps(s, copy, dll);
            foreach (var n in new[] { 1, 2, 3 }) s.Delete(n);
        }
        program.StandardInput.Close();
        Assert(program.WaitForExit(5000) && program.ExitCode == 3, "it should go on after debugging");
    });
    Task(name + ": while it runs", () =>
    {
        using var program = Started(56122, false);
        for (int again = 0; again < 2; again++) // it can be connected to again
        {
            using var s = MonoSession.Connect("127.0.0.1", 56122, p => p == dll, null, Console.WriteLine);
            Assert(s.Run(true).Reason == "signal-received", "should pause");
            Assert(s.Threads().Count(t => t.Current) == 1 && s.Loaded().Contains(dll), "threads and files");
            _ = System.Threading.Tasks.Task.Delay(400).ContinueWith(_ => s.Interrupt());
            Assert(s.Continue().Reason == "signal-received", "and again");
            var copy = DebugCopy.For(dll);
            var twice = Method(copy, "Twice");
            int number = s.Break(dll, twice, Line(copy, twice, "return"), Line(copy, twice, "return") + 1, "n % 3 == 0")!.Value;
            Assert(s.Continue().Reason == "breakpoint-hit" && int.Parse(s.Evaluate("n").Value.Value) % 3 == 0, "a condition");
            s.Delete(number);
            s.Catch("System.FormatException");
            var stop = s.Continue();
            Assert(stop.Details.Get("exception-name") == "System.FormatException" && stop.Details.Get("exception").StartsWith("round "), $"stopped for {stop.Reason} {stop.Details.Get("exception-name")}");
            var own = s.Frames(50).First(f => f.Line > 0);
            Assert(own.Function == "Ticker.Program.Fail(int)", $"thrown in {own.Function}");
            Assert(s.Evaluate("$exception._message").Value.Value.StartsWith("\"round "), "the exception can be looked into");
        }
        Thread.Sleep(300);
        Assert(!program.HasExited, "letting go must not end it");
        program.Kill();
    });
    Task(name + ": it ends", () =>
    {
        using var program = Started(56123, false);
        using var s = MonoSession.Connect("127.0.0.1", 56123, p => p == dll, null, Console.WriteLine);
        _ = System.Threading.Tasks.Task.Delay(500).ContinueWith(_ => program.StandardInput.Close());
        var stop = s.Run(false);
        Assert(stop.Exited, $"stopped for {stop.Reason}");
    });
}

// Every kind of value, at the line of Ticker that calls Twice
void Values(LiveSession s)
{
    void Is(string expression, string expected)
    {
        string got;
        try { got = s.Evaluate(expression).Value.Value; } catch (DebuggerException e) { got = "error: " + e.Message; }
        Assert(got == expected, $"{expression} is {got}, not {expected}");
    }
    int round = int.Parse(s.Evaluate("round").Value.Value);
    var names = s.Locals().Select(v => v.Name).ToList();
    foreach (var name in new[] { "round", "dog", "list", "dictionary", "num3" }) Assert(names.Contains(name), $"{name} should be there: {string.Join(", ", names)}");
    Is("dog", "{Ticker.Dog}");
    Is("dog.Name", "\"Rex\"");
    Is("dog.Friend.Name", "\"Max\"");
    Is("dog.Friend.Friend", "null");
    Is("dog.Friend.Friend == null && dog.Legs == 4", "true");
    Is("dog.Legs", "4");
    Is("dog.Speak(round)", $"\"Rex{round}\"");
    Is("dog.ToString()", "\"Ticker.Dog\"");
    Is("Dog.Count + Ticker.Dog.Count", "2");
    Is("dog.Bad", "error: threw System.InvalidOperationException: no bones");
    Is("list", "{System.Collections.Generic.List<string>} Count = 3");
    Is("list[1]", "\"two\"");
    Is("list[1].ToUpper() + '!'", "\"TWO!\"");
    Is("list.Count", "3");
    Is("list.IndexOf(\"three\")", "2");
    Is("dictionary[\"b\"] * 10", "20");
    Is("num3", "12.50");
    Is("dateTime.Year", "2024");
    Is("Math.Max(round, 1000000)", "1000000");
    Is("Twice(21)", "42");
    Is("nothing.At.All", "error: There is no nothing.At.All here.");
    Is("round +", "error: Expected expression");
    foreach (var (type, value) in new[] { ("Ticker.Mood", "Busy"), ("Ticker.Access", "Read | Write"), ("int[,]", "{int[2, 3]}"), ("Ticker.Holder<string>", "{Ticker.Holder<string>}"), ("char", "120 'x'"), ("int", "42") })
        Assert(s.Locals().Any(v => v.Type == type && v.Value == value), $"a {type} with {value} should be there: {string.Join(", ", s.Locals())}");
    var whole = s.Inspect("list");
    Assert(whole.Parts == 3 && s.Inside(whole.Id, 1, 5).Select(p => p.Value).SequenceEqual(["\"two\"", "\"three\""]), "items of a list");
    Assert(s.Evaluate("dictionary").Children.Select(c => $"{c.Name}={c.Value}").SequenceEqual(["[\"a\"]=1", "[\"b\"]=2"]), "items of a dictionary");
    var parts = s.Evaluate("dog").Children;
    Assert(parts.Any(p => p.Name == "Legs" && p.Value == "4") && parts.Any(p => p.Name == "Bad" && p.Value.StartsWith("<threw")) && parts.Count(p => p.Name == "Name") == 1, "fields and properties: " + string.Join(", ", parts));
    // Changing things
    var name0 = s.Inside(s.Inspect("dog").Id, 0, 20).First(p => p.Name == "Name");
    s.Change(name0, "\"Bello\" + round");
    Is("dog.Name", $"\"Bello{round}\"");
    s.Change(s.Inspect("dog.Friend"), "dog");
    Is("dog.Friend.Friend.Name", $"\"Bello{round}\"");
    s.Change(s.Inspect("dog.Friend"), "null");
    Is("dog.Friend", "null");
    s.Change(s.Inspect("num3"), "99.5m");
    Is("num3", "99.5");
    s.Change(s.Inspect("list[0]"), "list[2]");
    Is("list[0]", "\"three\"");
    foreach (var bad in new[] { "5", "list" }) try { s.Change(s.Inspect("dog"), bad); Assert(false, $"{bad} is no dog"); } catch (DebuggerException) { }
}

// From the line of Ticker that calls Twice
void Steps(LiveSession s, DebugCopy copy, string ticker)
{
    string At() { var f = s.Frames(1)[0]; return f.Line == 0 ? f.Function : copy.Source(f.File)![f.Line - 1].Trim(); }
    int round = int.Parse(s.Evaluate("round").Value.Value);
    Assert(At().Contains("Twice("), $"at {At()}");
    s.Take(Step.Into);
    Assert(s.Frames(2)[0].Function == "Ticker.Program.Twice(int)" && s.Frames(2)[1].Function == "Ticker.Program.Tick(int)", $"into Twice: {s.Frames(1)[0]}");
    Assert(At().StartsWith("return") || At().StartsWith("int"), $"at {At()}");
    s.Take(Step.Out);
    Assert(s.Frames(1)[0].Function == "Ticker.Program.Tick(int)", "out again");
    // The same line once more
    var tick = Method(copy, "Tick");
    s.SetNext(ticker, tick, Line(copy, tick, "Twice("), Line(copy, tick, "Twice(") + 1);
    Assert(At().Contains("Twice("), $"set back to {At()}");
    s.Take(Step.Over);
    Assert(s.Frames(1)[0].Function == "Ticker.Program.Tick(int)" && !At().Contains("Twice("), $"over it: {At()}");
    try { s.SetNext(ticker, Method(copy, "Twice"), 0, 1); Assert(false, "another method can't be next"); } catch (DebuggerException) { }
    // Over an await
    var wait = copy.Metadata.GetTypes().Single(t => t.Name.Contains("<Wait>")).FindMethod("MoveNext").MDToken.Raw;
    int number = s.Break(ticker, wait, Line(copy, wait, "Delay"), Line(copy, wait, "Delay") + 1, null)!.Value;
    Assert(s.Continue() is { Reason: "breakpoint-hit" } stop && stop.Details.Get("bkptno") == number.ToString(), "in Wait");
    Assert(s.Frames(1)[0].Function == "Ticker.Program.Wait()", $"named {s.Frames(1)[0].Function}");
    int first = int.Parse(s.Evaluate("round").Value.Value);
    s.Take(Step.Over);
    Assert(s.Frames(1)[0].Function == "Ticker.Program.Wait()" && !At().Contains("Delay") && s.Evaluate("round").Value.Value == first.ToString(), $"over the await: {At()}");
    Assert(first >= round, "later");
}

ClrSession Launch(string dll, string arguments, out Func<string> output, string? folder = null)
{
    var text = new System.Text.StringBuilder();
    var pipes = new TargetPipes(t => { lock (text) text.Append(t); });
    output = () => { pipes.Dispose(); lock (text) return text.ToString(); };
    return ClrSession.Launch(new ProgramFiles(dll), arguments, pipes, folder ?? Path.GetDirectoryName(dll), Console.WriteLine);
}

Process Running(string dll)
{
    var p = Process.Start(new ProcessStartInfo("dotnet", [dll]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
    Assert(p.StandardOutput.ReadLine()!.StartsWith("ready"), "the program should run");
    _ = p.StandardOutput.ReadToEndAsync();
    return p;
}

static uint Method(DebugCopy copy, string name) => copy.Methods.Single(m => m.Name == name).Token;

// Where a line starts in a method's IL, by its text
static int Line(DebugCopy copy, uint method, string text) =>
    copy.Ranges(method).First(r => r.Line > 0 && copy.Source(r.File)![r.Line - 1].Contains(text)).Start;

void Assert(bool ok, string what) { if (!ok) throw new Exception(what); }

void Task(string name, Action check)
{
    if (!name.Contains(only)) return;
    var clock = Stopwatch.StartNew();
    try
    {
        var work = System.Threading.Tasks.Task.Run(check);
        if (!work.Wait(60000)) throw new Exception("took too long");
        Console.WriteLine($"[pass] {name} ({clock.Elapsed.TotalSeconds:0.0} s)");
    }
    catch (Exception e) { failed++; var x = e is AggregateException { InnerException: { } i } ? i : e; Console.WriteLine($"[FAIL] {name}: {(x.GetType() == typeof(Exception) ? x.Message + x.StackTrace!.Split('\n').FirstOrDefault(l => l.Contains("Program.cs") && !l.Contains("Assert")) : x)}"); }
}
