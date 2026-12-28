using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ilforge.Debug;

/// <summary>What Windows needs to start a program for debugging, and .NET has no methods for.</summary>
[SupportedOSPlatform("windows")]
public static class Windows
{
    /// <summary>Starts a program that waits before its first instruction, so that a debugger can get ready.</summary>
    /// <param name="arguments">As they would be typed.</param>
    /// <returns>The program, and what lets it go.</returns>
    public static (Process Program, Action Go) StartWaiting(string exe, string arguments, string? folder, TargetPipes pipes)
    {
        var (input, output) = pipes.Handles;
        var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = UseHandles, Input = input.DangerousGetHandle(), Output = output.DangerousGetHandle(), Error = output.DangerousGetHandle() };
        if (!CreateProcess(exe, new StringBuilder($"\"{exe}\" {arguments}"), 0, 0, true, Suspended | NoWindow, 0, folder, ref start, out var made))
            throw new DebuggerException($"{Path.GetFileName(exe)} could not be started: {new Win32Exception().Message}");
        try
        {
            var program = Process.GetProcessById(made.Id);
            _ = program.SafeHandle; // so that the exit code can still be read when it has ended
            return (program, () =>
            {
                uint result = ResumeThread(made.Thread);
                CloseHandle(made.Thread);
                if (result == uint.MaxValue) throw new DebuggerException("The program could not be started.");
            });
        }
        catch
        {
            TerminateProcess(made.Process, 1);
            CloseHandle(made.Thread);
            throw;
        }
        finally { CloseHandle(made.Process); }
    }

    /// <summary>The `dotnet` that a terminal would start. The current folder doesn't count.</summary>
    public static string FindDotnet() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => p.Trim('"'))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"))
            .Where(Path.IsPathFullyQualified).Select(p => Path.Combine(p, "dotnet.exe")).FirstOrDefault(File.Exists)
        ?? throw new DebuggerException("dotnet.exe was not found. Install .NET to run this program.");

    // Links to files and folders need no special rights if they are hard links and junctions, unlike symbolic ones

    /// <summary>The same file in another place, or a copy if it is on another drive.</summary>
    public static void LinkFile(string link, string file)
    {
        // A read-only file has to be copied: a link to it could only be deleted by changing the original
        bool readOnly = File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly);
        if (!readOnly && CreateHardLink(link, file, 0)) return;
        File.Copy(file, link);
        if (readOnly) File.SetAttributes(link, FileAttributes.Normal);
    }

    public static void LinkFolder(string link, string folder)
    {
        Directory.CreateDirectory(link);
        using var handle = CreateFile(link, GenericWrite, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics | OpenReparsePoint, 0);
        string real = @"\??\" + Path.GetFullPath(folder).TrimEnd('\\') + "\\", shown = Path.GetFullPath(folder);
        var names = Encoding.Unicode.GetBytes(real + '\0' + shown + '\0');
        int realBytes = real.Length * 2, shownBytes = shown.Length * 2;
        var data = new MemoryStream();
        var writer = new BinaryWriter(data);
        writer.Write(MountPoint);
        writer.Write((ushort)(8 + names.Length));
        writer.Write((ushort)0);
        foreach (int n in new[] { 0, realBytes, realBytes + 2, shownBytes }) writer.Write((ushort)n);
        writer.Write(names);
        if (handle.IsInvalid || !DeviceIoControl(handle, SetReparsePoint, data.ToArray(), (int)data.Length, 0, 0, out _, 0))
        {
            var why = new Win32Exception().Message;
            handle.Dispose();
            Directory.Delete(link);
            throw new DebuggerException($"The folder {Path.GetFileName(folder)} next to the program can't be linked to: {why}");
        }
    }

    /// <summary>What console programs write when nothing was said about it.</summary>
    public static Encoding ConsoleEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return Encoding.GetEncoding((int)GetOEMCP()); }
        catch (Exception e) when (e is NotSupportedException or ArgumentException) { return Encoding.Latin1; }
    }

    const int UseHandles = 0x100;
    const uint Suspended = 0x4, NoWindow = 0x08000000, GenericWrite = 0x40000000, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000, SetReparsePoint = 0x900A4, MountPoint = 0xA0000003;

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2;
        public nint Reserved3, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public nint Process, Thread; public int Id, ThreadId; }

    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string exe, StringBuilder line, nint a, nint b, bool inherit, uint flags, nint environment, string? folder, ref StartupInfo start, out ProcessInfo made);
    [DllImport("kernel32", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string link, string file, nint security);
    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] data, int size, nint result, int resultSize, out int written, nint overlapped);
    [DllImport("kernel32", SetLastError = true)] static extern uint ResumeThread(nint thread);
    [DllImport("kernel32", SetLastError = true)] static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32")] static extern uint GetOEMCP();
}
