using System.Buffers.Binary;
using System.Text;

namespace Ilforge.Debug;

/// <summary>Reads what the debugger needs from a Linux program file: protections, entry point and imported functions.</summary>
public sealed class Elf
{
    readonly byte[] data;
    readonly bool wide, little;

    public int Bits => wide ? 64 : 32;
    public bool LittleEndian => little;
    public string Machine { get; }
    public ulong Entry { get; }
    public bool Pie { get; }
    public bool Nx { get; }
    public string Relro { get; } = "none";
    public bool Canary { get; }
    public int Fortified { get; }
    public bool Stripped { get; }
    public bool Static { get; }
    public string? RunPath { get; }
    /// <summary>Slots the loader fills with addresses of imported functions and data. Relative to the load address if Pie.</summary>
    public IReadOnlyList<(ulong Slot, string Name)> Imports { get; }

    public static bool IsElf(string path)
    {
        using var f = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        return f.ReadAtLeast(magic, 4, false) == 4 && magic.SequenceEqual("\u007fELF"u8);
    }

    public Elf(string path)
    {
        data = File.ReadAllBytes(path);
        if (data.Length < 52 || !data.AsSpan(0, 4).SequenceEqual("\u007fELF"u8)) throw new DebuggerException("Not a Linux program (ELF) file.");
        wide = data[4] == 2;
        little = data[5] == 1;
        try
        {
            int type = U16(16), machine = U16(18);
            Machine = machine switch { 3 => "x86", 62 => "x86-64", 40 => "ARM", 183 => "ARM64", 8 => "MIPS", 243 => "RISC-V", 20 => "PowerPC", 21 => "PowerPC64", _ => $"machine {machine}" };
            Entry = Word(24);

            var segments = new List<(uint Type, uint Flags, ulong Offset, ulong Address, ulong Size)>();
            ulong ph = Word(wide ? 32 : 28);
            int phSize = U16(wide ? 54 : 42), phCount = U16(wide ? 56 : 44);
            for (int i = 0; i < phCount; i++)
            {
                int p = checked((int)ph + i * phSize);
                segments.Add(wide
                    ? (U32(p), U32(p + 4), Word(p + 8), Word(p + 16), Word(p + 32))
                    : (U32(p), U32(p + 24), Word(p + 4), Word(p + 8), Word(p + 16)));
            }

            var stack = segments.Where(s => s.Type == 0x6474e551).ToList();
            Nx = stack.Count > 0 && (stack[0].Flags & 1) == 0;
            bool dynamicLinker = segments.Any(s => s.Type == 3), now = false, pieFlag = false;
            ulong runPath = 0, strings = 0;
            var dynamic = segments.FirstOrDefault(s => s.Type == 2);
            for (ulong o = dynamic.Offset; dynamic.Size > 0 && o + (ulong)(wide ? 16 : 8) <= dynamic.Offset + dynamic.Size; o += (ulong)(wide ? 16 : 8))
            {
                ulong tag = Word((int)o), value = Word((int)o + (wide ? 8 : 4));
                if (tag == 0) break;
                if (tag == 5) strings = value;
                if (tag is 15 or 29) runPath = value;
                if (tag == 24 || tag == 30 && (value & 8) != 0 || tag == 0x6ffffffb && (value & 1) != 0) now = true;
                if (tag == 0x6ffffffb && (value & 0x08000000) != 0) pieFlag = true;
            }
            Static = !dynamicLinker;
            Pie = type == 3 && (dynamicLinker || pieFlag);
            if (segments.Any(s => s.Type == 0x6474e552)) Relro = now ? "full" : "partial";
            if (runPath != 0 && FileOffset(strings) is { } so) RunPath = Text(so + (int)runPath);

            int? FileOffset(ulong address)
            {
                foreach (var s in segments)
                    if (s.Type == 1 && address >= s.Address && address < s.Address + s.Size) return (int)(address - s.Address + s.Offset);
                return null;
            }

            // Sections: symbols and relocations
            var sections = new List<(uint Type, ulong Offset, ulong Size, uint Link, ulong Each)>();
            ulong sh = Word(wide ? 40 : 32);
            int shSize = U16(wide ? 58 : 46), shCount = sh == 0 ? 0 : U16(wide ? 60 : 48);
            for (int i = 0; i < shCount; i++)
            {
                int p = checked((int)sh + i * shSize);
                sections.Add(wide
                    ? (U32(p + 4), Word(p + 24), Word(p + 32), U32(p + 40), Word(p + 56))
                    : (U32(p + 4), Word(p + 16), Word(p + 20), U32(p + 24), Word(p + 36)));
            }
            Stripped = !sections.Any(s => s.Type == 2);
            var names = new HashSet<string>();
            foreach (var s in sections.Where(s => s.Type is 2 or 11 && s.Each > 0))
                for (ulong i = 0; i < s.Size / s.Each; i++) names.Add(Symbol(s, i));
            Canary = names.Any(n => n is "__stack_chk_fail" or "__stack_chk_fail_local" or "__intel_security_cookie");
            Fortified = names.Count(n => n.StartsWith("__") && n.EndsWith("_chk") && n != "__stack_chk_fail");

            var imports = new List<(ulong, string)>();
            foreach (var s in sections.Where(s => s.Type is 4 or 9 && s.Each > 0 && s.Link < sections.Count))
                for (ulong i = 0; i < s.Size / s.Each; i++)
                {
                    int p = checked((int)(s.Offset + i * s.Each));
                    ulong info = Word(p + (wide ? 8 : 4)), symbol = wide ? info >> 32 : info >> 8, kind = wide ? info & 0xffffffff : info & 0xff;
                    bool fills = Machine is "x86" or "x86-64" ? kind is 6 or 7 : Machine == "ARM64" ? kind is 1025 or 1026 : Machine == "ARM" && kind is 21 or 22;
                    if (fills && symbol != 0) imports.Add((Word(p), Symbol(sections[(int)s.Link], symbol)));
                }
            Imports = imports;

            string Symbol((uint Type, ulong Offset, ulong Size, uint Link, ulong Each) table, ulong index) =>
                table.Link < sections.Count ? Text(checked((int)(sections[(int)table.Link].Offset + U32((int)(table.Offset + index * table.Each))))) : "";
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            throw new DebuggerException("The program file is damaged or uses an unusual layout.");
        }
    }

    ushort U16(int o) => little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o, 2)) : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(o, 2));
    uint U32(int o) => little ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(o, 4));
    ulong Word(int o) => !wide ? U32(o) : little ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o, 8)) : BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(o, 8));

    string Text(int o)
    {
        int end = Array.IndexOf(data, (byte)0, o);
        return Encoding.UTF8.GetString(data, o, (end < 0 ? data.Length : end) - o);
    }
}

/// <summary>Text where every group of n letters appears once, so a crash value shows how far into the input it was.</summary>
public static class Pattern
{
    public static string Create(int length, int n)
    {
        const int k = 26;
        var output = new StringBuilder(length);
        var a = new int[k * n];
        // Same order as the usual cyclic pattern tools
        void Walk(int t, int p)
        {
            if (output.Length >= length) return;
            if (t > n)
            {
                if (n % p == 0)
                    for (int j = 1; j <= p && output.Length < length; j++) output.Append((char)('a' + a[j]));
                return;
            }
            a[t] = a[t - p];
            Walk(t + 1, p);
            for (int j = a[t - p] + 1; j < k && output.Length < length; j++) { a[t] = j; Walk(t + 1, t); }
        }
        Walk(1, 1);
        return output.ToString();
    }

    /// <summary>Where the value (a number from a register, or a piece of the text) sits in the pattern. -1 if it isn't there.</summary>
    public static int Offset(string value, int n, bool littleEndian, int limit = 1 << 20)
    {
        string piece;
        if (Numbers.Parse(value) is { } number)
        {
            var bytes = BitConverter.GetBytes(number).Take(n).ToArray();
            if (!littleEndian) Array.Reverse(bytes);
            piece = Encoding.Latin1.GetString(bytes).TrimEnd('\0');
        }
        else piece = value;
        return piece.Length < Math.Min(4, n) ? -1 : Create(limit, n).IndexOf(piece, StringComparison.Ordinal);
    }
}
