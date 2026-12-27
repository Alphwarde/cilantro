using System.ComponentModel;

namespace Ilforge.Desktop;

/// <summary>A line below the code: something found, or a group of such lines.</summary>
sealed class ResultRow(Place? place, string name, string text, int depth = 0) : INotifyPropertyChanged
{
    public Place? Place => place;
    public string Name => name;
    public string Text => text;
    public int Depth => depth;
    public double Indent => depth * 14;
    /// <summary>What a click does, if not going to Place.</summary>
    public Func<Task>? Open { get; init; }
    /// <summary>What the Delete key does.</summary>
    public Func<Task>? Remove { get; init; }
    /// <summary>Finds the lines below this one, the first time it is opened.</summary>
    public Func<Task<List<ResultRow>>>? Load { get; init; }
    public List<ResultRow>? Children { get; set; }
    public string Arrow => Load is null && Children is null ? "" : IsExpanded ? "▾" : "▸";

    public bool IsExpanded
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Arrow))); }
    }

    public IEnumerable<ResultRow> WithChildren() => IsExpanded && Children is { } c ? c.SelectMany(r => r.WithChildren()).Prepend(this) : [this];

    public event PropertyChangedEventHandler? PropertyChanged;
}
