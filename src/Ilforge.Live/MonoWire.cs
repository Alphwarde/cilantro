using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Ilforge.Debug;

namespace Ilforge.Live;

/// <summary>What a question to Mono starts with. The numbers are the protocol's.</summary>
enum About : byte { Program = 1, Object = 9, Text = 10, Thread = 11, Array = 13, Request = 15, Frame = 16, Domain = 20, Assembly = 21, Method = 22, Type = 23, Module = 24, Event = 64 }

/// <summary>The connection to a program on Mono. Every question gets one answer, and events arrive in between.</summary>
sealed class MonoWire : IDisposable
{
    const string Hello = "DWP-Handshake";
    const int HeaderSize = 11;

    readonly TcpClient socket;
    readonly NetworkStream stream;
    readonly ConcurrentDictionary<int, TaskCompletionSource<Reader>> open = new();
    int last;
    volatile bool closed;

    /// <summary>Events, in the order they arrived. It ends when the connection does.</summary>
    public BlockingCollection<Reader> Events { get; } = [];
    /// <summary>Set once both sides agreed.</summary>
    public int Version { get; set; }

    public MonoWire(string host, int port)
    {
        socket = new TcpClient { NoDelay = true };
        try
        {
            if (!socket.ConnectAsync(host, port).Wait(5000)) throw new IOException("no answer");
            stream = socket.GetStream();
            stream.ReadTimeout = 5000;
            var hello = new byte[Hello.Length];
            stream.ReadExactly(hello);
            if (Encoding.ASCII.GetString(hello) != Hello) throw new IOException("something else answered");
            stream.Write(hello);
            stream.ReadTimeout = Timeout.Infinite;
        }
        catch (Exception e) when (e is IOException or SocketException or AggregateException)
        {
            socket.Dispose();
            throw new DebuggerException($"No Mono program waits for a debugger at {host}:{port} ({(e is AggregateException { InnerException: { } inner } ? inner : e).Message}).");
        }
        new Thread(Listen) { IsBackground = true, Name = "Mono connection" }.Start();
    }

    void Listen()
    {
        try
        {
            var header = new byte[HeaderSize];
            while (true)
            {
                stream.ReadExactly(header);
                int length = BinaryPrimitives.ReadInt32BigEndian(header) - HeaderSize;
                if (length is < 0 or > 1 << 28) break;
                var body = new byte[length];
                stream.ReadExactly(body);
                int id = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                if ((header[8] & 0x80) == 0) { if (header[9] == (byte)About.Event) Events.Add(new(body, 0)); }
                else if (open.TryRemove(id, out var waiting)) waiting.TrySetResult(new(body, BinaryPrimitives.ReadInt16BigEndian(header.AsSpan(9))));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        closed = true;
        Events.CompleteAdding();
        foreach (var id in open.Keys) if (open.TryRemove(id, out var waiting)) waiting.TrySetException(Ended());
    }

    static DebuggerException Ended() => new("The program has ended.");

    /// <summary>Asks without waiting. The id can be used to call it off.</summary>
    public (int Id, Task<Reader> Answer) Send(About about, int command, Writer? with = null)
    {
        int id = Interlocked.Increment(ref last);
        var waiting = new TaskCompletionSource<Reader>(TaskCreationOptions.RunContinuationsAsynchronously);
        open[id] = waiting;
        var body = with?.Bytes ?? [];
        var packet = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), id);
        (packet[9], packet[10]) = ((byte)about, (byte)command);
        body.CopyTo(packet, HeaderSize);
        try { lock (open) stream.Write(packet); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { open.TryRemove(id, out _); throw Ended(); }
        if (closed && open.TryRemove(id, out _)) throw Ended();
        return (id, waiting.Task);
    }

    /// <summary>Asks and gives the answer, also if it is a refusal.</summary>
    public Reader Try(About about, int command, Writer? with = null) => Send(about, command, with).Answer.GetAwaiter().GetResult();

    public Reader Ask(About about, int command, Writer? with = null)
    {
        var answer = Try(about, command, with);
        return answer.Error == 0 ? answer : throw new DebuggerException(Explain(answer.Error));
    }

    public static string Explain(int error) => error switch
    {
        20 => "it is gone from memory",
        25 or 30 => "The program has moved on.",
        100 => "This version of Mono can't do that.",
        101 => "The program is running.",
        102 => "Mono doesn't accept this here.",
        103 => "it was unloaded",
        104 => "can't run code of the program at this point",
        105 => "Mono knows nothing about it",
        106 => "Mono can't stop here.",
        107 => "took too long",
        _ => $"Mono says error {error}.",
    };

    public void Dispose()
    {
        closed = true;
        socket.Dispose();
    }

    public sealed class Writer
    {
        readonly MemoryStream bytes = new();
        public byte[] Bytes => bytes.ToArray();
        public Writer Byte(int value) { bytes.WriteByte((byte)value); return this; }
        public Writer Bool(bool value) => Byte(value ? 1 : 0);
        public Writer Int(int value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); bytes.Write(b); return this; }
        public Writer Long(long value) => Int((int)(value >> 32)).Int((int)value);
        public Writer Id(long value) => Int((int)value);
        public Writer Text(string value) { var b = Encoding.UTF8.GetBytes(value); Int(b.Length); bytes.Write(b); return this; }

        public Writer Value(Raw v)
        {
            Byte((byte)v.Tag);
            switch (v.Tag)
            {
                case Tag.Bool: return Int(v.Plain is true ? 1 : 0);
                case Tag.Char: return Int((char)v.Plain!);
                case Tag.I1 or Tag.U1 or Tag.I2 or Tag.U2 or Tag.I4: return Int(Convert.ToInt32(v.Plain));
                case Tag.U4: return Int(unchecked((int)(uint)v.Plain!));
                case Tag.I8: return Long((long)v.Plain!);
                case Tag.U8: return Long(unchecked((long)(ulong)v.Plain!));
                case Tag.R4: return Int(BitConverter.SingleToInt32Bits((float)v.Plain!));
                case Tag.R8: return Long(BitConverter.DoubleToInt64Bits((double)v.Plain!));
                case Tag.I or Tag.Pointer: return Long((nint)v.Plain!);
                case Tag.U: return Long(unchecked((long)(nuint)v.Plain!));
                case Tag.Object: return Id(v.Id);
                case Tag.Null: return this;
                case Tag.Struct:
                    Byte(0).Id(v.Id).Int(v.Fields.Length);
                    foreach (var f in v.Fields) Value(f);
                    return this;
                default: throw new DebuggerException("This can't be written.");
            }
        }
    }

    public sealed class Reader(byte[] body, int error)
    {
        int at;
        public int Error => error;
        ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || at + count > body.Length) throw new DebuggerException("Mono sent something that can't be read.");
            at += count;
            return body.AsSpan(at - count, count);
        }
        public int Byte() => Take(1)[0];
        public int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public long Id() => Int();
        public long Long() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
        public string Text() => Encoding.UTF8.GetString(Take(Int()));
        public string WideText() => Encoding.Unicode.GetString(Take(Int()));
        public void Skip(int count) => Take(count);
        public long[] Ids(int count) { var ids = new long[count]; for (int i = 0; i < count; i++) ids[i] = Id(); return ids; }
        public long[] Ids() => Ids(Int());

        public Raw Value()
        {
            var tag = (Tag)Byte();
            return tag switch
            {
                Tag.Void or Tag.Null => new(tag),
                Tag.Bool => new(tag, Int() != 0),
                Tag.Char => new(tag, unchecked((char)Int())),
                Tag.I1 => new(tag, unchecked((sbyte)Int())),
                Tag.U1 => new(tag, unchecked((byte)Int())),
                Tag.I2 => new(tag, unchecked((short)Int())),
                Tag.U2 => new(tag, unchecked((ushort)Int())),
                Tag.I4 => new(tag, Int()),
                Tag.U4 => new(tag, unchecked((uint)Int())),
                Tag.I8 => new(tag, Long()),
                Tag.U8 => new(tag, unchecked((ulong)Long())),
                Tag.R4 => new(tag, BitConverter.Int32BitsToSingle(Int())),
                Tag.R8 => new(tag, BitConverter.Int64BitsToDouble(Long())),
                Tag.I or Tag.Pointer => new(tag, (nint)Long()),
                Tag.U => new(tag, unchecked((nuint)(ulong)Long())),
                // What it refers to is asked for when needed, so they are all the same here
                Tag.String or Tag.Class or Tag.Array or Tag.Object or Tag.List => new(Tag.Object) { Id = Id() },
                Tag.Struct => Struct(),
                Tag.Type => new(tag) { Id = Id() },
                Tag.Outer => new(tag) { Id = Int() },
                _ => throw new DebuggerException($"This kind of value ({(int)tag:X2}) can't be read."),
            };
        }

        Raw Struct()
        {
            Byte();
            long type = Id();
            var fields = new Raw[Int()];
            for (int i = 0; i < fields.Length; i++) fields[i] = Value();
            return new(Tag.Struct) { Id = type, Fields = fields };
        }
    }
}

enum Tag : byte
{
    Void = 1, Bool, Char, I1, U1, I2, U2, I4, U4, I8, U8, R4, R8, String, Pointer, Struct = 0x11, Class = 0x12, Array = 0x14, I = 0x18, U = 0x19, Object = 0x1C, List = 0x1D,
    Null = 0xF0, Type = 0xF1, Outer = 0xF2,
}

/// <summary>A value as it travels: a simple one, the id of an object, or a struct with everything in it.</summary>
sealed record Raw(Tag Tag, object? Plain = null)
{
    /// <summary>The object, or the type of a struct.</summary>
    public long Id { get; init; }
    public Raw[] Fields { get; init; } = [];
}
