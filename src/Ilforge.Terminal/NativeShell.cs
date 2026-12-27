using System.Text;
using Ilforge.Debug;

namespace Ilforge.Terminal;

/// <summary>Commands and live view for native programs.</summary>
sealed class NativeShell : DebugShell
{
    readonly NativeSession s;
    readonly Dictionary<string, ulong> last = [];
    int frame;

    public override IReadOnlyList<Command> Commands { get; }
    public override string Footer => "Every other command goes to GDB, so x/10gx $rsp, info functions, catch syscall and the rest all work.";

    public NativeShell(NativeSession session, string arguments)
    {
        s = session;
        s.Arguments = arguments;
        Commands =
        [
            new(["start"], "[args]", "Run and stop at main", a => { SetArguments(a); Show(s.Start()); }),
            new(["run", "r"], "[args]", "Run until something stops it. Input: run < file", a => { SetArguments(a); Show(s.Run()); }),
            new(["continue", "c"], "", "Keep running", _ => Show(s.Continue()), true),
            new(["next", "n"], "", "Next line, or instruction if there is no source", _ => Show(s.Take(Step.Over)), true),
            new(["step", "s"], "", "The same, but go into calls", _ => Show(s.Take(Step.Into)), true),
            new(["ni"], "", "Next instruction", _ => Show(s.Take(Step.InstructionOver)), true),
            new(["si"], "", "Next instruction, into calls", _ => Show(s.Take(Step.InstructionInto)), true),
            new(["finish", "fin"], "", "Run until this function returns", _ => Show(s.Take(Step.Out))),
            new(["kill"], "", "End the program", _ => s.Kill()),
            new(["b"], "place [if condition]", "Stop at a function, line or *address", a => Gdb("break " + a)),
            new(["bl"], "", "List breakpoints", _ => Gdb("info breakpoints")),
            new(["context", "ctx"], "", "Show the live view again", _ => Context()),
            new(["regs"], "", "Registers", _ => Registers()),
            new(["tele"], "[address] [count]", "Follow the pointers in memory", Telescope),
            new(["hexdump", "hd"], "address [bytes]", "Memory as hex and text", HexDump),
            new(["u"], "[address] [count]", "Disassemble", Disassemble),
            new(["bt"], "", "How it got here", _ => Trace(30)),
            new(["frame", "f"], "number", "Look at another function in the trace", a => { frame = Count(a, 0); s.SelectFrame(frame); Context(); }),
            new(["p"], "expression", "Work out a value", Print),
            new(["set"], "$rax = 5", "Change a register, variable or GDB setting", Set),
            new(["write"], "address \"text\" | hex", "Change memory", Write),
            new(["search"], "\"text\" | 0xnumber | hex", "Find something in memory", Search),
            new(["vmmap"], "[address or name]", "Memory layout", Maps),
            .. Shared(),
            new(["checksec"], "", "The program's protections", _ => CheckSec()),
            new(["got"], "", "Imported functions and where they point", _ => Got()),
            new(["canary"], "", "The stack canary", _ => Canary()),
            new(["pattern"], "create n | offset value", "Find how far into the input a crash is", PatternCommand),
        ];
    }

    protected override string ValueOf(string expression) => Ui.Clean(s.Evaluate(expression));
    protected override IEnumerable<string> BreakpointCommands() => s.BreakpointCommands();
    public override void Interrupt() => s.Interrupt();
    public override void Dispose() => s.Dispose();

    void SetArguments(string a) => s.Arguments = Arguments(s.Arguments, a);
    static int Count(string text, int otherwise) => text == "" ? otherwise : Numbers.Parse(text) is { } n and <= int.MaxValue ? (int)n : throw new DebuggerException($"'{text}' is not a number.");

    /// <summary>Splits "address count", where the address may contain spaces.</summary>
    static (string First, string Second) Split(string a)
    {
        int space = a.LastIndexOf(' ');
        return space > 0 && Numbers.Parse(a[(space + 1)..]) is not null && !"+-*/&|^(".Contains(a[..space].TrimEnd()[^1]) ? (a[..space].Trim(), a[(space + 1)..]) : (a, "");
    }

    public override void Other(string line) => Gdb(line);

    void Gdb(string line)
    {
        // Our own redirections have to be in place before GDB starts the target
        var text = s.Console(line);
        if (text != "") Console.Write(Ui.Clean(text, true));
        if (text != "" && !text.EndsWith('\n')) Console.WriteLine();
        if (s.TookOff) Show(s.WaitForStop());
        else s.Forget();
    }

    public void Show(Stop stop)
    {
        frame = 0;
        TargetTerminal.CatchUp();
        var d = stop.Details;
        if (stop.Exited)
        {
            last.Clear();
            Console.WriteLine();
            Console.WriteLine(stop.Reason == "exited-signalled"
                ? Ui.Bad($"The program was killed by {d.Get("signal-name")} ({d.Get("signal-meaning")}).")
                : Ui.Good($"The program finished with exit code {(d.Get("exit-code") is { Length: > 0 } code ? Convert.ToInt32(code, 8) : 0)}."));
            return;
        }
        Context();
        var why = stop.Reason switch
        {
            "breakpoint-hit" when d.Get("disp") == "del" => null, // our own, from start
            "breakpoint-hit" => $"Breakpoint {d.Get("bkptno")}",
            "signal-received" when d.Get("signal-name") == "SIGINT" => "Paused",
            "signal-received" => Ui.Bad($"{d.Get("signal-name")}: {d.Get("signal-meaning")}"),
            "function-finished" when d.Has("return-value") => "Returned " + Ui.Clean(d.Get("return-value")),
            "function-finished" => "Returned",
            "watchpoint-trigger" => $"{d["wpt"].Get("exp")} changed: {d["value"].Get("old")} → {d["value"].Get("new")}",
            "watchpoint-scope" => "The watched variable no longer exists",
            "end-stepping-range" or "" => null,
            var other => other,
        };
        if (why is not null) Console.WriteLine(why);
    }

    // ---------- the live view ----------

    void Context()
    {
        if (!s.Alive) throw new DebuggerException("The program is not running. Use start or run.");
        Registers();
        Code();
        Source();
        Ui.Section("stack");
        Pointers(s.Address("$sp"), 8);
        Watched();
        Ui.Section("trace");
        Trace(6);
        Console.WriteLine(Ui.Accent(new string('─', Ui.Width)));
    }

    void Registers()
    {
        Ui.Section("registers");
        foreach (var (name, value) in s.Registers())
        {
            bool changed = last.TryGetValue(name, out var old) && old != value;
            last[name] = value;
            var label = name.PadRight(7);
            Console.WriteLine($"{(changed ? Ui.Changed(label) : Ui.Bold(label))}{(name is "eflags" or "cpsr" ? Flags(name, value) : Describe(value))}");
        }
    }

    static string Flags(string name, ulong v)
    {
        (string, int)[] bits = name == "eflags" ? [("carry", 0), ("parity", 2), ("adjust", 4), ("zero", 6), ("sign", 7), ("trap", 8), ("direction", 10), ("overflow", 11)]
            : [("negative", 31), ("zero", 30), ("carry", 29), ("overflow", 28)];
        return $"0x{v:x} [" + string.Join(' ', bits.Select(b => (v >> b.Item2 & 1) == 1 ? Ui.Bold(b.Item1.ToUpperInvariant()) : Ui.Dim(b.Item1))) + "]";
    }

    /// <summary>A value, and what it leads to if it is an address.</summary>
    string Describe(ulong value)
    {
        var b = new StringBuilder(Address(value));
        var seen = new HashSet<ulong> { value };
        for (int depth = 0; depth < 5; depth++)
        {
            if (s.RegionOf(value) is not { } region) return b.Append(depth == 0 ? Ascii(value) : "").ToString();
            var symbol = s.Symbol(value);
            if (symbol != "") b.Append(Ui.Dim($" <{Ui.Clean(symbol)}>"));
            if (region is { Executable: true, Writable: false })
            {
                if (s.Disassemble(value, 1) is [var i]) b.Append(Ui.Dim("  " + Ui.Clean(i.Text)));
                return b.ToString();
            }
            var bytes = s.Read(value, 48);
            int length = bytes.TakeWhile(c => c is >= 32 and < 127 or 9 or 10 or 13).Count();
            bool pointer = s.ReadPointer(value) is { } inside && inside != 0 && s.RegionOf(inside) is not null;
            if (!pointer && length >= 3 && (length == bytes.Length || bytes[length] == 0 || length >= 8))
                return b.Append(" → " + Ui.Text("\"" + Encoding.ASCII.GetString(bytes, 0, length).Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + (length == bytes.Length ? "…" : "") + "\"")).ToString();
            if (s.ReadPointer(value) is not { } next) return b.ToString();
            b.Append(" → " + Address(next));
            if (!seen.Add(next)) return b.Append(Ui.Dim(" (loop)")).ToString();
            value = next;
        }
        return b.ToString();
    }

    string Ascii(ulong v)
    {
        var bytes = BitConverter.GetBytes(v).Take(s.PointerSize).ToArray();
        int n = bytes.TakeWhile(c => c is >= 32 and < 127).Count();
        return n >= 4 && bytes.Skip(n).All(c => c == 0) ? " " + Ui.Text($"\"{Encoding.ASCII.GetString(bytes, 0, n)}\"") : "";
    }

    string Address(ulong v)
    {
        var text = $"0x{v:x}";
        if (s.RegionOf(v) is not { } r) return text;
        return r.Name.StartsWith("[stack") ? Ui.Stack(text) : r.Name == "[heap]" ? Ui.Heap(text) : r.Executable ? Ui.Code(text) : Ui.Data(text);
    }

    void Code()
    {
        ulong pc = s.Address("$pc");
        Ui.Section(s.Symbol(pc) is { Length: > 0 } where ? "code: " + Ui.Clean(where) : "code");
        var all = s.Function(pc);
        int at = all.Select((i, n) => (i, n)).FirstOrDefault(x => x.i.Address == pc, (null!, -1)).Item2;
        var shown = at >= 0 ? all.Skip(Math.Max(0, at - 4)).Take(10).ToList() : [.. s.Disassemble(pc, 7)];
        if (shown.Count == 0) Console.WriteLine(Ui.Bad($"There is no code at 0x{pc:x}."));
        foreach (var i in shown) Print(i, pc);
    }

    void Print(Instruction i, ulong pc)
    {
        bool here = i.Address == pc;
        var offset = i.Function == "" ? "" : Ui.Clean($"<{Ui.Cut(i.Function, 24)}+{i.Offset}>");
        var text = Ui.Clean(i.Text);
        Console.WriteLine($"{(here ? Ui.Accent("▶") : " ")} {Ui.Dim($"0x{i.Address:x} {offset,-12}")}  {(here ? Ui.Bold(text) : text)}{(here ? Branch(i) : "")}");
    }

    /// <summary>Whether the jump about to run will be taken.</summary>
    string Branch(Instruction i)
    {
        if (s.Elf?.Machine is not ("x86" or "x86-64") || frame != 0) return "";
        var name = i.Text.Split(' ')[0];
        if (name[0] != 'j' || name == "jmp") return "";
        ulong f = s.Registers().First(r => r.Name == "eflags").Value;
        bool C = (f & 1) != 0, P = (f >> 2 & 1) != 0, Z = (f >> 6 & 1) != 0, S = (f >> 7 & 1) != 0, O = (f >> 11 & 1) != 0;
        bool? taken = name switch
        {
            "je" or "jz" => Z, "jne" or "jnz" => !Z, "js" => S, "jns" => !S, "jo" => O, "jno" => !O, "jp" or "jpe" => P, "jnp" or "jpo" => !P,
            "jb" or "jc" or "jnae" => C, "jae" or "jnc" or "jnb" => !C, "jbe" or "jna" => C || Z, "ja" or "jnbe" => !C && !Z,
            "jl" or "jnge" => S != O, "jge" or "jnl" => S == O, "jle" or "jng" => Z || S != O, "jg" or "jnle" => !Z && S == O, _ => null,
        };
        return taken is null ? "" : taken.Value ? Ui.Good("   ✓ jumps") : Ui.Bad("   ✗ does not jump");
    }

    void Source()
    {
        if (s.CurrentFrame() is not { Line: > 0 } f || !File.Exists(f.File)) return;
        Ui.Section($"source: {Ui.Clean(Path.GetFileName(f.File))}:{f.Line}");
        int n = Math.Max(1, f.Line - 2);
        foreach (var line in File.ReadLines(f.File).Skip(n - 1).Take(5))
        {
            Console.WriteLine($"{(n == f.Line ? Ui.Accent("▶") : " ")} {Ui.Dim($"{n,4}")}  {Ui.CSharp(line)}");
            n++;
        }
    }

    void Trace(int most)
    {
        foreach (var f in s.Frames(most))
            Console.WriteLine($"{(f.Level == frame ? Ui.Accent("▶") : " ")} #{f.Level,-2} {Address(f.Address)} {Ui.Clean(f.Function == "" ? "?" : f.Function)}{Ui.Dim(f.Line > 0 ? $"  {Ui.Clean(Path.GetFileName(f.File))}:{f.Line}" : f.Module != "" ? "  " + Ui.Clean(Path.GetFileName(f.Module)) : "")}");
    }

    // ---------- commands ----------

    void Pointers(ulong address, int count)
    {
        var registers = s.Registers().Where(r => r.Name is not ("eflags" or "cpsr")).ToLookup(r => r.Value, r => r.Name);
        for (int i = 0; i < count; i++)
        {
            ulong at = address + (ulong)(i * s.PointerSize);
            if (s.ReadPointer(at) is not { } value) { Console.WriteLine(Ui.Bad($"0x{at:x} can't be read.")); return; }
            var names = string.Join(", ", registers[at]);
            Console.WriteLine($"{Address(at)}{Ui.Dim($"+{i * s.PointerSize:x3}")}  {Describe(value)}{(names == "" ? "" : Ui.Accent("  ← " + names))}");
        }
    }

    void Telescope(string a)
    {
        var (address, count) = Split(a);
        Pointers(address == "" ? s.Address("$sp") : s.Address(address), Math.Min(Count(count, 16), 1024));
    }

    void HexDump(string a)
    {
        if (a == "") throw new DebuggerException("Use: hexdump address [bytes]");
        var (address, count) = Split(a);
        ulong at = s.Address(address);
        var bytes = s.Read(at, Math.Clamp(Count(count, 128), 1, 1 << 20));
        if (bytes.Length == 0) throw new DebuggerException($"0x{at:x} can't be read.");
        Ui.HexDump(at, bytes);
    }

    void Disassemble(string a)
    {
        var (address, count) = Split(a);
        ulong at = s.Address(address == "" ? "$pc" : address), pc = s.Address("$pc");
        var list = s.Disassemble(at, Math.Min(Count(count, 12), 10000));
        if (list.Count == 0) throw new DebuggerException($"There is no code at 0x{at:x}.");
        foreach (var i in list) Print(i, pc);
    }

    void Print(string a)
    {
        if (a == "") throw new DebuggerException("Use: p expression");
        if (a.StartsWith('/')) { Gdb("print" + a); return; }
        var text = s.Evaluate(a);
        Console.WriteLine(Ui.Clean(text) + (s.Alive && Numbers.Parse(text) is { } v && text.StartsWith("0x") && s.RegionOf(v) is not null ? Ui.Dim("   ") + Describe(v) : ""));
    }

    void Set(string a)
    {
        // Changing the target needs an =, GDB's own settings don't
        if (a.Contains('=') && !a.StartsWith("args") && !a.StartsWith("env")) { s.Evaluate(a.StartsWith("var ") ? a[4..] : a); s.Forget(); }
        else if (a.StartsWith("args")) s.Arguments = a[4..].Trim();
        else Gdb("set " + a);
    }

    static byte[] Bytes(string text)
    {
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') return Encoding.UTF8.GetBytes(text[1..^1].Replace("\\n", "\n").Replace("\\0", "\0"));
        var hex = text.Replace(" ", "");
        try { return hex.Length > 0 ? Convert.FromHexString(hex) : throw new FormatException(); }
        catch (FormatException) { throw new DebuggerException("Give text in quotes, or bytes in hex like 90 90 c3."); }
    }

    void Write(string a)
    {
        int space = a.IndexOf(' ');
        if (space < 0) throw new DebuggerException("Use: write address \"text\", or write address 90 90 c3");
        ulong at = s.Address(a[..space]);
        var bytes = Bytes(a[space..].Trim());
        s.Write(at, bytes);
        Console.WriteLine($"Wrote {bytes.Length} bytes to 0x{at:x}.");
    }

    void Search(string a)
    {
        byte[] what;
        if (a.StartsWith("0x") && Numbers.Parse(a) is { } n)
        {
            what = BitConverter.GetBytes(n)[..(n > uint.MaxValue ? s.PointerSize : 4)];
            if (!s.LittleEndian) Array.Reverse(what);
        }
        else what = Bytes(a);
        int count = 0;
        foreach (var hit in s.Search(what))
        {
            if (++count > 100) { Console.WriteLine("Only the first 100 are shown."); return; }
            var r = s.RegionOf(hit);
            Console.WriteLine($"{Address(hit)}  {Ui.Dim(r?.Access + " " + Ui.Clean(Path.GetFileName(r?.Name ?? "")))}  {Ui.Text(string.Concat(s.Read(hit, 32).Select(b => b is >= 32 and < 127 ? (char)b : '.')))}");
        }
        if (count == 0) Console.WriteLine("Not found.");
    }

    void Maps(string a)
    {
        ulong? address = null;
        if (a != "") try { address = s.Address(a); } catch (DebuggerException) { }
        var list = s.Maps().Where(m => a == "" || address is { } x && m.Contains(x) || m.Name.Contains(a)).ToList();
        if (list.Count == 0) throw new DebuggerException("Nothing is mapped there.");
        Console.WriteLine(Ui.Dim($"{"start",-18} {"end",-18} {"size",9}  access  name"));
        foreach (var m in list)
        {
            var line = $"{$"0x{m.Start:x}",-18} {$"0x{m.End:x}",-18} {$"0x{m.End - m.Start:x}",9}  {m.Access}    {Ui.Clean(m.Name)}{(address is { } x && m.Contains(x) ? $"  (+0x{x - m.Start:x})" : "")}";
            Console.WriteLine(m.Executable && m.Writable ? Ui.Bad(line) : m.Executable ? Ui.Code(line) : m.Name.StartsWith("[stack") ? Ui.Stack(line) : m.Name == "[heap]" ? Ui.Heap(line) : line);
        }
    }

    void CheckSec()
    {
        var e = s.Elf ?? throw new DebuggerException("There is no program file to check.");
        void Row(string name, bool good, string text) => Console.WriteLine($"{name,-10} {(good ? Ui.Good(text) : Ui.Bad(text))}");
        Console.WriteLine($"{"File",-10} {e.Machine}, {e.Bits}-bit{(e.Static ? ", static" : "")}{(e.Stripped ? ", stripped" : "")}");
        Row("RELRO", e.Relro == "full", e.Relro);
        Row("Canary", e.Canary, e.Canary ? "found" : "none");
        Row("NX", e.Nx, e.Nx ? "on" : "off: the stack can run code");
        Row("PIE", e.Pie, e.Pie ? "on" : "off: always loads at the same address");
        Row("Fortify", e.Fortified > 0, e.Fortified > 0 ? $"{e.Fortified} functions" : "none");
        if (e.RunPath is not null) Row("RunPath", false, Ui.Clean(e.RunPath));
    }

    void Got()
    {
        var e = s.Elf ?? throw new DebuggerException("There is no program file to check.");
        ulong start = e.Pie ? s.LoadAddress() ?? 0 : 0;
        if (e.Imports.Count == 0) Console.WriteLine("Nothing is imported.");
        foreach (var (slot, name) in e.Imports)
            Console.WriteLine($"{Address(start + slot)}  {Ui.Clean(name),-28} {(s.ReadPointer(start + slot) is { } v ? Describe(v) : "")}");
    }

    void Canary()
    {
        var c = s.Canary() ?? throw new DebuggerException("The canary could not be found.");
        Console.WriteLine($"0x{c:x}");
        if (s.Elf is { Canary: false }) Console.WriteLine(Ui.Dim("The program itself doesn't use it, but the libraries do."));
    }

    void PatternCommand(string a)
    {
        var p = a.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (p is ["create", var length]) Console.WriteLine(Pattern.Create(Math.Clamp(Count(length, 0), 0, 1 << 20), s.PointerSize));
        else if (p is ["offset", var value])
        {
            if (!value.All(char.IsAsciiLetterOrDigit)) value = $"0x{s.Address(value):x}";
            int at = Pattern.Offset(value, s.PointerSize, s.LittleEndian);
            Console.WriteLine(at < 0 ? "That is not part of the pattern." : $"{at}");
        }
        else throw new DebuggerException("Use: pattern create 200, or pattern offset $rsp");
    }
}
