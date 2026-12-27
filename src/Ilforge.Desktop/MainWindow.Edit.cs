using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Ilforge.Core;

namespace Ilforge.Desktop;

// Everything that changes a file. The original on disk is never touched.
public sealed partial class MainWindow
{
    readonly SemaphoreSlim editing = new(1); // one change at a time, each with its new tree

    /// <summary>Does a change in the background and brings the whole window up to date with it.</summary>
    /// <param name="change">Returns what is wrong, or nothing if it worked.</param>
    async Task<IReadOnlyList<string>> Change(OpenModule m, Func<IModule, IReadOnlyList<string>> change, int? line = null, bool showNew = false)
    {
        RefuseWhileDebugging();
        await editing.WaitAsync();
        try
        {
            var points = debugger.Breakpoints.Where(b => b.Module == m).ToList();
            var (errors, now, moved, lost) = await Task.Run(() =>
            {
                var wrong = change(m.Engine);
                if (wrong.Count > 0) return (wrong, null!, null!, null!);
                var where = m.Engine.Moved;
                return (wrong, Contents.Read(m.Engine), where, points.Where(b => !HasCode(m.Engine, where.GetValueOrDefault(b.Method, b.Method), b.Start)).ToList());
            });
            if (errors.Count > 0) return errors;

            foreach (var b in points) b.Method = moved.GetValueOrDefault(b.Method, b.Method);
            foreach (var b in lost) await debugger.Remove(b);
            var before = m.Entries;
            RebuildTree(m, now, moved);
            m.SetPatched(m.Engine.IsEdited);

            if (showNew && m.Entries.Values.FirstOrDefault(e => e.IsCode && !before.ContainsKey(e.Token)) is { } added) { await Go(new(m, added.Token)); return []; }
            if (tab.Current is { } place)
            {
                if (place.Module == m) tab.Current = place = place with { Line = line };
                Reveal(place);
            }
            var scroll = Scroll;
            var shown = tab;
            await Render();
            if (line is null && scroll != default) Dispatcher.UIThread.Post(() => { if (tab == shown) Scroll = scroll; }, DispatcherPriority.Loaded);
            return [];
        }
        finally { editing.Release(); }
    }

    Task Change(OpenModule m, Action<IModule> change, int? line = null) => Change(m, e => { change(e); return []; }, line);
    Task<IReadOnlyList<string>> Compile(OpenModule m, Func<IModule, CompileResult> change, bool showNew = false) => Change(m, e => change(e) is { Ok: false } r ? r.Errors : [], null, showNew);

    static bool HasCode(IModule m, uint method, int offset)
    {
        try { return m.GetIL(method).Any(l => l.Offset == offset); }
        catch (ArgumentException) { return false; } // the method is gone
    }

    /// <summary>Puts the new tree in, and points everything that is open to where it is now.</summary>
    void RebuildTree(OpenModule m, Contents now, IReadOnlyDictionary<uint, uint> moved)
    {
        selecting = true;
        var before = m.Entries.Keys.Select(m.ItemFor).OfType<TreeItem>().ToDictionary(i => i.Token!.Value);
        int at = rows.IndexOf(m.Root);
        rows.RemoveRange(at, rows.Count(r => r.Module == m));
        m.Rebuild(now);
        rows.Insert(at, m.Root);
        if (m.Root.IsExpanded) rows.InsertRange(at + 1, m.Root.VisibleChildren().ToList());
        selecting = false;

        uint? Now(uint token) => moved.GetValueOrDefault(token, token) is var t && m.Entries.ContainsKey(t) ? t : null;
        void Update(List<Place> places)
        {
            var kept = places.Select(p => p.Module != m ? p : Now(p.Token) is uint t ? p with { Token = t } : null).OfType<Place>().ToList();
            places.Clear();
            places.AddRange(kept);
        }
        foreach (var t in tabs)
        {
            Update(t.Past);
            Update(t.Future);
            if (t.Current is not { } c || c.Module != m) continue;
            // What is gone makes way for what it was in
            var token = Now(c.Token);
            for (var up = before.GetValueOrDefault(c.Token)?.Parent; token is null && up is not null; up = up.Parent) token = up.Token is uint u ? Now(u) : null;
            t.Current = new(m, token ?? OpenModule.ModuleToken, token == c.Token ? c.Line : null);
            var entry = m.Entries[t.Current.Token];
            (t.Title, t.Tip) = (entry.Name, $"{entry.FullName}\n{m.Path}");
        }
    }

    internal async Task Undo(bool redo = false)
    {
        if (tab.Current?.Module is not { } m) return;
        string? name = null;
        await Change(m, e => { name = redo ? e.Redo() : e.Undo(); });
        Say(name is null ? $"Nothing to {(redo ? "redo" : "undo")}" : $"{(redo ? "Redone" : "Undone")}: {name}");
    }

    // ---------- code ----------

    static string OperandToEdit(ILLine line) => line.OperandToken is uint t ? $"0x{t:X8}" : line.Operand;

    async Task EditInstruction(ILLine line)
    {
        if (tab.Current is not { } place) return;
        RefuseWhileDebugging();
        if (await Dialogs.EditInstruction(this, "Edit instruction", line.OpCode, OperandToEdit(line), (op, value) => Patch(place, line.Index, op, value)))
            Say($"Patched instruction {line.Index}");
    }

    internal Task Patch(Place place, int index, string opCode, string operand) =>
        Change(place.Module, e => e.PatchInstruction(place.Token, index, opCode, operand), tab.Current is { } c && c.Module == place.Module && c.Token == place.Token ? index : null);

    /// <param name="index">The new instruction's number.</param>
    async Task InsertInstruction(int index)
    {
        if (tab.Current is not { } place) return;
        RefuseWhileDebugging();
        if (await Dialogs.EditInstruction(this, "Insert instruction", "nop", "", (op, value) => Change(place.Module, e => e.InsertInstruction(place.Token, index, op, value), index)))
            Say($"Inserted instruction {index}");
    }

    async Task ChangeSelectedIL(string done, Action<IModule, uint, int[]> change)
    {
        if (tab.Current is not { } place || !IL.IsVisible) return;
        var chosen = IL.SelectedItems!.OfType<ILRow>().Select(r => r.Index).Order().ToArray();
        if (chosen.Length == 0) return;
        await Change(place.Module, e => change(e, place.Token, chosen), chosen[0]);
        Say($"{done} {(chosen.Length == 1 ? $"instruction {chosen[0]}" : $"{chosen.Length} instructions")}");
    }

    async Task EditBody(Place place)
    {
        if (Of(place) is not { Kind: "method" } entry) return;
        RefuseWhileDebugging();
        var text = await Task.Run(() => place.Module.Engine.GetBodyText(place.Token));
        if (await Dialogs.EditCode(this, "Edit IL", entry.Display, text, "", "Apply", async t => { await Change(place.Module, e => e.SetBodyText(place.Token, t)); return []; }))
            Say($"Changed {entry.Name}");
    }

    /// <summary>The method, the type, or for anything else the type that it is in.</summary>
    async Task EditCSharp(Place place)
    {
        if (Of(place) is not { IsCode: true } entry) return;
        if (entry.Kind == "method") { await EditMethod(place); return; }
        RefuseWhileDebugging();
        var type = entry;
        if (!entry.IsType)
        {
            var parent = place.Module.ItemFor(place.Token)?.Parent;
            while (parent is not null && !(parent.Token is uint t && place.Module.Entries[t].IsType)) parent = parent.Parent;
            if (parent?.Token is not uint found) return;
            type = place.Module.Entries[found];
        }
        Say($"Decompiling {type.Name}...");
        var text = await Task.Run(() => place.Module.Engine.GetTypeText(type.Token));
        Say("Ready");
        if (await Dialogs.EditCode(this, $"Edit {type.Kind}", $"{type.FullName}. What you leave as it is keeps its exact instructions.", text, "", "Compile",
            t => Compile(place.Module, e => e.ReplaceType(type.Token, t)), 560, entry.IsType ? "" : entry.Name))
            Say($"Compiled {type.Name}");
    }

    async Task EditMethod(Place place)
    {
        if (Of(place) is not { Kind: "method" } entry) return;
        RefuseWhileDebugging();
        string text = "", note = "";
        try { text = CSharpText.BodyOf(await Task.Run(() => place.Module.Engine.Decompile(place.Token))); }
        catch (Exception e) { note = e.Message; }
        if (await Dialogs.EditMethod(this, entry.Display, text, note, body => Compile(place, body)))
            Say($"Compiled {entry.Name}");
    }

    /// <summary>Returns the errors, or nothing if it worked.</summary>
    internal Task<IReadOnlyList<string>> Compile(Place place, string body) => Compile(place.Module, e => e.ReplaceBody(place.Token, body));

    // ---------- types and members ----------

    async Task EditProperties(Place place)
    {
        if (Of(place) is not { } entry || !entry.IsCode && entry.Kind != "module") return;
        RefuseWhileDebugging();
        var settings = await Task.Run(() => place.Module.Engine.GetSettings(place.Token));
        if (await Dialogs.Properties(this, $"Properties of {entry.Name}", settings, values => Change(place.Module, e => e.SetSettings(place.Token, values))))
            Say($"Changed {entry.Name}");
    }

    async Task Rename(Place place)
    {
        if (Of(place) is not { IsCode: true } entry) return;
        RefuseWhileDebugging();
        if (await Dialogs.EditText(this, "Rename", $"New name of {entry.FullName}", entry.Name, text => Change(place.Module, e => e.Rename(place.Token, text.Trim()))))
            Say($"Renamed {entry.Name}");
    }

    async Task EditAttributes(Place place)
    {
        if (Of(place) is not { } entry || !entry.IsCode && entry.Kind != "module") return;
        RefuseWhileDebugging();
        var text = await Task.Run(() => place.Module.Engine.GetAttributes(place.Token));
        if (await Dialogs.EditCode(this, "Edit attributes", entry.FullName, text, "", "Compile", t => Compile(place.Module, e => e.SetAttributes(place.Token, t))))
            Say($"Changed {entry.Name}");
    }

    async Task AddTypes(OpenModule m, string? space)
    {
        RefuseWhileDebugging();
        var start = $"{(string.IsNullOrEmpty(space) ? "" : $"namespace {space};\n\n")}public class NewClass\n{{\n}}\n";
        if (await Dialogs.EditCode(this, "Add types", $"Classes, structs, interfaces and so on, added to {m.Info.Name}", start, "", "Compile", t => Compile(m, e => e.AddTypes(t), showNew: true)))
            Say("Added");
    }

    async Task AddMembers(Place place)
    {
        if (Of(place) is not { IsType: true } entry) return;
        RefuseWhileDebugging();
        if (await Dialogs.EditCode(this, "Add members", entry.Kind == "enum" ? $"Values, added to {entry.FullName}" : $"Methods, fields, properties, events or nested types, added to {entry.FullName}", entry.Kind == "enum" ? "NewValue = 100," : "public void NewMethod()\n{\n}\n", "", "Compile",
            t => Compile(place.Module, e => e.AddMembers(place.Token, t), showNew: true)))
            Say($"Added to {entry.Name}");
    }

    async Task Delete(Place place)
    {
        if (Of(place) is not { } entry || !entry.IsCode && entry.Kind != "resource") return;
        RefuseWhileDebugging();
        if (!await Dialogs.Confirm(this, $"Delete {entry.FullName}? Undo brings it back.", "Delete")) return;
        await Change(place.Module, e => { if (entry.IsCode) e.Delete(place.Token); else e.DeleteResource(place.Token); });
        Say($"Deleted {entry.Name}");
    }

    // ---------- resources ----------

    async Task<string?> PickOne(string title) =>
        (await StorageProvider.OpenFilePickerAsync(new() { Title = title })).FirstOrDefault()?.TryGetLocalPath();

    async Task PickNewResource(OpenModule m)
    {
        RefuseWhileDebugging();
        if (await PickOne("Add a file as a resource") is not { } path) return;
        await Dialogs.EditText(this, "Add resource", "Name of the new resource", Path.GetFileName(path), async name =>
        {
            var data = await File.ReadAllBytesAsync(path);
            await Change(m, e => { e.AddResource(name.Trim(), data); return []; }, showNew: false);
            Say($"Added {name.Trim()}");
        });
    }

    async Task PickReplacement(Place place)
    {
        if (Of(place) is not { Kind: "resource" } entry) return;
        RefuseWhileDebugging();
        if (await PickOne($"Replace {entry.Name}") is { } path) await ReplaceResource(place, path);
    }

    internal async Task ReplaceResource(Place place, string path)
    {
        var data = await File.ReadAllBytesAsync(path);
        await Change(place.Module, e => e.SetResource(place.Token, data));
        Say($"Replaced {Of(place)?.Name}");
    }

    // ---------- bytes ----------

    async Task EditBytes()
    {
        if (tab.Current is not { } place || Hex.ItemsSource is not HexRows shown || Hex.SelectedItem is not HexRow row) return;
        RefuseWhileDebugging();
        if (Of(place) is { Kind: "assembly" or "table" }) throw new InvalidOperationException("Select the file itself in the tree to change its bytes.");
        var old = shown.File.Data.AsSpan(row.Offset, Math.Min(HexRow.Width, shown.File.Data.Length - row.Offset)).ToArray();
        await Dialogs.EditText(this, "Edit bytes", $"Bytes from {row.Offset:X} on, in hex", string.Join(" ", old.Select(b => b.ToString("X2"))), async text =>
        {
            await SetBytes(place, row.Offset, [.. ReadPattern(text).Select(b => b ?? throw new ArgumentException("?? only works for searching."))]);
            Say($"Changed bytes at {row.Offset:X}");
        });
    }

    internal async Task SetBytes(Place place, int offset, byte[] bytes)
    {
        if (Of(place)?.Kind != "resource") { await Change(place.Module, e => e.SetBytes(offset, bytes)); return; }
        await Change(place.Module, e =>
        {
            var data = e.GetResource(place.Token).Data.ToArray();
            if (offset + bytes.Length > data.Length) throw new ArgumentException("That goes past the end.");
            bytes.CopyTo(data, offset);
            e.SetResource(place.Token, data);
        });
    }

    /// <summary>"4D 5A ?? 00", where ?? is any byte.</summary>
    static List<byte?> ReadPattern(string text)
    {
        var digits = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (digits.Length == 0 || digits.Length % 2 != 0) throw new ArgumentException("Write two hex digits for each byte, like 4D 5A 90.");
        return [.. digits.Chunk(2).Select(p => new string(p) is var pair && pair == "??" ? (byte?)null
            : byte.TryParse(pair, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var b) ? b : throw new ArgumentException($"{pair} is not a byte in hex."))];
    }
}
