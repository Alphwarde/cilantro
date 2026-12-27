using System.Text;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Util;
using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    const uint ResourceTable = 0x28000000, EntryIds = 0xF0000000;
    const int MaxText = 4 << 20;

    List<ResourceNode>? resources; // read again after a change
    readonly Dictionary<Resource, uint> resourceIds = []; // so a resource keeps its number when others come and go
    uint lastResource = ResourceTable, lastEntry = EntryIds;
    readonly Dictionary<uint, object?> resourceValues = [];
    readonly Dictionary<(uint, string), uint> entryIds = [];

    public IReadOnlyList<ResourceNode> GetResources()
    {
        lock (gate)
        {
            if (resources is not null) return resources;
            var list = new List<ResourceNode>();
            for (int i = 0; i < module.Resources.Count; i++)
            {
                var r = module.Resources[i];
                if (!resourceIds.TryGetValue(r, out var id)) resourceIds[r] = id = ++lastResource;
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
                        var entry = (id, name);
                        if (!entryIds.TryGetValue(entry, out var entryId)) entryIds[entry] = entryId = ++lastEntry;
                        resourceValues[entryId] = value;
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
            if (entryIds.FirstOrDefault(e => e.Value == id).Key.Item2 is { } entry && entry.EndsWith(".baml", StringComparison.OrdinalIgnoreCase) && Xaml(bytes) is { } xaml) return new(bytes, xaml);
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

    /// <summary>WPF windows are stored in a form of their own. This is the XAML they were made from.</summary>
    string? Xaml(byte[] baml)
    {
        try
        {
            Decompiler(); // makes the file it needs
            return new ICSharpCode.BamlDecompiler.XamlDecompiler(new ICSharpCode.BamlDecompiler.BamlDecompilerTypeSystem(decompiledFile!, resolver!), new ICSharpCode.BamlDecompiler.BamlDecompilerSettings { ThrowOnAssemblyResolveErrors = false })
                .Decompile(new MemoryStream(baml)).Xaml.ToString();
        }
        catch (Exception) { return null; } // the bytes are still there to look at
    }

    // ---------- changing ----------

    public uint AddResource(string name, byte[] data)
    {
        lock (gate)
        {
            if (NotEmpty(name) is var n && module.Resources.Any(r => r.Name == n)) throw new ArgumentException($"There is already a resource called {name}.");
            var made = new EmbeddedResource(name, data, ManifestResourceAttributes.Public);
            ChangeResources($"Add {name}", Add(module.Resources, made));
            GetResources();
            return resourceIds[made];
        }
    }

    public void DeleteResource(uint id)
    {
        lock (gate)
        {
            if (OwnerOf(id, out var resource) is { } entry) ChangeEntries(resource, entry, null);
            else ChangeResources($"Delete {resource.Name}", Remove(module.Resources, resource));
        }
    }

    public void SetResource(uint id, byte[] data)
    {
        lock (gate)
        {
            if (OwnerOf(id, out var resource) is { } entry) ChangeEntries(resource, entry, data);
            else Replace(resource, data);
        }
    }

    void Replace(Resource old, byte[] data)
    {
        if (old is not EmbeddedResource) throw new ArgumentException("Only resources inside this file can be changed.");
        var made = new EmbeddedResource(old.Name, data, old.Attributes) { Offset = old.Offset };
        foreach (var a in old.CustomAttributes) made.CustomAttributes.Add(a);
        resourceIds[made] = resourceIds[old]; // it is still the same one to the user
        int at = module.Resources.IndexOf(old);
        ChangeResources($"Change {old.Name}", new Step(() => module.Resources[at] = made, () => module.Resources[at] = old));
    }

    void ChangeResources(string name, Step step) => Change(name, new Step(() => { step.Do(); resources = null; }, () => { step.Undo(); resources = null; }));

    /// <summary>The name of the entry if this is one, and the resource it is in.</summary>
    string? OwnerOf(uint id, out Resource resource)
    {
        GetResources();
        var entry = entryIds.FirstOrDefault(e => e.Value == id).Key;
        uint outer = entry.Item2 is null ? id : entry.Item1;
        resource = module.Resources.FirstOrDefault(r => resourceIds.GetValueOrDefault(r) == outer) ?? throw new ArgumentException($"No resource 0x{id:X8}");
        return entry.Item2;
    }

    /// <summary>Writes a .resources file again with one entry changed, or removed when there is no data.</summary>
    void ChangeEntries(Resource resource, string entry, byte[]? data)
    {
        var set = dnlib.DotNet.Resources.ResourceReader.Read(module, dnlib.IO.ByteArrayDataReaderFactory.CreateReader((byte[])resourceValues[resourceIds[resource]]!));
        var made = set.ReaderType == dnlib.DotNet.Resources.ResourceReaderType.ResourceReader ? dnlib.DotNet.Resources.ResourceElementSet.CreateForResourceReader(module, set.FormatVersion)
            : dnlib.DotNet.Resources.ResourceElementSet.CreateForDeserializingResourceReader(new AssemblyNameInfo(set.ResourceReaderTypeName[(set.ResourceReaderTypeName.IndexOf(',') + 1)..].Trim()).Version, set.FormatVersion);
        foreach (var e in set.ResourceElements)
        {
            if (e.Name != entry) { made.Add(e); continue; }
            if (data is null) continue;
            var code = e.ResourceData.Code;
            var text = Encoding.UTF8.GetString(data);
            object value = code switch
            {
                dnlib.DotNet.Resources.ResourceTypeCode.String => text,
                dnlib.DotNet.Resources.ResourceTypeCode.ByteArray or dnlib.DotNet.Resources.ResourceTypeCode.Stream => data,
                >= dnlib.DotNet.Resources.ResourceTypeCode.Boolean and <= dnlib.DotNet.Resources.ResourceTypeCode.TimeSpan => Primitive(code.ToString(), text.Trim()),
                _ => throw new ArgumentException("This kind of entry can't be changed."),
            };
            made.Add(new() { Name = e.Name, ResourceData = new dnlib.DotNet.Resources.BuiltInResourceData(code, value) });
        }
        var output = new MemoryStream();
        dnlib.DotNet.Resources.ResourceWriter.Write(module, output, made);
        Replace(resource, output.ToArray());

        static object Primitive(string type, string text)
        {
            var t = Type.GetType("System." + type)!;
            try { return t == typeof(TimeSpan) ? TimeSpan.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : Convert.ChangeType(text, t, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException) { throw new ArgumentException($"'{text}' is not a {type}."); }
        }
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
