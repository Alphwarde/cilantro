using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ilforge.Terminal;

/// <summary>Colours and shared pieces of the view.</summary>
static partial class Ui
{
    public static bool Colour = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null or "";

    static string Paint(int colour, string s) => Colour && s != "" ? $"\e[38;5;{colour}m{s}\e[0m" : s;
    public static string Bold(string s) => Colour && s != "" ? $"\e[1m{s}\e[0m" : s;
    public static string Accent(string s) => Paint(77, s);
    public static string Dim(string s) => Paint(244, s);
    public static string Bad(string s) => Paint(203, s);
    public static string Good(string s) => Paint(77, s);
    public static string Changed(string s) => Paint(203, s);
    public static string Text(string s) => Paint(180, s);
    public static string Code(string s) => Paint(215, s);
    public static string Stack(string s) => Paint(141, s);
    public static string Heap(string s) => Paint(75, s);
    public static string Data(string s) => Paint(80, s);

    public static int Width { get { try { return Console.IsOutputRedirected ? 100 : Math.Clamp(Console.WindowWidth, 40, 200); } catch (IOException) { return 100; } } }

    public static void Section(string title) => Console.WriteLine(Accent("── ") + Bold(title) + " " + Accent(new string('─', Math.Max(2, Width - title.Length - 5))));
    public static void Error(string message) => Console.WriteLine(Bad(Clean(message)));

    /// <summary>
    /// Text from the target, made safe to print: control characters could drive the terminal, and invisible ones
    /// hide what is there.
    /// </summary>
    public static string Clean(string s, bool lines = false)
    {
        var b = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { b.Append(c).Append(s[++i]); continue; }
            bool plain = c == '\t' || lines && c == '\n' || c == ' ' || char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator);
            b.Append(plain ? c.ToString() : $"\\u{(int)c:X4}");
        }
        return b.ToString();
    }

    public static string Cut(string s, int length) => s.Length <= length ? s : s[..Math.Max(0, length - 1)] + "…";

    public static string CSharp(string line)
    {
        line = Clean(line.Replace("\t", "    "));
        return Colour ? Tokens().Replace(line, m => m.Groups[1].Success ? Text(m.Value) : m.Groups[2].Success ? Dim(m.Value) : m.Groups[3].Success ? Heap(m.Value) : Stack(m.Value)) : line;
    }

    [GeneratedRegex("""("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])+')|(//.*)|\b(abstract|as|async|await|base|bool|break|byte|case|catch|char|class|const|continue|decimal|default|do|double|else|enum|false|finally|float|for|foreach|goto|if|in|int|interface|internal|is|lock|long|namespace|new|null|object|out|override|private|protected|public|readonly|ref|return|sbyte|sealed|short|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unsafe|ushort|using|var|virtual|void|while|yield)\b|\b(0x[0-9a-fA-F]+|\d+)\b""")]
    private static partial Regex Tokens();

    public static void HexDump(ulong address, byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i += 16)
        {
            var row = bytes.AsSpan(i, Math.Min(16, bytes.Length - i)).ToArray();
            var hex = string.Join(' ', row.Select(b => b == 0 ? Dim("00") : $"{b:x2}")) + new string(' ', (16 - row.Length) * 3);
            Console.WriteLine($"{Dim($"0x{address + (ulong)i:x}")}  {hex}  {Text(string.Concat(row.Select(b => b is >= 32 and < 127 ? (char)b : '.')))}");
        }
    }
}

/// <summary>Reads a command line, with history, editing keys and Tab completion.</summary>
sealed class LineEditor(string? historyFile)
{
    readonly List<string> history = historyFile is not null && File.Exists(historyFile) ? [.. File.ReadAllLines(historyFile).TakeLast(1000)] : [];

    /// <summary>Null at the end of input, or when Ctrl+D is pressed on an empty line.</summary>
    public string? Read(string prompt, IReadOnlyList<string> words)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Write(prompt + "> ");
            var line = Console.ReadLine();
            if (Console.IsInputRedirected) Console.WriteLine(line);
            return line;
        }

        var text = new StringBuilder();
        int at = 0, place = history.Count;
        string draft = "";
        bool before = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            Draw();
            while (true)
            {
                var k = Console.ReadKey(true);
                bool ctrl = k.Modifiers.HasFlag(ConsoleModifiers.Control);
                switch (k.Key)
                {
                    case ConsoleKey.Enter:
                        at = text.Length; Draw(); Console.WriteLine();
                        Remember(text.ToString());
                        return text.ToString();
                    case ConsoleKey.C when ctrl: Console.WriteLine("^C"); text.Clear(); at = 0; place = history.Count; break;
                    case ConsoleKey.D when ctrl && text.Length == 0: Console.WriteLine(); return null;
                    case ConsoleKey.L when ctrl: Console.Clear(); break;
                    case ConsoleKey.A when ctrl: case ConsoleKey.Home: at = 0; break;
                    case ConsoleKey.E when ctrl: case ConsoleKey.End: at = text.Length; break;
                    case ConsoleKey.U when ctrl: text.Remove(0, at); at = 0; break;
                    case ConsoleKey.K when ctrl: text.Length = at; break;
                    case ConsoleKey.W when ctrl:
                        int start = at;
                        while (start > 0 && text[start - 1] == ' ') start--;
                        while (start > 0 && text[start - 1] != ' ') start--;
                        text.Remove(start, at - start); at = start; break;
                    case ConsoleKey.LeftArrow: at = Math.Max(0, at - 1); break;
                    case ConsoleKey.RightArrow: at = Math.Min(text.Length, at + 1); break;
                    case ConsoleKey.Backspace: if (at > 0) text.Remove(--at, 1); break;
                    case ConsoleKey.Delete: if (at < text.Length) text.Remove(at, 1); break;
                    case ConsoleKey.UpArrow or ConsoleKey.DownArrow:
                        int next = place + (k.Key == ConsoleKey.UpArrow ? -1 : 1);
                        if (next < 0 || next > history.Count) break;
                        if (place == history.Count) draft = text.ToString();
                        place = next;
                        text.Clear().Append(place == history.Count ? draft : history[place]);
                        at = text.Length;
                        break;
                    case ConsoleKey.Tab:
                        var typed = text.ToString(0, at);
                        if (typed == "" || typed.Contains(' ')) break;
                        var fits = words.Where(w => w.StartsWith(typed)).ToList();
                        if (fits.Count == 0) break;
                        var common = fits.Aggregate((a, b) => a[..a.Zip(b).TakeWhile(p => p.First == p.Second).Count()]);
                        text.Insert(at, common[at..] + (fits.Count == 1 ? " " : ""));
                        at += common.Length - typed.Length + (fits.Count == 1 ? 1 : 0);
                        if (fits.Count > 1 && common == typed) { Console.WriteLine(); Console.WriteLine(string.Join("  ", fits)); }
                        break;
                    default:
                        if (!char.IsControl(k.KeyChar)) text.Insert(at++, k.KeyChar);
                        break;
                }
                if (!Console.KeyAvailable) Draw(); // pasted text is drawn once
            }
        }
        finally { Console.TreatControlCAsInput = before; }

        void Draw()
        {
            int room = Math.Max(10, Ui.Width - prompt.Length - 4), from = Math.Max(0, at - room);
            var shown = text.ToString(from, Math.Min(room, text.Length - from));
            Console.Write($"\r\e[K{Ui.Accent(prompt)}{Ui.Bold(">")} {Ui.Clean(shown)}\r\e[{prompt.Length + 2 + at - from}C");
        }
    }

    void Remember(string line)
    {
        if (line.Trim() == "" || history.LastOrDefault() == line) return;
        history.Add(line);
        if (historyFile is null) return;
        try { Directory.CreateDirectory(Path.GetDirectoryName(historyFile)!); File.AppendAllText(historyFile, line + "\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A command: its names, how to use it, what it does, and whether Enter repeats it.</summary>
sealed record Command(string[] Names, string Usage, string Help, Action<string> Run, bool Repeats = false);

abstract class DebugShell : IDisposable
{
    public abstract IReadOnlyList<Command> Commands { get; }
    /// <summary>What to do with a command that isn't in the list.</summary>
    public abstract void Other(string line);
    public abstract void Interrupt();
    public abstract void Dispose();
    public abstract string Footer { get; }

    readonly List<string> watched = [];
    string? saved;

    protected abstract string ValueOf(string expression);
    /// <summary>Commands that set the breakpoints again.</summary>
    protected abstract IEnumerable<string> BreakpointCommands();

    protected IEnumerable<Command> Shared() =>
    [
        new(["display"], "expression", "Show a value after every stop", a =>
        {
            if (a == "") throw new Debug.DebuggerException("Use: display expression");
            if (!watched.Contains(a)) watched.Add(a);
            Watched();
        }),
        new(["undisplay"], "[number]", "Stop showing one, or all of them", a =>
        {
            if (a == "") watched.Clear();
            else if (int.TryParse(a, out var n) && n >= 1 && n <= watched.Count) watched.RemoveAt(n - 1);
            else throw new Debug.DebuggerException("There is no such number.");
        }),
        new(["save"], "", "Keep the breakpoints and displays for next time", _ => Save()),
        new(["restore"], "", "Bring back the saved ones", _ => Restore()),
    ];

    protected void Watched()
    {
        if (watched.Count == 0) return;
        Ui.Section("display");
        for (int i = 0; i < watched.Count; i++)
        {
            string value;
            try { value = ValueOf(watched[i]); }
            catch (Debug.DebuggerException) { value = Ui.Dim("not available here"); }
            Console.WriteLine($"{Ui.Dim($"{i + 1}")} {Ui.Bold(Ui.Clean(watched[i]))} = {value}");
        }
    }

    /// <summary>Notes which program this is, and says so if something was saved for it.</summary>
    public void Remember(string? program)
    {
        if (program is null) return;
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/state");
        var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(program)))[..16];
        saved = Path.Combine(state, "coriander", $"{Path.GetFileName(program)}-{id}");
        if (File.Exists(saved)) Console.WriteLine($"There are saved breakpoints. {Ui.Accent("restore")} brings them back.");
    }

    void Save()
    {
        if (saved is null) throw new Debug.DebuggerException("Only possible for a program opened from a file.");
        List<string> lines = [.. BreakpointCommands(), .. watched.Select(w => "display " + w)];
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllLines(saved, lines);
        Console.WriteLine($"Saved {lines.Count}.");
    }

    void Restore()
    {
        if (saved is null || !File.Exists(saved)) throw new Debug.DebuggerException("Nothing is saved for this program.");
        foreach (var line in File.ReadAllLines(saved))
            if (line.StartsWith("display ")) { if (!watched.Contains(line[8..])) watched.Add(line[8..]); }
            else
                try { Execute(line); }
                catch (Debug.DebuggerException e) { Ui.Error($"{line}: {e.Message}"); }
    }

    public void Execute(string line)
    {
        line = line.Trim();
        int space = line.IndexOf(' ');
        var name = space < 0 ? line : line[..space];
        if (Commands.FirstOrDefault(c => c.Names.Contains(name)) is { } command) command.Run(space < 0 ? "" : line[space..].Trim());
        else Other(line);
    }

    /// <summary>New arguments replace the old ones, but "run &lt; file" only adds the input.</summary>
    protected static string Arguments(string old, string typed) =>
        typed == "" ? old : typed[0] == '<' ? old.Split(" < ")[0] + " " + typed.Insert(1, typed.StartsWith("< ") ? "" : " ") : typed;

    public bool Repeats(string line) => Commands.FirstOrDefault(c => c.Names.Contains(line.Trim().Split(' ')[0]))?.Repeats ?? false;

    public void Help()
    {
        foreach (var c in Commands)
            Console.WriteLine($"  {Ui.Accent((string.Join(", ", c.Names) + (c.Usage == "" ? "" : " " + c.Usage)).PadRight(36))} {c.Help}");
        Console.WriteLine($"  {Ui.Accent("help, quit".PadRight(36))} This list / leave");
        Console.WriteLine();
        Console.WriteLine(Ui.Dim(Footer));
    }
}
