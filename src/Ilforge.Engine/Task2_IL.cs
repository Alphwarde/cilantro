using System.Globalization;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    public IReadOnlyList<ILLine> GetIL(uint methodToken)
    {
        lock (gate)
        {
            var body = Method(methodToken).Body;
            if (body is null) return [];
            body.UpdateInstructionOffsets(); // offsets go stale after a patch
            return body.Instructions.Select((ins, i) =>
                new ILLine(i, ins.Offset, ins.OpCode.Name, Format(ins.Operand), LocalToken(ins.Operand),
                    ins.Operand is ITypeDefOrRef or MemberRef or MethodSpec && LocalToken(ins.Operand) is null)).ToList();
        }
    }

    // Anything ReplaceBody added after loading. dnlib only resolves tokens that were in the file.
    Dictionary<uint, IMDTokenProvider> added = [];

    /// <param name="user">The method that uses it, which decides what T means in it.</param>
    IMDTokenProvider? Resolve(uint token, MethodDef? user = null) =>
        (module.ResolveToken(token, GenericParamContext.Create(user)) as IMDTokenProvider ?? added.GetValueOrDefault(token)) is { } found
        && (found is not IMemberDef member || member.Module is not null) ? found : null; // deleted ones have no module

    static string Format(object? operand) => operand switch
    {
        null => "",
        string s => Quote(s),
        Instruction target => Label(target),
        IList<Instruction> targets => string.Join(", ", targets.Select(Label)),
        Parameter p => p.IsHiddenThisParameter ? "this" : string.IsNullOrEmpty(p.Name) ? $"A_{p.Index}" : p.Name,
        Local l => $"V_{l.Index}",
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => operand.ToString() ?? "",
    };

    static string Label(Instruction? target) => target is null ? "IL_????" : $"IL_{target.Offset:X4}";

    /// <summary>The token of the operand if it is defined in this module, looking through generic instances.</summary>
    static uint? LocalToken(object? operand) => operand switch
    {
        TypeDef or MethodDef or FieldDef => ((IMDTokenProvider)operand).MDToken.Raw,
        MethodSpec spec => LocalToken(spec.Method),
        TypeSpec spec => LocalToken(spec.ScopeType as TypeDef),
        // Members of our own generic types are MemberRefs too: List<T> in this module, used as List<int>
        MemberRef r when r.DeclaringType?.ScopeType is TypeDef owner =>
            r.IsMethodRef ? LocalToken(owner.FindMethod(r.Name, r.MethodSig)) : LocalToken(owner.FindField(r.Name, r.FieldSig)),
        _ => null,
    };

    /// <summary>A C# string literal. Unquote in Task4_Patch.cs reads it back.</summary>
    static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(c).Append(s[++i]);
                continue;
            }
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ when char.IsControl(c) || char.IsSurrogate(c) || c is '\u2028' or '\u2029'
                    || char.GetUnicodeCategory(c) == UnicodeCategory.Format => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }
        return sb.Append('"').ToString();
    }
}
