using System.Text;
using dnlib.DotNet;
using ICSharpCode.Decompiler.CSharp.Syntax;
using Ilforge.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ilforge.Engine;

// How it works:
//   1. Write a copy of the module where the method's own class is open: not sealed, members public.
//   2. Compile a class that derives from it and holds the new body. That makes `this`, `base` and
//      unqualified members work as they do in the original method.
//   3. Graft.cs moves the compiled method back and points everything at the real class.
public sealed partial class Module
{
    const string PatchClass = "__IlforgePatch";

    FrameworkReferences? references;

    public CompileResult ReplaceBody(uint methodToken, string csharpBody)
    {
        lock (gate)
        {
            var method = Method(methodToken);
            try
            {
                if (method.Body is null) throw new CompileException("This method has no body to replace.");
                if (method.DeclaringType.IsInterface) throw new CompileException("Methods in interfaces are not supported yet.");
                if (method.DeclaringType.IsValueType && !method.IsStatic)
                    throw new CompileException("Instance methods of structs are not supported yet. Edit the IL instead.");

                references ??= new FrameworkReferences(module, Decompiler(), resolver!);
                var copy = OpenCopy(method, out var openMethod);
                var name = UniqueName(method);
                var source = PatchSource.Write(openMethod, name, PatchSource.SpellBackingFields(csharpBody), Usings(method));
                var errors = Compile(copy, source, name, method, out var compiled);
                if (errors.Count > 0) return new(false, errors);

                var graft = new Graft(module, copy, ModuleDefMD.Load(compiled), method, name, references, source.UsesBase);
                foreach (var item in graft.Apply()) added[item.MDToken.Raw] = item;
                DropDecompiler();
                return new(true, []);
            }
            catch (CompileException e) { return new(false, [e.Message]); }
        }
    }

    /// <summary>A method name that appears nowhere in the class, so nothing generated from it can clash.</summary>
    static string UniqueName(MethodDef method)
    {
        for (int n = 1; ; n++)
        {
            var name = $"{PatchSource.Identifier(method.Name, "Method")}__p{n}";
            var tag = $"__p{n}";
            var type = method.DeclaringType;
            if (!type.Methods.Any(m => m.Name.Contains(tag)) && !type.NestedTypes.Any(t => t.Name.Contains(tag))
                && !method.Module.Types.Any(t => t.Name.Contains(tag))) return name;
        }
    }

    /// <summary>The namespaces the decompiler imports for this class, plus the usual implicit ones.</summary>
    IEnumerable<string> Usings(MethodDef method)
    {
        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle((int)method.DeclaringType.MDToken.Raw);
        var names = Decompiler().Decompile(handle).Members.OfType<UsingDeclaration>().Select(u => u.Namespace);
        return names.Concat(["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Text",
                "System.Threading", "System.Threading.Tasks"])
            .Distinct().Where(n => references!.HasNamespace(n) || module.Types.Any(t => t.Namespace == n)).ToList();
    }

    /// <summary>The module as the compiler sees it. Tokens match the original, so results can be mapped back.</summary>
    ModuleDefMD OpenCopy(MethodDef method, out MethodDef openMethod)
    {
        var ms = new MemoryStream();
        SaveKeepingTokens(module, ms);
        var copy = ModuleDefMD.Load(ms.ToArray());
        copy.Resources.Clear();
        openMethod = (MethodDef)copy.ResolveToken(method.MDToken.Raw);
        var target = openMethod.DeclaringType;

        // Private members are reachable from the class itself and from classes nested in it
        var reachable = new HashSet<TypeDef>();
        for (var t = target; t is not null; t = t.DeclaringType) reachable.Add(t);
        var bases = new HashSet<TypeDef>();
        for (var t = target.BaseType?.ScopeType as TypeDef; t is not null && bases.Add(t); t = t.BaseType?.ScopeType as TypeDef) { }

        foreach (var type in copy.GetTypes())
        {
            // Names C# can't spell, from the compiler or an obfuscator
            if (!PatchSource.IsIdentifier(type.Name.String.Split('`')[0]))
                type.Name = $"__T{type.MDToken.Raw:X8}";
            if (type.Namespace.String.Length > 0 && !type.Namespace.String.Split('.').All(PatchSource.IsIdentifier))
                type.Namespace = $"__N{type.MDToken.Raw:X8}";

            bool mine = reachable.Contains(type), inherited = bases.Contains(type);
            if (!type.IsNested) type.Visibility = TypeAttributes.Public;
            else if (type.IsNestedAssembly || type.IsNestedFamilyOrAssembly || reachable.Contains(type.DeclaringType)
                || inherited && !type.IsNestedPrivate || bases.Contains(type.DeclaringType) && !type.IsNestedPrivate)
                type.Visibility = TypeAttributes.NestedPublic;

            foreach (var m in type.Methods)
            {
                m.Body = null;
                if (m.IsAssembly || m.IsFamilyOrAssembly || mine && !m.IsPrivateScope || inherited && (m.IsFamily || m.IsFamilyAndAssembly))
                    m.Access = MethodAttributes.Public;
            }
            foreach (var f in type.Fields) f.Name = PatchSource.SpellBackingFields(f.Name);
            foreach (var f in type.Fields)
                if (f.IsAssembly || f.IsFamilyOrAssembly || mine && !f.IsPrivateScope || inherited && (f.IsFamily || f.IsFamilyAndAssembly))
                    f.Access = FieldAttributes.Public;

            // Inside its own class `Changed` means the field behind the event, so hide the event
            if (mine)
                foreach (var e in type.Events.Where(e => type.FindField(e.Name) is not null).ToList())
                    type.Events.Remove(e);
        }

        target.IsSealed = target.IsAbstract = false;
        if (target.FindMethod("<Clone>$") is { } clone) clone.Name = "__Clone"; // only records may derive from records
        if (method.IsConstructor) // constructors may assign readonly fields
            foreach (var f in target.Fields.Where(f => f.IsStatic == method.IsStatic)) f.IsInitOnly = false;

        // The derived class needs a base constructor to call. No real one takes an int*****.
        target.Methods.Add(new MethodDefUser(".ctor", MethodSig.CreateInstance(copy.CorLibTypes.Void, PatchSource.Marker(copy)),
            MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName));
        return copy;
    }

    List<string> Compile(ModuleDefMD copy, PatchSource source, string name, MethodDef method, out byte[] compiled)
    {
        compiled = [];
        var tree = CSharpSyntaxTree.ParseText(source.Text, PatchSource.ParseOptions);
        var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count == 0 && !source.IsIntact(tree)) return ["There is an extra } in the body."];
        if (errors.Count == 0)
        {
            var image = new MemoryStream();
            SaveKeepingTokens(copy, image);
            var compilation = CSharpCompilation.Create("__ilforge_patch", [tree],
                [.. references!.Metadata, MetadataReference.CreateFromImage(image.ToArray())],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));
            var output = new MemoryStream();
            var result = compilation.Emit(output);
            if (result.Success) { compiled = output.ToArray(); return []; }
            errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        }
        return errors.OrderBy(d => d.Location.SourceSpan.Start).Take(20).Select(d =>
            $"{source.Position(d.Location)}error {d.Id}: {d.GetMessage()}"
                .Replace(name, method.Name).Replace(PatchClass, method.DeclaringType.Name)).Distinct().ToList();
    }

    sealed class CompileException(string message) : Exception(message);
}
