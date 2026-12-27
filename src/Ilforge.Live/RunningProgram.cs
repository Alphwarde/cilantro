using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Ilforge.Live;

/// <summary>A .NET program that runs on this computer and can be attached to.</summary>
/// <param name="File">Its .dll, if that can be told from outside.</param>
/// <param name="Port">Where it waits for a debugger, for Mono. Others don't need one.</param>
public sealed partial record RunningProgram(int Id, string Name, string Command, string? File, int? Port)
{
    public static IReadOnlyList<RunningProgram> List()
    {
        var found = new Dictionary<int, RunningProgram>();
        foreach (var id in WithRuntime().Distinct())
            if (id != Environment.ProcessId && About(id) is { } p) found[id] = p;
        if (OperatingSystem.IsLinux())
        {
            var unity = UnityPorts();
            foreach (var folder in Directory.EnumerateDirectories("/proc"))
                if (int.TryParse(Path.GetFileName(folder), out int id) && (MonoPort(folder) ?? Listening(folder, unity)) is { } port && About(id) is { } p) found[id] = p with { Port = port };
        }
        else
            foreach (var p in Process.GetProcessesByName("Unity"))
                using (p) if (About(p.Id) is { } editor) found[p.Id] = editor with { Port = 56000 + p.Id % 1000 };
        return [.. found.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id)];
    }

    /// <summary>Every modern .NET program offers a door for tools, named after it.</summary>
    static IEnumerable<int> WithRuntime()
    {
        string[] doors;
        try { doors = OperatingSystem.IsWindows() ? Directory.GetFiles(@"\\.\pipe\") : Directory.GetFiles(Path.GetTempPath(), "dotnet-diagnostic-*"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        return doors.Select(d => Door().Match(Path.GetFileName(d))).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value));
    }

    static RunningProgram? About(int id)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                using var p = Process.GetProcessById(id);
                var path = "";
                try { path = p.MainModule?.FileName ?? ""; } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                return new(id, p.ProcessName, path, Main(path, []), null);
            }
            var words = System.IO.File.ReadAllText($"/proc/{id}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return null; // it ended, and only its door is left
            var program = new FileInfo($"/proc/{id}/exe").LinkTarget ?? words[0];
            var folder = new DirectoryInfo($"/proc/{id}/cwd").LinkTarget ?? "/";
            var file = Main(program, words.Skip(1).Select(w => Path.Combine(folder, w)));
            return new(id, Path.GetFileNameWithoutExtension(file ?? program), string.Join(' ', words), file, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
    }

    static string? Main(string program, IEnumerable<string> words)
    {
        var beside = OperatingSystem.IsWindows() ? Path.ChangeExtension(program, ".dll") : program + ".dll";
        if (Path.GetFileNameWithoutExtension(program) is not ("dotnet" or "mono" or "mono-sgen")) return System.IO.File.Exists(beside) ? beside : null;
        return words.Select(Path.GetFullPath).FirstOrDefault(w => (w.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || w.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) && System.IO.File.Exists(w));
    }

    /// <summary>Unity waits for debuggers at a port from 56000 on. Gives the ones in use, by the number of the socket.</summary>
    static Dictionary<string, int> UnityPorts()
    {
        var found = new Dictionary<string, int>();
        foreach (var table in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
            try
            {
                foreach (var line in System.IO.File.ReadLines(table).Skip(1))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); // the fourth is the state, 0A for listening
                    if (parts.Length > 9 && parts[3] == "0A" && Convert.ToInt32(parts[1][(parts[1].LastIndexOf(':') + 1)..], 16) is >= 56000 and < 57000 and var port) found[$"socket:[{parts[9]}]"] = port;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return found;
    }

    static int? Listening(string folder, Dictionary<string, int> sockets)
    {
        if (sockets.Count == 0) return null;
        try
        {
            foreach (var handle in Directory.EnumerateFileSystemEntries(Path.Combine(folder, "fd")))
                if (new FileInfo(handle).LinkTarget is { } target && sockets.TryGetValue(target, out int port)) return port;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    static int? MonoPort(string folder)
    {
        try
        {
            foreach (var file in new[] { "cmdline", "environ" })
                if (Agent().Match(System.IO.File.ReadAllText(Path.Combine(folder, file))) is { Success: true } m && m.Value.Contains("server=y")) return int.Parse(m.Groups[1].Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    [GeneratedRegex(@"^dotnet-diagnostic-(\d+)")] private static partial Regex Door();
    [GeneratedRegex(@"--debugger-agent=[^\0 ]*address=[^\0 ,]*:(\d+)[^\0 ]*")] private static partial Regex Agent();
}
