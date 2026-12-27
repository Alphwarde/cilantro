using Ilforge.Debug;

namespace Ilforge.Terminal;

/// <summary>Commands and live view for .NET programs.</summary>
sealed class DotNetShell : DebugShell
{
    readonly DotNetSession s;
    readonly Dictionary<string, string> last = [];
    int frame;

    public override IReadOnlyList<Command> Commands { get; }
    public override string Footer => "The code is decompiled, so names of local variables may differ from the original.";

    public DotNetShell(DotNetSession session, string arguments)
    {
        s = session;
        s.Arguments = arguments;
        Commands =
        [
            new(["start"], "[args]", "Run and stop at the first line", a => { SetArguments(a); Show(s.Run(true)); }),
            new(["run", "r"], "[args]", "Run until something stops it. Input: run < file", a => { SetArguments(a); Show(s.Run(false)); }),
            new(["continue", "c"], "", "Keep running", _ => Show(s.Continue()), true),
            new(["next", "n"], "", "Next line", _ => Show(s.Take(Step.Over)), true),
            new(["step", "s"], "", "Next line, into calls", _ => Show(s.Take(Step.Into)), true),
            new(["finish", "fin"], "", "Run until this method returns", _ => Show(s.Take(Step.Out))),
            new(["kill"], "", "End the program", _ => s.End()),
            new(["b", "break"], "place [if condition]", "Stop at Method, Type.Method, 0x06000003 or File.cs:12", Break),
            new(["bl"], "", "List breakpoints", _ => List()),
            new(["delete", "d"], "number", "Remove a breakpoint", a => { if (!int.TryParse(a, out var n) || !s.Delete(n)) throw new DebuggerException("There is no such breakpoint."); }),
            new(["context", "ctx"], "", "Show the live view again", _ => Context()),
            new(["locals"], "", "Variables in this method", _ => Locals()),
            new(["p"], "expression", "Work out a value, like key.Length or Secret[1] ^ 0x42", Print),
            new(["set"], "name = value", "Change a variable", Set),
            new(["bt"], "", "How it got here", _ => Trace(30)),
            new(["frame", "f"], "number", "Look at another method in the trace", a => { frame = int.TryParse(a, out var n) ? n : 0; Context(); }),
            new(["il"], "[lines]", "The IL around here", a => IL(int.TryParse(a, out var n) ? n : 12)),
            new(["list", "l"], "[Method or File.cs]", "Decompiled code", Source),
            new(["methods"], "[text]", "Find methods", Methods),
            new(["files"], "", "Decompiled files", _ => { foreach (var f in s.Copy.Files) Console.WriteLine(Ui.Clean(f)); }),
        ];
    }

    public override void Interrupt() => s.Interrupt();
    public override void Dispose() => s.Dispose();
    public override void Other(string line) => throw new DebuggerException($"There is no command '{line.Split(' ')[0]}' for .NET programs. Type help for the list.");

    void SetArguments(string a) => s.Arguments = Arguments(s.Arguments, a);

    public void Show(Stop stop)
    {
        frame = 0;
        TargetTerminal.CatchUp();
        var d = stop.Details;
        if (stop.Exited)
        {
            last.Clear();
            Console.WriteLine();
            Console.WriteLine(Ui.Good($"The program finished with exit code {(d.Get("exit-code") is { Length: > 0 } c ? c : "0")}."));
            return;
        }
        Context();
        if (stop.Reason == "breakpoint-hit") Console.WriteLine("Breakpoint");
        else if (stop.Reason == "exception-received") Console.WriteLine(Ui.Bad(Ui.Clean($"{(d.Get("exception-stage") == "unhandled" ? "Unhandled " : "")}{d.Get("exception-name")}: {d.Get("exception")}")));
        else if (stop.Reason is "signal-received" or "interrupted") Console.WriteLine("Paused");
        else if (stop.Reason is not ("end-stepping-range" or "entry-point-hit" or "")) Console.WriteLine(Ui.Clean(stop.Reason));
    }

    void Context()
    {
        var frames = s.Frames(30);
        if (frames.FirstOrDefault(f => f.Level == frame) is { } f)
        {
            if (s.Copy.Source(f.File) is { } lines && f.Line > 0)
            {
                Ui.Section($"code: {Ui.Clean(f.File)}:{f.Line}");
                Lines(lines, f.Line - 5, 11, f.Line);
                if (f.Token != 0) { Ui.Section("il"); IL(7); }
            }
            else Console.WriteLine(Ui.Dim("This is code outside the program, so there is nothing decompiled to show. finish returns to it."));
        }
        Ui.Section("variables");
        try { Locals(); } catch (DebuggerException) { Console.WriteLine(Ui.Dim("not available here")); }
        Ui.Section("trace");
        Trace(6);
        Console.WriteLine(Ui.Accent(new string('─', Ui.Width)));
    }

    static void Lines(string[] lines, int first, int count, int current)
    {
        for (int n = Math.Max(1, first); n < first + count && n <= lines.Length; n++)
            Console.WriteLine($"{(n == current ? Ui.Accent("▶") : " ")} {Ui.Dim($"{n,4}")}  {Ui.CSharp(lines[n - 1])}");
    }

    void IL(int count)
    {
        var f = s.Frames(30).FirstOrDefault(f => f.Level == frame) ?? throw new DebuggerException("There is no code here.");
        var (lines, current) = s.Copy.IL(f.Token, f.ILOffset, count / 3, count - count / 3 - 1);
        for (int i = 0; i < lines.Count; i++)
        {
            var text = $"{lines[i].OpCode,-10} {Ui.Cut(Ui.Clean(lines[i].Operand), Ui.Width - 24)}";
            Console.WriteLine($"{(i == current ? Ui.Accent("▶") : " ")} {Ui.Dim($"IL_{lines[i].Offset:X4}")}  {(i == current ? Ui.Bold(text) : text)}");
        }
    }

    void Locals()
    {
        var all = s.Locals(frame);
        if (all.Count == 0) Console.WriteLine(Ui.Dim("none"));
        foreach (var v in all)
        {
            bool changed = frame == 0 && last.TryGetValue(v.Name, out var old) && old != v.Value;
            if (frame == 0) last[v.Name] = v.Value;
            var name = Ui.Clean(v.Name);
            Console.WriteLine($"{(changed ? Ui.Changed(name) : Ui.Bold(name))} = {Value(v)}");
        }
    }

    static string Value(Variable v)
    {
        var text = Ui.Cut(Ui.Clean(v.Value.Replace("\n", "\\n")), 200);
        return text.StartsWith('"') ? Ui.Text(text) : text;
    }

    void Print(string a)
    {
        if (a == "") throw new DebuggerException("Use: p expression");
        var (value, children) = s.Evaluate(a, frame);
        Console.WriteLine($"{Value(value)}{Ui.Dim(value.Type == "" ? "" : "  " + Ui.Clean(value.Type))}");
        foreach (var c in children) Console.WriteLine($"  {Ui.Bold(Ui.Clean(c.Name))} = {Value(c)}");
    }

    void Set(string a)
    {
        if (a.StartsWith("args")) { s.Arguments = a[4..].Trim(); return; }
        int equals = a.IndexOf('=');
        if (equals < 1) throw new DebuggerException("Use: set name = value");
        s.Assign(a[..equals].Trim(), a[(equals + 1)..].Trim(), frame);
        Console.WriteLine($"{Ui.Clean(a[..equals].Trim())} = {Value(s.Evaluate(a[..equals].Trim(), frame).Value)}");
    }

    void Break(string a)
    {
        if (a == "") throw new DebuggerException("Use: b Method, or b File.cs:12");
        int condition = a.IndexOf(" if ");
        foreach (var b in s.Break(condition < 0 ? a : a[..condition].Trim(), condition < 0 ? null : a[(condition + 4)..].Trim())) Describe(b);
    }

    static void Describe(DotNetBreakpoint b) => Console.WriteLine($"Breakpoint {b.Number}: {Ui.Clean(b.File)}:{b.Line}{(b.Label == "" ? "" : "  " + Ui.Clean(b.Label))}{(b.Condition is null ? "" : "  if " + Ui.Clean(b.Condition))}");

    void List()
    {
        if (s.Breakpoints.Count == 0) Console.WriteLine("No breakpoints.");
        foreach (var b in s.Breakpoints) Describe(b);
    }

    void Trace(int most)
    {
        foreach (var f in s.Frames(most))
            Console.WriteLine($"{(f.Level == frame ? Ui.Accent("▶") : " ")} #{f.Level,-2} {Ui.Clean(f.Function == "" ? "?" : f.Function)}{Ui.Dim(f.Line > 0 ? $"  {Ui.Clean(f.File)}:{f.Line}" : "")}");
    }

    void Source(string a)
    {
        if (a == "")
        {
            var f = s.Frames(30).FirstOrDefault(f => f.Level == frame);
            if (f is null || s.Copy.Source(f.File) is not { } here) throw new DebuggerException("There is no decompiled code here.");
            Lines(here, f.Line - 15, 31, f.Line);
            return;
        }
        if (s.Copy.Files.FirstOrDefault(f => f.Replace('\\', '/') is var n && (n == a.Replace('\\', '/') || n.EndsWith("/" + a.Replace('\\', '/')))) is { } file) { Lines(s.Copy.Source(file)!, 1, int.MaxValue - 1, 0); return; }
        var m = s.Copy.Methods.FirstOrDefault(m => m.Name == a || $"{m.Type}.{m.Name}".EndsWith("." + a) || Numbers.Parse(a) == m.Token) ?? throw new DebuggerException($"No method or file called {a}.");
        Console.WriteLine(Ui.Dim($"{Ui.Clean(m.File)}:{m.Line}"));
        Lines(s.Copy.Source(m.File)!, m.Line - 3, 30, m.Line);
    }

    void Methods(string a)
    {
        var found = s.Copy.Methods.Where(m => $"{m.Type}.{m.Name}".Contains(a, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0) Console.WriteLine("None.");
        foreach (var m in found.Take(200)) Console.WriteLine($"{Ui.Dim($"0x{m.Token:x8}")}  {Ui.Clean($"{m.Type}.{m.Name}")}");
        if (found.Count > 200) Console.WriteLine($"…and {found.Count - 200} more. Add some text to narrow it down.");
    }
}
