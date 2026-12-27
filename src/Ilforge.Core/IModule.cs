namespace Ilforge.Core;

/// <summary>
/// One open assembly. The frontend only ever talks to this interface.
/// Tokens are metadata tokens: 0x02xxxxxx type, 0x04xxxxxx field, 0x06xxxxxx method,
/// 0x14xxxxxx event, 0x17xxxxxx property. 0x00000001 is the module itself.
/// Throw NotImplementedException for anything unfinished; the UI shows its message.
/// Throw ArgumentException for bad input (unknown token, bad operand).
/// </summary>
public partial interface IModule
{
    ModuleInfo Info { get; }

    /// <summary>Top-level types only. Nested types go in TypeNode.Nested.</summary>
    IReadOnlyList<TypeNode> GetTypes();

    /// <summary>IL of a method. Empty for abstract and extern methods.</summary>
    IReadOnlyList<ILLine> GetIL(uint methodToken);

    /// <summary>C# for a type or member, or the assembly attributes for the module. Must reflect patches made since opening.</summary>
    string Decompile(uint token);

    /// <summary>The same C#, and which instructions each line came from.</summary>
    SourceCode GetSource(uint token) => new(Decompile(token), []);

    /// <summary>
    /// The method someone wrote that a generated one came from: lambdas, local functions, iterators and async methods
    /// are compiled into methods of their own. Any other method is its own owner.
    /// </summary>
    uint GetOwner(uint methodToken) => methodToken;

    /// <summary>Every ldstr whose string contains <paramref name="text"/>, ignoring case.</summary>
    IReadOnlyList<Reference> FindStrings(string text);

    /// <summary>Every instruction in this module whose operand is the given type, field or method.</summary>
    IReadOnlyList<Reference> FindReferences(uint token);

    /// <summary>
    /// Replace one instruction. Operand syntax:
    ///   (empty)      no operand
    ///   "text"       string for ldstr, C# style escapes
    ///   42 / 1.5     number
    ///   IL_001A      branch target
    ///   0x06000003   type, field or method token
    /// </summary>
    void PatchInstruction(uint methodToken, int index, string opCode, string operand);

    /// <summary>Compile C# statements and use them as the new method body.</summary>
    CompileResult ReplaceBody(uint methodToken, string csharpBody);

    /// <summary>Write the patched module. Never touches the original file.</summary>
    void Save(Stream output);

    /// <summary>Files stored inside the assembly.</summary>
    IReadOnlyList<ResourceNode> GetResources() => throw new NotImplementedException("Resources are not supported here.");

    ResourceContent GetResource(uint id) => throw new NotImplementedException("Resources are not supported here.");

    /// <summary>The whole file with patches made so far, and where the given type or member is in it.</summary>
    FileBytes GetBytes(uint token) => throw new NotImplementedException("The hex view is not supported here.");

    /// <summary>Decompiles everything into a C# project in an empty folder.</summary>
    /// <param name="progress">Called with files done and files in total, from any thread.</param>
    /// <returns>How many parts could not be decompiled. The files say which, and why.</returns>
    int ExportProject(string folder, Action<int, int>? progress = null) => throw new NotImplementedException("Exporting is not supported here.");
}

public interface IEngine
{
    IModule Open(string path);
}

public record ModuleInfo(string Name, string Runtime, string Architecture, uint? EntryPoint);

/// <param name="Kind">class, struct, interface, enum or delegate</param>
public record TypeNode(uint Token, string Namespace, string Name, string Kind,
    IReadOnlyList<MemberNode> Members, IReadOnlyList<TypeNode> Nested);

/// <param name="Kind">method, field, property or event</param>
/// <param name="Display">What the tree shows, e.g. "Validate(String) : Boolean"</param>
public record MemberNode(uint Token, string Name, string Kind, string Display);

/// <param name="OperandToken">Set when the operand is a type, field or method defined in this module.</param>
/// <param name="IsOutside">The operand is a type or member of another assembly. Locate finds it.</param>
public record ILLine(int Index, uint Offset, string OpCode, string Operand, uint? OperandToken, bool IsOutside = false);

/// <summary>A place in the code: instruction number Index of method MethodToken.</summary>
public record Reference(uint MethodToken, string Method, int Index, string Text);

/// <param name="Id">Made up by the engine for entries inside a .resources file.</param>
/// <param name="Kind">embedded or linked. For an entry, the type of its value.</param>
/// <param name="Entries">What a .resources file contains.</param>
public record ResourceNode(uint Id, string Name, string Kind, IReadOnlyList<ResourceNode> Entries);

/// <param name="Text">Null when it isn't text.</param>
public record ResourceContent(byte[] Data, string? Text);

/// <param name="Length">0 when there is nothing to point at.</param>
public record FileBytes(byte[] Data, int Start, int Length);

/// <param name="Links">In order. Null when unknown.</param>
public record SourceCode(string Text, IReadOnlyList<CodePoint> Points, IReadOnlyList<CodeLink>? Links = null);

/// <summary>A name in the C# and what it stands for.</summary>
/// <param name="File">Where the member is, or null for this module.</param>
/// <param name="Token">0 for something without one, like a local variable.</param>
/// <param name="Kind">type, constructor, method, field, property, event or local</param>
/// <param name="Tip">Its declaration, to show next to it.</param>
/// <param name="Id">The same for every mention of the same thing.</param>
public record CodeLink(int Start, int Length, string? File, uint Token, string Kind, string Tip, int Id);

/// <summary>A piece of C# where a program can be stopped, and the instructions it stands for.</summary>
/// <param name="End">The first IL offset after it.</param>
/// <param name="Line">Counted from 1.</param>
public record CodePoint(uint Method, int Start, int End, int Line, int Column, int EndLine);

public record CompileResult(bool Ok, IReadOnlyList<string> Errors);
