// A target for editing: generics, interfaces, a struct, a property, an event, a constant and an exception handler
namespace Shapes;

public static class Program
{
    public const int Answer = 42;

    public static void Main()
    {
        IShape[] shapes = [new Square(3), new Circle { Radius = 2 }];
        foreach (var s in shapes) Console.WriteLine(s.Describe());
        var pair = new Pair<int> { First = 1, Second = 2 };
        Console.WriteLine(pair.Swap().First);
        var point = new Point(1, 2);
        point.Move(10);
        Console.WriteLine(point);
        Console.WriteLine(Shared.Tools.Triple(Answer));
        Console.WriteLine(Safe("x"));
        var counter = new Counter();
        counter.Changed += n => Console.WriteLine("changed " + n);
        counter.Raise();
    }

    static int Safe(string text)
    {
        try { return int.Parse(text); }
        catch (FormatException) { return -1; }
    }
}

public interface IShape
{
    double Area { get; }
    string Describe() => $"{GetType().Name} {Area:0}";
}

public class Square(double side) : IShape
{
    public virtual double Area => side * side;
    public override string ToString() => "square";
}

[Obsolete("old")]
public sealed class Circle : Square, IShape
{
    public Circle() : base(1) { }
    public double Radius { get; set; }
    public override double Area => 3 * Radius * Radius;
}

public class Pair<T>
{
    public T First = default!, Second = default!;
    public Pair<T> Swap() => new() { First = Second, Second = First };
}

public struct Point(int x, int y)
{
    public int X = x, Y = y;
    public void Move(int by) { X += by; Y += by; }
    public override readonly string ToString() => $"{X},{Y}";
}

public class Counter
{
    int count;
    public event Action<int>? Changed;
    public void Raise() { count++; Changed?.Invoke(count); }
}
