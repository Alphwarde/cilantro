// Runs until its input ends, so there is something to attach to
using System.Runtime.CompilerServices;

namespace Ticker;

enum Mood { Calm, Busy = 5 }
[Flags] enum Access { None, Read = 1, Write = 2 }

struct Spot(int x, int y)
{
    public int X = x, Y = y;
    public readonly int Sum => X + Y;
}

abstract class Animal
{
    public string Name { get; set; } = "";
    public abstract int Legs { get; }
    public virtual string Speak(int times) => Name + times;
}

sealed class Dog : Animal
{
    public static int Count = 1;
    public override int Legs => 4;
    public int Bad => throw new InvalidOperationException("no bones");
    public Dog? Friend;
}

sealed class Holder<T>(T item)
{
    public T Item = item;
    public T Get() => Item;
}

static class Program
{
    static int total;

    static async Task Main(string[] args)
    {
        Console.WriteLine($"ready {Environment.ProcessId}");
        _ = Task.Run(() => { while (Console.In.ReadLine() is not null) { } Environment.Exit(3); });
        for (int round = 1; ; round++)
        {
            Tick(round);
            await Wait(round);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Tick(int round)
    {
        var dog = new Dog { Name = "Rex", Friend = new Dog { Name = "Max" } };
        var spot = new Spot(round, 2);
        var words = new List<string> { "one", "two", "three" };
        var ages = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
        int[,] grid = { { 1, 2, 3 }, { 4, 5, 6 } };
        int? some = 7, none = null;
        var mood = Mood.Busy;
        var access = Access.Read | Access.Write;
        decimal price = 12.50m;
        var when = new DateTime(2024, 5, 6, 7, 8, 9);
        object boxed = 42;
        var holder = new Holder<string>("held");
        char letter = 'x';
        total += dog.Legs + spot.Sum + words.Count + ages.Count + grid[1, 1] + (some ?? 0) + (none ?? 0) + (int)mood + (int)access + (int)price + when.Day + (int)boxed + holder.Get().Length + letter;
        int twice = Twice(round);
        Func<int, int> add = n => n + twice;
        total += add(round);
        try { Fail(round); }
        catch (FormatException) { total++; }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Twice(int n)
    {
        int result = n * 2;
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Fail(int round)
    {
        if (round % 2 == 0) throw new FormatException($"round {round}");
    }

    static async Task<int> Wait(int round)
    {
        int before = round * 10;
        await Task.Delay(100);
        int after = before + 1;
        return after;
    }
}
