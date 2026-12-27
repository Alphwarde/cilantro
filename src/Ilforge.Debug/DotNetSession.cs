using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ilforge.Debug;

public sealed record DotNetFrame(int Level, string Function, string File, int Line, uint Token, int ILOffset, string Module);
public sealed record DotNetThread(string Id, string Name, bool Current);
public sealed record Variable(string Name, string Type, string Value);
/// <param name="Id">For Inside and Change. Good until the program moves.</param>
public sealed record InspectedValue(string Id, string Name, string Type, string Value, int Parts);
public sealed record DotNetBreakpoint(int Number, string Module, string File, int Line, string? Condition, string Label);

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
    string stoppedThread = "";
    volatile bool alive, disposed;
    readonly object points = new(); // held while breakpoints change, so none is lost when they do as the program starts
    readonly object ending = new();
    readonly Func<string, byte[]?> contents;

    readonly List<DebugCopy> copies = [];
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> modules = new(); // netcoredbg's id -> file
    readonly Action<string> say;
    string? thread; // chosen by the user, until the program moves

    /// <summary>The program's main file.</summary>
    public DebugCopy Copy => copies[0];
    /// <summary>The main file and every library that is decompiled too.</summary>
    public IReadOnlyList<DebugCopy> Copies => copies;
    /// <summary>Exceptions to stop at as soon as they are thrown. "*" is all of them.</summary>
    public HashSet<string> Catches { get; } = [];
    public bool Alive => alive;
    public string Arguments { get; set; } = "";
    /// <summary>Where the program's input and output go, as shell redirections. Our own terminal unless set.</summary>
    public string? Redirections { get; set; }
    /// <summary>The folder the program starts in. The current one unless set.</summary>
    public string? StartFolder { get; set; }
    public IReadOnlyList<DotNetBreakpoint> Breakpoints => breakpoints;

    /// <summary>The .dll to debug if the path is a .NET program: the .dll itself, or a launcher next to it.</summary>
    public static string? FindDll(string path)
    {
        var dll = Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? path : path + ".dll";
        return File.Exists(dll) && File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")) ? dll : null;
    }

    /// <param name="say">Told about slow work and about libraries that have to be left out.</param>
    /// <param name="contents">Gives the bytes to use for a file, or null for what is on disk.</param>
    public DotNetSession(string dll, Action<string>? say = null, Func<string, byte[]?>? contents = null)
    {
        this.contents = contents ?? (_ => null);
        this.say = say ?? (_ => { });
        folder = Path.GetDirectoryName(Path.GetFullPath(dll))!;
        app = Path.GetFileNameWithoutExtension(dll);
        debugger = FindDebugger() ?? throw new DebuggerException("netcoredbg is needed for .NET programs. Run ./build in the cilantro folder to install it.");
        using (var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, app + ".runtimeconfig.json")), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
            selfContained = config.RootElement.TryGetProperty("runtimeOptions", out var o) && o.TryGetProperty("includedFrameworks", out _);
        copies.Add(Prepare(dll));
        foreach (var name in OwnLibraries())
            try { copies.Add(Prepare(Path.Combine(folder, name + ".dll"))); }
            catch (DebuggerException e) { this.say($"{e.Message} It can run, but not be looked into."); }
    }

    DebugCopy Prepare(string dll) => DebugCopy.For(dll, () => say($"Decompiling {Path.GetFileName(dll)}. This is only needed once..."), contents(dll));

    /// <summary>Libraries built together with the program. Downloaded packages and .NET itself are left alone.</summary>
    IEnumerable<string> OwnLibraries()
    {
        var file = Path.Combine(folder, app + ".deps.json");
        if (!File.Exists(file)) return [];
        var names = new HashSet<string>();
        try
        {
            using var deps = JsonDocument.Parse(File.ReadAllText(file));
            var own = deps.RootElement.GetProperty("libraries").EnumerateObject().Where(l => l.Value.GetProperty("type").GetString() == "project").Select(l => l.Name).ToHashSet();
            foreach (var library in deps.RootElement.GetProperty("targets").EnumerateObject().SelectMany(t => t.Value.EnumerateObject()))
                if (own.Contains(library.Name) && library.Value.TryGetProperty("runtime", out var files))
                    foreach (var f in files.EnumerateObject()) names.Add(Path.GetFileNameWithoutExtension(f.Name));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
        names.Remove(app);
        return names.Where(n => File.Exists(Path.Combine(folder, n + ".dll"))).Order();
    }

    /// <summary>Other .dll files next to the program, which AddLibrary can take.</summary>
    public IEnumerable<string> OtherLibraries() =>
        Directory.EnumerateFiles(folder, "*.dll").Select(f => Path.GetFileNameWithoutExtension(f)).Where(n => copies.All(c => c.Name != n)).Order();

    /// <summary>Decompiles one more library. It counts from the next start.</summary>
    public DebugCopy AddLibrary(string name)
    {
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (copies.FirstOrDefault(c => c.Name == name) is { } known) return known;
        if (name.Contains('/') || !File.Exists(Path.Combine(folder, name + ".dll"))) throw new DebuggerException($"There is no {name}.dll next to the program.");
        var copy = Prepare(Path.Combine(folder, name + ".dll"));
        copies.Add(copy);
        return copy;
    }

    public DebugCopy? CopyOf(DotNetFrame frame) => copies.FirstOrDefault(c => c.Name == frame.Module);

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
        client = new(debugger, ["--interpreter=mi", "--", "/bin/sh", "-c", $"{(StartFolder is null ? "" : $"cd {Shell.Quote(StartFolder)} && ")}exec {target} {Redirections ?? TargetTerminal.Redirections()} {Arguments}"]);
        client.News += r => { if (r.Class == "library-loaded") modules[r.Values.Get("id")] = r.Values.Get("target-name"); };
        lock (points)
        {
            foreach (var b in breakpoints) Insert(b);
            foreach (var c in Catches) client.Send("-break-exception-insert throw " + c);
            alive = true;
        }
        if (disposed) { End(); throw new DebuggerException("Debugging was stopped."); }
        var stop = Go("-exec-run");
        if (stop.Reason != "entry-point-hit") return stop;
        var frame = stop.Details["frame"];
        if (stayAtEntry || breakpoints.Any(b => b.Module == app && b.File == frame.Get("fullname") && b.Line == frame.Int("line"))) return stop;
        return Continue();
    }

    /// <summary>
    /// The program's folder again, but with our copies of the files we decompiled. The rest are links, so the program finds
    /// everything it expects and nothing of the user's is written to.
    /// </summary>
    string MakeRunFolder()
    {
        var run = Directory.CreateTempSubdirectory("coriander-").FullName;
        HashSet<string> replaced = [app, .. copies.SelectMany(c => new[] { c.Name + ".dll", c.Name + ".pdb" })];
        foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (replaced.Contains(item.Name) && item is not DirectoryInfo) continue;
            if (item is DirectoryInfo) Directory.CreateSymbolicLink(Path.Combine(run, item.Name), item.FullName);
            else File.CreateSymbolicLink(Path.Combine(run, item.Name), item.FullName);
        }
        foreach (var c in copies)
        {
            File.Copy(c.Dll, Path.Combine(run, c.Name + ".dll"));
            File.Copy(c.Pdb, Path.Combine(run, c.Name + ".pdb"));
        }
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
        thread = null;
        MiRecord? r;
        TargetTerminal.Lend();
        try { c.Send(command); r = c.WaitForStop(); }
        finally { TargetTerminal.TakeBack(); }
        if (r is null) throw Lost();
        var reason = r.Values.Get("reason");
        stoppedThread = r.Values.Get("thread-id");
        if (reason.StartsWith("exited")) alive = false;
        return new(reason, !alive, r.Values);
    }

    DebuggerException Lost() { alive = false; return new("netcoredbg closed unexpectedly."); }
    MiClient Client => alive && client is not null ? client : throw new DebuggerException("The program is not running. Use start or run.");

    public void Interrupt() { try { if (alive) client?.Send("-exec-interrupt", 5); } catch (DebuggerException) { } }

    public void End() { lock (ending) EndNow(); }

    void EndNow()
    {
        if (alive) try { client?.Send("-exec-abort", 5); } catch (DebuggerException) { }
        alive = false;
        client?.Dispose();
        client = null;
        ids.Clear();
        modules.Clear();
        // Only our own links and copies: links are removed, never what they point to
        if (runFolder is not null && Directory.Exists(runFolder)) Directory.Delete(runFolder, true);
        runFolder = null;
    }

    // ---------- breakpoints ----------

    /// <summary>Where can be a method (Validate, KeyChecker.Validate, 0x06000003) or File.cs:12.
    /// Library!Validate looks in one library only.</summary>
    public IReadOnlyList<DotNetBreakpoint> Break(string where, string? condition)
    {
        var places = new List<(string Module, string File, int Line, string Label)>();
        var (within, place) = Within(where);
        where = place;
        if (FileAndLine().Match(where) is { Success: true } m)
        {
            var wanted = m.Groups[1].Value.Replace('/', '\\');
            var files = within.SelectMany(c => c.Files.Select(f => (Copy: c, File: f)))
                .Where(x => x.File.Replace('/', '\\') is var n && (n == wanted || n.EndsWith('\\' + wanted, StringComparison.OrdinalIgnoreCase))).ToList();
            if (files.Count(x => x.File.Replace('/', '\\') == wanted) == 1) files.RemoveAll(x => x.File.Replace('/', '\\') != wanted);
            if (files.Count == 0) throw new DebuggerException($"No file called {m.Groups[1].Value}. The command files lists them.");
            if (files.Count > 1) throw new DebuggerException("Several files match: " + string.Join(", ", files.Select(x => $"{x.Copy.Name}!{x.File}")));
            places.Add((files[0].Copy.Name, files[0].File, int.Parse(m.Groups[2].Value), ""));
        }
        else
        {
            var found = FindMethods(within, where);
            if (found.Count == 0) throw new DebuggerException($"No method called {where}. The command methods lists them.");
            if (found.Count > 20) throw new DebuggerException($"{found.Count} methods are called {where}. Add the type, like Type.{where}.");
            places.AddRange(found.Select(x => (x.Copy.Name, x.Method.File, x.Method.Line, $"{x.Method.Type}.{x.Method.Name}")));
        }
        var added = new List<DotNetBreakpoint>();
        foreach (var p in places.Distinct())
        {
            added.Add(Add(p.Module, p.File, p.Line, condition, p.Label));
        }
        return added;
    }

    /// <summary>Stops at a piece of a method's IL. Null if there is no line for it.</summary>
    public DotNetBreakpoint? Break(DebugCopy copy, uint method, int start, int end, string? condition) =>
        copy.Locate(method, start, end) is { } at ? Add(copy.Name, at.File, at.Line, condition, "") : null;

    DotNetBreakpoint Add(string module, string file, int line, string? condition, string label)
    {
        lock (points)
        {
            var b = new DotNetBreakpoint(++lastBreakpoint, module, file, line, condition, label);
            if (alive) Insert(b);
            breakpoints.Add(b);
            return b;
        }
    }

    /// <summary>Splits "Library!place" into where to look and what for.</summary>
    public (IReadOnlyList<DebugCopy> Copies, string Place) Within(string text)
    {
        int mark = text.IndexOf('!');
        if (mark < 1) return (copies, text);
        var name = text[..mark];
        return ([copies.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new DebuggerException($"{name} is not decompiled. The command lib adds it.")], text[(mark + 1)..]);
    }

    /// <summary>Methods by name, Type.name or token. A token alone means the main file, since every library has its own.</summary>
    public static List<(DebugCopy Copy, MethodLocation Method)> FindMethods(IReadOnlyList<DebugCopy> within, string where) =>
        Numbers.Parse(where) is { } token ? [.. within[0].Methods.Where(m => m.Token == token).Select(m => (within[0], m))]
        : [.. within.SelectMany(c => c.Methods.Select(m => (c, m))).Where(x => x.m.Name == where || $"{x.m.Type}.{x.m.Name}" is var full && (full == where || full.EndsWith("." + where)))];

    void Insert(DotNetBreakpoint b)
    {
        // Slashes in a file name confuse netcoredbg's own parser, so give it the exact name in quotes
        var r = client!.Send($"-break-insert -f {(b.Condition is { } c ? "-c " + MiClient.Quote(c) + " " : "")}{MiClient.Quote($"{b.Module}.dll!{b.File}:{b.Line}")}");
        ids[b.Number] = r.Values["bkpt"].Get("number");
    }

    /// <summary>Stops when this exception is thrown, even if the program handles it. "*" is every exception.</summary>
    public void Catch(string exception)
    {
        if (!ExceptionName().IsMatch(exception)) throw new DebuggerException("Give the full name of an exception, like System.FormatException, or * for all.");
        if (Catches.Add(exception) && alive) client!.Send("-break-exception-insert throw " + exception);
    }

    /// <summary>The breakpoint a stop was at, from the stop's bkptno.</summary>
    public int? NumberOf(string id) { lock (points) return ids.Where(i => i.Value == id).Select(i => (int?)i.Key).FirstOrDefault(); }

    /// <summary>Every .NET file the program has loaded so far. Our own copies are given as the files they were made from.</summary>
    public IReadOnlyList<string> Loaded() =>
        [.. modules.Values.Where(f => f != "").Select(f => Path.GetDirectoryName(f) == runFolder ? Path.Combine(folder, Path.GetFileName(f)) : f).Distinct().OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)];

    [GeneratedRegex(@"^(\*|[\w.+`]+)$")] private static partial Regex ExceptionName();

    public bool Delete(int number)
    {
        lock (points)
        {
            if (breakpoints.RemoveAll(b => b.Number == number) == 0) return false;
            if (alive && ids.Remove(number, out var id)) client!.Send("-break-delete " + id);
            return true;
        }
    }

    [GeneratedRegex(@"^(.+):(\d+)$")] private static partial Regex FileAndLine();

    // ---------- looking ----------

    public IReadOnlyList<DotNetFrame> Frames(int most) =>
        [.. Client.Send($"-stack-list-frames 0 {most - 1}{OnThread}").Values["stack"].Items.Select(i => ToFrame(i.Value))];

    string OnThread => thread is null ? "" : " --thread " + thread;

    public IReadOnlyList<DotNetThread> Threads()
    {
        var r = Client.Send("-thread-info").Values;
        var current = thread ?? stoppedThread;
        return [.. r["threads"].Items.Select(i => new DotNetThread(i.Value.Get("id"), i.Value.Get("name"), i.Value.Get("id") == current))];
    }

    /// <summary>Looks at another thread, until the program moves again.</summary>
    public void SelectThread(string id) => thread = Threads().Any(t => t.Id == id) ? id : throw new DebuggerException($"There is no thread {id}.");

    DotNetFrame ToFrame(MiValue f) => new(f.Int("level"), f.Get("func"), f.Get("fullname") is { Length: > 0 } n ? n : f.Get("file"), f.Int("line"),
        (uint)f["clr-addr"].Address("method-token"), f["clr-addr"].Int("il-offset"), Path.GetFileNameWithoutExtension(modules.GetValueOrDefault(f["clr-addr"].Get("module-id"), "")));

    public IReadOnlyList<Variable> Locals(int frame = 0)
    {
        var result = new List<Variable>();
        foreach (var (_, v) in Client.Send($"-stack-list-variables --frame {frame}{OnThread} --all-values").Values["variables"].Items)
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
    string Create(string expression, int frame) => $"-var-create - * {MiClient.Quote(expression)} --frame {frame}{OnThread}";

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

    /// <summary>A variable or expression that can be opened with Inside.</summary>
    public InspectedValue Inspect(string expression, int frame = 0) => ToValue(Client.Send(Create(expression, frame)).Values, expression);

    /// <summary>Fields, properties or items.</summary>
    public IReadOnlyList<InspectedValue> Inside(string id, int first, int count) =>
        [.. Client.Send($"-var-list-children --all-values {id} {first} {first + count}").Values["children"].Items.Select(c => ToValue(c.Value, c.Value.Get("exp")))];

    static InspectedValue ToValue(MiValue v, string name) => new(v.Get("name"), name, v.Get("type"), v.Get("value"), v.Get("value") == "null" ? 0 : v.Int("numchild"));

    public void Change(InspectedValue variable, string value) => Client.Send($"-var-assign {variable.Id} {MiClient.Quote(value)}");

    public void Dispose() { disposed = true; End(); }
}
