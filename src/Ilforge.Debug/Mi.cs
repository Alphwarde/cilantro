using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Ilforge.Debug;

public sealed class DebuggerException(string message) : Exception(message);

/// <summary>A value in GDB's machine interface (MI): text, or a list whose items may be named.</summary>
public sealed class MiValue
{
    public static readonly MiValue Empty = new();
    public string Text { get; init; } = "";
    public List<(string Name, MiValue Value)> Items { get; } = [];

    public MiValue this[string name] => Items.FirstOrDefault(i => i.Name == name).Value ?? Empty;
    public bool Has(string name) => Items.Any(i => i.Name == name);
    public string Get(string name) => this[name].Text;
    public ulong Address(string name) => Numbers.Parse(Get(name)) ?? 0;
    public int Int(string name) => int.TryParse(Get(name), out var n) ? n : 0;
}

/// <summary>One line from the debugger. Kind is ^ (answer), * (run state), = (news), ~ (text), @ (target text) or &amp; (log).</summary>
public sealed record MiRecord(int? Token, char Kind, string Class, MiValue Values)
{
    public static MiRecord? TryParse(string line)
    {
        int i = 0;
        while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
        if (i >= line.Length || !"^*=~@&".Contains(line[i])) return null;
        int? token = i > 0 && int.TryParse(line.AsSpan(0, i), out var t) ? t : null;
        char kind = line[i++];
        try
        {
            var p = new Parser(line, i);
            if (kind is '~' or '@' or '&')
                return i < line.Length && line[i] == '"' ? new(token, kind, p.String(), MiValue.Empty) : null;
            var name = p.Name();
            return name == "" ? null : new(token, kind, name, p.Results());
        }
        catch (FormatException) { return null; }
    }

    sealed class Parser(string s, int i)
    {
        public string Name()
        {
            int start = i;
            while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] is '-' or '_')) i++;
            return s[start..i];
        }

        public MiValue Results()
        {
            var v = new MiValue();
            while (i < s.Length && s[i] == ',') { i++; v.Items.Add(Item()); }
            return v;
        }

        (string, MiValue) Item()
        {
            if (i < s.Length && s[i] is '"' or '{' or '[') return ("", Value());
            var name = Name();
            if (i >= s.Length || s[i] != '=') throw new FormatException();
            i++;
            return (name, Value());
        }

        MiValue Value()
        {
            if (i >= s.Length) throw new FormatException();
            if (s[i] == '"') return new() { Text = String() };
            char close = s[i] switch { '{' => '}', '[' => ']', _ => throw new FormatException() };
            i++;
            var v = new MiValue();
            while (i < s.Length && s[i] != close)
            {
                v.Items.Add(Item());
                if (i < s.Length && s[i] == ',') i++;
            }
            if (i >= s.Length) throw new FormatException();
            i++;
            return v;
        }

        public string String()
        {
            var bytes = new List<byte>();
            Span<byte> utf8 = stackalloc byte[4];
            i++;
            while (true)
            {
                if (i >= s.Length) throw new FormatException();
                char c = s[i++];
                if (c == '"') return Encoding.UTF8.GetString([.. bytes]);
                if (c != '\\')
                {
                    var rune = Rune.GetRuneAt(s, i - 1) is var r && Rune.IsValid(r.Value) ? r : Rune.ReplacementChar;
                    i += rune.Utf16SequenceLength - 1;
                    bytes.AddRange(utf8[..rune.EncodeToUtf8(utf8)]);
                    continue;
                }
                if (i >= s.Length) throw new FormatException();
                c = s[i++];
                if (c is >= '0' and <= '7')
                {
                    int n = c - '0';
                    for (int k = 0; k < 2 && i < s.Length && s[i] is >= '0' and <= '7'; k++) n = n * 8 + s[i++] - '0';
                    bytes.Add((byte)n);
                }
                else bytes.Add((byte)(c switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'e' => 27, 'a' => 7, 'b' => 8, 'f' => 12, 'v' => 11, _ => c }));
            }
        }
    }
}

public static class Numbers
{
    /// <summary>Reads 123, 0x7b, or the number at the start of text such as "0x7b &lt;main+4&gt;".</summary>
    public static ulong? Parse(string text)
    {
        text = text.Trim();
        if (text.IndexOf(' ') is > 0 and var space) text = text[..space];
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var h) ? h : null;
        if (ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var u)) return u;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? unchecked((ulong)l) : null;
    }
}

public sealed record MiResult(string Class, MiValue Values, string Console);

/// <summary>Runs a debugger that speaks MI and talks to it.</summary>
public sealed class MiClient : IDisposable
{
    readonly Process process;
    readonly ConcurrentDictionary<int, TaskCompletionSource<MiRecord>> waiting = new();
    readonly BlockingCollection<MiRecord> stops = [];
    readonly StringBuilder console = new();
    readonly object gate = new();
    int lastToken;
    volatile bool running;

    public bool Running => running;
    public bool HasExited => process.HasExited;
    /// <summary>Raised on a background thread, for = records.</summary>
    public event Action<MiRecord>? News;

    public MiClient(string file, IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null)
    {
        // Its own session, so Ctrl+C in the terminal reaches only us
        var info = new ProcessStartInfo("setsid") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false) };
        info.ArgumentList.Add(file);
        foreach (var a in args) info.ArgumentList.Add(a);
        foreach (var (k, v) in environment ?? new Dictionary<string, string>()) info.Environment[k] = v;
        process = Process.Start(info)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        new Thread(Read) { IsBackground = true }.Start();
    }

    void Read()
    {
        try
        {
            while (process.StandardOutput.ReadLine() is { } line)
            {
                if (MiRecord.TryParse(line) is not { } r) continue;
                switch (r.Kind)
                {
                    case '^':
                        if (r.Token is { } t && waiting.TryRemove(t, out var w)) w.TrySetResult(r);
                        break;
                    case '*' when r.Class == "running": running = true; break;
                    case '*' when r.Class == "stopped": running = false; stops.Add(r); break;
                    case '=': News?.Invoke(r); break;
                    case '~': lock (gate) console.Append(r.Class); break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        running = false;
        stops.CompleteAdding();
        foreach (var w in waiting.Values) w.TrySetException(Gone());
    }

    static DebuggerException Gone() => new("The debugger underneath closed unexpectedly.");

    /// <summary>Sends a command and waits for its answer. Throws DebuggerException if it is refused.</summary>
    public MiResult Send(string command, int timeoutSeconds = 60)
    {
        int token = Interlocked.Increment(ref lastToken);
        var source = new TaskCompletionSource<MiRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[token] = source;
        lock (gate) console.Clear();
        if (stops.IsAddingCompleted) throw Gone();
        try { lock (process) { process.StandardInput.Write($"{token}{command.ReplaceLineEndings(" ")}\n"); process.StandardInput.Flush(); } }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { throw Gone(); }
        if (!source.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)).ContinueWith(t => t.IsCompletedSuccessfully || t.Exception?.InnerException is DebuggerException).Result)
        {
            waiting.TryRemove(token, out _);
            throw new DebuggerException("The debugger underneath did not answer in time.");
        }
        var r = source.Task.GetAwaiter().GetResult();
        string text;
        lock (gate) text = console.ToString();
        if (r.Class == "error") throw new DebuggerException(r.Values.Get("msg") is { Length: > 0 } m ? m : "The debugger refused the command.");
        return new(r.Class, r.Values, text);
    }

    public void ForgetStops() { while (stops.TryTake(out _)) { } }
    public bool StopWaiting => stops.Count > 0;

    /// <summary>Waits until the target stops. Null if the debugger went away.</summary>
    public MiRecord? WaitForStop()
    {
        try { return stops.Take(); }
        catch (InvalidOperationException) { return null; }
    }

    public static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public void Dispose()
    {
        try
        {
            process.StandardInput.Write("-gdb-exit\n");
            process.StandardInput.Close();
            if (!process.WaitForExit(2000)) process.Kill(true);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        process.Dispose();
    }
}
