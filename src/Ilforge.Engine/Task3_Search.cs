using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    // Matches the string itself, not its escaped display text, so C:\ and line breaks are found.
    public IReadOnlyList<Reference> FindStrings(string text) =>
        Scan(ins => ins.Operand is string s && s.Contains(text, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<Reference> FindReferences(uint token)
    {
        HashSet<uint> wanted;
        lock (gate)
            wanted = Resolve(token) switch
            {
                TypeDef or MethodDef or FieldDef => [token],
                // IL never mentions properties and events, only their accessors
                PropertyDef p => [.. p.GetMethods.Concat(p.SetMethods).Concat(p.OtherMethods).Select(m => m.MDToken.Raw)],
                EventDef e => [.. new[] { e.AddMethod, e.RemoveMethod, e.InvokeMethod }.OfType<MethodDef>()
                    .Concat(e.OtherMethods).Select(m => m.MDToken.Raw)],
                _ => throw new ArgumentException($"No type or member 0x{token:X8}"),
            };
        return Scan(ins => LocalToken(ins.Operand) is uint t && wanted.Contains(t));
    }

    List<Reference> Scan(Func<Instruction, bool> match)
    {
        lock (gate)
        {
            var hits = new List<Reference>();
            foreach (var method in module.GetTypes().SelectMany(t => t.Methods)) // includes nested types
            {
                if (method.Body is not { } body) continue;
                bool fresh = false;
                for (int i = 0; i < body.Instructions.Count; i++)
                {
                    var ins = body.Instructions[i];
                    if (!match(ins)) continue;
                    if (!fresh) { body.UpdateInstructionOffsets(); fresh = true; }
                    hits.Add(new(method.MDToken.Raw, $"{method.DeclaringType.Name}.{method.Name}", i,
                        $"{ins.OpCode.Name} {Format(ins.Operand)}"));
                }
            }
            return hits;
        }
    }
}
