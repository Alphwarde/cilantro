using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Ilforge.Debug;

/// <summary>Input and output for a program started from a window, where there is no terminal to share.</summary>
public sealed class TargetPipes : IDisposable
{
    readonly string? folder;
    readonly Stream output, mark; // what the program prints, and the same pipe for writing
    readonly (AnonymousPipeServerStream In, AnonymousPipeServerStream Out)? windows;
    readonly Encoding encoding = Encoding.UTF8;
    readonly Thread reader;
    Stream? input;
    volatile bool closing;

    /// <param name="wrote">Called on a background thread with what the program printed.</param>
    public TargetPipes(Action<string> wrote)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipes = (In: new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable), Out: new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable));
            (windows, input, output, encoding) = (pipes, pipes.In, pipes.Out, Windows.ConsoleEncoding());
            mark = new AnonymousPipeClientStream(PipeDirection.Out, pipes.Out.ClientSafePipeHandle);
        }
        else
        {
            folder = Directory.CreateTempSubdirectory("coriander-io-").FullName;
            string In = Path.Combine(folder, "in"), Out = Path.Combine(folder, "out");
            using (var make = Process.Start("mkfifo", ["-m", "600", In, Out])) make.WaitForExit();
            // For reading and writing, so that opening them doesn't wait for the program
            output = mark = Open(Out);
            input = Open(In);
            Redirections = $"<{Shell.Quote(In)} >{Shell.Quote(Out)} 2>&1";
        }
        reader = new Thread(() => Read(wrote)) { IsBackground = true };
        reader.Start();
    }

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 0);

    /// <summary>For the shell that starts the program.</summary>
    public string Redirections { get; } = "";
    /// <summary>The program's ends, on Windows.</summary>
    public (SafeHandle In, SafeHandle Out) Handles => windows is { } w ? (w.In.ClientSafePipeHandle, w.Out.ClientSafePipeHandle) : throw new PlatformNotSupportedException();

    public void Write(string text)
    {
        var bytes = encoding.GetBytes(text);
        if (input is not { } pipe) throw new DebuggerException("The program's input is closed.");
        pipe.Write(bytes);
        pipe.Flush();
    }

    /// <summary>Tells the program there is no more input.</summary>
    public void CloseInput() => Interlocked.Exchange(ref input, null)?.Dispose();

    void Read(Action<string> wrote)
    {
        var bytes = new byte[8192];
        // Most programs write UTF-8, and those that don't write something that isn't valid as that
        var decoder = Encoding.GetEncoding("utf-8", EncoderFallback.ReplacementFallback, encoding is UTF8Encoding ? DecoderFallback.ReplacementFallback : new OtherwiseFallback(encoding)).GetDecoder();
        var text = new char[4 * bytes.Length + 16];
        while (true)
        {
            int n = output.Read(bytes);
            bool last = n == 0 || closing && bytes[n - 1] == 0; // the mark that Dispose leaves
            int length = decoder.GetChars(bytes, 0, last && n > 0 ? n - 1 : n, text, 0, last);
            if (length > 0) wrote(new string(text, 0, length));
            if (last) return;
        }
    }

    /// <summary>Everything the program printed has been passed on when this returns.</summary>
    public void Dispose()
    {
        if (closing) return;
        CloseInput();
        closing = true;
        mark.WriteByte(0);
        mark.Flush();
        if (reader.Join(2000))
        {
            output.Dispose();
            mark.Dispose();
            windows?.In.ClientSafePipeHandle.Dispose();
        }
        if (folder is not null) Directory.Delete(folder, true);
    }

    /// <summary>Reads bytes that are no UTF-8 as another encoding.</summary>
    sealed class OtherwiseFallback(Encoding other) : DecoderFallback
    {
        public override int MaxCharCount => 4;
        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer(other);

        sealed class Buffer(Encoding other) : DecoderFallbackBuffer
        {
            string text = "";
            int at;
            public override int Remaining => text.Length - at;
            public override bool Fallback(byte[] unknown, int index) { (text, at) = (other.GetString(unknown), 0); return text.Length > 0; }
            public override char GetNextChar() => at < text.Length ? text[at++] : '\0';
            public override bool MovePrevious() { if (at == 0) return false; at--; return true; }
            public override void Reset() => (text, at) = ("", 0);
        }
    }
}
