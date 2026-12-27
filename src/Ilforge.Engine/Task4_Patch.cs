using System.Globalization;
using System.Reflection;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Ilforge.Engine;

public sealed partial class Module
{
    static readonly Dictionary<string, OpCode> OpCodesByName =
        typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode))
            .Select(f => (OpCode)f.GetValue(null)!)
            .Where(o => o.OpCodeType != OpCodeType.Nternal) // placeholders, not real instructions
            .GroupBy(o => o.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    public void PatchInstruction(uint methodToken, int index, string opCode, string operand)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            var body = method.Body ?? throw new ArgumentException("This method has no IL to patch.");
            if (index < 0 || index >= body.Instructions.Count)
                throw new ArgumentException($"No instruction {index}. The method has {body.Instructions.Count}.");
            var op = FindOpCode(opCode);

            body.UpdateInstructionOffsets(); // labels are offsets
            var ins = body.Instructions[index];
            var value = ParseOperand(method, body, op, operand.Trim(), ins.Operand);

            // The label was looked up in the old body, so find the same place in the copy
            var changed = Copy(body);
            Instruction In(Instruction i) => changed.Instructions[body.Instructions.IndexOf(i)];
            changed.Instructions[index].OpCode = op;
            changed.Instructions[index].Operand = value switch
            {
                Instruction t => In(t),
                IList<Instruction> list => list.Select(In).ToArray(),
                Local l => changed.Variables[l.Index],
                _ => value,
            };
            FixShortBranches(changed);
            Change($"Patch {method.Name}", Set(() => method.Body, b => method.Body = b, changed));
        }
    }

    static OpCode FindOpCode(string name) =>
        OpCodesByName.TryGetValue(name.Trim(), out var op) ? op : throw new ArgumentException($"Unknown opcode '{name}'.");

    object? ParseOperand(MethodDef method, CilBody body, OpCode op, string text, object? current)
    {
        // The edit box starts with the current operand. Unchanged text means "keep it", which is
        // the only way to spell some operands, like a method in another assembly.
        if (text.Length > 0 && Fits(op, current)
            && (text == Format(current) || LocalToken(current) is uint t && TryToken(text, out var same) && same == t))
            return current;

        switch (op.OperandType)
        {
            case OperandType.InlineNone:
                return text.Length == 0 ? null : throw new ArgumentException($"{op.Name} takes no operand.");
            case OperandType.InlineString:
                return Unquote(text);
            case OperandType.InlineI:
                return (int)ParseInteger(text, 32);
            case OperandType.InlineI8:
                return ParseInteger(text, 64);
            case OperandType.ShortInlineI when op.Code == Code.Ldc_I4_S:
                return (sbyte)ParseInteger(text, 8);
            case OperandType.ShortInlineI: // unaligned. and no.
                return byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
                    ? b : throw new ArgumentException($"{op.Name} needs a number from 0 to 255.");
            case OperandType.InlineR:
                return ParseDouble(text);
            case OperandType.ShortInlineR:
                return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
                    ? f : throw new ArgumentException($"'{text}' is not a number.");
            case OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget:
                return ParseLabel(body, text);
            case OperandType.InlineSwitch:
                return text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => ParseLabel(body, x)).ToArray();
            case OperandType.InlineVar or OperandType.ShortInlineVar:
                object variable = op.Name.Contains("arg") ? ParseArgument(method, text) : ParseLocal(body, text);
                int slot = variable is Local l ? l.Index : ((Parameter)variable).Index;
                if (op.OperandType == OperandType.ShortInlineVar && slot > 255)
                    throw new ArgumentException($"{op.Name} only reaches slot 255. Use {op.Name[..^2]}.");
                return variable;
            case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType
                or OperandType.InlineTok or OperandType.InlineSig:
                if (!TryToken(text, out var token))
                {
                    var types = new TypeText(this, method);
                    object named = text.Contains("::") ? types.Member(text)
                        : op.OperandType is OperandType.InlineType or OperandType.InlineTok ? types.Read(text).ToTypeDefOrRef()
                        : throw new ArgumentException($"{op.Name} needs a token like 0x06000003, or a name like System.Console::WriteLine(string).");
                    return Fits(op, named) ? named : throw new ArgumentException($"{text} is not something {op.Name} can use.");
                }
                object? target = Resolve(token, method);
                if (target is StandAloneSig sig) target = sig.MethodSig;
                return Fits(op, target) ? target : throw new ArgumentException($"0x{token:X8} is not something {op.Name} can use.");
            default:
                throw new ArgumentException($"{op.Name} is not supported.");
        }
    }

    static bool Fits(OpCode op, object? value) => op.OperandType switch
    {
        // MemberRef is both IMethod and IField, so ask it which one it is
        OperandType.InlineMethod => value is MethodDef or MethodSpec or MemberRef { IsMethodRef: true },
        OperandType.InlineField => value is FieldDef or MemberRef { IsFieldRef: true },
        OperandType.InlineType => value is ITypeDefOrRef,
        OperandType.InlineTok => value is ITypeDefOrRef or FieldDef or MethodDef or MethodSpec or MemberRef,
        OperandType.InlineSig => value is MethodSig,
        _ => false, // everything else can be parsed from its own text
    };

    static bool TryToken(string text, out uint token)
    {
        token = 0;
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out token);
    }

    static Instruction ParseLabel(CilBody body, string text) =>
        text.StartsWith("IL_", StringComparison.OrdinalIgnoreCase)
        && uint.TryParse(text.AsSpan(3), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var offset)
        && body.Instructions.FirstOrDefault(i => i.Offset == offset) is { } target
            ? target : throw new ArgumentException($"No instruction at '{text}'. Use a label like IL_001A.");

    /// <summary>A name, "this", or a slot number as in IL: 0 is "this" in instance methods.</summary>
    static Parameter ParseArgument(MethodDef method, string text) =>
        method.Parameters.FirstOrDefault(p => Format(p) == text)
        ?? method.Parameters.FirstOrDefault(p => $"{p.Index}" == text || $"A_{p.Index}" == text)
        ?? throw new ArgumentException($"No argument '{text}'. This method has: {string.Join(", ", method.Parameters.Select(Format))}.");

    static Local ParseLocal(CilBody body, string text) =>
        body.Variables.FirstOrDefault(l => $"V_{l.Index}" == text || $"{l.Index}" == text)
        ?? throw new ArgumentException($"No local '{text}'. This method has {body.Variables.Count}, starting at V_0.");

    /// <summary>Decimal, or hex as raw bits, so 0xFFFFFFFF is -1 for ldc.i4.</summary>
    static long ParseInteger(string text, int bits)
    {
        bool negative = text.StartsWith('-');
        var digits = negative ? text[1..] : text;
        bool hex = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!ulong.TryParse(hex ? digits[2..] : digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out var magnitude))
            throw new ArgumentException($"'{text}' is not a whole number.");
        var value = negative ? -(Int128)magnitude : magnitude;
        var half = (Int128)1 << (bits - 1);
        if (value < -half || value >= (hex && !negative ? half * 2 : half))
            throw new ArgumentException($"{text} does not fit in {bits} bits.");
        return unchecked((long)value);
    }

    static double ParseDouble(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d : throw new ArgumentException($"'{text}' is not a number.");

    /// <summary>br.s reaches about 127 bytes. If one no longer does, let dnlib pick the sizes again.</summary>
    static void FixShortBranches(CilBody body)
    {
        body.UpdateInstructionOffsets();
        bool tooFar = body.Instructions.Any(i => i.OpCode.OperandType == OperandType.ShortInlineBrTarget
            && i.Operand is Instruction target
            && (long)target.Offset - (i.Offset + i.GetSize()) is < sbyte.MinValue or > sbyte.MaxValue);
        if (!tooFar) return;
        body.SimplifyBranches();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    static string Unquote(string text)
    {
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"')
            throw new ArgumentException("Put the string in double quotes.");
        var sb = new StringBuilder();
        int i = 1, end = text.Length - 1;
        while (i < end)
        {
            char c = text[i++];
            if (c == '"') throw new ArgumentException("Write a quote inside the string as \\\".");
            if (c != '\\') { sb.Append(c); continue; }
            if (i == end) throw new ArgumentException("The string ends in the middle of an escape. Write a backslash as \\\\.");
            switch (c = text[i++])
            {
                case '"' or '\\' or '\'': sb.Append(c); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case '0': sb.Append('\0'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'e': sb.Append('\u001B'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case 'x': sb.Append((char)Hex(1, 4)); break;
                case 'u': sb.Append((char)Hex(4, 4)); break;
                case 'U':
                    var rune = Hex(8, 8);
                    sb.Append(Rune.IsValid(rune) ? new Rune(rune).ToString() : throw new ArgumentException("Not a Unicode character."));
                    break;
                default: throw new ArgumentException($"Unknown escape \\{c}. Write a backslash as \\\\.");
            }
        }
        return sb.ToString();

        uint Hex(int min, int max)
        {
            int start = i;
            while (i < end && i - start < max && char.IsAsciiHexDigit(text[i])) i++;
            if (i - start < min) throw new ArgumentException($"A \\{text[start - 1]} escape needs {min} hex digit(s).");
            return uint.Parse(text.AsSpan(start, i - start), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }
    }
}
