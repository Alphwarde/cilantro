using System.Text.Json;
using Ilforge.Core;

namespace Ilforge.Desktop;

/// <summary>A place in a file that need not be open. FullName tells if it is still the same thing.</summary>
sealed record Bookmark(string File, uint Token, int? Offset, string FullName, string Text);

/// <summary>What is remembered between runs.</summary>
sealed class Preferences
{
    public string Theme { get; set; } = "";
    public string CSharpVersion { get; set; } = "";
    public List<string> SwitchedOff { get; set; } = [];
    public bool Reopen { get; set; } = true;
    public List<string> Files { get; set; } = [];
    public List<Bookmark> Bookmarks { get; set; } = [];

    string? path; // null keeps everything in memory only

    public DecompileOptions Options() => new(CSharpVersion, SwitchedOff);

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "cilantro", "settings.json");

    public static Preferences Load(string path)
    {
        Preferences? found = null;
        try { if (File.Exists(path)) found = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { } // start afresh
        found ??= new();
        found.path = path;
        return found;
    }

    public void Save()
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".new", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(path + ".new", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // not worth stopping for
    }
}
