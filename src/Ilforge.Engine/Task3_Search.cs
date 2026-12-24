using Ilforge.Core;

namespace Ilforge.Engine;

public sealed partial class Module
{
    public IReadOnlyList<Reference> FindStrings(string text) =>
        throw new NotImplementedException("Task 3: string search (Task3_Search.cs)");

    public IReadOnlyList<Reference> FindReferences(uint token) =>
        throw new NotImplementedException("Task 3: cross-references (Task3_Search.cs)");
}
