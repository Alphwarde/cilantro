using dnlib.DotNet;
using dnlib.DotNet.Writer;

namespace Ilforge.Engine;

// Every change to the module goes through Change, so it can be undone.
public sealed partial class Module
{
    readonly record struct Step(Action Do, Action Undo);
    sealed record Edit(string Name, IReadOnlyList<Step> Steps);

    readonly List<Edit> done = [], undone = [];
    int baked;      // how many steps are already part of `original`
    int StepsDone => done.Sum(e => e.Steps.Count); // which stays the same when edits are put together
    Edit? lastSaved;

    public string? UndoName { get { lock (gate) return done.LastOrDefault()?.Name; } }
    public string? RedoName { get { lock (gate) return undone.LastOrDefault()?.Name; } }
    public bool IsEdited { get { lock (gate) return done.LastOrDefault() != lastSaved; } }
    public void MarkSaved() { lock (gate) lastSaved = done.LastOrDefault(); }

    public string? Undo()
    {
        lock (gate)
        {
            if (done.LastOrDefault() is not { } edit || group is { } g && done.Count <= g.From) return null;
            foreach (var step in edit.Steps.Reverse()) step.Undo();
            done.RemoveAt(done.Count - 1);
            undone.Add(edit);
            DropDecompiler();
            Renumber();
            return edit.Name;
        }
    }

    (string Name, int From, Edit? Last, Dictionary<IMemberDef, uint> Tokens)? group;

    public void BeginGroup(string name)
    {
        lock (gate)
        {
            if (group is not null) throw new InvalidOperationException("There is a group already.");
            group = (name, done.Count, done.LastOrDefault(), Tokens());
        }
    }

    public bool EndGroup()
    {
        lock (gate)
        {
            if (group is not { } g) return false;
            group = null;
            if (done.Count == g.From && done.LastOrDefault() == g.Last) { moved = []; return false; }
            Merge(g.Name, g.From);
            moved = Moves(g.Tokens);
            return true;
        }
    }

    Dictionary<IMemberDef, uint> Tokens() => made.Where(m => m.Module == module).ToDictionary(m => m, m => m.MDToken.Raw);
    Dictionary<uint, uint> Moves(Dictionary<IMemberDef, uint> before) => before.Where(t => t.Key.Module == module && t.Key.MDToken.Raw != t.Value).ToDictionary(t => t.Value, t => t.Key.MDToken.Raw);

    /// <summary>Makes one edit of all from there on.</summary>
    void Merge(string name, int from)
    {
        var parts = done.Skip(from).ToList();
        if (parts.Count == 0) return;
        var all = new Edit(name, [.. parts.SelectMany(e => e.Steps)]);
        if (lastSaved is not null && parts[^1] == lastSaved) lastSaved = all; // saved in between
        done.RemoveRange(from, parts.Count);
        done.Add(all);
    }

    public string? Redo()
    {
        lock (gate)
        {
            if (undone.LastOrDefault() is not { } edit) return null;
            foreach (var step in edit.Steps) step.Do();
            undone.RemoveAt(undone.Count - 1);
            done.Add(edit);
            DropDecompiler();
            Renumber();
            return edit.Name;
        }
    }

    /// <summary>All steps or none: if one fails, the ones before it are taken back.</summary>
    void Change(string name, IEnumerable<Step> steps)
    {
        var list = steps.ToList();
        if (list.Count == 0) return;
        int count = 0;
        try { foreach (var step in list) { step.Do(); count++; } }
        catch
        {
            foreach (var step in list.Take(count).Reverse()) step.Undo();
            throw;
        }
        undone.Clear();
        done.Add(new(name, list));
        DropDecompiler();
        copies.Clear();
        Renumber();
    }

    readonly HashSet<IMemberDef> made = []; // every type and member that was added, also those undone since
    Dictionary<uint, uint> moved = [];
    public IReadOnlyDictionary<uint, uint> Moved { get { lock (gate) return moved; } }

    /// <summary>
    /// What was in the file keeps its token for good. For what was added, dnlib picks tokens as it writes, by place and not by age,
    /// so take over its choice. Otherwise the decompiler and the debugger would mean something else by the same number.
    /// </summary>
    void Renumber()
    {
        moved = [];
        var here = made.Where(m => m.Module == module).ToList();
        if (here.Count == 0) return;
        foreach (var token in added.Where(a => a.Value is IMemberDef).Select(a => a.Key).ToList()) added.Remove(token);
        var tokens = new Dictionary<IMemberDef, uint>();
        CurrentBytes((o, e) =>
        {
            if (e.Event == ModuleWriterEvent.MDEndCreateTables) foreach (var m in here) tokens[m] = e.Writer.Metadata.GetToken(m).Raw;
        });
        foreach (var m in here)
        {
            uint was = m.MDToken.Raw, now = tokens.GetValueOrDefault(m, was);
            if (was != now) { moved[was] = now; m.Rid = now & 0xFFFFFF; }
            added[now] = m;
        }
    }

    void Change(string name, params Step[] steps) => Change(name, steps.AsEnumerable());

    /// <summary>Like Change, but only if the file can still be written afterwards.</summary>
    void ChangeSafely(string name, IEnumerable<Step> steps, string problem)
    {
        string? Failure()
        {
            try { Write(new MemoryStream()); return null; }
            catch (Exception e) { return e.Message; }
        }
        bool worked = Failure() is null; // some damaged files can't be written to begin with
        var redo = undone.ToList();
        Change(name, steps);
        if (!worked || Failure() is not { } failure) return;
        Undo();
        undone.Clear();
        undone.AddRange(redo);
        // dnlib says at length where it was when it went wrong. Only the place is interesting
        throw new ArgumentException(WritingPlace().Match(failure) is { Success: true } m ? $"{problem} See {m.Groups[1].Value.Replace('/', '.').Replace("::", ".")}." : $"{problem} {failure}");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"during writing \w+ '(?:[^' ]+ )?([^'(]+)")] private static partial System.Text.RegularExpressions.Regex WritingPlace();

    static Step Set<T>(Func<T> get, Action<T> set, T value)
    {
        var old = get();
        return new(() => set(value), () => set(old));
    }

    static Step Add<T>(IList<T> list, T item) => new(() => list.Add(item), () => list.Remove(item));

    static Step Remove<T>(IList<T> list, T item)
    {
        int at = -1;
        return new(() => { at = list.IndexOf(item); list.RemoveAt(at); }, () => list.Insert(at, item));
    }

    /// <summary>Replaces what is in a list, which dnlib doesn't let us swap as a whole.</summary>
    static Step Fill<T>(IList<T> list, IEnumerable<T> items)
    {
        List<T> old = [.. list], now = [.. items];
        void Put(List<T> all) { list.Clear(); foreach (var i in all) list.Add(i); }
        return new(() => Put(now), () => Put(old));
    }
}
