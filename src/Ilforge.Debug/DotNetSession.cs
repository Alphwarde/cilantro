using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ilforge.Debug;

public sealed record DotNetFrame(int Level, string Function, string File, int Line, uint Token, int ILOffset);
public sealed record Variable(string Name, string Type, string Value);
public sealed record DotNetBreakpoint(int Number, string File, int Line, string? Condition, string Label);

/// <summary>Debugs .NET programs through netcoredbg, showing decompiled C#.</summary>
public sealed partial class DotNetSession : IDisposable
{
    readonly string folder;    // of the original
    readonly string app;       // name without extension
    readonly bool selfContained;
    readonly string debugger;
    readonly List<DotNetBreakpoint> breakpoints = [];
    readonly Dictionary<int, string> ids = []; // our number -> netcoredbg's, for this run
    string? runFolder;
    MiClient? client;
    int lastBreakpoint;
    bool alive;

    public DebugCopy Copy { get; }
    public bool Alive => alive;
    public string Arguments { get; set; } = "";
    public IReadOnlyList<DotNetBreakpoint> Breakpoints => breakpoints;

    /// <summary>The .dll to debug if the path is a .NET program: the .dll itself, or a launcher next to it.</summary>
    public static string? FindDll(string path)
    {
        var dll = Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? path : path + ".dll";
        return File.Exists(dll) && File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")) ? dll : null;
    }

    public DotNetSession(string dll, Action? working = null)
    {
        folder = Path.GetDirectoryName(Path.GetFullPath(dll))!;
        app = Path.GetFileNameWithoutExtension(dll);
        debugger = FindDebugger() ?? throw new DebuggerException("netcoredbg is needed for .NET programs. Run ./build in the cilantro folder to install it.");
        using (var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, app + ".runtimeconfig.json")), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
            selfContained = config.RootElement.TryGetProperty("runtimeOptions", out var o) && o.TryGetProperty("includedFrameworks", out _);
        Copy = DebugCopy.For(dll, working);
    }

    static string? FindDebugger()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var places = new List<string?> { Environment.GetEnvironmentVariable("CORIANDER_NETCOREDBG"), Path.Combine(home, ".local/share/coriander/netcoredbg/netcoredbg") };
        places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Select(p => Path.Combine(p, "netcoredbg")));
        return places.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }

    // ---------- running ----------

    /// <param name="stayAtEntry">Stop on the first line instead of running to a breakpoint.</param>
    public Stop Run(bool stayAtEntry)
    {
        End();
        runFolder = MakeRunFolder();
        var target = selfContained ? Shell.Quote(Path.Combine(runFolder, app)) : "dotnet " + Shell.Quote(Path.Combine(runFolder, app + ".dll"));
        client = new(debugger, ["--interpreter=mi", "--", "/bin/sh", "-c", $"exec {target} {TargetTerminal.Redirections()} {Arguments}"]);
        foreach (var b in breakpoints) Insert(b);
        alive = true;
        var stop = Go("-exec-run");
        if (stop.Reason != "entry-point-hit") return stop;
        var frame = stop.Details["frame"];
        if (stayAtEntry || breakpoints.Any(b => b.File == frame.Get("fullname") && b.Line == frame.Int("line"))) return stop;
        return Continue();
    }

    /// <summary>
    /// The program's folder again, but with our copy of the main file. The rest are links, so the program finds
    /// everything it expects and nothing of the user's is written to.
    /// </summary>
    string MakeRunFolder()
    {
        var run = Directory.CreateTempSubdirectory("coriander-").FullName;
        string[] replaced = [app + ".dll", app + ".pdb", app];
        foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (replaced.Contains(item.Name) && item is not DirectoryInfo) continue;
            if (item is DirectoryInfo) Directory.CreateSymbolicLink(Path.Combine(run, item.Name), item.FullName);
            else File.CreateSymbolicLink(Path.Combine(run, item.Name), item.FullName);
        }
        File.Copy(Copy.Dll, Path.Combine(run, app + ".dll"));
        File.Copy(Copy.Pdb, Path.Combine(run, app + ".pdb"));
        var launcher = Path.Combine(folder, app);
        if (File.Exists(launcher)) File.Copy(launcher, Path.Combine(run, app));
        return run;
    }

    public Stop Continue() => Go("-exec-continue");

    public Stop Take(Step step) => Go(step switch
    {
        Step.Into => "-exec-step",
        Step.Over => "-exec-next",
        Step.Out => "-exec-finish",
        _ => throw new DebuggerException("Single instructions can't be stepped in .NET programs. Use s or n."),
    });

    Stop Go(string command)
    {
        var c = Client;
        c.ForgetStops();
        MiRecord? r;
        TargetTerminal.Lend();
        try { c.Send(command); r = c.WaitForStop(); }
        finally { TargetTerminal.TakeBack(); }
        if (r is null) throw Lost();
        var reason = r.Values.Get("reason");
        if (reason.StartsWith("exited")) alive = false;
        return new(reason, !alive, r.Values);
    }

    DebuggerException Lost() { alive = false; return new("netcoredbg closed unexpectedly."); }
    MiClient Client => alive && client is not null ? client : throw new DebuggerException("The program is not running. Use start or run.");

    public void Interrupt() { try { if (alive) client?.Send("-exec-interrupt", 5); } catch (DebuggerException) { } }

    public void End()
    {
        if (alive) try { client?.Send("-exec-abort", 5); } catch (DebuggerException) { }
        alive = false;
        client?.Dispose();
        client = null;
        ids.Clear();
        // Only our own links and copies: links are removed, never what they point to
        if (runFolder is not null && Directory.Exists(runFolder)) Directory.Delete(runFolder, true);
        runFolder = null;
    }

    // ---------- breakpoints ----------

    /// <summary>Where can be a method (Validate, KeyChecker.Validate, 0x06000003) or File.cs:12.</summary>
    public IReadOnlyList<DotNetBreakpoint> Break(string where, string? condition)
    {
        var places = new List<(string File, int Line, string Label)>();
        if (FileAndLine().Match(where) is { Success: true } m)
        {
            var wanted = m.Groups[1].Value.Replace('/', '\\');
            var files = Copy.Files.Where(f => f.Replace('/', '\\') is var n && (n == wanted || n.EndsWith('\\' + wanted, StringComparison.OrdinalIgnoreCase))).ToList();
            if (files.Count == 0) throw new DebuggerException($"No file called {m.Groups[1].Value}. The command files lists them.");
            if (files.Count > 1) throw new DebuggerException("Several files match: " + string.Join(", ", files));
            places.Add((files[0], int.Parse(m.Groups[2].Value), ""));
        }
        else
        {
            var found = Copy.Methods.Where(x => Numbers.Parse(where) is { } token ? x.Token == token
                : x.Name == where || $"{x.Type}.{x.Name}" == where || $"{x.Type}.{x.Name}".EndsWith("." + where)).ToList();
            if (found.Count == 0) throw new DebuggerException($"No method called {where}. The command methods lists them.");
            if (found.Count > 20) throw new DebuggerException($"{found.Count} methods are called {where}. Add the type, like Type.{where}.");
            places.AddRange(found.Select(x => (x.File, x.Line, $"{x.Type}.{x.Name}")));
        }
        var added = new List<DotNetBreakpoint>();
        foreach (var p in places.Distinct())
        {
            var b = new DotNetBreakpoint(++lastBreakpoint, p.File, p.Line, condition, p.Label);
            if (alive) Insert(b);
            breakpoints.Add(b);
            added.Add(b);
        }
        return added;
    }

    void Insert(DotNetBreakpoint b)
    {
        // Slashes in a file name confuse netcoredbg's own parser, so give it the exact name in quotes
        var r = client!.Send($"-break-insert -f {(b.Condition is { } c ? "-c " + MiClient.Quote(c) + " " : "")}{MiClient.Quote($"{b.File}:{b.Line}")}");
        ids[b.Number] = r.Values["bkpt"].Get("number");
    }

    public bool Delete(int number)
    {
        if (breakpoints.RemoveAll(b => b.Number == number) == 0) return false;
        if (alive && ids.Remove(number, out var id)) client!.Send("-break-delete " + id);
        return true;
    }

    [GeneratedRegex(@"^(.+):(\d+)$")] private static partial Regex FileAndLine();

    // ---------- looking ----------

    public IReadOnlyList<DotNetFrame> Frames(int most) =>
        [.. Client.Send($"-stack-list-frames 0 {most - 1}").Values["stack"].Items.Select(i => ToFrame(i.Value))];

    static DotNetFrame ToFrame(MiValue f) => new(f.Int("level"), f.Get("func"), f.Get("fullname") is { Length: > 0 } n ? n : f.Get("file"), f.Int("line"),
        (uint)f["clr-addr"].Address("method-token"), f["clr-addr"].Int("il-offset"));

    public IReadOnlyList<Variable> Locals(int frame = 0)
    {
        var result = new List<Variable>();
        foreach (var (_, v) in Client.Send($"-stack-list-variables --frame {frame} --all-values").Values["variables"].Items)
            result.Add(new(v.Get("name"), v.Get("type"), v.Get("value")));
        return result;
    }

    /// <summary>The value of an expression, and what is inside it.</summary>
    public (Variable Value, IReadOnlyList<Variable> Children) Evaluate(string expression, int frame = 0, int most = 32)
    {
        MiValue v;
        try { v = Client.Send(Create(expression, frame)).Values; }
        catch (DebuggerException) when (StringPart(expression, frame) is { } part) { return (part, []); }
        catch (DebuggerException) when (WithoutStringParts(expression, frame) is { } simpler && simpler != expression)
        {
            var (value, inside) = Evaluate(simpler, frame, most);
            return (value with { Name = expression }, inside);
        }
        var children = new List<Variable>();
        if (v.Int("numchild") > 0)
            foreach (var (_, c) in Client.Send($"-var-list-children --all-values {v.Get("name")} 0 {most}").Values["children"].Items)
                children.Add(new(c.Get("exp"), c.Get("type"), c.Get("value")));
        Client.Send("-var-delete " + v.Get("name"));
        return (new(expression, v.Get("type"), v.Get("value")), children);
    }

    // netcoredbg takes the frame for the expression unless it comes last
    static string Create(string expression, int frame) => $"-var-create - * {MiClient.Quote(expression)} --frame {frame}";

    /// <summary>netcoredbg can't read the length or the characters of a string, so do it here.</summary>
    Variable? StringPart(string expression, int frame)
    {
        if (OfString().Match(expression.Trim()) is not { Success: true } m) return null;
        try
        {
            var whole = Client.Send(Create(m.Groups[1].Value, frame)).Values;
            Client.Send("-var-delete " + whole.Get("name"));
            var text = whole.Get("value");
            if (whole.Get("type") != "string" || text.Length < 2 || text[0] != '"') return null;
            text = text[1..^1];
            if (m.Groups[2].Value == "") return new(expression, "int", text.Length.ToString());
            int at = int.TryParse(m.Groups[2].Value, out var n) ? n : int.Parse(Evaluate(m.Groups[2].Value, frame).Value.Value);
            return at >= 0 && at < text.Length ? new(expression, "char", $"{(int)text[at]} '{text[at]}'") : null;
        }
        catch (Exception e) when (e is DebuggerException or FormatException or OverflowException) { return null; }
    }

    /// <summary>The expression with every string length and character replaced by its number: key[0] ^ 5 becomes 97 ^ 5.</summary>
    string WithoutStringParts(string expression, int frame) =>
        PartInside().Replace(expression, m => m.Groups[1].Success && StringPart(m.Value, frame) is { } part ? part.Value.Split(' ')[0] : m.Value);

    [GeneratedRegex(@"^([\w.]+(?:\[\w+\][\w.]*)*?)(?:\.Length|\[([\w.]+)\])$")] private static partial Regex OfString();
    [GeneratedRegex(@"""(?:\\.|[^""\\])*""|((?<![\w.\]])[A-Za-z_][\w.]*(?:\[\w+\][\w.]*)*)")] private static partial Regex PartInside();

    public void Assign(string name, string value, int frame = 0)
    {
        var v = Client.Send(Create(name, frame)).Values.Get("name");
        try { Client.Send($"-var-assign {v} {MiClient.Quote(value)}"); }
        finally { Client.Send("-var-delete " + v); }
    }

    public void Dispose() => End();
}
