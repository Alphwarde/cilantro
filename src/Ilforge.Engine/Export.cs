using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;

namespace Ilforge.Engine;

public sealed partial class Module
{
    public int ExportProject(string folder, Action<int, int>? progress = null)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new IOException($"{folder} already has files in it. Pick an empty folder.");
        // Its own copy, so the rest of the program stays usable during a long export
        var ms = new MemoryStream();
        lock (gate) WriteForExport(ms);
        ms.Position = 0;
        using var file = new PEFile(module.Name, ms, PEStreamOptions.PrefetchEntireImage);
        var references = new UniversalAssemblyResolver(originalPath, false, file.DetectTargetFrameworkId());
        // Given twice: it also knows which references belong to .NET and need no path in the project file
        var project = new WholeProjectDecompiler(settings.Clone(), references, null, references, null);
        if (progress is not null) project.ProgressIndicator = new Forward(progress);
        Directory.CreateDirectory(folder);
        project.DecompileProject(file, folder, default);
        return project.Errors.Count;
    }

    /// <summary>Compact, so nothing that was deleted leaves a trace. Files that can't be written that way are still exported.</summary>
    void WriteForExport(MemoryStream output)
    {
        try { Save(output); }
        catch (Exception) { output.SetLength(0); SaveKeepingTokens(module, output); }
    }

    sealed class Forward(Action<int, int> report) : IProgress<DecompilationProgress>
    {
        public void Report(DecompilationProgress p) => report(p.UnitsCompleted, p.TotalUnits);
    }
}
