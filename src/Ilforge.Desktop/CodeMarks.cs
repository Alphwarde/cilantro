using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace Ilforge.Desktop;

/// <summary>Breakpoints and the line the program is at, by line number.</summary>
sealed class Marks
{
    public HashSet<int> Breakpoints { get; } = [];
    /// <summary>Those that are switched off.</summary>
    public HashSet<int> Off { get; } = [];
    public int Current { get; set; }
    /// <summary>The program is in a method called from here, not at this line itself.</summary>
    public bool IsCaller { get; set; }
}

/// <summary>The strip left of the line numbers. A click sets or removes a breakpoint.</summary>
sealed class MarkMargin(Marks marks, Action<int> clicked) : AbstractMargin
{
    public Marks Marks => marks;

    protected override Size MeasureOverride(Size available) => new(18, 0);

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brush("Bar"), new Rect(Bounds.Size));
        if (TextView is not { VisualLinesValid: true } view) return;
        foreach (var line in view.VisualLines)
        {
            int number = line.FirstDocumentLine.LineNumber;
            var center = new Point(9, line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextMiddle) - view.VerticalOffset);
            if (marks.Breakpoints.Contains(number)) context.DrawEllipse(marks.Off.Contains(number) ? null : Brush("Breakpoint"), new Pen(Brush("Breakpoint"), 1.5), center, 5.25, 5.25);
            if (marks.Current != number) continue;
            var arrow = new StreamGeometry();
            using (var g = arrow.Open())
            {
                g.BeginFigure(center + new Vector(-5, -5), true);
                g.LineTo(center + new Vector(6, 0));
                g.LineTo(center + new Vector(-5, 5));
                g.EndFigure(true);
            }
            context.DrawGeometry(marks.IsCaller ? null : Brush("Arrow"), new Pen(Brush(marks.IsCaller ? "Arrow" : "Bar")), arrow);
        }
    }

    IBrush Brush(string name) => this.TryFindResource(name, ActualThemeVariant, out var found) && found is IBrush b ? b : Brushes.Gray;

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null) oldTextView.VisualLinesChanged -= Redraw;
        if (newTextView is not null) newTextView.VisualLinesChanged += Redraw;
        base.OnTextViewChanged(oldTextView, newTextView);
    }

    void Redraw(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || TextView is not { } view) return;
        e.Handled = true;
        if (view.GetVisualLineFromVisualTop(e.GetPosition(view).Y + view.VerticalOffset) is { } line) clicked(line.FirstDocumentLine.LineNumber);
    }
}

/// <summary>Colors the line the program is at.</summary>
sealed class CurrentLine(Control owner, Marks marks) : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView view, DrawingContext context)
    {
        if (marks.Current == 0 || !view.VisualLinesValid || view.VisualLines.FirstOrDefault(l => l.FirstDocumentLine.LineNumber == marks.Current) is not { } line) return;
        if (owner.TryFindResource("CurrentLine", owner.ActualThemeVariant, out var found) && found is IBrush brush)
            context.FillRectangle(brush, new Rect(0, line.VisualTop - view.VerticalOffset, view.Bounds.Width, line.Height));
    }
}
