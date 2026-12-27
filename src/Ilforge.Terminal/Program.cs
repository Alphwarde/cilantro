using Ilforge.Debug;
using Ilforge.Terminal;

const string usage = """
    coriander: a terminal debugger for native Linux programs and .NET

      coriander [options] program [arguments]
      coriander -p PID                 Attach to a running native program

      -e "command"    Run a debugger command first. Can be repeated
      -x file         Run the commands in a file first
      --batch         Leave after those commands
      --help          This text

    The program does not run until you type start or run. It then really runs on this
    machine, so open programs you don't trust in a virtual machine.
    """;

if (OperatingSystem.IsLinux()) TargetTerminal.Remember();
var commands = new List<string>();
bool batch = false;
int? attach = null;
int at = 0;
for (; at < args.Length && args[at].StartsWith('-'); at++)
{
    bool more = at + 1 < args.Length;
    switch (args[at])
    {
        case "-e" when more: commands.Add(args[++at]); break;
        case "-x" when more:
            if (!File.Exists(args[++at])) return Fail($"There is no file {args[at]}.");
            commands.AddRange(File.ReadLines(args[at]).Where(l => l.Trim() is { Length: > 0 } t && t[0] != '#'));
            break;
        case "-p" when more && int.TryParse(args[at + 1], out var pid): attach = pid; at++; break;
        case "--batch": batch = true; break;
        case "-h" or "--help": Console.WriteLine(usage); return 0;
        default: Console.WriteLine(usage); return 2;
    }
}
if (!OperatingSystem.IsLinux()) return Fail("coriander runs on Linux.");
if (attach is null && at >= args.Length) { Console.WriteLine(usage); return 2; }

DebugShell shell;
try
{
    if (attach is { } pid)
    {
        var native = new NativeSession(null);
        native.Attach(pid);
        shell = new NativeShell(native, "");
        commands.Insert(0, "context");
    }
    else
    {
        var path = Path.GetFullPath(args[at]);
        if (!File.Exists(path)) return Fail($"There is no file {args[at]}.");
        var arguments = string.Join(' ', args.Skip(at + 1).Select(Shell.Quote));
        if (DotNetSession.FindDll(path) is { } dll)
        {
            shell = new DotNetShell(new DotNetSession(dll, m => Console.WriteLine(Ui.Clean(m))), arguments);
            Console.WriteLine($"{Ui.Bold(Ui.Clean(Path.GetFileName(dll)))}  .NET. Type {Ui.Accent("start")}, or {Ui.Accent("help")}.");
        }
        else if (Elf.IsElf(path))
        {
            shell = new NativeShell(new NativeSession(path), arguments);
            Console.WriteLine($"{Ui.Bold(Ui.Clean(Path.GetFileName(path)))}  native. Type {Ui.Accent("start")}, or {Ui.Accent("help")}.");
        }
        else return Fail(Path.GetExtension(path) == ".dll" ? "This .dll is a library. Open the program that uses it (it has a .runtimeconfig.json next to it)."
            : "This is neither a Linux program nor a .NET program.");
    }
}
catch (Exception e) when (e is DebuggerException or IOException or UnauthorizedAccessException) { return Fail(e.Message); }

using (shell)
{
    // Ctrl+C pauses the program being debugged, not the debugger
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; shell.Interrupt(); };
    // Closing the window ends the target too, and cleans up
    void Leave(System.Runtime.InteropServices.PosixSignalContext c) { shell.Dispose(); Environment.Exit(1); }
    using var hangup = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, Leave);
    using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Leave);
    var words = shell.Commands.SelectMany(c => c.Names).Append("help").Append("quit").Order().ToList();
    var editor = new LineEditor(Path.Combine(DebugCopy.CacheFolder, "history"));
    shell.Remember(attach is null ? Path.GetFullPath(args[at]) : null);
    foreach (var c in commands)
    {
        Console.WriteLine($"{Ui.Accent("coriander")}> {Ui.Clean(c)}");
        if (!Execute(c)) return 0;
    }
    string previous = "";
    while (!batch && editor.Read("coriander", words) is { } line)
    {
        if (line.Trim() == "") line = previous;
        else previous = shell.Repeats(line) ? line : "";
        if (!Execute(line)) break;
    }
}
return 0;

bool Execute(string line)
{
    switch (line.Trim())
    {
        case "": return true;
        case "q" or "quit" or "exit": return false;
        case "help" or "h" or "?": shell.Help(); return true;
    }
    try { shell.Execute(line); }
    catch (Exception e) when (e is DebuggerException or IOException or UnauthorizedAccessException) { Ui.Error(e.Message); }
    return true;
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
