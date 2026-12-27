using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    public SourceCode GetSource(uint token)
    {
        lock (gate)
        {
            if (token == module.MDToken.Raw) return new(Decompile(token), []);
            var decompiler = Decompiler();
            var tree = decompiler.Decompile(Handle(token));
            var text = new StringWriter();
            var format = settings.CSharpFormattingOptions;
            var links = new LinkWriter(this, text, TokenWriter.CreateWriterThatSetsLocationsInAST(text, format.IndentationString));
            // The writer notes where each piece of code ends up, which the points below need
            tree.AcceptVisitor(new CSharpOutputVisitor(links, format));
            var points = new List<CodePoint>();
            foreach (var (function, found) in decompiler.CreateSequencePoints(tree))
            {
                if ((function.MoveNextMethod ?? function.Method) is not { MetadataToken.IsNil: false } method) continue;
                var from = (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(method.MetadataToken);
                points.AddRange(found.Where(p => !p.IsHidden).Select(p => new CodePoint(from, RealStart(from, p.Offset, p.EndOffset), p.EndOffset, p.StartLine, p.StartColumn, p.EndLine)));
            }
            return new(text.ToString(), points, links.Links);
        }
    }

    /// <summary>
    /// The decompiler starts some lines at a jump that still belongs to the line before. The line itself starts after it.
    /// </summary>
    int RealStart(uint method, int start, int end)
    {
        if (Resolve(method) is not MethodDef { Body: { } body }) return start;
        var code = body.Instructions;
        int i = 0;
        while (i < code.Count && code[i].Offset < start) i++;
        if (i == 0 || i >= code.Count - 1) return start;
        int to = code[i].OpCode.Code is Code.Br or Code.Br_S ? i + 1
            : code[i].IsLdloc() && code[i + 1].OpCode.Code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S && code[i - 1].IsStloc()
                && code[i - 1].GetLocal(body.Variables) == code[i].GetLocal(body.Variables) ? i + 2 : i;
        return to < code.Count && code[to].Offset < end ? (int)code[to].Offset : start;
    }

    public uint GetOwner(uint methodToken)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            var seen = new HashSet<MethodDef>();
            while (seen.Add(method) && IsGenerated(method) && Maker(method) is { } maker) method = maker;
            return IsGenerated(method) ? methodToken : method.MDToken.Raw;
        }
    }

    // Names a C# compiler gives to what it makes itself: <Main>b__0, <Main>g__Local|0_0, <Count>d__1.MoveNext
    static bool IsGenerated(MethodDef m) => m.Name.StartsWith("<") && !m.Name.StartsWith("<Main>$") || IsMachine(m.DeclaringType);
    static bool IsMachine(TypeDef t) => t.DeclaringType is not null && t.Name.StartsWith("<") && t.Interfaces.Any(i =>
        i.Interface.FullName is "System.Runtime.CompilerServices.IAsyncStateMachine" or "System.Collections.IEnumerator" || i.Interface.FullName.StartsWith("System.Collections.Generic.IAsyncEnumerator"));

    /// <summary>The method that starts this state machine, or that uses this lambda or local function.</summary>
    static MethodDef? Maker(MethodDef generated)
    {
        var machine = IsMachine(generated.DeclaringType) ? generated.DeclaringType : null;
        var outer = generated.DeclaringType;
        while (outer.DeclaringType is not null && outer.Name.StartsWith("<")) outer = outer.DeclaringType;
        var near = outer.NestedTypes.Where(t => t.Name.StartsWith("<")).SelectMany(t => t.NestedTypes.Prepend(t)).Prepend(outer).SelectMany(t => t.Methods);
        return near.FirstOrDefault(m => m != generated && (machine is not null
            ? m.CustomAttributes.Any(a => a.TypeFullName.EndsWith("StateMachineAttribute") && a.ConstructorArguments.FirstOrDefault().Value is TypeDefOrRefSig s && s.TypeDefOrRef.ResolveTypeDef() == machine)
            : m.HasBody && m.Body.Instructions.Any(i => i.Operand is IMethod used && used.IsMethod && (used is MethodSpec spec ? spec.Method : used).ResolveMethodDef() == generated)));
    }
}
