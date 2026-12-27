using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using dnlib.DotNet;
using Ilforge.Core;
using MethodDefinitionHandle = System.Reflection.Metadata.MethodDefinitionHandle;

namespace Ilforge.Engine;

public sealed partial class Module
{
    byte[] original;
    byte[]? patched; // the file as it would be written now, made when asked for

    public FileBytes GetBytes(uint token)
    {
        lock (gate)
        {
            var bytes = CurrentBytes();
            try
            {
                var (start, length) = Find(bytes, token);
                return new(bytes, start, length);
            }
            // Files made hard to read on purpose can still be looked at, without a mark
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or ArgumentException or OverflowException) { return new(bytes, 0, 0); }
        }
    }

    byte[] CurrentBytes(dnlib.DotNet.Writer.EventHandler2<dnlib.DotNet.Writer.ModuleWriterEventArgs>? watch = null)
    {
        if (done.Count == baked) return original;
        if (patched is not null && watch is null) return patched;
        var ms = new MemoryStream();
        SaveKeepingTokens(module, ms, watch);
        return patched = ms.ToArray();
    }

    public void SetBytes(int offset, byte[] data)
    {
        lock (gate)
        {
            var bytes = (byte[])GetBytes(module.MDToken.Raw).Data.Clone();
            if (offset < 0 || offset > bytes.Length - data.Length) throw new ArgumentException($"The file has {bytes.Length} bytes.");
            if (bytes.AsSpan(offset, data.Length).SequenceEqual(data)) return;
            data.CopyTo(bytes, offset);
            ModuleDefMD changed;
            try
            {
                changed = Load(bytes);
                foreach (var m in changed.GetTypes().SelectMany(t => t.Methods)) _ = m.MethodSig; // reads the tables
            }
            catch (Exception e) { throw new ArgumentException($"The file could no longer be read with that. {e.Message}"); }
            GetResources();
            if (changed.Resources.Count == module.Resources.Count)
                for (int i = 0; i < changed.Resources.Count; i++) resourceIds[changed.Resources[i]] = resourceIds[module.Resources[i]];
            // From here on this is the file, so it can be written byte by byte. Undoing goes back to the module before.
            var (oldModule, oldOriginal, oldBaked, oldAdded) = (module, original, baked, added);
            int position = done.Count + 1;
            void Use(ModuleDefMD m, byte[] o, int b, Dictionary<uint, IMDTokenProvider> a)
            {
                (module, original, baked, added) = (m, o, b, a);
                (resources, references) = (null, null);
            }
            Change($"Change {data.Length} byte{(data.Length == 1 ? "" : "s")}", new Step(() => Use(changed, bytes, position, []), () => Use(oldModule, oldOriginal, oldBaked, oldAdded)));
        }
    }

    /// <summary>A method's body, or for everything else its row in the metadata tables.</summary>
    static (int Start, int Length) Find(byte[] bytes, uint token)
    {
        using var pe = new PEReader(new MemoryStream(bytes));
        var reader = pe.GetMetadataReader();
        var table = (TableIndex)(token >> 24);
        int row = (int)(token & 0xFFFFFF);
        if (table == TableIndex.Module || row == 0 || !Enum.IsDefined(table) || row > reader.GetTableRowCount(table)) return (0, 0);
        if (table == TableIndex.MethodDef)
        {
            int rva = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).RelativeVirtualAddress;
            int index = rva == 0 ? -1 : pe.PEHeaders.GetContainingSectionIndex(rva);
            if (index >= 0)
            {
                var section = pe.PEHeaders.SectionHeaders[index];
                return Within(rva - section.VirtualAddress + section.PointerToRawData, pe.GetMethodBody(rva).Size);
            }
        }
        int size = reader.GetTableRowSize(table);
        return Within(pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(table) + (row - 1) * size, size);

        (int, int) Within(int start, int length) => start >= 0 && length >= 0 && start <= bytes.Length - length ? (start, length) : (0, 0);
    }
}
