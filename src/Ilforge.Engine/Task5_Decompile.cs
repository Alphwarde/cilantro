using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;

namespace Ilforge.Engine;

public sealed partial class Module
{
    static readonly DecompilerSettings Settings = new() { ThrowOnAssemblyResolveErrors = false };
    CSharpDecompiler? decompiler; // rebuilt after each patch
    PEFile? decompiledFile;
    UniversalAssemblyResolver? resolver;

    public string Decompile(uint token)
    {
        lock (gate)
        {
            if (token == module.MDToken.Raw) return Decompiler().DecompileModuleAndAssemblyAttributesToString();
            return Decompiler().DecompileAsString(Handle(token));
        }
    }

    System.Reflection.Metadata.EntityHandle Handle(uint token) =>
        Resolve(token) is TypeDef or MethodDef or FieldDef or PropertyDef or EventDef ? MetadataTokens.EntityHandle((int)token)
            : throw new ArgumentException($"No type or member 0x{token:X8}");

    // ILSpy reads bytes, not dnlib objects, so write the patched module to memory first
    CSharpDecompiler Decompiler()
    {
        if (decompiler is not null) return decompiler;
        var ms = new MemoryStream();
        SaveKeepingTokens(module, ms);
        ms.Position = 0;
        decompiledFile = new PEFile(module.Name, ms, PEStreamOptions.PrefetchEntireImage);
        resolver ??= new UniversalAssemblyResolver(originalPath, false, decompiledFile.DetectTargetFrameworkId());
        return decompiler = new CSharpDecompiler(decompiledFile, resolver,
            Settings);
    }

    /// <summary>
    /// Dead code after a patched branch, and most obfuscated code, stops dnlib from working out the stack
    /// size. It runs fine, and dnlib falls back to the old size plus some room. Anything else is a real error.
    /// </summary>
    sealed class WriteLogger : ILogger
    {
        public bool IgnoresEvent(LoggerEvent level) => level != LoggerEvent.Error;
        public void Log(object sender, LoggerEvent level, string format, params object[] args)
        {
            if (level == LoggerEvent.Error && !format.StartsWith("Error calculating max stack value"))
                throw new ModuleWriterException(string.Format(format, args));
        }
    }

    /// <summary>Call after every change to the module.</summary>
    void DropDecompiler()
    {
        edited = true;
        patched = null;
        decompiler = null;
        decompiledFile?.Dispose();
        decompiledFile = null;
    }

    /// <summary>
    /// Without PreserveRids dnlib may renumber methods, and we would show the wrong one.
    /// The logger lets a method with broken IL through, so the others can still be read.
    /// </summary>
    static void SaveKeepingTokens(ModuleDefMD module, Stream output)
    {
        var options = new ModuleWriterOptions(module) { Logger = DummyLogger.NoThrowInstance };
        options.MetadataOptions.Flags |= MetadataFlags.PreserveRids;
        module.Write(output, options);
    }
}
