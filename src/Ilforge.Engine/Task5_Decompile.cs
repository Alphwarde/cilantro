using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using dnlib.DotNet;
using dnlib.DotNet.MD;
using dnlib.DotNet.Writer;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;

namespace Ilforge.Engine;

public sealed partial class Module
{
    DecompilerSettings settings = new() { ThrowOnAssemblyResolveErrors = false };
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
        decompiledFile = new PEFile(module.Name, new MemoryStream(CurrentBytes()), PEStreamOptions.PrefetchEntireImage);
        resolver ??= new UniversalAssemblyResolver(originalPath, false, decompiledFile.DetectTargetFrameworkId());
        return decompiler = new CSharpDecompiler(decompiledFile, resolver,
            settings);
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
        patched = null;
        decompiler = null;
        decompiledFile?.Dispose();
        decompiledFile = null;
    }

    /// <summary>
    /// Without PreserveRids dnlib may renumber methods, and we would show the wrong one.
    /// The logger lets a method with broken IL through, so the others can still be read.
    /// </summary>
    static void SaveKeepingTokens(ModuleDefMD module, Stream output, EventHandler2<ModuleWriterEventArgs>? watch = null)
    {
        var options = WriterOptions(module, DummyLogger.NoThrowInstance);
        options.MetadataOptions.Flags |= MetadataFlags.PreserveRids;
        if (watch is not null) options.WriterEvent += watch;
        module.Write(output, options);
    }

    static ModuleWriterOptions WriterOptions(ModuleDefMD module, ILogger logger)
    {
        var options = new ModuleWriterOptions(module) { Logger = logger };
        if (IsPrecompiled(module))
        {
            // Files prepared with ReadyToRun also have machine code, which no longer fits and is left out.
            // The runtime only takes the rest if the file says that there is just IL in it.
            options.Cor20HeaderOptions.Flags = (options.Cor20HeaderOptions.Flags ?? module.Cor20HeaderFlags) & ~ComImageFlags.ILLibrary | ComImageFlags.ILOnly;
            // On other systems than Windows the processor is written mixed with a number for the system:
            // Linux, macOS, FreeBSD, NetBSD and SunOS. dnlib knows the mixed ones by name too, so compare with the plain ones
            int[] processors = [0x014C, 0x8664, 0x01C4, 0xAA64, 0x6264, 0x5064];
            int machine = (int)module.Machine;
            if (!processors.Contains(machine) && new[] { 0x7B79, 0x4644, 0xADC4, 0x1993, 0x1992 }.Select(system => machine ^ system).FirstOrDefault(processors.Contains) is > 0 and var plain)
                options.PEHeadersOptions.Machine = (dnlib.PE.Machine)plain;
        }
        return options;
    }

    static bool IsPrecompiled(ModuleDefMD module)
    {
        var header = module.Metadata.ImageCor20Header.ManagedNativeHeader;
        return header.Size >= 4 && module.Metadata.PEImage.CreateReader(header.VirtualAddress, 4).ReadUInt32() == 0x00525452; // "RTR"
    }

    /// <summary>The file for others to use, with numbers as compact as they can be.</summary>
    void Write(Stream output)
    {
        // Files that mix IL with other machine code, such as C++/CLI, have to keep it
        if (!module.IsILOnly && !IsPrecompiled(module) && module.Metadata.ImageCor20Header is var h && (h.VTableFixups.Size > 0 || h.ManagedNativeHeader.Size > 0 || module.GetTypes().Any(t => t.Methods.Any(m => m.IsNative))))
            module.NativeWrite(output, new NativeModuleWriterOptions(module, false) { Logger = new WriteLogger() });
        else module.Write(output, WriterOptions(module, new WriteLogger()));
    }
}
