using System.Text;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Ilforge.Engine;

// Changing more than one instruction: inserting, removing, and a method's whole IL as text.
public sealed partial class Module
{
    static CilBody Copy(CilBody old)
    {
        var body = new CilBody { InitLocals = old.InitLocals, MaxStack = old.MaxStack, KeepOldMaxStack = old.KeepOldMaxStack };
        Graft.Append(old, old.Instructions, body, t => t, o => o);
        for (int i = 0; i < old.Variables.Count; i++) body.Variables[i].Name = old.Variables[i].Name;
        body.UpdateInstructionOffsets();
        return body;
    }

    /// <summary>Changes a copy of the body and puts it in place, so undoing is putting the old one back.</summary>
    void ChangeBody(uint methodToken, string name, Action<MethodDef, CilBody> change)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            var body = Copy(method.Body ?? throw new ArgumentException("This method has no IL to change."));
            change(method, body);
            FixShortBranches(body);
            Change($"{name} in {method.Name}", Set(() => method.Body, b => method.Body = b, body));
        }
    }

    static void CheckIndex(CilBody body, int index, int end)
    {
        if (index < 0 || index >= end) throw new ArgumentException($"No instruction {index}. The method has {body.Instructions.Count}.");
    }

    public void InsertInstruction(uint methodToken, int index, string opCode, string operand) =>
        ChangeBody(methodToken, "Insert instruction", (method, body) =>
        {
            CheckIndex(body, index, body.Instructions.Count + 1);
            var op = FindOpCode(opCode);
            body.Instructions.Insert(index, new Instruction(op, ParseOperand(method, body, op, operand.Trim(), null)));
        });

    /// <summary>Jumps to a removed instruction go to the one after it.</summary>
    public void RemoveInstructions(uint methodToken, IReadOnlyCollection<int> indexes) =>
        ChangeBody(methodToken, "Remove instructions", (_, body) =>
        {
            foreach (int i in indexes) CheckIndex(body, i, body.Instructions.Count);
            var gone = indexes.Select(i => body.Instructions[i]).ToHashSet();
            if (gone.Count == body.Instructions.Count) throw new ArgumentException("A method needs at least one instruction, such as ret.");
            var next = new Dictionary<Instruction, Instruction?>();
            Instruction? following = null;
            foreach (var ins in body.Instructions.Reverse())
            {
                if (gone.Contains(ins)) next[ins] = following; else following = ins;
            }
            Instruction? Aim(Instruction? i) => i is not null && next.TryGetValue(i, out var n) ? n : i;
            foreach (var ins in body.Instructions.Where(i => !gone.Contains(i)))
            {
                if (ins.Operand is Instruction t) ins.Operand = Aim(t) ?? throw new ArgumentException($"{Label(ins)} jumps to an instruction you are removing, and nothing comes after it.");
                else if (ins.Operand is IList<Instruction> list) ins.Operand = list.Select(t => Aim(t) ?? throw new ArgumentException($"{Label(ins)} jumps to an instruction you are removing, and nothing comes after it.")).ToArray();
            }
            foreach (var h in body.ExceptionHandlers)
            {
                (h.TryStart, h.TryEnd, h.FilterStart) = (Aim(h.TryStart), Aim(h.TryEnd), Aim(h.FilterStart));
                (h.HandlerStart, h.HandlerEnd) = (Aim(h.HandlerStart), Aim(h.HandlerEnd));
            }
            // A block with nothing left in it goes too
            foreach (var h in body.ExceptionHandlers.Where(h => h.TryStart == h.TryEnd || h.HandlerStart == h.HandlerEnd).ToList()) body.ExceptionHandlers.Remove(h);
            foreach (var ins in gone) body.Instructions.Remove(ins);
        });

    public void NopInstructions(uint methodToken, IReadOnlyCollection<int> indexes) =>
        ChangeBody(methodToken, "Replace with nop", (_, body) =>
        {
            foreach (int i in indexes)
            {
                CheckIndex(body, i, body.Instructions.Count);
                (body.Instructions[i].OpCode, body.Instructions[i].Operand) = (OpCodes.Nop, null);
            }
        });

    static readonly (Code, Code)[] Opposites =
    [
        (Code.Brtrue, Code.Brfalse), (Code.Beq, Code.Bne_Un), (Code.Blt, Code.Bge), (Code.Bgt, Code.Ble),
        (Code.Blt_Un, Code.Bge_Un), (Code.Bgt_Un, Code.Ble_Un), (Code.Brtrue_S, Code.Brfalse_S), (Code.Beq_S, Code.Bne_Un_S),
        (Code.Blt_S, Code.Bge_S), (Code.Bgt_S, Code.Ble_S), (Code.Blt_Un_S, Code.Bge_Un_S), (Code.Bgt_Un_S, Code.Ble_Un_S),
    ];

    /// <summary>Makes a conditional jump happen exactly when it didn't.</summary>
    public void InvertBranch(uint methodToken, int index) =>
        ChangeBody(methodToken, "Reverse branch", (_, body) =>
        {
            CheckIndex(body, index, body.Instructions.Count);
            var ins = body.Instructions[index];
            foreach (var (a, b) in Opposites)
                if (ins.OpCode.Code == a || ins.OpCode.Code == b) { ins.OpCode = (ins.OpCode.Code == a ? b : a).ToOpCode(); return; }
            throw new ArgumentException($"{ins.OpCode.Name} is not a conditional jump.");
        });

    // ---------- the whole body as text ----------

    /// <summary>
    /// Locals, instructions and exception handlers, in the form SetBodyText reads. Members are written as tokens,
    /// with their name in a comment.
    /// </summary>
    public string GetBodyText(uint methodToken)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            var body = method.Body ?? throw new ArgumentException("This method has no IL to change.");
            body.UpdateInstructionOffsets();
            var types = new TypeText(this, method);
            var sb = new StringBuilder();
            sb.Append(body.InitLocals ? ".locals init\n" : ".locals\n");
            foreach (var l in body.Variables) sb.Append($"    V_{l.Index} {types.Write(l.Type)}\n");
            sb.Append(".code\n");
            foreach (var i in body.Instructions) sb.Append($"    {$"{Label(i)}: {i.OpCode.Name,-10} {Editable(i.Operand)}".TrimEnd()}\n");
            sb.Append(".handlers\n");
            foreach (var h in body.ExceptionHandlers)
            {
                string kind = h.HandlerType switch
                {
                    ExceptionHandlerType.Catch => "catch " + (h.CatchType is null ? "object" : types.Write(h.CatchType.ToTypeSig())),
                    ExceptionHandlerType.Filter => "filter " + Label(h.FilterStart),
                    var other => other.ToString().ToLowerInvariant(),
                };
                sb.Append($"    try {Label(h.TryStart)} {End(h.TryEnd)} {kind} {Label(h.HandlerStart)} {End(h.HandlerEnd)}\n");
            }
            return sb.ToString();

            static string End(Instruction? i) => i is null ? "end" : Label(i);
        }
    }

    string Editable(object? operand) => operand is MethodSig || TokenOf(operand) is not { } token ? Format(operand) : $"0x{token:X8}  // {Format(operand).ReplaceLineEndings(" ")}";

    /// <summary>A token that ParseOperand understands. What was made since loading has none yet and gets one here.</summary>
    uint? TokenOf(object? operand)
    {
        if (operand is not (ITypeDefOrRef or MemberRef or IMethod or IField) || operand is not IMDTokenProvider p) return null;
        if (p.MDToken.Rid == 0) module.UpdateRowId(p);
        if (module.ResolveToken(p.MDToken.Raw) is null) added.TryAdd(p.MDToken.Raw, p);
        return p.MDToken.Raw;
    }

    [GeneratedRegex(@"^(?:([\w.]+)\s*:)?\s*(?:([a-z][a-z0-9.]*)(?:\s+(.*))?)?$", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex CodeLine();
    [GeneratedRegex(@"^try\s+(\S+)\s+(\S+)\s+(?:(finally|fault)|catch\s+(.+?)|filter\s+(\S+))\s+(\S+)\s+(\S+)$")] private static partial Regex HandlerLine();

    public void SetBodyText(uint methodToken, string text)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            var old = method.Body;
            old?.UpdateInstructionOffsets();
            var types = new TypeText(this, method);
            foreach (var l in old?.Variables ?? Enumerable.Empty<Local>()) types.Remember(l.Type);
            foreach (var h in old?.ExceptionHandlers ?? []) if (h.CatchType is { } c) types.Remember(c.ToTypeSig());
            // Operands that can't be spelled, like the signature of a calli, are found by how they are shown
            var known = new Dictionary<string, object>();
            foreach (var i in old?.Instructions ?? []) if (i.Operand is MethodSig) known.TryAdd(Format(i.Operand), i.Operand);

            var body = new CilBody();
            var labels = new Dictionary<string, Instruction>(StringComparer.OrdinalIgnoreCase);
            var waiting = new List<(int Line, Instruction Ins, string Operand)>();
            var handlers = new List<(int Line, string Text)>();
            var pending = new List<string>(); // labels waiting for their instruction
            string part = ".code";
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            for (int n = 0; n < lines.Length; n++)
            {
                var line = WithoutComment(lines[n]).Trim();
                if (line.Length == 0) continue;
                At(n, () =>
                {
                    if (line.StartsWith('.'))
                    {
                        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        part = words[0];
                        if (part is not (".locals" or ".code" or ".handlers")) throw new ArgumentException($"{part} is not a part of a body. The parts are .locals, .code and .handlers.");
                        if (part == ".locals") body.InitLocals = words.Contains("init");
                    }
                    else if (part == ".locals")
                    {
                        var words = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                        if (words.Length != 2 || words[0] != $"V_{body.Variables.Count}") throw new ArgumentException($"Write V_{body.Variables.Count} and then its type. Locals are numbered in order.");
                        body.Variables.Add(new Local(types.Read(words[1])));
                    }
                    else if (part == ".code")
                    {
                        if (CodeLine().Match(line) is not { Success: true } m) throw new ArgumentException("Write a label if needed, then an opcode and its operand.");
                        if (m.Groups[1].Success)
                        {
                            if (labels.ContainsKey(m.Groups[1].Value) || pending.Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"The label {m.Groups[1].Value} is used twice.");
                            pending.Add(m.Groups[1].Value);
                        }
                        if (!m.Groups[2].Success) return;
                        var ins = new Instruction(FindOpCode(m.Groups[2].Value));
                        foreach (var l in pending) labels[l] = ins;
                        pending.Clear();
                        body.Instructions.Add(ins);
                        waiting.Add((n, ins, m.Groups[3].Value.Trim()));
                    }
                    else handlers.Add((n, line));
                });
            }
            if (body.Instructions.Count == 0) throw new ArgumentException("A method needs at least one instruction, such as ret.");
            if (pending.Count > 0) throw new ArgumentException($"The label {pending[0]} has no instruction after it.");

            Instruction Target(string label) => labels.GetValueOrDefault(label) ?? throw new ArgumentException($"There is no label {label}.");
            foreach (var (n, ins, operand) in waiting)
                At(n, () => ins.Operand = ins.OpCode.OperandType switch
                {
                    OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget => Target(operand),
                    OperandType.InlineSwitch => operand.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Target).ToArray(),
                    OperandType.InlineSig when known.TryGetValue(operand, out var sig) => sig,
                    _ => ParseOperand(method, body, ins.OpCode, operand, null),
                });
            foreach (var (n, line) in handlers)
                At(n, () =>
                {
                    if (HandlerLine().Match(line) is not { Success: true } m)
                        throw new ArgumentException("Write: try START END catch TYPE START END. Or finally, fault or filter LABEL instead of catch TYPE. Every END is the label after the block.");
                    Instruction? End(string label) => label.Equals("end", StringComparison.OrdinalIgnoreCase) ? null : Target(label);
                    var h = new ExceptionHandler(m.Groups[3].Value switch { "finally" => ExceptionHandlerType.Finally, "fault" => ExceptionHandlerType.Fault, _ => m.Groups[5].Success ? ExceptionHandlerType.Filter : ExceptionHandlerType.Catch })
                    {
                        TryStart = Target(m.Groups[1].Value), TryEnd = End(m.Groups[2].Value), HandlerStart = Target(m.Groups[6].Value), HandlerEnd = End(m.Groups[7].Value),
                    };
                    if (m.Groups[4].Success) h.CatchType = types.Read(m.Groups[4].Value).ToTypeDefOrRef();
                    if (m.Groups[5].Success) h.FilterStart = Target(m.Groups[5].Value);
                    body.ExceptionHandlers.Add(h);
                });
            body.UpdateInstructionOffsets();
            FixShortBranches(body);
            if (method.IsAbstract || method.IsPinvokeImpl || method.IsRuntime) throw new ArgumentException("This kind of method can't have a body.");
            Change($"Edit IL of {method.Name}", Set(() => method.Body, b => method.Body = b, body));
        }

        static void At(int line, Action read)
        {
            try { read(); }
            catch (Exception e) when (e is ArgumentException or CompileException) { throw new ArgumentException($"Line {line + 1}: {e.Message}"); }
        }
    }

    /// <summary>Cuts off // unless it is inside a string.</summary>
    static string WithoutComment(string line)
    {
        bool inside = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (inside && line[i] == '\\') i++;
            else if (line[i] == '"') inside = !inside;
            else if (!inside && line[i] == '/' && i + 1 < line.Length && line[i + 1] == '/') return line[..i];
        }
        return line;
    }
}
