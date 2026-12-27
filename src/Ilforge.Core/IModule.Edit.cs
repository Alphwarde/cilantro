namespace Ilforge.Core;

// What the desktop app offers on top of the basics. An engine can leave these out.
public partial interface IModule
{
    private static NotImplementedException Missing => new("This is not supported here.");

    // ---------- undo ----------

    /// <summary>What Undo would take back, or null.</summary>
    string? UndoName => null;
    string? RedoName => null;
    /// <summary>There are changes since opening or MarkSaved.</summary>
    bool IsEdited => false;
    void MarkSaved() { }
    /// <summary>Added types and members can get another token with any later change. This is how in the last one: old to new.</summary>
    IReadOnlyDictionary<uint, uint> Moved => new Dictionary<uint, uint>();
    /// <returns>The name of the change, or null if there was none.</returns>
    string? Undo() => null;
    /// <summary>What changes until EndGroup counts as one change. Undo can't go further back in the meantime.</summary>
    void BeginGroup(string name) { }
    /// <returns>If there were any changes. Moved then tells about all of them.</returns>
    bool EndGroup() => false;
    string? Redo() => null;

    // ---------- IL ----------

    void InsertInstruction(uint methodToken, int index, string opCode, string operand) => throw Missing;
    void RemoveInstructions(uint methodToken, IReadOnlyCollection<int> indexes) => throw Missing;
    void NopInstructions(uint methodToken, IReadOnlyCollection<int> indexes) => throw Missing;
    void InvertBranch(uint methodToken, int index) => throw Missing;
    /// <summary>Locals, instructions and exception handlers as text that SetBodyText reads back.</summary>
    string GetBodyText(uint methodToken) => throw Missing;
    void SetBodyText(uint methodToken, string text) => throw Missing;

    // ---------- types and members ----------

    /// <summary>What can be changed about a type, member or the module.</summary>
    IReadOnlyList<Setting> GetSettings(uint token) => throw Missing;
    /// <summary>Only the changed ones need to be given.</summary>
    void SetSettings(uint token, IReadOnlyDictionary<string, string> values) => throw Missing;
    void Rename(uint token, string name) => SetSettings(token, new Dictionary<string, string> { ["Name"] = name });
    /// <summary>Refuses if something still uses it.</summary>
    void Delete(uint token) => throw Missing;
    /// <summary>Attributes as C#, one per line.</summary>
    string GetAttributes(uint token) => throw Missing;
    CompileResult SetAttributes(uint token, string csharp) => throw Missing;
    /// <summary>Compiles whole types and adds them to the module.</summary>
    CompileResult AddTypes(string csharp) => throw Missing;
    /// <summary>Compiles methods, fields, properties, events or nested types and adds them to a type.</summary>
    CompileResult AddMembers(uint typeToken, string csharp) => throw Missing;

    /// <summary>A type as C# that can be edited and given to ReplaceType.</summary>
    string GetTypeText(uint typeToken) => throw Missing;
    /// <summary>Compiles what differs from GetTypeText and changes just that.</summary>
    CompileResult ReplaceType(uint typeToken, string csharp) => throw Missing;

    // ---------- resources and bytes ----------

    uint AddResource(string name, byte[] data) => throw Missing;
    void SetResource(uint id, byte[] data) => throw Missing;
    void DeleteResource(uint id) => throw Missing;
    /// <summary>Overwrites bytes of the file as it is now. Refuses if it could no longer be read.</summary>
    void SetBytes(int offset, byte[] data) => throw Missing;

    // ---------- looking around ----------

    /// <summary>IL as text for a type, any member or the module.</summary>
    string Disassemble(uint token) => throw Missing;
    /// <summary>Numbers in the code, given as in C#: 42, 0x2A or 1.5.</summary>
    IReadOnlyList<Reference> FindNumbers(string number) => [];
    /// <summary>Where the operand of an instruction is defined, which may be in another file.</summary>
    MemberPlace? Locate(uint methodToken, int index) => null;
    /// <summary>The assemblies this one uses.</summary>
    IReadOnlyList<AssemblyNode> GetAssemblies() => [];
    /// <summary>How others use it and what it uses itself.</summary>
    IReadOnlyList<AnalysisGroup> Analyze(uint token) => throw Missing;
    /// <summary>What this module does with something defined in another one.</summary>
    IReadOnlyList<AnalysisGroup> Analyze(MemberKey key) => [];
    /// <summary>How other modules can recognize a type or member of this one.</summary>
    MemberKey? KeyOf(uint token) => null;
    /// <summary>Headers and metadata tables of the file.</summary>
    IReadOnlyList<StructureNode> GetStructure() => [];
    string GetStructureText(uint id) => throw Missing;

    void SetOptions(DecompileOptions options) { }
    /// <summary>Like Decompile, but Visual Basic. It is translated from the C#, so it can't be compiled back.</summary>
    string DecompileToBasic(uint token) => throw Missing;
}

/// <param name="Kind">text, flag ("true" or "false") or choice</param>
public record Setting(string Name, string Kind, string Value, IReadOnlyList<string>? Choices = null, string Tip = "");

public record MemberPlace(string File, uint Token);

/// <param name="File">Where it was found, or null.</param>
public record AssemblyNode(uint Token, string Name, string Version, string? File);

public record MemberKey(string Assembly, string Type, string Member, string Signature);

public record AnalysisGroup(string Name, IReadOnlyList<AnalysisItem> Items);

/// <param name="Token">What it is about. 0 when it is in another file; then Outside says which.</param>
/// <param name="Index">The instruction, or null for the member as a whole.</param>
public record AnalysisItem(uint Token, string Name, string Text, int? Index = null, MemberPlace? Outside = null);

public record StructureNode(uint Id, string Name);

/// <param name="Version">A C# version like 7.3, or empty for the newest.</param>
/// <param name="Off">Names from All to switch off.</param>
public record DecompileOptions(string Version, IReadOnlyCollection<string> Off)
{
    /// <summary>What can be switched off, to see what the compiler really made of it.</summary>
    public static IReadOnlyList<(string Name, string Text)> All { get; } =
    [
        ("AsyncAwait", "async and await"), ("YieldReturn", "Iterators (yield return)"), ("AnonymousMethods", "Lambdas and anonymous methods"),
        ("LocalFunctions", "Local functions"), ("AutomaticProperties", "Automatic properties"), ("AutomaticEvents", "Automatic events"),
        ("UsingStatement", "using"), ("ForEachStatement", "foreach"), ("LockStatement", "lock"), ("SwitchStatementOnString", "switch on strings"),
        ("QueryExpressions", "LINQ queries"), ("ObjectOrCollectionInitializers", "Object and collection initializers"),
        ("StringInterpolation", "Interpolated strings"), ("ExtensionMethods", "Extension methods called like members"),
        ("ExpressionTrees", "Expression trees"), ("RecordClasses", "Records"), ("SwitchExpressions", "switch expressions"),
        ("PatternMatching", "Pattern matching"), ("Dynamic", "dynamic"), ("UsingDeclarations", "Short type names, with using at the top"),
        ("ShowXmlDocumentation", "Documentation comments"),
    ];
    /// <summary>Only the newest C# is always allowed to use everything.</summary>
    public static IReadOnlyList<string> Versions { get; } = ["", "14.0", "13.0", "12.0", "11.0", "10.0", "9.0", "8.0", "7.3", "7.0", "6", "5", "4", "3", "2", "1"];
}
