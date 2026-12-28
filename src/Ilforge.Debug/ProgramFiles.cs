using System.Text.Json;

namespace Ilforge.Debug;

/// <summary>A .NET program made ready to be debugged: it and its own libraries, decompiled, and a folder to run them from.</summary>
public sealed class ProgramFiles
{
    readonly bool selfContained;
    readonly Func<string, byte[]?> contents;
    readonly Action<string> say;
    readonly List<DebugCopy> copies = [];

    /// <summary>Where the original is.</summary>
    public string Folder { get; }
    /// <summary>The program's name without its extension.</summary>
    public string App { get; }
    /// <summary>The main file, then every library that is decompiled too.</summary>
    public IReadOnlyList<DebugCopy> Copies => copies;

    /// <summary>The .dll to debug if the path is a .NET program: the .dll itself, or a launcher next to it.</summary>
    public static string? FindDll(string path)
    {
        var dll = Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? path
            : OperatingSystem.IsWindows() && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? Path.ChangeExtension(path, ".dll") : path + ".dll";
        return File.Exists(dll) && File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")) ? dll : null;
    }

    /// <param name="say">Told about slow work and about libraries that have to be left out.</param>
    /// <param name="contents">Gives the bytes to use for a file, or null for what is on disk.</param>
    public ProgramFiles(string dll, Action<string>? say = null, Func<string, byte[]?>? contents = null)
    {
        this.contents = contents ?? (_ => null);
        this.say = say ?? (_ => { });
        Folder = Path.GetDirectoryName(Path.GetFullPath(dll))!;
        App = Path.GetFileNameWithoutExtension(dll);
        using (var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, App + ".runtimeconfig.json")), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
            selfContained = config.RootElement.TryGetProperty("runtimeOptions", out var o) && o.TryGetProperty("includedFrameworks", out _);
        copies.Add(Prepare(dll));
        foreach (var name in OwnLibraries())
            try { copies.Add(Prepare(Path.Combine(Folder, name + ".dll"))); }
            catch (DebuggerException e) { this.say($"{e.Message} It can run, but not be looked into."); }
    }

    DebugCopy Prepare(string dll) => DebugCopy.For(dll, () => say($"Decompiling {Path.GetFileName(dll)}. This is only needed once..."), contents(dll));

    /// <summary>Libraries built together with the program. Downloaded packages and .NET itself are left alone.</summary>
    IEnumerable<string> OwnLibraries()
    {
        var file = Path.Combine(Folder, App + ".deps.json");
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
        names.Remove(App);
        return names.Where(n => File.Exists(Path.Combine(Folder, n + ".dll"))).Order();
    }

    /// <summary>Other .dll files next to the program, which AddLibrary can take.</summary>
    public IEnumerable<string> OtherLibraries() =>
        Directory.EnumerateFiles(Folder, "*.dll").Select(f => Path.GetFileNameWithoutExtension(f)).Where(n => copies.All(c => c.Name != n)).Order();

    /// <summary>Decompiles one more library. It counts from the next start.</summary>
    public DebugCopy AddLibrary(string name)
    {
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (copies.FirstOrDefault(c => c.Name == name) is { } known) return known;
        if (name.Contains('/') || name.Contains(Path.DirectorySeparatorChar) || !File.Exists(Path.Combine(Folder, name + ".dll"))) throw new DebuggerException($"There is no {name}.dll next to the program.");
        var copy = Prepare(Path.Combine(Folder, name + ".dll"));
        copies.Add(copy);
        return copy;
    }

    /// <summary>
    /// The program's folder again, but with our copies of the files we decompiled. The rest are links, so the program finds
    /// everything it expects and nothing of the user's is written to.
    /// </summary>
    public string MakeRunFolder()
    {
        var run = Directory.CreateTempSubdirectory("coriander-").FullName;
        var launcher = App + (OperatingSystem.IsWindows() ? ".exe" : "");
        HashSet<string> replaced = [launcher, .. copies.SelectMany(c => new[] { c.Name + ".dll", c.Name + ".pdb" })];
        foreach (var item in new DirectoryInfo(Folder).EnumerateFileSystemInfos())
        {
            if (replaced.Contains(item.Name) && item is not DirectoryInfo) continue;
            if (OperatingSystem.IsWindows())
            {
                if (item is DirectoryInfo) Windows.LinkFolder(Path.Combine(run, item.Name), item.FullName);
                else Windows.LinkFile(Path.Combine(run, item.Name), item.FullName);
            }
            else if (item is DirectoryInfo) Directory.CreateSymbolicLink(Path.Combine(run, item.Name), item.FullName);
            else File.CreateSymbolicLink(Path.Combine(run, item.Name), item.FullName);
        }
        foreach (var c in copies)
        {
            File.Copy(c.Dll, Path.Combine(run, c.Name + ".dll"));
            File.Copy(c.Pdb, Path.Combine(run, c.Name + ".pdb"));
        }
        if (File.Exists(Path.Combine(Folder, launcher))) File.Copy(Path.Combine(Folder, launcher), Path.Combine(run, launcher));
        return run;
    }

    /// <summary>The shell command that runs it.</summary>
    public string Command(string runFolder) => selfContained ? Shell.Quote(Path.Combine(runFolder, App)) : "dotnet " + Shell.Quote(Path.Combine(runFolder, App + ".dll"));

    /// <summary>The same for Windows: what to start, and what comes before the user's arguments.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public (string Exe, string Arguments) Start(string runFolder) =>
        selfContained ? (Path.Combine(runFolder, App + ".exe"), "") : (Windows.FindDotnet(), $"\"{Path.Combine(runFolder, App + ".dll")}\" ");

    /// <summary>Only our own links and copies: links are removed, never what they point to.</summary>
    public static void Remove(string? runFolder)
    {
        if (runFolder is null || !Directory.Exists(runFolder)) return;
        for (int i = 0; ; i++)
            try
            {
                foreach (var link in new DirectoryInfo(runFolder).EnumerateDirectories().Where(d => d.Attributes.HasFlag(FileAttributes.ReparsePoint)).ToList()) link.Delete();
                // A hard link to a file that can't be written to can't be deleted either, and the original has to stay as it is
                Directory.Delete(runFolder, true);
                return;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
            {
                // Windows keeps files of a program for a moment after it ended. What can't be deleted stays in the folder for temporary files.
                if (i == 20) return;
                Thread.Sleep(100);
            }
    }
}
