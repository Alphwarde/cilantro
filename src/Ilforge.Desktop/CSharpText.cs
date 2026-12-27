using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Ilforge.Core;

namespace Ilforge.Desktop;

/// <summary>Colors C# and knows which names lead somewhere.</summary>
sealed partial class CSharpText(Control owner) : DocumentColorizingTransformer
{
    readonly record struct Piece(int Start, int End, string Color, CodeLink? Link, bool Leads);

    static readonly HashSet<string> Keywords = [.. ("abstract as base bool break byte case catch char checked class const continue " +
        "decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get goto if implicit " +
        "in init int interface internal is lock long namespace new null object operator out override params private protected public " +
        "readonly record ref return sbyte sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint " +
        "ulong unchecked unsafe ushort using var virtual void volatile when where while yield async await").Split(' ')];

    [GeneratedRegex("""(?<com>//[^\n]*|/\*[\s\S]*?\*/)|(?<str>\$?@"(?:[^"]|"")*"|@\$"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+')|(?<num>\b\d[\w.]*)|(?<id>@?[\p{L}_]\w*)""")]
    private static partial Regex Tokens { get; }

    static readonly HashSet<string> BasicKeywords = new(("AddHandler AddressOf Alias And AndAlso As Async Await Boolean ByRef Byte ByVal Call Case Catch CBool CByte CChar CDate CDbl CDec Char CInt Class CLng CObj Const " +
        "Continue CSByte CShort CSng CStr CType CUInt CULng CUShort Custom Date Decimal Declare Default Delegate Dim DirectCast Do Double Each Else ElseIf End Enum Erase Error Event Exit False Finally For Friend Function Get " +
        "GetType GoTo Handles If Implements Imports In Inherits Integer Interface Is IsNot Iterator Let Lib Like Long Loop Me Mod Module MustInherit MustOverride MyBase MyClass NameOf Namespace Narrowing New Next Not Nothing " +
        "NotInheritable NotOverridable Object Of On Operator Option Optional Or OrElse Out Overloads Overridable Overrides ParamArray Partial Private Property Protected Public RaiseEvent ReadOnly ReDim RemoveHandler Resume Return " +
        "SByte Select Set Shadows Shared Short Single Static Step Stop String Structure Sub SyncLock Then Throw To True Try TryCast TypeOf UInteger ULong UShort Using Wend When While Widening With WithEvents WriteOnly Xor Yield").Split(' '), StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("""(?<com>'[^\n]*)|(?<str>\$?"(?:[^"]|"")*"c?)|(?<num>\b\d[\w.]*|&[HhOoBb][\dA-Fa-f_]+)|(?<id>\[?[\p{L}_]\w*)""")]
    private static partial Regex BasicTokens { get; }

    List<Piece> pieces = [];

    /// <summary>The thing whose every mention is marked, or 0.</summary>
    public int Selected { get; set; }

    /// <param name="links">What the names mean. Without them, colors are a guess from how the text looks.</param>
    /// <param name="current">What is on screen, which needs no link to itself.</param>
    /// <param name="basic">It is Visual Basic.</param>
    public void Read(string text, IReadOnlyList<CodeLink>? links = null, uint current = 0, bool basic = false)
    {
        var list = new List<Piece>();
        Selected = 0;
        int next = 0;
        foreach (Match m in (basic ? BasicTokens : Tokens).Matches(text))
        {
            int at = m.Index, end = m.Index + m.Length;
            string color = m.Groups["com"].Success ? "Comment" : m.Groups["str"].Success ? "String" : m.Groups["num"].Success ? "Number"
                : (basic ? BasicKeywords : Keywords).Contains(m.Value) ? "Keyword" : links is null && end < text.Length && text[end] == '(' ? "Method" : "Text";
            // An interpolated string has names inside
            for (; links is not null && next < links.Count && links[next].Start < end; next++)
            {
                var link = links[next];
                if (link.Start < at) continue;
                if (link.Start > at) list.Add(new(at, link.Start, color, null, false));
                at = link.Start + link.Length;
                list.Add(new(link.Start, at, color == "Keyword" ? color : link.Kind switch { "type" or "constructor" => "Type", "method" => "Method", _ => "Text" },
                    link, link.Token != 0 && !(link.File is null && link.Token == current)));
            }
            if (at < end) list.Add(new(at, end, color, null, false));
        }
        pieces = list;
    }

    /// <summary>What is written there, if it is a name with a meaning.</summary>
    public CodeLink? LinkAt(int offset) => PieceAt(offset)?.Link;

    /// <summary>The same, but only if there is somewhere to go.</summary>
    public CodeLink? TargetAt(int offset) => PieceAt(offset) is { Leads: true } p ? p.Link : null;

    Piece? PieceAt(int offset)
    {
        int i = First(offset);
        return i < pieces.Count && pieces[i].Start <= offset ? pieces[i] : null;
    }

    /// <summary>Every mention of the selected thing in a part of the text.</summary>
    public IEnumerable<(int Start, int End)> Mentions(int from, int to)
    {
        if (Selected == 0) yield break;
        for (int i = First(from); i < pieces.Count && pieces[i].Start < to; i++)
            if (pieces[i].Link?.Id == Selected) yield return (pieces[i].Start, pieces[i].End);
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

/// <summary>Marks every mention of the name the caret is on.</summary>
sealed class SameNames(Control owner, CSharpText names) : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView view, DrawingContext context)
    {
        if (names.Selected == 0 || !view.VisualLinesValid || view.VisualLines.Count == 0 || !owner.TryFindResource("Same", owner.ActualThemeVariant, out var found) || found is not IBrush brush) return;
        foreach (var (start, end) in names.Mentions(view.VisualLines[0].FirstDocumentLine.Offset, view.VisualLines[^1].LastDocumentLine.EndOffset))
            foreach (var box in BackgroundGeometryBuilder.GetRectsForSegment(view, new TextSegment { StartOffset = start, EndOffset = end }))
                context.FillRectangle(brush, box, 2);
    }
}
