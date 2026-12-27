using System.Reflection.PortableExecutable;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.MD;
using Ilforge.Core;

namespace Ilforge.Engine;

// The file as it is stored: headers, sections and metadata tables, with the offset of each row.
public sealed partial class Module
{
    const uint StructureIds = 0xE0000000, TableIds = StructureIds + 0x100;
    const int MostRows = 100_000;

    static readonly string[] Parts = ["Headers", "Sections and directories", "Metadata streams"];

    public IReadOnlyList<StructureNode> GetStructure()
    {
        lock (gate)
        {
            var tables = module.TablesStream;
            // Counts from when it was opened. Adding to them would mean writing the file just to fill the tree
            return [.. Parts.Select((p, i) => new StructureNode(StructureIds + (uint)i, p)),
                .. Enum.GetValues<Table>().Distinct().Where(t => (int)t < 0x40 && tables.Get(t) is { Rows: > 0 }).Select(t => new StructureNode(TableIds + (uint)t, $"{(int)t:X2} {t}"))];
        }
    }

    public string GetStructureText(uint id)
    {
        lock (gate)
        {
            var bytes = GetBytes(module.MDToken.Raw).Data;
            if (id >= TableIds) return TableText(bytes, (Table)(id - TableIds));
            using var pe = new PEReader(new MemoryStream(bytes));
            var sb = new StringBuilder();
            switch (id - StructureIds)
            {
                case 0: Headers(sb, pe.PEHeaders); break;
                case 1:
                    sb.Append($"{"Name",-10}{"Offset",-10}{"Size",-10}{"RVA",-10}{"In memory",-10}Flags\n");
                    foreach (var s in pe.PEHeaders.SectionHeaders) sb.Append($"{s.Name,-10}{s.PointerToRawData,-10:X}{s.SizeOfRawData,-10:X}{s.VirtualAddress,-10:X}{s.VirtualSize,-10:X}{s.SectionCharacteristics}\n");
                    if (pe.PEHeaders.PEHeader is { } h)
                    {
                        sb.Append($"\n{"Directory",-28}{"RVA",-10}Size\n");
                        foreach (var p in typeof(PEHeader).GetProperties().Where(p => p.PropertyType == typeof(DirectoryEntry)))
                            if (p.GetValue(h) is DirectoryEntry { Size: > 0 } d) sb.Append($"{p.Name.Replace("TableDirectory", "").Replace("Directory", ""),-28}{d.RelativeVirtualAddress,-10:X}{d.Size:X}\n");
                    }
                    break;
                case 2:
                    using (var loaded = ModuleDefMD.Load(bytes))
                    {
                        var (file, header) = (loaded.Metadata, loaded.Metadata.MetadataHeader);
                        sb.Append($"Version {header.VersionString}, format {header.MajorVersion}.{header.MinorVersion}, at offset {(uint)header.StartOffset:X}\n\n{"Stream",-14}{"Offset",-10}Size\n");
                        foreach (var s in file.AllStreams) sb.Append($"{s.Name,-14}{(uint)s.StartOffset,-10:X}{(uint)(s.EndOffset - s.StartOffset):X}\n");
                    }
                    break;
                default: throw new ArgumentException($"No part 0x{id:X8}");
            }
            return sb.ToString();
        }
    }

    static void Headers(StringBuilder sb, PEHeaders all)
    {
        foreach (var (title, header) in new[] { ("COFF header", (object?)all.CoffHeader), ("Optional header", all.PEHeader), ("CLI header", all.CorHeader) })
        {
            if (header is null) continue;
            sb.Append($"{title}\n");
            foreach (var p in header.GetType().GetProperties())
            {
                if (p.GetValue(header) is not { } value) continue;
                var text = value switch
                {
                    DirectoryEntry d => d.Size == 0 ? "" : $"RVA {d.RelativeVirtualAddress:X}, size {d.Size:X}",
                    Enum e => $"{Convert.ToInt64(e):X}  {e}",
                    IFormattable n and not Enum => $"{n.ToString("X", null)}{(p.Name == "TimeDateStamp" ? $"  {DateTimeOffset.FromUnixTimeSeconds((uint)(int)value):yyyy-MM-dd HH:mm:ss} UTC, or a checksum in reproducible builds" : "")}",
                    _ => value.ToString() ?? "",
                };
                if (text != "") sb.Append($"    {p.Name,-34}{text}\n");
            }
            sb.Append('\n');
        }
    }

    static string TableText(byte[] bytes, Table which)
    {
        using var loaded = ModuleDefMD.Load(bytes);
        var file = loaded.Metadata;
        var tables = file.TablesStream;
        var table = tables.Get(which) ?? throw new ArgumentException($"There is no table {which}.");
        var columns = table.Columns;
        var rows = new List<string[]> { (string[])["Token", "Offset", .. columns.Select(c => c.Name)] };
        uint count = Math.Min(table.Rows, MostRows);
        for (uint rid = 1; rid <= count; rid++)
        {
            var row = new string[columns.Count + 2];
            row[0] = $"{(uint)which << 24 | rid:X8}";
            row[1] = $"{(uint)table.StartOffset + (rid - 1) * table.RowSize:X}";
            for (int c = 0; c < columns.Count; c++) row[c + 2] = Cell(columns[c].ColumnSize, Number((int)(table.StartOffset + (rid - 1) * table.RowSize + (uint)columns[c].Offset), columns[c].Size));
            rows.Add(row);
        }
        var widths = Enumerable.Range(0, columns.Count + 2).Select(c => Math.Min(60, rows.Max(r => r[c].Length)) + 2).ToArray();
        var sb = new StringBuilder();
        foreach (var r in rows) sb.Append(string.Concat(r.Select((cell, c) => cell.PadRight(widths[c]))).TrimEnd()).Append('\n');
        if (count < table.Rows) sb.Append($"... and {table.Rows - count} more\n");
        return sb.ToString();

        uint Number(int at, int size) => size switch { 1 => bytes[at], 2 => BitConverter.ToUInt16(bytes, at), _ => BitConverter.ToUInt32(bytes, at) };

        string Cell(ColumnSize kind, uint v)
        {
            switch (kind)
            {
                case ColumnSize.Strings: return v == 0 ? "\"\"" : Quote(file.StringsStream.ReadNoNull(v).String);
                case ColumnSize.GUID: return v == 0 ? "0" : file.GuidStream.Read(v)?.ToString() ?? $"{v:X}";
                case ColumnSize.Blob:
                    if (v == 0) return "-";
                    var blob = file.BlobStream.ReadNoNull(v);
                    return Convert.ToHexString(blob, 0, Math.Min(blob.Length, 16)) + (blob.Length > 16 ? $"... ({blob.Length} bytes)" : "");
                case <= ColumnSize.CustomDebugInformation: return v == 0 ? "-" : $"{(uint)kind << 24 | v:X8}";
                case >= ColumnSize.TypeDefOrRef:
                    var coded = typeof(CodedToken).GetField(kind.ToString())?.GetValue(null) as CodedToken;
                    return coded is null ? $"{v:X}" : !coded.Decode(v, out uint token) ? "?" : (token & 0xFFFFFF) == 0 ? "-" : $"{token:X8}";
                default: return $"{v:X}";
            }
        }
    }
}
