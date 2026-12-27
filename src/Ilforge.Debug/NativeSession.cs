using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Ilforge.Debug;

public sealed record MapRegion(ulong Start, ulong End, string Access, ulong Offset, string Name)
{
    public bool Contains(ulong a) => a >= Start && a < End;
    public bool Executable => Access.Contains('x');
    public bool Writable => Access.Contains('w');
}

public sealed record Instruction(ulong Address, string Text, string Function, int Offset);
public sealed record Frame(int Level, ulong Address, string Function, string File, int Line, string Module);

/// <summary>Debugs native programs through GDB.</summary>
public sealed class NativeSession : IDisposable
{
    [DllImport("libc")] static extern int kill(int pid, int signal);

    readonly MiClient gdb;
    readonly Dictionary<ulong, string> symbols = [];
    List<MapRegion>? maps;
    string[]? registerNames;
    volatile int pid;

    public string? Program { get; }
    public Elf? Elf { get; private set; }
    public int Pid => pid;
    public bool Alive => pid != 0;
    public int PointerSize { get; private set; } = 8;
    public bool LittleEndian => Elf?.LittleEndian ?? true;
    public string Arguments { get; set; } = "";

    public NativeSession(string? program)
    {
        Program = program;
        try { gdb = new("gdb", ["-nx", "-q", "--interpreter=mi3"], new Dictionary<string, string> { ["SHELL"] = "/bin/sh" }); }
        catch (System.ComponentModel.Win32Exception) { throw new DebuggerException("setsid is missing. Install the util-linux package."); }
        gdb.News += r =>
        {
            if (r.Class == "thread-group-started") pid = r.Values.Int("pid");
            if (r.Class == "thread-group-exited") pid = 0;
        };
        try { gdb.Send("-gdb-set confirm off"); }
        catch (DebuggerException) { throw new DebuggerException("GDB is needed for native programs. Install it with your package manager, for example: sudo apt install gdb"); }
        foreach (var s in new[] { "pagination off", "width 0", "height 0", "disassembly-flavor intel", "debuginfod enabled off", "print asm-demangle on", "breakpoint pending on" })
            try { gdb.Send("-gdb-set " + s); } catch (DebuggerException) { } // not every GDB build knows every setting
        // GDB adds these, which would move the stack compared with a normal run
        Console("unset environment LINES");
        Console("unset environment COLUMNS");
        if (Environment.GetEnvironmentVariable("SHELL") is { } shell) Console("set environment SHELL " + shell);
        if (program is not null)
        {
            gdb.Send("-file-exec-and-symbols " + MiClient.Quote(program));
            Elf = new Elf(program);
            PointerSize = Elf.Bits / 8;
        }
    }

    /// <summary>Runs any GDB command and returns what it prints. Check TookOff afterwards: it may have started the target.</summary>
    public string Console(string command)
    {
        TargetTerminal.Lend(); // it may start the target
        try { return gdb.Send("-interpreter-exec console " + MiClient.Quote(command), 600).Console; }
        finally { if (!TookOff) TargetTerminal.TakeBack(); }
    }

    /// <summary>True if the last command made the target run, so its stop has to be waited for.</summary>
    public bool TookOff => gdb.Running || gdb.StopWaiting;

    /// <summary>The breakpoints as commands that set them again.</summary>
    public IEnumerable<string> BreakpointCommands()
    {
        foreach (var (_, b) in gdb.Send("-break-list").Values["BreakpointTable"]["body"].Items)
        {
            if (b.Get("disp") == "del" || b.Get("original-location") is not { Length: > 0 } place) continue;
            var type = b.Get("type");
            var command = type switch { "breakpoint" => "break", "hw breakpoint" => "hbreak", _ => null };
            if (command is not null) yield return $"{command} {place}{(b.Has("cond") ? " if " + b.Get("cond") : "")}";
        }
    }

    // ---------- running ----------

    public Stop Run()
    {
        PrepareRun();
        return Go("-exec-run");
    }

    /// <summary>Runs to main, or to the program's entry point if main can't be found.</summary>
    public Stop Start()
    {
        PrepareRun();
        ulong? main = null;
        try { main = Numbers.Parse(gdb.Send("-data-evaluate-expression " + MiClient.Quote("(void*)&main")).Values.Get("value")); } catch (DebuggerException) { }
        if (main is not null)
        {
            gdb.Send("-break-insert -t main");
            return Go("-exec-run");
        }

        gdb.ForgetStops();
        Console("starti");
        var stop = WaitForStop();
        if (stop.Exited || Elf is null) return stop;
        ulong entry = Elf.Entry + (Elf.Pie ? LoadAddress() ?? 0 : 0);
        gdb.Send($"-break-insert -t *0x{entry:x}");
        stop = Go("-exec-continue");
        if (stop.Exited || Elf.Static) return stop;
        // A stripped program still has to hand main to the C library
        try
        {
            gdb.Send("-break-insert -t *__libc_start_main");
            stop = Go("-exec-continue");
            if (stop.Exited) return stop;
            var where = Elf.Machine switch { "x86-64" => "$rdi", "ARM64" => "$x0", "x86" => "*(unsigned int*)($esp+4)", "ARM" => "$r0", _ => null };
            if (where is null) return stop;
            var address = Numbers.Parse(Evaluate($"(unsigned long){where}"));
            gdb.Send($"-break-insert -t *0x{address:x}");
            return Go("-exec-continue");
        }
        catch (DebuggerException) { return stop; }
    }

    void PrepareRun()
    {
        if (Program is null) throw new DebuggerException("There is no program file to run. Start with: coriander <program>");
        if (Alive) Kill();
        Console($"set args {TargetTerminal.Redirections()} {Arguments}");
    }

    public Stop Continue() => Go("-exec-continue");

    public Stop Take(Step step)
    {
        NeedTarget();
        bool lines = step is Step.Into or Step.Over && CurrentFrame() is { Line: > 0 };
        return Go(step switch
        {
            Step.Into when lines => "-exec-step",
            Step.Over when lines => "-exec-next",
            Step.Out => "-exec-finish",
            Step.Into or Step.InstructionInto => "-exec-step-instruction",
            _ => "-exec-next-instruction",
        });
    }

    Stop Go(string command)
    {
        if (command != "-exec-run") NeedTarget();
        gdb.ForgetStops();
        TargetTerminal.Lend();
        try { gdb.Send(command, 600); }
        catch { TargetTerminal.TakeBack(); throw; }
        return WaitForStop();
    }

    public Stop WaitForStop()
    {
        var r = gdb.WaitForStop();
        TargetTerminal.TakeBack();
        if (r is null) throw new DebuggerException("GDB closed unexpectedly.");
        Forget();
        var reason = r.Values.Get("reason");
        if (reason.StartsWith("exited")) pid = 0;
        return new(reason, reason.StartsWith("exited"), r.Values);
    }

    /// <summary>Drops what was remembered about memory. Call after anything that may have changed the target.</summary>
    public void Forget() { maps = null; symbols.Clear(); }

    public void Interrupt() { if (pid is > 0 and var p) _ = kill(p, 2); }
    public void Kill() { if (Alive) { Console("kill"); pid = 0; Forget(); } }

    public void Attach(int target)
    {
        gdb.ForgetStops();
        try { gdb.Send($"-target-attach {target}"); }
        catch (DebuggerException e) when (e.Message.Contains("ptrace") || e.Message.Contains("not permitted"))
        {
            throw new DebuggerException("Linux only lets you attach to programs you started from here. Run coriander with sudo to attach to this one.");
        }
        pid = target;
        if (gdb.Running || gdb.StopWaiting) WaitForStop();
        try { if (new FileInfo($"/proc/{target}/exe").ResolveLinkTarget(true) is { } exe) { Elf = new Elf($"/proc/{target}/exe"); PointerSize = Elf.Bits / 8; } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Forget();
    }

    void NeedTarget() { if (!Alive) throw new DebuggerException("The program is not running. Use start or run."); }

    // ---------- looking ----------

    public string Evaluate(string expression) => gdb.Send("-data-evaluate-expression " + MiClient.Quote(expression)).Values.Get("value");

    /// <summary>The value of an expression as an address or number.</summary>
    public ulong Address(string expression)
    {
        if (Numbers.Parse(expression) is { } n) return n;
        string value;
        try { value = Evaluate($"(unsigned long)({expression})"); }
        catch (DebuggerException) { value = Evaluate($"(unsigned long)&({expression})"); }
        return Numbers.Parse(value) ?? throw new DebuggerException($"'{expression}' is not an address.");
    }

    public IReadOnlyList<(string Name, ulong Value)> Registers()
    {
        NeedTarget();
        registerNames ??= [.. gdb.Send("-data-list-register-names").Values["register-names"].Items.Select(i => i.Value.Text)];
        string[] wanted = Elf?.Machine switch
        {
            "x86-64" => ["rax", "rbx", "rcx", "rdx", "rsi", "rdi", "rbp", "rsp", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "rip", "eflags"],
            "x86" => ["eax", "ebx", "ecx", "edx", "esi", "edi", "ebp", "esp", "eip", "eflags"],
            "ARM64" => [.. Enumerable.Range(0, 31).Select(i => $"x{i}"), "sp", "pc", "cpsr"],
            _ => [.. registerNames.Where(n => n != "").Take(34)],
        };
        var numbers = wanted.Select(w => Array.IndexOf(registerNames, w)).Where(i => i >= 0).ToArray();
        return [.. gdb.Send("-data-list-register-values x " + string.Join(' ', numbers)).Values["register-values"].Items
            .Select(i => (registerNames[i.Value.Int("number")], Numbers.Parse(i.Value.Get("value"))))
            .Where(r => r.Item2 is not null).Select(r => (r.Item1, r.Item2!.Value))];
    }

    public Frame? CurrentFrame()
    {
        if (!Alive) return null;
        try { return ToFrame(gdb.Send("-stack-info-frame").Values["frame"]); }
        catch (DebuggerException) { return null; }
    }

    public IReadOnlyList<Frame> Frames(int most)
    {
        NeedTarget();
        try { return [.. gdb.Send($"-stack-list-frames 0 {most - 1}").Values["stack"].Items.Select(i => ToFrame(i.Value))]; }
        catch (DebuggerException) { return []; }
    }

    static Frame ToFrame(MiValue f) => new(f.Int("level"), f.Address("addr"), f.Get("func"), f.Get("fullname") is { Length: > 0 } full ? full : f.Get("file"), f.Int("line"), f.Get("from"));

    public void SelectFrame(int level) { NeedTarget(); gdb.Send($"-stack-select-frame {level}"); }

    public IReadOnlyList<MapRegion> Maps()
    {
        if (maps is not null) return maps;
        NeedTarget();
        var list = new List<MapRegion>();
        foreach (var line in File.ReadLines($"/proc/{pid}/maps"))
        {
            var p = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
            var range = p[0].Split('-');
            ulong Hex(string s) => ulong.Parse(s, NumberStyles.AllowHexSpecifier);
            list.Add(new(Hex(range[0]), Hex(range[1]), p[1], Hex(p[2]), p.Length > 5 ? p[5].Trim() : ""));
        }
        return maps = list;
    }

    public MapRegion? RegionOf(ulong address) => Maps().FirstOrDefault(m => m.Contains(address));

    /// <summary>Where the program itself was loaded.</summary>
    public ulong? LoadAddress()
    {
        var file = new FileInfo($"/proc/{pid}/exe").LinkTarget;
        return Maps().Where(m => m.Name == file).Select(m => (ulong?)(m.Start - m.Offset)).FirstOrDefault();
    }

    /// <summary>Reads memory. Returns fewer bytes if part of it isn't readable.</summary>
    public byte[] Read(ulong address, int length)
    {
        NeedTarget();
        try
        {
            var first = gdb.Send($"-data-read-memory-bytes 0x{address:x} {length}").Values["memory"].Items.FirstOrDefault().Value;
            return first is null || first.Address("begin") != address ? [] : Convert.FromHexString(first.Get("contents"));
        }
        catch (DebuggerException) { return []; }
    }

    public ulong? ReadPointer(ulong address)
    {
        var b = Read(address, PointerSize);
        if (b.Length < PointerSize) return null;
        if (PointerSize == 4) return LittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
        return LittleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(b) : BinaryPrimitives.ReadUInt64BigEndian(b);
    }

    public void Write(ulong address, byte[] bytes)
    {
        NeedTarget();
        gdb.Send($"-data-write-memory-bytes 0x{address:x} {Convert.ToHexStringLower(bytes)}");
        Forget();
    }

    /// <summary>"main+4", or "" if nothing is known about the address.</summary>
    public string Symbol(ulong address)
    {
        if (symbols.TryGetValue(address, out var known)) return known;
        string text;
        try { text = Console($"info symbol 0x{address:x}").Trim(); } catch (DebuggerException) { text = ""; }
        text = text.StartsWith("No symbol") ? "" : text.Split(" in section ")[0].Replace(" + ", "+");
        return symbols[address] = text;
    }

    /// <summary>Instructions from an address on.</summary>
    public IReadOnlyList<Instruction> Disassemble(ulong address, int count)
    {
        NeedTarget();
        if (RegionOf(address) is not { } region) return [];
        ulong end = Math.Min(region.End, address + (ulong)count * 15);
        try { return [.. Instructions($"-data-disassemble -s 0x{address:x} -e 0x{end:x} -- 0").Take(count)]; }
        catch (DebuggerException) { return []; }
    }

    /// <summary>The whole function around an address, or nothing if GDB doesn't know where it starts.</summary>
    public IReadOnlyList<Instruction> Function(ulong address)
    {
        NeedTarget();
        try { return Instructions($"-data-disassemble -a 0x{address:x} -- 0"); }
        catch (DebuggerException) { return []; }
    }

    List<Instruction> Instructions(string command) =>
        [.. gdb.Send(command).Values["asm_insns"].Items.Select(i => new Instruction(i.Value.Address("address"), i.Value.Get("inst").Replace('\t', ' '), i.Value.Get("func-name"), i.Value.Int("offset")))];

    /// <summary>The value that guards the stack, read from where the kernel put it. Null if it can't be found.</summary>
    public ulong? Canary()
    {
        NeedTarget();
        var aux = File.ReadAllBytes($"/proc/{pid}/auxv");
        for (int i = 0; i + 2 * PointerSize <= aux.Length; i += 2 * PointerSize)
        {
            ulong Word(int o) => PointerSize == 8 ? BitConverter.ToUInt64(aux, o) : BitConverter.ToUInt32(aux, o);
            if (Word(i) == 25) return ReadPointer(Word(i + PointerSize)) & ~0xffUL; // AT_RANDOM; the lowest byte is always 0
        }
        return null;
    }

    /// <summary>Finds bytes in all readable memory.</summary>
    public IEnumerable<ulong> Search(byte[] what)
    {
        const int chunk = 1 << 20;
        foreach (var m in Maps().Where(m => m.Access[0] == 'r' && m.Name is not ("[vvar]" or "[vvar_vclock]" or "[vsyscall]")))
            for (ulong at = m.Start; at < m.End; at += chunk)
            {
                var bytes = Read(at, (int)Math.Min(m.End - at, (ulong)(chunk + what.Length - 1)));
                for (int i = 0; ;)
                {
                    int hit = bytes.AsSpan(i).IndexOf(what);
                    if (hit < 0 || i + hit >= chunk) break;
                    yield return at + (ulong)(i + hit);
                    i += hit + 1;
                }
            }
    }

    public void Dispose() => gdb.Dispose();
}
