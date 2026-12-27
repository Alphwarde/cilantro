// A debugging target with its own library, a handled exception and a second thread
namespace Demo;

static class Program
{
    static int Main()
    {
        int nine = Shared.Tools.Triple(3);
        try { int.Parse("abc"); }
        catch (FormatException) { Console.WriteLine("handled"); }
        var worker = new Thread(Work) { Name = "worker" };
        worker.Start();
        Thread.Sleep(300);
        Meet(nine);
        worker.Join();
        return 0;
    }

    static void Work()
    {
        int inside = 77;
        Thread.Sleep(1500);
        Console.WriteLine(inside);
    }

    static void Meet(int value) => Console.WriteLine(value);
}
