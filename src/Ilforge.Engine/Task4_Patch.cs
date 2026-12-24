using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    public void PatchInstruction(uint methodToken, int index, string opCode, string operand) =>
        throw new NotImplementedException("Task 4: patch an instruction (Task4_Patch.cs)");
}
