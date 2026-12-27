using System.ComponentModel;
using Avalonia;

namespace Ilforge.Desktop;

enum View { CSharp, VisualBasic, IL, Hex }

/// <summary>Each tab has its own history, view and scroll position.</summary>
sealed class Tab : INotifyPropertyChanged
{
    public List<Place> Past { get; } = [];
    public List<Place> Future { get; } = [];
    public Place? Current { get; set; }
    public View View { get; set; }
    public Vector Scroll { get; set; }

    public string Title
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Title))); }
    } = "Empty";

    /// <summary>Full name and file, since several tabs can have the same title.</summary>
    public string Tip
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Tip))); }
    } = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Drops everything that belongs to a closed file.</summary>
    public void Forget(OpenModule m)
    {
        Past.RemoveAll(p => p.Module == m);
        Future.RemoveAll(p => p.Module == m);
        if (Current?.Module == m) Current = null;
    }
}
