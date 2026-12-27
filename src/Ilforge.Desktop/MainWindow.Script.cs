using Avalonia.Threading;
using Ilforge.Core;
using Ilforge.Engine;

namespace Ilforge.Desktop;

// C# that works with the open files. It only runs what the user wrote or opened, when they press Run.
public sealed partial class MainWindow
{
    ScriptWindow? scripts;
    Scripting? scripting; // keeps the variables
    ScriptGlobals? globals;
    Action<string> scriptOutput = _ => { };

    internal void OpenScripts()
    {
        if (scripts is not null) { scripts.Activate(); return; }
        scripts = new ScriptWindow(this) { Text = lastScript };
        scripts.Closed += (_, _) => { lastScript = scripts.Text; scripts = null; };
        scripts.Show(this);
    }

    string lastScript = """
        // File is the file on screen, Files are all of them, Token is what is on screen.
        // Types(), Members() and Methods() list what is in it, and Print shows something.
        // File can also change things: Rename, ReplaceBody, AddMembers, PatchInstruction...
        foreach (var type in Types().Take(10))
            Print($"{type.Token:X8} {type.Namespace}.{type.Name}, {type.Members.Count} members");
        """.ReplaceLineEndings("\n");

    internal void ForgetScript() => scripting = null;

    /// <returns>What went wrong, or nothing.</returns>
    internal async Task<string> RunScript(string code, Action<string> print, CancellationToken stop)
    {
        RefuseWhileDebugging();
        await editing.WaitAsync(stop);
        var open = modules.ToList();
        var touched = new List<OpenModule>();
        string wrong;
        try
        {
            scriptOutput = print;
            if (scripting is null)
            {
                globals = new ScriptGlobals(text => scriptOutput(text),
                    path => Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        var m = await AddFile(Path.GetFullPath(path));
                        if (!open.Contains(m)) { m.Engine.BeginGroup("Script"); open.Add(m); }
                        globals!.Files = [.. modules.Select(x => x.Engine)];
                        return m.Engine;
                    }).GetAwaiter().GetResult(),
                    (file, token) => Dispatcher.UIThread.Post(() => { if (modules.FirstOrDefault(m => m.Engine == file) is { } m) Run(() => Go(new(m, token))); }));
                scripting = new Scripting(globals);
            }
            globals!.Files = [.. open.Select(m => m.Engine)];
            globals.Use(tab.Current?.Module.Engine, tab.Current?.Token ?? 0);
            foreach (var m in open) m.Engine.BeginGroup("Script");
            try { wrong = await Task.Run(() => scripting.Run(code, stop), CancellationToken.None); }
            finally { foreach (var m in open) if (m.Engine.EndGroup()) touched.Add(m); }
        }
        finally { editing.Release(); }
        foreach (var m in touched) await Change(m, _ => { }); // shows what is different
        return wrong;
    }
}
