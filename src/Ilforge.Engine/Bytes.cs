using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    readonly byte[] original;
    byte[]? patched; // the file as it would be written now, made when asked for
    bool edited;

    public FileBytes GetBytes(uint token)
    {
        lock (gate)
        {
            var bytes = original;
            if (edited)
            {
                if (patched is null)
                {
                    var ms = new MemoryStream();
                    SaveKeepingTokens(module, ms);
                    patched = ms.ToArray();
                }
                bytes = patched;
            }
            try
            {
                var (start, length) = Find(bytes, token);
                return new(bytes, start, length);
            }
            // Files made hard to read on purpose can still be looked at, without a mark
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or ArgumentException or OverflowException) { return new(bytes, 0, 0); }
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
