using System.Text;
using Ilforge.Core;

namespace Ilforge.Web;

/// <summary>Canned data so the UI can run before the real engine exists (--demo).</summary>
public sealed class DemoEngine : IEngine { public IModule Open(string path) => new DemoModule(); }

public sealed class DemoModule : IModule
{
    const uint Main = 0x06000001, Validate = 0x06000002, Licensed = 0x06000003;

    readonly Dictionary<uint, List<ILLine>> il = new()
    {
        [Main] =
        [
            new(0, 0x00, "call", "bool CrackMe.License::IsLicensed()", Licensed),
            new(1, 0x05, "brtrue.s", "IL_0017", null),
            new(2, 0x07, "ldarg.0", "", null),
            new(3, 0x08, "ldc.i4.0", "", null),
            new(4, 0x09, "ldelem.ref", "", null),
            new(5, 0x0A, "call", "bool CrackMe.KeyChecker::Validate(string)", Validate),
            new(6, 0x0F, "brtrue.s", "IL_0017", null),
            new(7, 0x11, "ldstr", "\"Nope.\"", null),
            new(8, 0x16, "br.s", "IL_001C", null),
            new(9, 0x17, "ldstr", "\"Correct!\"", null),
            new(10, 0x1C, "call", "void System.Console::WriteLine(string)", null),
            new(11, 0x21, "ret", "", null),
        ],
        [Validate] =
        [
            new(0, 0x00, "ldarg.0", "", null),
            new(1, 0x01, "ldstr", "\"demo-key\"", null),
            new(2, 0x06, "call", "bool System.String::op_Equality(string, string)", null),
            new(3, 0x0B, "ret", "", null),
        ],
        [Licensed] = [new(0, 0, "ldc.i4.0", "", null), new(1, 1, "ret", "", null)],
    };

    readonly Dictionary<uint, string> body = new()
    {
        [Main] = "if (License.IsLicensed() || KeyChecker.Validate(args[0]))\n{\n    Console.WriteLine(\"Correct!\");\n}\nelse\n{\n    Console.WriteLine(\"Nope.\");\n}",
        [Validate] = "return key == \"demo-key\";",
        [Licensed] = "return false;",
    };

    static readonly Dictionary<uint, string> Signature = new()
    {
        [Main] = "public static void Main(string[] args)",
        [Validate] = "public static bool Validate(string key)",
        [Licensed] = "public static bool IsLicensed()",
    };

    static readonly TypeNode[] Types =
    [
        new(0x02000002, "CrackMe", "Program", "class", [new(Main, "Main", "method", "Main(String[]) : Void")], []),
        new(0x02000003, "CrackMe", "KeyChecker", "class", [new(Validate, "Validate", "method", "Validate(String) : Boolean")], []),
        new(0x02000004, "CrackMe", "License", "class", [new(Licensed, "IsLicensed", "method", "IsLicensed() : Boolean")], []),
    ];

    public ModuleInfo Info => new("CrackMe.dll (demo)", ".NET 10.0", "AnyCPU", Main);
    public IReadOnlyList<TypeNode> GetTypes() => Types;
    public IReadOnlyList<ILLine> GetIL(uint t) => il.TryGetValue(t, out var l) ? l : throw new ArgumentException("Unknown method");

    public string Decompile(uint token)
    {
        if (Signature.ContainsKey(token)) return MethodText(token);
        var type = Types.FirstOrDefault(t => t.Token == token) ?? throw new ArgumentException("Unknown token");
        return $"using System;\n\nnamespace {type.Namespace};\n\npublic static class {type.Name}\n{{\n"
            + string.Join("\n\n", type.Members.Select(m => Indent(MethodText(m.Token)))) + "\n}\n";
    }

    string MethodText(uint t) => $"{Signature[t]}\n{{\n{Indent(body[t])}\n}}";
    static string Indent(string s) => string.Join("\n", s.Split('\n').Select(l => "    " + l));
    static string Name(uint t) => Types.SelectMany(x => x.Members.Select(m => (m.Token, Full: $"{x.Name}.{m.Name}"))).First(x => x.Token == t).Full;

    IReadOnlyList<Reference> Where(Func<ILLine, bool> match) =>
        [.. il.SelectMany(m => m.Value.Where(match).Select(l => new Reference(m.Key, Name(m.Key), l.Index, $"{l.OpCode} {l.Operand}")))];

    public IReadOnlyList<Reference> FindStrings(string text) =>
        Where(l => l.OpCode == "ldstr" && l.Operand.Contains(text, StringComparison.OrdinalIgnoreCase));
    public IReadOnlyList<Reference> FindReferences(uint token) => Where(l => l.OperandToken == token);

    public void PatchInstruction(uint t, int index, string opCode, string operand) =>
        il[t][index] = il[t][index] with { OpCode = opCode, Operand = operand, OperandToken = null };

    public CompileResult ReplaceBody(uint t, string text)
    {
        if (!text.TrimEnd().EndsWith(';') && !text.TrimEnd().EndsWith('}')) return new(false, ["(1,1): error CS1002: ; expected"]);
        body[t] = text;
        return new(true, []);
    }

    public void Save(Stream output) => output.Write(Encoding.UTF8.GetBytes("ilforge demo file, not a real assembly\n"));
}
