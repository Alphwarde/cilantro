using dnlib.DotNet;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>What the module references, plus the rest of its framework, found on this machine.</summary>
    sealed class FrameworkReferences
    {
        public List<MetadataReference> Metadata { get; } = [];
        readonly ModuleDefMD module;
        readonly Dictionary<string, List<AssemblyRef>> forwarders = []; // type name -> assemblies that forward it
        readonly HashSet<string> namespaces = [];
        readonly CSharpCompilation probe;

        public FrameworkReferences(ModuleDefMD module, UniversalAssemblyResolver resolver)
        {
            this.module = module;
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>(module.GetAssemblyRefs().Select(a => a.FullName));
            var seen = new HashSet<string>(queue);
            string? core = null;

            while (queue.TryDequeue(out var fullName))
            {
                var file = resolver.FindAssemblyFile(AssemblyNameReference.Parse(fullName));
                if (file is null) continue;
                Add(file);
            }
            // The whole shared framework, so new code can use more than the original did
            if (core is not null)
                foreach (var file in Directory.EnumerateFiles(core, "*.dll")) Add(file);
            else
                foreach (var extra in new[] { "System", "System.Core" })
                    if (module.GetAssemblyRef("mscorlib") is { } m
                        && resolver.FindAssemblyFile(AssemblyNameReference.Parse(m.FullName.Replace("mscorlib", extra))) is { } file) Add(file);

            probe = CSharpCompilation.Create("probe", references: Metadata);
            if (probe.GetSpecialType(SpecialType.System_Object).TypeKind == TypeKind.Error)
                throw new CompileException("Can't find the .NET framework this file was built for, so there is nothing to compile against. Edit the IL instead.");

            void Walk(INamespaceSymbol n)
            {
                foreach (var child in n.GetNamespaceMembers()) { namespaces.Add(child.ToDisplayString()); Walk(child); }
            }
            Walk(probe.GlobalNamespace);

            void Add(string file)
            {
                if (files.ContainsKey(Path.GetFileNameWithoutExtension(file))) return;
                byte[] bytes = File.ReadAllBytes(file);
                ModuleDefMD m;
                try { m = ModuleDefMD.Load(bytes); }
                catch (BadImageFormatException) { return; } // native library
                using (m)
                {
                    if (m.Assembly is null) return;
                    files[Path.GetFileNameWithoutExtension(file)] = file;
                    Metadata.Add(MetadataReference.CreateFromImage(bytes, filePath: file));
                    if (m.Assembly.Name == "System.Private.CoreLib") core = Path.GetDirectoryName(file);
                    var self = new AssemblyRefUser(m.Assembly.Name, m.Assembly.Version, m.Assembly.PublicKeyToken, m.Assembly.Culture);
                    foreach (var e in m.ExportedTypes.Where(e => e.IsForwarder && e.DeclaringType is null))
                    {
                        if (!forwarders.TryGetValue(e.FullName, out var list)) forwarders[e.FullName] = list = [];
                        list.Add(self);
                    }
                    foreach (var r in m.GetAssemblyRefs().Select(r => r.FullName))
                        if (seen.Add(r)) queue.Enqueue(r);
                }
            }
        }

        /// <summary>A type by its C# name, with the number of type parameters after a backquote.</summary>
        public ITypeDefOrRef? Find(string name)
        {
            // Nested types are written with a dot too, so try every place where the namespace could end
            var parts = name.Split('.');
            for (int n = parts.Length - 1; n >= 0; n--)
            {
                var full = string.Join('.', parts[..(n + 1)]) + string.Concat(parts[(n + 1)..].Select(p => "+" + p));
                if (probe.GetTypeByMetadataName(full) is not { } symbol && (symbol = probe.GetTypesByMetadataName(full).FirstOrDefault()!) is null) continue;
                var chain = new Stack<INamedTypeSymbol>();
                for (var t = symbol; t is not null; t = t.ContainingType) chain.Push(t);
                var outer = chain.Pop();
                var space = outer.ContainingNamespace is { IsGlobalNamespace: false } s ? s.ToDisplayString() : "";
                var a = outer.ContainingAssembly.Identity;
                var from = new AssemblyRefUser(a.Name, a.Version, new PublicKeyToken(a.PublicKeyToken.ToArray()), a.CultureName);
                ITypeDefOrRef found = new TypeRefUser(module, space, outer.MetadataName, ScopeFor(space.Length > 0 ? $"{space}.{outer.MetadataName}" : outer.MetadataName, from));
                foreach (var t in chain) found = new TypeRefUser(module, "", t.MetadataName, (TypeRef)found);
                return found;
            }
            return null;
        }

        public bool HasNamespace(string name) => namespaces.Contains(name);

        /// <summary>
        /// Compiling against the real framework gives references to System.Private.CoreLib. Programs should
        /// reference the public assembly that forwards the type, preferably one this module already uses.
        /// </summary>
        public AssemblyRef ScopeFor(string typeName, IAssembly definedIn)
        {
            var used = module.GetAssemblyRefs().ToList();
            AssemblyRef? Used(string name) => used.FirstOrDefault(a => a.Name == name);
            if (Used(definedIn.Name) is { } direct) return direct;
            var options = forwarders.GetValueOrDefault(typeName) ?? [];
            if (options.Select(o => Used(o.Name)).FirstOrDefault(a => a is not null) is { } known) return known;
            if (definedIn.Name.StartsWith("System.Private.") && options.Count > 0)
                return options.FirstOrDefault(o => o.Name == "System.Runtime")
                    ?? options.FirstOrDefault(o => o.Name != "mscorlib" && o.Name != "netstandard") ?? options[0];
            return definedIn.ToAssemblyRef();
        }
    }
}
