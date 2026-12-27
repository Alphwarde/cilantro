using System.Text;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Util;
using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    const uint ResourceTable = 0x28000000, EntryIds = 0xF0000000;
    const int MaxText = 4 << 20;

    List<ResourceNode>? resources; // never changes: patches only touch code
    readonly Dictionary<uint, object?> resourceValues = [];

    public IReadOnlyList<ResourceNode> GetResources()
    {
        lock (gate)
        {
            if (resources is not null) return resources;
            var list = new List<ResourceNode>();
            uint entryId = EntryIds;
            for (int i = 0; i < module.Resources.Count; i++)
            {
                var r = module.Resources[i];
                uint id = ResourceTable + (uint)i + 1;
                resourceValues[id] = r switch
                {
                    EmbeddedResource e => e.CreateReader().ToArray(),
                    LinkedResource l => $"This resource is in a separate file: {l.FileName}",
                    AssemblyLinkedResource a => $"This resource is in another assembly: {a.Assembly.FullName}",
                    _ => "Unknown kind of resource.",
                };
                var entries = new List<ResourceNode>();
                if (resourceValues[id] is byte[] data && r.Name.EndsWith(".resources"))
                    foreach (var (name, value) in Entries(data))
                    {
                        resourceValues[++entryId] = value;
                        entries.Add(new(entryId, name, TypeOf(value), []));
                    }
                list.Add(new(id, r.Name, r is EmbeddedResource ? "embedded" : "linked", entries));
            }
            return resources = list;
        }
    }

    public ResourceContent GetResource(uint id)
    {
        lock (gate)
        {
            var node = GetResources().FirstOrDefault(r => r.Id == id);
            if (!resourceValues.TryGetValue(id, out var value)) throw new ArgumentException($"No resource 0x{id:X8}");
            if (node is { Entries.Count: > 0 })
                return new(ToBytes(value), string.Join("\n", node.Entries.Select(e => $"{e.Name}  ({e.Kind}){Summary(resourceValues[e.Id])}")));
            var bytes = ToBytes(value);
            return new(bytes, value is byte[] or Stream or ResourceSerializedObject ? AsText(bytes) : value?.ToString() ?? "null");
        }
    }

    /// <summary>What a .resources file holds. Objects in it are kept as bytes and never created, which could run code.</summary>
    static List<KeyValuePair<string, object?>> Entries(byte[] data)
    {
        try
        {
            using var file = new ResourcesFile(new MemoryStream(data), false);
            return [.. file.Select(e => KeyValuePair.Create(e.Key, (object?)e.Value)).OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or ArgumentException or FormatException or OverflowException or NotSupportedException) { return []; } // still readable as hex
    }

    static string TypeOf(object? value) => value switch
    {
        null => "null",
        byte[] or Stream => "bytes",
        ResourceSerializedObject o => o.TypeName?.Split(',')[0] ?? "object",
        _ => value.GetType().Name,
    };

    static byte[] ToBytes(object? value)
    {
        switch (value)
        {
            case byte[] b: return b;
            case ResourceSerializedObject o: return o.GetBytes();
            case Stream s:
                var copy = new MemoryStream();
                s.Position = 0;
                s.CopyTo(copy);
                return copy.ToArray();
            default: return Encoding.UTF8.GetBytes(value?.ToString() ?? "");
        }
    }

    static string Summary(object? value)
    {
        if (value is byte[] or Stream or ResourceSerializedObject or null) return "";
        var text = value.ToString() ?? "";
        return " = " + (text.Length > 200 ? text[..200] + "…" : text).ReplaceLineEndings("⏎");
    }

    /// <summary>The text, or null if these bytes are something else.</summary>
    static string? AsText(byte[] data)
    {
        if (data.Length > MaxText) return null;
        Encoding encoding = data is [0xFF, 0xFE, ..] ? new UnicodeEncoding(false, true, true)
            : data is [0xFE, 0xFF, ..] ? new UnicodeEncoding(true, true, true) : new UTF8Encoding(true, true);
        try
        {
            var text = encoding.GetString(data).TrimStart('\uFEFF');
            return text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f')) ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }
}
