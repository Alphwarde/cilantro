using System.Runtime.InteropServices;

namespace Ilforge.Debug;

/// <summary>Why the target stopped. Exited is true when the program is over.</summary>
public sealed record Stop(string Reason, bool Exited, MiValue Details);

public enum Step { Into, Over, Out, InstructionInto, InstructionOver }

/// <summary>Where the target's own input and output go, as shell redirections.</summary>
public static class TargetTerminal
{
    [DllImport("libc")] static extern int isatty(int fd);

    [DllImport("libc")] static extern long lseek(int fd, long offset, int whence);

    [DllImport("libc")] static extern int tcgetattr(int fd, byte[] settings);
    [DllImport("libc")] static extern int tcsetattr(int fd, int when, byte[] settings);
    static byte[]? original, ours;

    static byte[]? Settings() { var b = new byte[256]; return tcgetattr(0, b) == 0 ? b : null; } // larger than any termios

    /// <summary>Notes how the terminal was set up. Call before anything reads from it.</summary>
    public static void Remember() => original = Settings();

    /// <summary>Reading keys for the prompt changes the terminal. The target needs it as it was: typing shown, whole lines.</summary>
    public static void Lend()
    {
        if (original is null || ours is not null || (ours = Settings()) is null) return;
        _ = tcsetattr(0, 1, original);
    }

    public static void TakeBack()
    {
        if (ours is not null) _ = tcsetattr(0, 1, ours);
        ours = null;
    }

    /// <summary>If our output goes to a file, the target has been adding to it too. Carry on after what it wrote.</summary>
    public static void CatchUp() { _ = lseek(1, 0, 2); _ = lseek(2, 0, 2); }

    public static bool IsTerminal(int fd) => isatty(fd) == 1;

    /// <summary>The target shares our terminal. It never gets our debugger pipes, and in a script it reads nothing.</summary>
    public static string Redirections()
    {
        int me = Environment.ProcessId;
        string Real(int fd) => new FileInfo($"/proc/self/fd/{fd}").LinkTarget is { } t && t.StartsWith("/dev/") ? Shell.Quote(t) : $"/proc/{me}/fd/{fd}";
        var input = IsTerminal(0) ? Real(0) : "/dev/null";
        return $"<{input} >>{Real(1)} 2>>{Real(2)}";
    }
}

public static class Shell
{
    public static string Quote(string s) =>
        s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || "/._-+=:,@%".Contains(c)) ? s : "'" + s.Replace("'", "'\\''") + "'";
}
