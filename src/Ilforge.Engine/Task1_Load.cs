using Ilforge.Core;
using IModule = Ilforge.Core.IModule; // dnlib has an IModule too

namespace Ilforge.Engine;

public sealed class Engine : IEngine
{
    public IModule Open(string path) => new Module(path);
}

public sealed partial class Module : IModule
{
    public Module(string path) =>
        throw new NotImplementedException("Task 1: load the assembly (Task1_Load.cs)");

    public ModuleInfo Info => throw new NotImplementedException("Task 1: module info");

    public IReadOnlyList<TypeNode> GetTypes() =>
        throw new NotImplementedException("Task 1: list types and members");

    public void Save(Stream output) =>
        throw new NotImplementedException("Task 1: write the module");
}
