using System.ComponentModel;
using Ilforge.Debug;

namespace Ilforge.Desktop;

/// <summary>A line in the list of variables. Path names it across steps, so it stays open.</summary>
sealed class ValueRow(string path, string name, string value, string type, int depth, InspectedValue? inside, string? watch, bool changed) : INotifyPropertyChanged
{
    public string Path => path;
    public string Name => name;
    public string Value => value;
    public string Type => type;
    public int Depth => depth;
    public InspectedValue? Inside => inside;
    /// <summary>The expression, for one the user added.</summary>
    public string? Watch => watch;
    public bool IsChanged => changed;
    public double Indent => depth * 14;
    public string Arrow => inside is not { Parts: > 0 } ? "" : IsExpanded ? "▾" : "▸";
    public bool IsString => value.StartsWith('"');

    public bool IsExpanded
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Arrow))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

sealed record FrameRow(DotNetFrame Frame, bool HasCode)
{
    public string Name => Frame.Function == "" ? "(outside .NET)" : Frame.Function;
    public string Module => Frame.Module;
}

sealed record FileRow(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

sealed record ThreadRow(DotNetThread Thread)
{
    public string Mark => Thread.Current ? "▶" : "";
    public string Text => $"{Thread.Id}  {Thread.Name}";
}
