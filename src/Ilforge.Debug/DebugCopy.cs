using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Pdb;
using dnlib.DotNet.Writer;
using SequencePoint = dnlib.DotNet.Pdb.SequencePoint;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.DebugInfo;
using ICSharpCode.Decompiler.Metadata;

namespace Ilforge.Debug;

public sealed record MethodLocation(uint Token, string Type, string Name, string File, int Line);
public readonly record struct CodeRange(int Start, int End, string File, int Line);
public sealed record IlLine(int Offset, string OpCode, string Operand);

/// <summary>
/// A copy of a .NET program with debug symbols made from its decompiled code, so it can be debugged without the
/// originals. Made once per version of a file and kept in the user's cache folder. The original is never changed.
/// </summary>
public sealed class DebugCopy
{
    const string FormatVersion = "1"; // change when the generated files change
    const int Hidden = 0xFEEFEE;

    readonly ModuleDefMD module;
    readonly Dictionary<string, string[]> sources;

    /// <summary>The file name without its extension.</summary>
    public string Name { get; }
    public string Dll { get; }
    public string Pdb { get; }
    public IReadOnlyList<MethodLocation> Methods { get; }

    public static string CacheFolder => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"), "coriander");

    /// <param name="contents">Used instead of what is in the file, for a program with unsaved patches.</param>
    /// <param name="working">Called if the copy has to be made, which can take a while.</param>
    public static DebugCopy For(string path, Action? working = null, byte[]? contents = null)
    {
        var bytes = contents ?? File.ReadAllBytes(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var folder = Path.Combine(CacheFolder, "symbols", $"{name}-{FormatVersion}-{Convert.ToHexStringLower(SHA256.HashData(bytes))[..24]}");
        if (!File.Exists(Path.Combine(folder, "sources.json")))
        {
            working?.Invoke();
            var parent = Path.GetDirectoryName(folder)!;
            Directory.CreateDirectory(parent);
            var draft = Path.Combine(parent, Path.GetRandomFileName());
            Directory.CreateDirectory(draft);
            try
            {
                Make(path, bytes, name, draft);
                if (Directory.Exists(folder)) Directory.Delete(folder, true); // left unfinished
                Directory.Move(draft, folder);
            }
            finally { if (Directory.Exists(draft)) Directory.Delete(draft, true); }
        }
        return new(folder, name);
    }

    DebugCopy(string folder, string name)
    {
        Name = name;
        Dll = Path.Combine(folder, name + ".dll");
        Pdb = Path.Combine(folder, name + ".pdb");
        sources = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "sources.json")))!
            .ToDictionary(p => p.Key, p => p.Value.Split('\n'));
        module = ModuleDefMD.Load(File.ReadAllBytes(Dll), new ModuleCreationOptions { TryToLoadPdbFromDisk = false, PdbFileOrData = File.ReadAllBytes(Pdb) });
        var methods = new List<MethodLocation>();
        foreach (var type in module.GetTypes())
            foreach (var m in type.Methods)
                if (FirstPoint(m) is { } p)
                    methods.Add(new(m.MDToken.Raw, type.ReflectionFullName.Replace('+', '.'), m.Name, p.Document.Url, p.StartLine));
        Methods = methods;
    }

    /// <summary>Async methods and iterators keep their code in a generated MoveNext method.</summary>
    static MethodDef Body(MethodDef m)
    {
        var machine = m.CustomAttributes.FirstOrDefault(a => a.TypeFullName is
            "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute");
        return machine?.ConstructorArguments.FirstOrDefault().Value is TypeDefOrRefSig { TypeDefOrRef: var t }
            && t.ResolveTypeDef()?.FindMethod("MoveNext") is { } body ? body : m;
    }

    static SequencePoint? FirstPoint(MethodDef m)
    {
        var body = Body(m);
        // Debug builds start with an instruction that does nothing, for the opening brace. The line after it is more use
        if (body == m && m.Body?.Instructions is [{ OpCode.Code: Code.Nop }, { SequencePoint: { StartLine: not Hidden } second }, ..]) return second;
        var points = body.Body?.Instructions.Select(i => i.SequencePoint).Where(p => p is not null && p.StartLine != Hidden).ToList() ?? [];
        // The start of MoveNext runs again after every await or yield, so use the first real line instead
        return (body != m ? points.Where(p => p.StartLine > points[0].StartLine).MinBy(p => p.StartLine) : null) ?? points.FirstOrDefault();
    }

    /// <summary>
    /// The line for a piece of a method's IL. Lines can start a little later here than in other decompiled code (see
    /// CorrectLines), so any that starts inside the piece will do, and otherwise the one the piece is part of.
    /// </summary>
    public (string File, int Line)? Locate(uint method, int start, int end)
    {
        if (module.ResolveToken(method) is not MethodDef { Body: { } body }) return null;
        var points = body.Instructions.Where(i => i.SequencePoint is { StartLine: not Hidden }).ToList();
        var found = points.FirstOrDefault(i => i.Offset >= start && i.Offset < end) ?? points.LastOrDefault(i => i.Offset <= start) ?? points.FirstOrDefault();
        return found is null ? null : (found.SequencePoint.Document.Url, found.SequencePoint.StartLine);
    }

    /// <summary>The decompiled file's own types and methods. Their tokens are the same as in the original.</summary>
    public ModuleDefMD Metadata => module;

    /// <summary>The pieces of IL that belong to one step, in order. Line is 0 for code that has no line.</summary>
    public IReadOnlyList<CodeRange> Ranges(uint method)
    {
        if (module.ResolveToken(method) is not MethodDef { Body: { Instructions: [.., var last] all } }) return [];
        var points = all.Where(i => i.SequencePoint is not null).ToList();
        int end = (int)last.Offset + last.GetSize();
        var ranges = points.Select((p, i) => new CodeRange((int)p.Offset, i + 1 < points.Count ? (int)points[i + 1].Offset : end, p.SequencePoint.Document.Url, p.SequencePoint.StartLine is Hidden ? 0 : p.SequencePoint.StartLine)).ToList();
        if (points.Count > 0 && points[0].Offset > 0) ranges.Insert(0, new(0, (int)points[0].Offset, "", 0));
        return ranges;
    }

    /// <summary>Where a method starts, past what only prepares it.</summary>
    public (uint Method, int Offset)? Start(uint method) =>
        module.ResolveToken(method) is MethodDef m && FirstPoint(m) is { } p && Body(m) is var body ? (body.MDToken.Raw, (int)body.Body.Instructions.First(i => i.SequencePoint == p).Offset) : null;

    /// <summary>The variables that have a name at an offset, by their number.</summary>
    public IReadOnlyList<(int Index, string Name)> Variables(uint method, int offset)
    {
        if (module.ResolveToken(method) is not MethodDef { Body: { PdbMethod.Scope: { } all } }) return [];
        var found = new List<(int, string)>();
        void Look(PdbScope scope)
        {
            if (scope != all && (scope.Start is { } start && offset < start.Offset || scope.End is { } end && offset >= end.Offset)) return;
            found.AddRange(scope.Variables.Where(v => (v.Attributes & PdbLocalAttributes.DebuggerHidden) == 0).Select(v => (v.Local.Index, v.Name)));
            foreach (var inner in scope.Scopes) Look(inner);
        }
        Look(all);
        return found;
    }

    public string[]? Source(string file) => sources.GetValueOrDefault(file);
    public IEnumerable<string> Files => sources.Keys;

    /// <summary>The IL around an offset, and the index of the line it falls on.</summary>
    public (IReadOnlyList<IlLine> Lines, int Current) IL(uint token, int offset, int before, int after)
    {
        if (module.ResolveToken(token) is not MethodDef { Body: { } body }) return ([], -1);
        var all = body.Instructions;
        int at = 0;
        while (at + 1 < all.Count && all[at + 1].Offset <= offset) at++;
        int first = Math.Max(0, at - before);
        return ([.. all.Skip(first).Take(at - first + 1 + after).Select(i => new IlLine((int)i.Offset, i.OpCode.Name, Operand(i.Operand)))], at - first);
    }

    static string Operand(object? o) => o switch
    {
        null => "",
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"",
        dnlib.DotNet.Emit.Instruction i => $"IL_{i.Offset:X4}",
        IList<dnlib.DotNet.Emit.Instruction> many => string.Join(", ", many.Select(i => $"IL_{i.Offset:X4}")),
        IMethod m => $"{m.DeclaringType?.FullName}::{m.Name}",
        IField f => $"{f.DeclaringType?.FullName}::{f.Name}",
        IFormattable n => n.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => o.ToString() ?? "",
    };

    // ---------- making one ----------

    static void Make(string path, byte[] bytes, string name, string folder)
    {
        try
        {
            using (var original = ModuleDefMD.Load(bytes))
            {
                // The runtime wants a debug entry in the file, and unnamed parameters can't be shown or evaluated
                bool changed = NameParameters(original);
                using var file = new PEFile(path, new MemoryStream(bytes), PEStreamOptions.PrefetchEntireImage);
                if (changed || !PortablePdbWriter.HasCodeViewDebugDirectoryEntry(file) || !original.IsILOnly)
                {
                    original.CreatePdbState(PdbFileKind.PortablePDB);
                    bytes = Write(original, name, new MemoryStream());
                }
            }

            using var pe = new PEFile(path, new MemoryStream(bytes), PEStreamOptions.PrefetchEntireImage);
            var settings = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false };
            var decompiler = new CSharpDecompiler(pe, new UniversalAssemblyResolver(path, false, pe.DetectTargetFrameworkId()), settings);
            var symbols = new MemoryStream();
            new PortablePdbWriter { NoLogo = true }.WritePdb(pe, decompiler, settings, symbols);

            using var module = ModuleDefMD.Load(bytes, new ModuleCreationOptions { TryToLoadPdbFromDisk = false, PdbFileOrData = symbols.ToArray() });
            foreach (var m in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)) CorrectLines(m);
            var pdb = new MemoryStream();
            var dll = Write(module, name, pdb);

            File.WriteAllBytes(Path.Combine(folder, name + ".dll"), dll);
            File.WriteAllBytes(Path.Combine(folder, name + ".pdb"), pdb.ToArray());
            File.WriteAllText(Path.Combine(folder, "sources.json"), JsonSerializer.Serialize(Sources(symbols.ToArray())));
        }
        catch (Exception e) when (e is not (DebuggerException or IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            throw new DebuggerException($"Could not prepare {Path.GetFileName(path)} for debugging: {e.Message}");
        }
    }

    static byte[] Write(ModuleDefMD module, string name, Stream pdb)
    {
        // Machine code compiled ahead of time is not copied, so say the file is plain IL
        if (!module.IsILOnly) module.Machine = dnlib.PE.Machine.I386; // with plain IL this means any processor
        module.IsILOnly = true;
        module.Cor20HeaderFlags &= ~dnlib.DotNet.MD.ComImageFlags.ILLibrary;
        module.IsStrongNameSigned = false;
        var options = new ModuleWriterOptions(module) { WritePdb = true, PdbStream = pdb, PdbFileNameInDebugDirectory = name + ".pdb", Logger = DummyLogger.NoThrowInstance };
        // Methods keep their tokens. Parameters may not: added ones would need a table the symbol writer refuses
        options.MetadataOptions.Flags |= MetadataFlags.PreserveRids & ~MetadataFlags.PreserveParamRids | MetadataFlags.KeepOldMaxStack;
        var output = new MemoryStream();
        module.Write(output, options);
        return output.ToArray();
    }

    static bool NameParameters(ModuleDefMD module)
    {
        bool changed = false;
        foreach (var p in module.GetTypes().SelectMany(t => t.Methods).SelectMany(m => m.Parameters))
            if (p.IsNormalMethodParameter && string.IsNullOrWhiteSpace(p.Name))
            {
                p.CreateParamDef();
                p.ParamDef.Name = $"P_{p.MethodSigIndex}"; // what the decompiler calls it
                changed = true;
            }
        return changed;
    }

    /// <summary>
    /// The decompiler starts some lines at a jump that still belongs to the line before, so stepping would show
    /// lines that never ran. Moves those starts to the first instruction after the jump.
    /// </summary>
    static void CorrectLines(MethodDef m)
    {
        var code = m.Body.Instructions;
        var original = code.Select(i => i.SequencePoint).ToArray();
        for (int i = 1; i < code.Count - 1; i++)
        {
            if (original[i] is not { } point || point.StartLine == Hidden) continue;
            int to = i;
            if (code[i].OpCode.Code is Code.Br or Code.Br_S) to = i + 1;
            else if (code[i].IsLdloc() && code[i + 1].IsConditionalBranch() && code[i + 1].OpCode.StackBehaviourPop == StackBehaviour.Popi
                && code[i - 1].IsStloc() && code[i - 1].GetLocal(m.Body.Variables) == code[i].GetLocal(m.Body.Variables)) to = i + 2;
            if (to == i || to >= code.Count || original[to] is not null) continue;
            code[i].SequencePoint = null;
            code[to].SequencePoint = point;
        }
    }

    static Dictionary<string, string> Sources(byte[] pdb)
    {
        var embedded = new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
        using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdb));
        var reader = provider.GetMetadataReader();
        var result = new Dictionary<string, string>();
        foreach (var handle in reader.Documents)
            foreach (var info in reader.GetCustomDebugInformation(handle).Select(reader.GetCustomDebugInformation))
            {
                if (reader.GetGuid(info.Kind) != embedded) continue;
                var blob = reader.GetBlobBytes(info.Value);
                Stream text = new MemoryStream(blob, 4, blob.Length - 4);
                if (BitConverter.ToInt32(blob) > 0) text = new System.IO.Compression.DeflateStream(text, System.IO.Compression.CompressionMode.Decompress);
                result[reader.GetString(reader.GetDocument(handle).Name)] = new StreamReader(text).ReadToEnd().ReplaceLineEndings("\n");
            }
        return result;
    }
}
