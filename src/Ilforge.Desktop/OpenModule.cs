using System.ComponentModel;
using Ilforge.Core;

namespace Ilforge.Desktop;

/// <summary>A line in the tree: module, namespace, type or member.</summary>
sealed class TreeItem(OpenModule module, string key, string kind, string text, int depth, uint? token) : INotifyPropertyChanged
{
    public OpenModule Module => module;
    public string Key => key;     // stays the same when the tree is rebuilt
    public string Kind => kind;
    public uint? Token => token;
    public int Depth => depth;
    public TreeItem? Parent { get; private set; }
    public List<TreeItem> Children { get; } = [];
    public string Text { get; private set; } = text;
    public bool IsExpanded { get; private set; }

    public double Indent => depth * 14;
    public string Arrow => Children.Count == 0 ? "" : IsExpanded ? "▾" : "▸";
    public string Icon => kind switch
    {
        "module" => "▣", "namespace" => "{}", "class" => "C", "struct" => "S", "interface" => "I", "enum" => "E",
        "delegate" => "D", "method" => "M", "field" => "F", "property" => "P", "event" => "V", "folder" => "▤", "resource" => "R", "assembly" => "▢", "table" => "≡", _ => "?",
    };
    public bool IsModule => kind == "module";
    public bool IsType => kind is "class" or "struct" or "interface" or "enum" or "delegate";
    public bool IsMethod => kind == "method";
    public bool IsField => kind == "field";
    public bool IsOther => kind is "property" or "event" or "resource" or "assembly" or "table";

    public event PropertyChangedEventHandler? PropertyChanged;

    public TreeItem Add(TreeItem child) { child.Parent = this; Children.Add(child); return child; }
    public void SetExpanded(bool value) { IsExpanded = value; Changed(nameof(Arrow)); }
    public void SetText(string value) { Text = value; Changed(nameof(Text)); }
    void Changed(string name) => PropertyChanged?.Invoke(this, new(name));

    /// <summary>The rows below this one that are visible when it is expanded.</summary>
    public IEnumerable<TreeItem> VisibleChildren() =>
        Children.SelectMany(c => c.IsExpanded ? c.VisibleChildren().Prepend(c) : [c]);
}

/// <summary>A type or member that can be shown. FullName includes the namespace and outer types.</summary>
sealed record Entry(uint Token, string Name, string FullName, string Kind, string Display, bool IsType)
{
    /// <summary>Has a token, and code that can mention it.</summary>
    public bool IsCode => Kind is not ("module" or "resource" or "assembly" or "table");
}

/// <summary>What the tree is made of. Reading it can take a moment, so that happens in the background.</summary>
sealed record Contents(ModuleInfo Info, IReadOnlyList<TypeNode> Types, IReadOnlyList<ResourceNode> Resources, IReadOnlyList<AssemblyNode> Assemblies, IReadOnlyList<StructureNode> Structure)
{
    public static Contents Read(IModule m) => new(m.Info, m.GetTypes(), m.GetResources(), m.GetAssemblies(), m.GetStructure());
}

/// <summary>An opened file with its tree and lookup tables.</summary>
sealed class OpenModule
{
    public const uint ModuleToken = 1;

    public string Path { get; }
    public IModule Engine { get; }
    public ModuleInfo Info => contents.Info;
    public bool Patched { get; private set; }
    public TreeItem Root { get; private set; } = null!;
    public Dictionary<uint, Entry> Entries { get; private set; } = null!;
    public Dictionary<string, uint?> Unique { get; private set; } = null!; // null when several share the name
    public IReadOnlyList<AssemblyNode> Assemblies => contents.Assemblies;
    Dictionary<uint, TreeItem> items = null!;
    Contents contents;

    public OpenModule(string path, IModule engine)
    {
        (Path, Engine, contents) = (path, engine, Contents.Read(engine));
        Build([]);
        Root.SetExpanded(true);
    }

    public TreeItem? ItemFor(uint token) => items.GetValueOrDefault(token);

    public void SetPatched(bool value) { Patched = value; Root.SetText(Title); }
    string Title => Info.Name + (Patched ? " *" : "");

    /// <summary>After a change. Even compiling a lambda or async method adds types.</summary>
    public void Rebuild(Contents now)
    {
        var open = new HashSet<string>();
        void Collect(TreeItem i) { if (i.IsExpanded) open.Add(i.Key); i.Children.ForEach(Collect); }
        Collect(Root);
        contents = now;
        Build(open);
    }

    void Build(HashSet<string> open)
    {
        Entries = [];
        Unique = [];
        items = [];
        Root = new TreeItem(this, "module", "module", Title, 0, ModuleToken);
        items[ModuleToken] = Root;
        Entries[ModuleToken] = new(ModuleToken, Info.Name, Info.Name, "module", Info.Name, false);
        foreach (var group in contents.Types.GroupBy(t => t.Namespace).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var ns = Root.Add(new TreeItem(this, "ns:" + group.Key, "namespace", group.Key.Length > 0 ? group.Key : "-", 1, null));
            foreach (var t in group) AddType(ns, t, group.Key.Length > 0 ? $"{group.Key}.{t.Name}" : t.Name);
        }
        AddFolder("references", "References", contents.Assemblies.Select(a => (a.Token, a.Name, "assembly")));
        AddFolder("structure", "File structure", contents.Structure.Select(s => (s.Id, s.Name, "table")));
        if (contents.Resources is { Count: > 0 } resources)
        {
            var folder = Root.Add(new TreeItem(this, "resources", "folder", "Resources", 1, null));
            foreach (var r in resources)
            {
                var item = AddResource(folder, r, r.Name);
                foreach (var e in r.Entries) AddResource(item, e, $"{r.Name}/{e.Name}");
            }
        }
        void Restore(TreeItem i) { if (open.Contains(i.Key)) i.SetExpanded(true); i.Children.ForEach(Restore); }
        Restore(Root);
    }

    void AddType(TreeItem parent, TypeNode t, string fullName)
    {
        var item = Index(parent, new Entry(t.Token, t.Name, fullName, t.Kind, t.Name, true));
        foreach (var n in t.Nested) AddType(item, n, $"{fullName}.{n.Name}");
        foreach (var m in t.Members) Index(item, new Entry(m.Token, m.Name, $"{fullName}.{m.Name}", m.Kind, m.Display, false));
    }

    void AddFolder(string key, string text, IEnumerable<(uint Token, string Name, string Kind)> inside)
    {
        TreeItem? folder = null;
        foreach (var (token, name, kind) in inside)
        {
            folder ??= Root.Add(new TreeItem(this, key, "folder", text, 1, null));
            Entries[token] = new(token, name, name, kind, name, false);
            items[token] = folder.Add(new TreeItem(this, $"{token:X8}", kind, name, 2, token));
        }
    }

    // Not in Unique: C# doesn't mention resources by these names
    TreeItem AddResource(TreeItem parent, ResourceNode r, string fullName)
    {
        Entries[r.Id] = new(r.Id, r.Name, fullName, "resource", r.Name, false);
        return items[r.Id] = parent.Add(new TreeItem(this, $"{r.Id:X8}", "resource", r.Name, parent.Depth + 1, r.Id));
    }

    TreeItem Index(TreeItem parent, Entry e)
    {
        Entries[e.Token] = e;
        Unique[e.Name] = Unique.ContainsKey(e.Name) ? null : e.Token;
        return items[e.Token] = parent.Add(new TreeItem(this, $"{e.Token:X8}", e.Kind, e.Display, parent.Depth + 1, e.Token));
    }
}
