using System.Diagnostics;
using System.Text;

namespace Ilforge.Debug;

/// <summary>Input and output for a program started from a window, where there is no terminal to share.</summary>
public sealed class TargetPipes : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("coriander-io-").FullName;
    readonly FileStream output;
    readonly Thread reader;
    FileStream? input;
    volatile bool closing;

    /// <param name="wrote">Called on a background thread with what the program printed.</param>
    public TargetPipes(Action<string> wrote)
    {
        string In = Path.Combine(folder, "in"), Out = Path.Combine(folder, "out");
        using (var make = Process.Start("mkfifo", ["-m", "600", In, Out])) make.WaitForExit();
        // For reading and writing, so that opening them doesn't wait for the program
        output = Open(Out);
        input = Open(In);
        Redirections = $"<{Shell.Quote(In)} >{Shell.Quote(Out)} 2>&1";
        reader = new Thread(() => Read(wrote)) { IsBackground = true };
        reader.Start();
    }

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 0);

    public string Redirections { get; }

    public void Write(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (input is not { } pipe) throw new DebuggerException("The program's input is closed.");
        pipe.Write(bytes);
        pipe.Flush();
    }

    /// <summary>Tells the program there is no more input.</summary>
    public void CloseInput() => Interlocked.Exchange(ref input, null)?.Dispose();

    void Read(Action<string> wrote)
    {
        var bytes = new byte[8192];
        var decoder = Encoding.UTF8.GetDecoder();
        var text = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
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
        output.WriteByte(0);
        output.Flush();
        if (reader.Join(2000)) output.Dispose();
        Directory.Delete(folder, true);
    }
}
