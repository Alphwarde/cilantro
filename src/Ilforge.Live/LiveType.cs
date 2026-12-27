using dnlib.DotNet;
using Ilforge.Debug;

namespace Ilforge.Live;

/// <summary>A .NET file that the program has loaded.</summary>
public sealed class LoadedFile
{
    /// <summary>The original, also when the program runs from a copy of it.</summary>
    public required string Path { get; init; }
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    /// <summary>What the engine calls it.</summary>
    public required object Handle { get; init; }
    /// <summary>With its decompiled lines, for a file whose code can be looked into.</summary>
    public DebugCopy? Copy { get; set; }
    /// <summary>The id that changes with every build, if the running program told.</summary>
    public Guid? Version { get; init; }

    /// <summary>Its types and methods, or null if the file can't be read here.</summary>
    public ModuleDefMD? Metadata
    {
        get
        {
            if (Copy is not null) return Copy.Metadata;
            if (field is null && !tried)
            {
                tried = true;
                try { field = File.Exists(Path) ? ModuleDefMD.Load(Path) : null; } catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException) { }
                if (field is not null && Version is { } v && field.Mvid != v) field = null; // was replaced since
            }
            return field;
        }
    }
    bool tried;
}

/// <summary>The type of a value in the program.</summary>
public sealed class LiveType
{
    /// <summary>What the engine calls it.</summary>
    public required object Handle { get; init; }
    /// <summary>Written like in C#.</summary>
    public required string Name { get; init; }
    public LoadedFile? File { get; init; }
    public TypeDef? Def { get; init; }
    public Func<LiveType?> FindBase { get; init; } = () => null;

    public LiveType? Base { get { if (!looked) { field = FindBase(); looked = true; } return field; } }
    bool looked;

    /// <summary>It, then what it inherits from.</summary>
    public IEnumerable<LiveType> Line { get { for (var t = this; t is not null; t = t.Base) yield return t; } }

    public bool IsEnum => Def?.IsEnum == true;
    public override string ToString() => Name;

    static readonly Dictionary<string, string> Short = new()
    {
        ["System.Boolean"] = "bool", ["System.Byte"] = "byte", ["System.SByte"] = "sbyte", ["System.Char"] = "char", ["System.Decimal"] = "decimal", ["System.Double"] = "double", ["System.Single"] = "float",
        ["System.Int32"] = "int", ["System.UInt32"] = "uint", ["System.IntPtr"] = "nint", ["System.UIntPtr"] = "nuint", ["System.Int64"] = "long", ["System.UInt64"] = "ulong", ["System.Int16"] = "short", ["System.UInt16"] = "ushort",
        ["System.Object"] = "object", ["System.String"] = "string", ["System.Void"] = "void",
    };

    /// <summary>The C# name of a type, with its generic arguments spread over the types it is nested in.</summary>
    public static string Spell(string fullName, IReadOnlyList<string> arguments)
    {
        if (Short.TryGetValue(fullName, out var word)) return word;
        if (fullName == "System.Nullable`1" && arguments is [var only]) return only + "?";
        if (fullName.StartsWith("System.ValueTuple`") && arguments.Count > 1) return $"({string.Join(", ", arguments)})";
        int used = 0;
        return string.Join('.', fullName.Split('+', '/').Select(part =>
        {
            int tick = part.LastIndexOf('`');
            if (tick < 0 || !int.TryParse(part[(tick + 1)..], out int count)) return part;
            var mine = arguments.Skip(used).Take(count).ToList();
            used += count;
            return $"{part[..tick]}<{(mine.Count == 0 ? new string(',', count - 1) : string.Join(", ", mine))}>";
        }));
    }

    public static string Spell(TypeSig? sig) => sig switch
    {
        null => "?",
        SZArraySig a => Spell(a.Next) + "[]",
        ArraySig a => $"{Spell(a.Next)}[{new string(',', (int)Math.Max(1, a.Rank) - 1)}]",
        ByRefSig r => "ref " + Spell(r.Next),
        PtrSig p => Spell(p.Next) + "*",
        GenericInstSig g => Spell(g.GenericType.TypeDefOrRef.ReflectionFullName, [.. g.GenericArguments.Select(Spell)]),
        GenericSig v => v.GenericParam?.Name ?? $"T{v.Number}",
        TypeDefOrRefSig t => Spell(t.TypeDefOrRef.ReflectionFullName, []),
        { Next: { } next } => Spell(next),
        _ => sig.FullName,
    };
}
