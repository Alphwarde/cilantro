using System.Reflection.PortableExecutable;
using dnlib.DotNet;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.Metadata;
using Ilforge.Core;
using IAssemblyResolver = dnlib.DotNet.IAssemblyResolver;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>Finds the assemblies a module refers to, next to it or in the .NET it was made for.</summary>
    sealed class Neighbors(Module home) : IAssemblyResolver
    {
        readonly Dictionary<string, AssemblyDef?> found = new(StringComparer.OrdinalIgnoreCase);
        UniversalAssemblyResolver? files;

        public string? FileOf(IAssembly assembly)
        {
            if (files is null)
            {
                // The one from the decompiler may not exist yet, and making it would write the whole module
                using var pe = new PEFile(home.module.Name, new MemoryStream(home.original), PEStreamOptions.PrefetchEntireImage);
                files = new UniversalAssemblyResolver(home.originalPath, false, pe.DetectTargetFrameworkId());
            }
            try { return files.FindAssemblyFile(AssemblyNameReference.Parse(assembly.FullName)); }
            catch (Exception e) when (e is IOException or ArgumentException or BadImageFormatException) { return null; }
        }

        public AssemblyDef? Resolve(IAssembly assembly, ModuleDef source)
        {
            if (home.module?.Assembly is { } own && own.Name == assembly.Name) return own;
            var name = assembly.FullName;
            if (found.TryGetValue(name, out var known)) return known;
            found[name] = null; // in case it is damaged
            if (FileOf(assembly) is not { } file) return null;
            try
            {
                var context = new ModuleContext(this);
                var module = ModuleDefMD.Load(File.ReadAllBytes(file), context);
                context.Resolver = new Resolver(this) { ProjectWinMDRefs = false };
                module.Location = file;
                return found[name] = module.Assembly;
            }
            catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public IReadOnlyList<AssemblyNode> GetAssemblies()
    {
        lock (gate)
        {
            var neighbors = (Neighbors)module.Context.AssemblyResolver;
            return [.. module.GetAssemblyRefs().OrderBy(a => a.Name.String, StringComparer.OrdinalIgnoreCase).Select(a => new AssemblyNode(a.MDToken.Raw, a.Name, a.Version.ToString(), neighbors.FileOf(a)))];
        }
    }

    public MemberPlace? Locate(uint methodToken, int index)
    {
        lock (gate)
        {
            var code = Method(methodToken).Body?.Instructions;
            return code is null || index < 0 || index >= code.Count ? null : PlaceOf(code[index].Operand);
        }
    }

    static MemberPlace? PlaceOf(object? operand)
    {
        IMemberDef? found = operand switch
        {
            MethodSpec s => (s.Method as IMethod).ResolveMethodDef(),
            MemberRef { IsMethodRef: true } r => r.ResolveMethodDef(),
            MemberRef r => r.ResolveFieldDef(),
            ITypeDefOrRef t => t.ScopeType.ResolveTypeDef(),
            IMemberDef d => d,
            _ => null,
        };
        return found?.Module is ModuleDefMD { Location.Length: > 0 } m ? new(m.Location, found.MDToken.Raw) : null;
    }
}
