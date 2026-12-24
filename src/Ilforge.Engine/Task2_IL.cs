using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    public IReadOnlyList<ILLine> GetIL(uint methodToken) =>
        throw new NotImplementedException("Task 2: disassemble the method (Task2_IL.cs)");
}
