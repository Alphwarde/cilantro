namespace Ilforge.Core;

/// <summary>
/// One open assembly. The frontend only ever talks to this interface.
/// Tokens are metadata tokens: 0x02xxxxxx type, 0x04xxxxxx field, 0x06xxxxxx method,
/// 0x14xxxxxx event, 0x17xxxxxx property.
/// Throw NotImplementedException for anything unfinished; the UI shows its message.
/// Throw ArgumentException for bad input (unknown token, bad operand).
/// </summary>
public interface IModule
{
    ModuleInfo Info { get; }

    /// <summary>Top-level types only. Nested types go in TypeNode.Nested.</summary>
    IReadOnlyList<TypeNode> GetTypes();

    /// <summary>IL of a method. Empty for abstract and extern methods.</summary>
    IReadOnlyList<ILLine> GetIL(uint methodToken);

    /// <summary>C# for a type or member. Must reflect patches made since opening.</summary>
    string Decompile(uint token);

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
public record ILLine(int Index, uint Offset, string OpCode, string Operand, uint? OperandToken);

/// <summary>A place in the code: instruction number Index of method MethodToken.</summary>
public record Reference(uint MethodToken, string Method, int Index, string Text);

public record CompileResult(bool Ok, IReadOnlyList<string> Errors);
