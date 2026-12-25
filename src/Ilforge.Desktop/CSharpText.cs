using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Ilforge.Desktop;

/// <summary>Colors C# and knows which names lead somewhere.</summary>
sealed partial class CSharpText(Control owner) : DocumentColorizingTransformer
{
    readonly record struct Piece(int Start, int End, string Color, uint? Target);

    static readonly HashSet<string> Keywords = [.. ("abstract as base bool break byte case catch char checked class const continue " +
        "decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get goto if implicit " +
        "in init int interface internal is lock long namespace new null object operator out override params private protected public " +
        "readonly record ref return sbyte sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint " +
        "ulong unchecked unsafe ushort using var virtual void volatile when where while yield async await").Split(' ')];

    [GeneratedRegex("""(?<com>//[^\n]*|/\*[\s\S]*?\*/)|(?<str>\$?@"(?:[^"]|"")*"|@\$"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+')|(?<num>\b\d[\w.]*)|(?<id>[A-Za-z_]\w*)""")]
    private static partial Regex Tokens { get; }

    List<Piece> pieces = [];

    /// <summary>Links go by name, so only names that mean one thing in the module get one.</summary>
    public void Read(string text, OpenModule? module = null, uint current = 0)
    {
        var list = new List<Piece>();
        foreach (Match m in Tokens.Matches(text))
        {
            int end = m.Index + m.Length;
            if (m.Groups["com"].Success) list.Add(new(m.Index, end, "Comment", null));
            else if (m.Groups["str"].Success) list.Add(new(m.Index, end, "String", null));
            else if (m.Groups["num"].Success) list.Add(new(m.Index, end, "Number", null));
            else if (Keywords.Contains(m.Value)) list.Add(new(m.Index, end, "Keyword", null));
            else
            {
                var entry = module?.Unique.GetValueOrDefault(m.Value) is uint t ? module.Entries[t] : null;
                bool call = end < text.Length && text[end] == '(';
                var color = entry is { IsType: true } ? "Type" : entry?.Kind == "method" || entry is null && call ? "Method" : "Text";
                list.Add(new(m.Index, end, color, entry is not null && entry.Token != current ? entry.Token : null));
            }
        }
        pieces = list;
    }

    public uint? TargetAt(int offset)
    {
        int i = First(offset);
        return i < pieces.Count && pieces[i].Start <= offset ? pieces[i].Target : null;
    }

    /// <summary>The first piece that ends after the offset.</summary>
    int First(int offset)
    {
        int low = 0, high = pieces.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (pieces[mid].End <= offset) low = mid + 1; else high = mid;
        }
        return low;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        for (int i = First(line.Offset); i < pieces.Count && pieces[i].Start < line.EndOffset; i++)
        {
            var p = pieces[i];
            if (owner.TryFindResource(p.Color, owner.ActualThemeVariant, out var found) && found is IBrush brush)
                ChangeLinePart(Math.Max(p.Start, line.Offset), Math.Min(p.End, line.EndOffset),
                    e => e.TextRunProperties.SetForegroundBrush(brush));
        }
    }

    /// <summary>The statements of a decompiled method, without its signature, ready to edit.</summary>
    public static string BodyOf(string text)
    {
        text = text.Replace("\r", "");
        int open = text.IndexOf('{'), close = text.LastIndexOf('}');
        if (open < 0 || close < open) return "";
        var lines = text[(open + 1)..close].TrimEnd().Split('\n').SkipWhile(string.IsNullOrWhiteSpace).ToList();
        int pad = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join("\n", lines.Select(l => l.Length >= pad ? l[pad..] : ""));
    }
}
