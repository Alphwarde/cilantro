using System.Collections;
using System.Text;
using Ilforge.Core;

namespace Ilforge.Desktop;

/// <summary>16 bytes. The marked ones belong to the selected method or member.</summary>
sealed record HexRow(FileBytes File, int Offset)
{
    public const int Width = 16;
    const char Space = '\u00A0'; // normal spaces at the end of a text don't take up room

    int Count => Math.Min(Width, File.Data.Length - Offset);
    int From => Math.Clamp(File.Start - Offset, 0, Count);
    int To => Math.Clamp(File.Start + File.Length - Offset, 0, Count);

    public string Label => $"{Offset:X8}";
    public string Before => Hex(0, From);
    public string Marked => Hex(From, To);
    public string After => Hex(To, Width);
    public string Ascii
    {
        get
        {
            var text = new StringBuilder(Width);
            foreach (var b in File.Data.AsSpan(Offset, Count)) text.Append(b is > 32 and < 127 ? (char)b : b == 32 ? Space : '.');
            return text.ToString();
        }
    }

    string Hex(int from, int to)
    {
        var text = new StringBuilder(Width * 3);
        for (int i = from; i < to; i++)
        {
            if (i < Count) text.Append(File.Data[Offset + i].ToString("X2")).Append(Space);
            else text.Append(Space, 3);
        }
        return text.ToString();
    }

    public override string ToString() => $"{Label}  {Hex(0, Width)} {Ascii}".Replace(Space, ' ');
}

/// <summary>Makes rows only when the list asks for them, so large files open at once.</summary>
sealed class HexRows(FileBytes file) : IList, IReadOnlyList<HexRow>
{
    public FileBytes File => file;
    /// <summary>What is marked was searched for, and is not the selected member.</summary>
    public bool Found { get; init; }
    public int Count => (int)(((long)file.Data.Length + HexRow.Width - 1) / HexRow.Width);
    public HexRow this[int index] => (uint)index < (uint)Count ? new(file, index * HexRow.Width) : throw new ArgumentOutOfRangeException(nameof(index));
    public int IndexOf(object? value) => value is HexRow r && ReferenceEquals(r.File, file) ? r.Offset / HexRow.Width : -1;
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public IEnumerator<HexRow> GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    public void CopyTo(Array array, int index) { foreach (var row in this) array.SetValue(row, index++); }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
}
