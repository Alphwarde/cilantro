using System.Globalization;
using Ilforge.Debug;

namespace Ilforge.Live;

public enum LiveKind { Null, Plain, Array, Object, Gone }

/// <summary>A value in the stopped program, or one that was worked out from others.</summary>
public abstract class LiveValue
{
    public LiveKind Kind { get; protected init; }
    /// <summary>Null for a value whose type nobody knows, like null itself.</summary>
    public LiveType? Type { get; protected init; }
    /// <summary>A number, bool, char or string, or a decimal, DateTime, TimeSpan or Guid. An enum gives its number.</summary>
    public object? Plain { get; protected init; }
    /// <summary>Why there is no value, when it is gone.</summary>
    public string Reason { get; protected init; } = "";
    /// <summary>The length of an array in every direction.</summary>
    public int[] Bounds { get; protected init; } = [];
    public int Length => Bounds.Length == 0 ? 0 : Bounds.Aggregate(1, (a, b) => a * b);

    public virtual LiveValue Item(int position) => throw new DebuggerException("It isn't an array.");
    public virtual void Set(LiveValue value) => throw new DebuggerException("This can't be changed.");

    public string TypeName => Type?.Name ?? (Plain is { } p ? LiveType.Spell(p.GetType().FullName!, []) : Kind == LiveKind.Null ? "null" : "");

    /// <summary>One line for a list of variables.</summary>
    public string Text => Kind switch
    {
        LiveKind.Null => "null",
        LiveKind.Gone => $"<{Reason}>",
        LiveKind.Array => $"{{{ArrayName()}}}",
        LiveKind.Object => $"{{{TypeName}}}",
        _ => Type is { IsEnum: true } e ? EnumText(e) : Show(Plain),
    };

    string ArrayName()
    {
        var name = TypeName;
        int at = name.IndexOf('['); // the first one is the array itself, the rest belong to its items
        int end = at < 0 ? -1 : name.IndexOf(']', at);
        return end < 0 ? name : $"{name[..at]}[{string.Join(", ", Bounds)}]{name[(end + 1)..]}";
    }

    string EnumText(LiveType e)
    {
        static ulong Bits(object n) => n switch { ulong u => u, IConvertible c and not char => unchecked((ulong)c.ToInt64(null)), char c => c, _ => 0 };
        var names = e.Def!.Fields.Where(f => f.IsLiteral && f.Constant?.Value is not null).Select(f => (f.Name.String, Value: Bits(f.Constant.Value))).ToList();
        ulong mine = Bits(Plain!);
        if (names.FirstOrDefault(n => n.Value == mine) is { String: { } exact }) return exact;
        if (e.Def.CustomAttributes.IsDefined("System.FlagsAttribute"))
        {
            var parts = new List<string>();
            ulong left = mine;
            foreach (var (name, value) in names.OrderByDescending(n => n.Value))
                if (value != 0 && (left & value) == value) { parts.Insert(0, name); left &= ~value; }
            if (left == 0 && parts.Count > 0) return string.Join(" | ", parts);
        }
        return Show(Plain);
    }

    public static string Show(object? plain) => plain switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        char c => $"{(int)c} '{Escape(c.ToString(), '\'')}'",
        string s => $"\"{Escape(s, '"')}\"",
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => plain.ToString() ?? "",
    };

    static string Escape(string s, char quote)
    {
        if (!s.Any(c => c == quote || c == '\\' || char.IsControl(c))) return s;
        return string.Concat(s.Select(c => c switch
        {
            '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\0' => "\\0", '\\' => "\\\\",
            _ when c == quote => "\\" + c,
            _ when char.IsControl(c) => $"\\u{(int)c:x4}",
            _ => c.ToString(),
        }));
    }

    public static LiveValue Of(object? plain) => new Computed(plain);
    public static LiveValue None(string reason) => new Missing(reason);

    sealed class Computed : LiveValue
    {
        public Computed(object? plain) => (Kind, Plain) = (plain is null ? LiveKind.Null : LiveKind.Plain, plain);
    }

    sealed class Missing : LiveValue
    {
        public Missing(string reason) => (Kind, Reason) = (LiveKind.Gone, reason);
    }

    /// <summary>A number as another type of number, like C# does it without a cast. Fails if it doesn't fit.</summary>
    public static object Fit(object? value, Type wanted)
    {
        try
        {
            if (value is null) throw new DebuggerException($"null can't be stored in a {LiveType.Spell(wanted.FullName!, [])}.");
            if (value.GetType() == wanted) return value;
            if (value is string or bool || wanted == typeof(bool) || wanted == typeof(string) || value is double or float or decimal && wanted.IsPrimitive && wanted != typeof(double) && wanted != typeof(float))
                throw new InvalidCastException();
            if (value is char c) value = (int)c;
            if (wanted == typeof(char)) return (char)Convert.ToUInt16(value, CultureInfo.InvariantCulture);
            if (wanted == typeof(nint)) return checked((nint)Convert.ToInt64(value, CultureInfo.InvariantCulture));
            if (wanted == typeof(nuint)) return checked((nuint)Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            if (value is nint n) value = (long)n;
            if (value is nuint u) value = (ulong)u;
            return Convert.ChangeType(value, wanted, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is InvalidCastException or OverflowException or FormatException) { throw new DebuggerException($"{Show(value)} can't be stored in a {LiveType.Spell(wanted.FullName!, [])}."); }
    }
}
