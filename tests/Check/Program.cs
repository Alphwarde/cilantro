// Progress checker. Runs your engine against samples/CrackMe and reports each task.
//   dotnet run --project tests/Check
using System.Diagnostics;
using Ilforge.Core;
using Ilforge.Engine;

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
    root = Path.GetDirectoryName(root) ?? throw new Exception("Run this from inside the repo.");
var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
var sample = Path.Combine(root, "samples", "CrackMe", "bin", config, "net10.0", "CrackMe.dll");

var withLibrary = Path.Combine(root, "samples", "WithLibrary", "App", "bin", config, "net10.0", "App.dll");

int failed = 0;
Task("1 load", () =>
{
    var m = Open();
    Assert(m.Info.Name.StartsWith("CrackMe"), "Info.Name should be CrackMe or CrackMe.dll");
    Assert(m.Info.EntryPoint == Method(m, "Main"), "Info.EntryPoint should be the token of Main");
    Assert(m.GetTypes().Any(t => t is { Name: "KeyChecker", Namespace: "CrackMe", Kind: "class" }), "class CrackMe.KeyChecker is missing");
    Assert(m.GetTypes().SelectMany(t => t.Members).Any(x => x is { Name: "Secret", Kind: "field" }), "field Secret is missing");
});
Task("1 save", () => Assert(Run(Open()) == "Nope.", "a saved, unpatched copy should still print Nope."));
Task("2 IL", () =>
{
    var m = Open();
    var il = m.GetIL(Method(m, "IsLicensed"));
    Assert(il.Select(l => l.OpCode).SequenceEqual(["ldc.i4.0", "ret"]), "IsLicensed should be ldc.i4.0, ret");
    var main = m.GetIL(Method(m, "Main"));
    Assert(main.Any(l => l.Operand == "\"Nope.\""), "ldstr operands should be shown in quotes");
    Assert(main.Any(l => l.OperandToken == Method(m, "Validate")), "the call to Validate should set OperandToken");
    Assert(main.Any(l => l.Operand.StartsWith("IL_")), "branch operands should look like IL_001A");
});
Task("3 strings", () =>
{
    var m = Open();
    var hits = m.FindStrings("nope");
    Assert(hits.Count == 1 && hits[0].MethodToken == Method(m, "Main"), "\"nope\" should match once, in Main");
});
Task("3 xrefs", () =>
{
    var m = Open();
    var refs = m.FindReferences(Method(m, "Validate"));
    Assert(refs.Count == 1 && refs[0].MethodToken == Method(m, "Main"), "Validate should be used once, in Main");
});
Task("5 source positions", () =>
{
    var m = Open();
    uint validate = Method(m, "Validate");
    var code = m.GetSource(validate);
    Assert(code.Text == m.Decompile(validate), "the text should be the same as without positions");
    var lines = code.Text.Split('\n');
    string LineAt(int offset) => lines[code.Points.Where(p => p.Method == validate && p.Start <= offset).MaxBy(p => p.Start)!.Line - 1];
    Assert(LineAt(0).Contains("Secret.Length"), "the method starts at its first statement");
    var il = m.GetIL(validate);
    Assert(LineAt((int)il.First(l => l.OpCode == "xor").Offset).Contains("0x42") || LineAt((int)il.First(l => l.OpCode == "xor").Offset).Contains("66"), "the xor belongs to the line that has it");
    var inside = code.Points.Single(p => p.Method == validate && lines[p.Line - 1].Contains("Secret[i]"));
    Assert(il.Single(l => l.Offset == inside.Start).OpCode.StartsWith("ldarg"), "a line in a loop starts after the jump to its condition");
    m = new Ilforge.Engine.Engine().Open(withLibrary);
    uint later = Method(m, "Later");
    var points = m.GetSource(later).Points;
    Assert(points.Select(p => p.Method).Distinct().Count() == 2 && points.All(p => m.GetOwner(p.Method) == later), "an async method's code and its lambda belong to it");
    var all = m.GetTypes().SelectMany(Everything).Where(x => x.Kind == "method").ToList();
    Assert(all.Any(x => x.Name.StartsWith('<')) && all.All(x => all.Single(y => y.Token == m.GetOwner(x.Token)).Name[0] != '<'), "nothing generated should be left without an owner");
    IEnumerable<MemberNode> Everything(TypeNode t) => t.Members.Concat(t.Nested.SelectMany(Everything));
});
Task("4 patch", () =>
{
    var m = Open();
    m.PatchInstruction(Method(m, "IsLicensed"), 0, "ldc.i4.1", "");
    Assert(Run(m) == "Licensed!", "ldc.i4.0 -> ldc.i4.1 in IsLicensed should print Licensed!");
});
Task("4 patch string", () =>
{
    var m = Open();
    var main = Method(m, "Main");
    m.PatchInstruction(main, m.GetIL(main).Single(l => l.Operand == "\"Nope.\"").Index, "ldstr", "\"patched\"");
    Assert(Run(m) == "patched", "the replaced string should be printed");
});
Task("5 decompile", () =>
{
    var m = Open();
    var token = Method(m, "IsLicensed");
    Assert(m.Decompile(token).Contains("return false"), "IsLicensed should contain return false");
    m.PatchInstruction(token, 0, "ldc.i4.1", "");
    Assert(m.Decompile(token).Contains("return true"), "after a patch it should contain return true");
});
Task("6 compile", () =>
{
    var m = Open();
    var token = Method(m, "IsLicensed");
    var bad = m.ReplaceBody(token, "return 1 +;");
    Assert(!bad.Ok && bad.Errors.Count > 0, "a syntax error should come back in Errors");
    var good = m.ReplaceBody(token, "return 1 + 1 == 2;");
    Assert(good.Ok, "a valid body should compile: " + string.Join("; ", good.Errors));
    Assert(Run(m) == "Licensed!", "the new body should run");
});
Task("7 resources", () =>
{
    var m = new Engine().Open(withLibrary);
    var all = m.GetResources();
    ResourceContent Content(ResourceNode r) => m.GetResource(r.Id);
    Assert(Content(all.Single(r => r.Name == "App.note.txt")).Text!.StartsWith("A note"), "text should be readable");
    var logo = Content(all.Single(r => r.Name == "App.logo.png"));
    Assert(logo.Text is null && logo.Data.SequenceEqual(File.ReadAllBytes(Path.Combine(root, "samples/WithLibrary/App/logo.png"))), "the image should be the same file");
    var texts = all.Single(r => r.Name == "App.Texts.resources");
    Assert(Content(texts.Entries.Single(e => e.Name == "Greeting")).Text == "Hello from a resource", "entries of a .resources file");
    Assert(Content(texts.Entries.Single(e => e.Name == "Logo")).Data.SequenceEqual(logo.Data), "binary entries");
    Assert(Content(texts).Text!.Contains("Greeting  (String) = Hello"), "the .resources file should list its entries");
    Assert(m.Decompile(1).Contains("AssemblyCompany"), "the module should show the assembly attributes");
});
Task("8 bytes", () =>
{
    var m = Open();
    var file = m.GetBytes(Method(m, "IsLicensed"));
    Assert(file.Data.SequenceEqual(File.ReadAllBytes(sample)), "unpatched bytes should be the file itself");
    Assert(file.Data.AsSpan(file.Start, file.Length).SequenceEqual(new byte[] { 0x0A, 0x16, 0x2A }), "IsLicensed is a tiny header, ldc.i4.0, ret");
    var type = m.GetTypes().First(t => t.Name == "KeyChecker").Token;
    Assert(m.GetBytes(type) is { Length: > 0, Start: > 0 }, "a type should point at its metadata row");
    Assert(m.GetBytes(1).Length == 0, "the module has nothing to point at");
    m.PatchInstruction(Method(m, "IsLicensed"), 0, "ldc.i4.1", "");
    file = m.GetBytes(Method(m, "IsLicensed"));
    Assert(file.Data.AsSpan(file.Start, file.Length).SequenceEqual(new byte[] { 0x0A, 0x17, 0x2A }), "a patch should show in the bytes");
});
Task("9 export", () =>
{
    var folder = Directory.CreateTempSubdirectory("ilforge-export").FullName;
    try
    {
        var m = Open();
        m.PatchInstruction(Method(m, "IsLicensed"), 0, "ldc.i4.1", "");
        int seen = 0;
        Assert(m.ExportProject(folder, (_, _) => Interlocked.Increment(ref seen)) == 0 && seen > 0, "everything should be decompiled");
        Assert(DotNet("build", folder, "-o", Path.Combine(folder, "out")).Contains("0 Error(s)"), "the exported project should build");
        Assert(!File.ReadAllText(Path.Combine(folder, "CrackMe.csproj")).Contains("HintPath"), "the project should not point at this computer's copy of .NET");
        Assert(DotNet(Path.Combine(folder, "out", "CrackMe.dll")).Trim() == "Licensed!", "and run, with the patch");
        try { m.ExportProject(folder); Assert(false, "a folder with files in it should be refused"); }
        catch (IOException) { }
    }
    finally { Directory.Delete(folder, true); }
});
var shapes = Path.Combine(root, "samples", "Shapes", "bin", config, "net10.0", "Shapes.dll");
const string Before = "Square 9|Circle 12|2|11,12|lib 126|126|-1|changed 1";

Task("10 undo", () =>
{
    var m = Shapes();
    var original = m.GetBytes(1).Data;
    Assert(!m.IsEdited && m.Undo() is null, "nothing to undo yet");
    uint safe = Method(m, "Safe");
    m.PatchInstruction(Method(m, "Main"), 0, "nop", "");
    m.Undo();
    Assert(m.GetBytes(1).Data.SequenceEqual(original) && !m.IsEdited && m.RedoName is not null, "undoing the only change gives the original file back");
    m.Redo();
    Assert(m.IsEdited && m.GetIL(Method(m, "Main"))[0].OpCode == "nop", "redo does it again");
    m.MarkSaved();
    Assert(!m.IsEdited, "saved");
    m.Undo();
    Assert(m.IsEdited, "undoing past the save is a change again");
    // Several kinds of edits, taken back in one go and done again
    Good(m.ReplaceBody(safe, "Func<int, int> f = n => n + text.Length; return f(1);"));
    Good(m.AddMembers(Type(m, "Counter"), "public int Twice => count * 2;"));
    m.Rename(Type(m, "Square"), "Quad");
    m.Delete(Token(m, "Counter", "Twice"));
    while (m.Undo() is not null) { }
    Assert(m.GetBytes(1).Data.SequenceEqual(original) && Run(m, shapes) == Before, "everything undone");
    Good(m.ReplaceBody(safe, "Func<int, int> g = n => n * 7; return g(1);")); // numbers of undone types are not used again
    Assert(Run(m, shapes) == Before.Replace("-1", "7") && m.GetSource(safe).Text.Contains("* 7"), "a change after undoing");
});
Task("11 instructions", () =>
{
    var m = Shapes();
    uint safe = Method(m, "Safe"), main = Method(m, "Main");
    int ret = m.GetIL(safe).Count;
    m.InsertInstruction(main, 0, "call", "System.Console::WriteLine(string)");
    m.InsertInstruction(main, 0, "ldstr", "\"first\"");
    Assert(Run(m, shapes) == "first|" + Before, "a call to a method the file didn't use before");
    m.RemoveInstructions(main, [0, 1]);
    Assert(Run(m, shapes) == Before, "removed again");
    Throws(() => m.RemoveInstructions(safe, [.. Enumerable.Range(0, ret)]), "a method can't be left empty");
    var crack = Open();
    var branch = crack.GetIL(Method(crack, "Main")).First(l => l.OpCode.StartsWith("brfalse"));
    crack.InvertBranch(Method(crack, "Main"), branch.Index);
    Assert(Run(crack) == "Licensed!", "the first check should be the other way round");
    crack.InvertBranch(Method(crack, "Main"), branch.Index);
    Assert(Run(crack) == "Nope.", "and back");
    crack.NopInstructions(Method(crack, "Main"), [0, 1]);
    Assert(Run(crack) == "Licensed!", "without the check");
    // A jump to a removed instruction goes to the next one
    var il = crack.GetIL(Method(crack, "Validate"));
    var jump = il.First(l => l.Operand.StartsWith("IL_"));
    var target = il.Single(l => $"IL_{l.Offset:X4}" == jump.Operand);
    var next = il[target.Index + 1];
    crack.RemoveInstructions(Method(crack, "Validate"), [target.Index]);
    var now = crack.GetIL(Method(crack, "Validate"));
    Assert(now.Single(l => $"IL_{l.Offset:X4}" == now[jump.Index].Operand).OpCode == next.OpCode, "the jump moves on");
});
Task("12 body as text", () =>
{
    foreach (var file in new[] { sample, withLibrary, shapes })
    {
        var m = new Engine().Open(file);
        foreach (var method in Members(m).Where(x => x.Kind == "method").ToList())
        {
            var before = m.GetIL(method.Token);
            if (before.Count == 0) continue;
            var text = m.GetBodyText(method.Token);
            m.SetBodyText(method.Token, text);
            Assert(m.GetBodyText(method.Token) == text && m.GetIL(method.Token).SequenceEqual(before), $"{method.Name} should come back the same from its text");
        }
        if (file == shapes) Assert(Run(m, shapes) == Before, "and still run");
    }
    var s = Shapes();
    uint safe = Method(s, "Safe");
    s.SetBodyText(safe, """
        .locals init
            V_0 int
            V_1 System.Collections.Generic.List<string>
        .code
            newobj System.Collections.Generic.List<string>::.ctor()
            stloc V_1
            ldloc V_1
            ldstr "a // b"   // not a comment inside the quotes
            callvirt System.Collections.Generic.List<string>::Add(T)
        start: ldloc V_1
            callvirt System.Collections.Generic.List<string>::get_Count()
            newobj System.Exception::.ctor()
            throw
        handler: pop
            ldc.i4 77
            stloc.0
            leave out
        out: ldloc.0
            ret
        .handlers
            try start handler catch System.Exception handler out
        """);
    Assert(Run(s, shapes) == Before.Replace("-1", "77"), "a body written by hand, with a local, a generic list and a handler");
    var e = Throws(() => s.SetBodyText(safe, ".code\nldc.i4.0\nbr nowhere"), "an unknown label");
    Assert(e.Contains("Line 3") && e.Contains("nowhere"), "the error should say where: " + e);
});
Task("13 settings and names", () =>
{
    var m = Shapes();
    foreach (var x in Members(m)) Assert(m.GetSettings(x.Token).Any(s => s.Name == "Name" && s.Value == x.Name), "every member has a name setting");
    foreach (var s in Members(m).Select(x => x.Token).Concat(Types(m).Select(t => t.Token)).Append(1u).SelectMany(t => m.GetSettings(t)))
        Assert(s.Kind is "text" || s.Kind == "flag" && s.Value is "true" or "false" || s.Kind == "choice" && s.Choices!.Contains(s.Value), $"{s.Name} is {s.Value}, which is not one of its choices");
    foreach (var x in Members(m).ToList()) m.SetSettings(x.Token, m.GetSettings(x.Token).ToDictionary(s => s.Name, s => s.Value));
    Assert(!m.IsEdited, "setting everything to what it is changes nothing");
    m.Rename(Type(m, "Pair`1"), "Duo`1");
    m.Rename(Token(m, "Duo`1", "First"), "Uno");
    m.Rename(Token(m, "Duo`1", "Swap"), "Flip");
    m.Rename(Token(m, "Square", "Area"), "Surface"); // an interface, two classes and their accessors
    m.SetSettings(Type(m, "Point"), new Dictionary<string, string> { ["Name"] = "Spot", ["Namespace"] = "Other.Place" });
    Assert(Members(m).Count(x => x.Name == "Surface") == 3 && Members(m).Count(x => x.Name == "get_Surface") == 3, "a property is renamed everywhere it is overridden or implemented");
    Assert(Run(m, shapes) == Before, "renamed members, some of them generic or virtual, still find each other: " + Run(m, shapes));
    var code = m.Decompile(Method(m, "Main"));
    Assert(code.Contains("Flip()") && code.Contains("Uno") && code.Contains("Spot"), "the new names are in the code");
    Throws(() => m.Rename(Token(m, "Square", "ToString"), "Text"), "object.ToString can't be renamed here");
    Throws(() => m.Rename(Type(m, "Spot"), ""), "a type needs a name");
    m.SetSettings(Method(m, "Safe"), new Dictionary<string, string> { ["Access"] = "public", ["Parameters"] = "string words" });
    Assert(m.Decompile(Method(m, "Safe")).Contains("public static int Safe(string words)"), "access and parameter names");
    m.SetSettings(Token(m, "Counter", "count"), new Dictionary<string, string> { ["Type"] = "long", ["Access"] = "protected internal" });
    Assert(m.Decompile(Token(m, "Counter", "count")).Contains("protected internal long count"), "a field's type");
    m.SetSettings(Token(m, "Program", "Answer"), new Dictionary<string, string> { ["Value"] = "0x10" });
    Assert(m.Decompile(Token(m, "Program", "Answer")).Contains("Answer = 16"), "a constant");
    m.SetSettings(1, new Dictionary<string, string> { ["Version"] = "2.3.4.5", ["Assembly name"] = "Other" });
    var saved = new MemoryStream();
    m.Save(saved);
    var name = new System.Reflection.Metadata.MetadataReader[1];
    using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(saved.ToArray()));
    var assembly = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe).GetAssemblyDefinition().GetAssemblyName();
    Assert(assembly.Name == "Other" && assembly.Version!.ToString() == "2.3.4.5", "the assembly's name and version");
    Throws(() => m.SetSettings(Method(m, "Safe"), new Dictionary<string, string> { ["Returns"] = "No.Such.Type" }), "an unknown type");
});
Task("14 adding and deleting", () =>
{
    var m = Shapes();
    Good(m.AddTypes("""
        namespace Extra;
        [Flags] public enum Mode { None, Fast = 4 }
        public interface INamed { string Name { get; } }
        public record Person(string Name, int Age) : INamed
        {
            public event Action? Born;
            public class Inner { public static readonly int[] Numbers = [1, 2, 3, 4, 5, 6, 7, 8]; public int Total(int plus = 5) => Numbers.Sum(n => n + plus); }
            public void Raise() => Born?.Invoke();
        }
        public static class Helpers
        {
            public static async System.Threading.Tasks.Task<int> Later(this Person p) { await System.Threading.Tasks.Task.Delay(1); return p.Age; }
            public static System.Collections.Generic.IEnumerable<int> Count() { for (int i = 0; i < 3; i++) yield return i; }
        }
        """));
    Good(m.ReplaceBody(Method(m, "Main"), """
        var p = new Extra.Person("Ann", 30);
        p.Born += () => Console.WriteLine("born");
        p.Raise();
        Console.WriteLine($"{p} {new Extra.Person.Inner().Total()} {Extra.Helpers.Later(p).Result} {string.Join("", Extra.Helpers.Count())} {Extra.Mode.Fast}");
        """));
    Assert(Run(m, shapes) == "born|Person { Name = Ann, Age = 30 }  76 30 012 Fast".Replace("  ", " "), "new types should work: " + Run(m, shapes));
    Assert(!m.AddTypes("class Broken { int X( }").Ok && !m.AddTypes("namespace Shapes; class Square { }").Ok, "errors and taken names are refused");

    m = Shapes();
    Good(m.AddMembers(Type(m, "Counter"), """
        public Counter(int start) { count = start; Log("made"); }
        public Counter(string text) : this(text.Length) { }
        public Counter(char c) : this() { count = c; }
        void Log(string what) => Changed?.Invoke(what.Length + count);
        public int Double { get; set; }
        public event Action? Other;
        public override string ToString() => $"{count} {Double} {base.ToString()} {Other is null}";
        [Obsolete] public static int Sum(params int[] all) => all.Where(x => x > 1).Sum();
        public class Deep { public int Value = 9; }
        """));
    Good(m.ReplaceBody(Method(m, "Main"), "Console.WriteLine(new Counter(\"four\") { Double = 8 }); Console.WriteLine(Counter.Sum(1, 2, 3) + new Counter.Deep().Value);"));
    Assert(Run(m, shapes) == "4 8 Shapes.Counter True|14", "new members, constructors included, should work: " + Run(m, shapes));
    var twice = m.AddMembers(Type(m, "Counter"), "int count;");
    Assert(!twice.Ok, "a second field of the same name is refused");
    var wrong = m.AddMembers(Type(m, "Counter"), "public int One() => 1;\npublic Counter(char c) { nope = 1; }");
    Assert(!wrong.Ok && wrong.Errors[0].StartsWith("(2,26)"), "errors point at the user's text: " + string.Join(" ", wrong.Errors));

    m = Shapes();
    Assert(Throws(() => m.Delete(Token(m, "Circle", "Radius")), "a property that is used can't go").Contains("See Shapes."), "and it says where it is used");
    Throws(() => m.Delete(Type(m, "Point")), "a type that is used can't go");
    Throws(() => m.Delete(Method(m, "Main")), "nor can the entry point");
    Assert(!m.IsEdited && Run(m, shapes) == Before, "refusing leaves everything as it was");
    Good(m.ReplaceBody(Method(m, "Main"), "Console.WriteLine(1);"));
    m.Delete(Type(m, "Counter"));
    m.Delete(Token(m, "Circle", "Area"));
    m.Delete(Token(m, "Circle", "Radius"));
    Assert(Members(m).All(x => !x.Name.Contains("Radius") || x.Kind == "field"), "the accessors go with the property");
    Assert(Run(m, shapes) == "1", "still runs");
    Assert(m.Decompile(Method(m, "Safe")).Contains("int.Parse") && !m.GetSource(Type(m, "Circle")).Text.Contains("double Radius"), "the rest can still be read");
    Assert(!m.GetTypes().Any(t => t.Namespace.Contains("dummy")), "no traces");
});
Task("15 structs and interfaces", () =>
{
    var m = Shapes();
    Good(m.ReplaceBody(Method(m, "Move"), "int Y2 = this.Y; X -= by; Y = Y2 * by + X; var copy = this; Console.WriteLine(copy.X); var Y3 = new { X = 5 }; Y += Y3.X; Tell(Math.Max(X, 1)); void Tell(int X) => Console.WriteLine(X);"));
    Good(m.ReplaceBody(Method(m, "Describe"), "return ToString() + (int)Area + GetType().Name;"));
    var constructor = m.GetTypes().Single(t => t.Name == "Point").Members.Single(x => x.Name == ".ctor").Token;
    Good(m.ReplaceBody(constructor, "X = x + 1; Y = 0;"));
    Assert(Run(m, shapes) == Before.Replace("Square 9|Circle 12", "square9Square|square12Circle").Replace("11,12", "-8|1|-8,-3"), "methods of a struct and an interface: " + Run(m, shapes));
    var bad = m.ReplaceBody(Method(m, "Move"), "X = 1;\nY = X + nope;");
    Assert(!bad.Ok && bad.Errors[0].StartsWith("(2,9)"), "columns don't count what was added: " + string.Join(" ", bad.Errors));
});
Task("16 attributes", () =>
{
    var m = Shapes();
    uint circle = Type(m, "Circle");
    Assert(m.GetAttributes(circle) == "[Obsolete(\"old\")]", "shown as in C#: " + m.GetAttributes(circle));
    Good(m.SetAttributes(circle, "[Obsolete(\"new\", true)]\n[System.ComponentModel.Description(\"round\")]"));
    Assert(m.Decompile(circle).Contains("[Obsolete(\"new\", true)]") && m.GetAttributes(circle).Contains("Description(\"round\")"), "changed and added");
    Assert(!m.SetAttributes(circle, "[Nope]").Ok, "an unknown attribute");
    Good(m.SetAttributes(circle, ""));
    Assert(m.GetAttributes(circle) == "", "removed");
    Good(m.SetAttributes(Method(m, "Safe"), "[Obsolete]"));
    Assert(m.GetAttributes(1).Contains("AssemblyTitle"), "those of the assembly");
    Good(m.SetAttributes(1, m.GetAttributes(1).Replace("AssemblyTitle(\"Shapes\")", "AssemblyTitle(\"Changed\")")));
    Assert(m.Decompile(1).Contains("AssemblyTitle(\"Changed\")") && Run(m, shapes) == Before, "changed for the assembly too");
});
Task("17 analysis", () =>
{
    var m = Shapes();
    List<string> Names(IReadOnlyList<AnalysisGroup> groups, string name) => [.. groups.Single(g => g.Name == name).Items.Select(i => i.Name)];
    var area = m.Analyze(Token(m, "Square", "get_Area"));
    Assert(Names(area, "Overridden or implemented by").SequenceEqual(["Shapes.Circle.get_Area"]) && Names(area, "Overrides or implements").SequenceEqual(["Shapes.IShape.get_Area"]), "overrides and interfaces");
    var square = m.Analyze(Type(m, "Square"));
    Assert(Names(square, "Derived types").SequenceEqual(["Shapes.Circle"]) && Names(square, "Base types").SequenceEqual(["System.Object", "Shapes.IShape"]), "base and derived types");
    Assert(Names(square, "Created by").SequenceEqual(["Shapes.Program.Main"]), "who creates it");
    var count = m.Analyze(Token(m, "Counter", "count"));
    Assert(Names(count, "Assigned by").SequenceEqual(["Shapes.Counter.Raise"]) && Names(count, "Read by").Count == 2, "reads and writes");
    var uses = m.Analyze(Method(m, "Safe")).Single(g => g.Name == "Uses").Items;
    Assert(uses.Any(i => i.Name.Contains("System.Int32::Parse") && i.Outside is { File: var f, Token: > 0 } && File.Exists(f)), "what it uses, with where it is: " + string.Join(", ", uses));
    Assert(Names(m.Analyze(Token(m, "Pair`1", "First")), "Read by") is { Count: 3 }, "members of generic types: " + string.Join(", ", m.Analyze(Token(m, "Pair`1", "First")).SelectMany(g => g.Items)));
    // Across files
    var lib = new Engine().Open(Path.Combine(Path.GetDirectoryName(shapes)!, "Lib.dll"));
    var key = lib.KeyOf(Method(lib, "Triple"))!;
    Assert(Names(m.Analyze(key), "Used by").SequenceEqual(["Shapes.Program.Main"]), "used from another file");
    Assert(Names(m.Analyze(lib.KeyOf(Type(lib, "Tools"))!), "Used by").SequenceEqual(["Shapes.Program.Main"]), "a type too");
    var call = m.GetIL(Method(m, "Main")).Single(l => l.Operand.Contains("Triple"));
    Assert(call is { OperandToken: null, IsOutside: true } && m.Locate(Method(m, "Main"), call.Index) == new MemberPlace(Path.Combine(Path.GetDirectoryName(shapes)!, "Lib.dll"), Method(lib, "Triple")), "and where it is defined");
    Assert(m.GetAssemblies().Single(a => a.Name == "Lib").File is not null && m.GetAssemblies().All(a => a.File is not null), "the assemblies it uses");
});
Task("18 links", () =>
{
    var m = Shapes();
    var code = m.GetSource(Method(m, "Main"));
    var links = code.Links!;
    CodeLink At(string text) => links.First(l => l.Start == code.Text.IndexOf(text, StringComparison.Ordinal));
    Assert(links.All(l => l.Length > 0) && links.Zip(links.Skip(1)).All(p => p.First.Start + p.First.Length <= p.Second.Start), "in order, without overlaps");
    Assert(At("Swap()").Token == Method(m, "Swap") && At("Swap()").File is null, "a method here");
    Assert(At("Triple(").File!.EndsWith("Lib.dll") && At("WriteLine(").File is not null, "methods elsewhere");
    Assert(At("Circle").Token == m.GetTypes().Single(t => t.Name == "Circle").Members.Single(x => x.Name == ".ctor").Token, "new Circle leads to its constructor");
    var point = links.Where(l => l.Kind == "local" && code.Text.Substring(l.Start, l.Length) == "point").ToList();
    Assert(point.Count == 3 && point.DistinctBy(l => l.Id).Count() == 1 && point[0].Tip == "Point point", "every mention of a local is the same thing");
    var whole = m.GetSource(Type(m, "Program"));
    Assert(whole.Links!.All(l => whole.Text.Substring(l.Start, l.Length) is var t && t.Trim() == t && t.Length > 0), "links cover whole names");
});
Task("19 resources", () =>
{
    var m = new Engine().Open(withLibrary);
    ResourceNode Find(string name) => m.GetResources().SelectMany(r => r.Entries.Prepend(r)).Single(r => r.Name == name);
    uint note = Find("App.note.txt").Id, greeting = Find("Greeting").Id;
    m.SetResource(note, "changed"u8.ToArray());
    m.SetResource(greeting, "Hi"u8.ToArray());
    Assert(m.GetResource(note).Text == "changed" && m.GetResource(greeting).Text == "Hi" && Find("Greeting").Id == greeting, "changed, under the same number");
    m.AddResource("new.bin", [1, 2, 3]);
    m.DeleteResource(Find("Logo").Id);
    var saved = new MemoryStream();
    m.Save(saved);
    var path = Path.Combine(Directory.CreateTempSubdirectory("ilforge-check").FullName, "App.dll");
    try
    {
        File.WriteAllBytes(path, saved.ToArray());
        var again = new Engine().Open(path);
        Assert(again.GetResources().Single(r => r.Name == "App.Texts.resources").Entries.Select(e => e.Name).SequenceEqual(["Greeting"]) && again.GetResources().Any(r => r.Name == "new.bin"), "all of it is saved");
    }
    finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    while (m.Undo() is not null) { }
    Assert(m.GetResource(greeting).Text == "Hello from a resource" && Find("Logo").Kind == "bytes", "and can be undone");
});
Task("20 bytes and structure", () =>
{
    var m = Open();
    var at = m.GetBytes(Method(m, "IsLicensed"));
    m.SetBytes(at.Start + 1, [0x17]);
    Assert(m.GetIL(Method(m, "IsLicensed"))[0].OpCode == "ldc.i4.1" && Run(m) == "Licensed!", "a changed byte is changed code");
    var saved = new MemoryStream();
    m.Save(saved);
    Assert(saved.ToArray().Zip(File.ReadAllBytes(sample)).Count(p => p.First != p.Second) == 1, "and the only thing that differs in the file");
    m.PatchInstruction(Method(m, "Main"), m.GetIL(Method(m, "Main")).Single(l => l.Operand == "\"Licensed!\"").Index, "ldstr", "\"both\"");
    Assert(Run(m) == "both", "other edits go on top");
    m.Undo(); m.Undo();
    Assert(Run(m) == "Nope." && !m.IsEdited, "undone");
    m.Redo();
    Assert(Run(m) == "Licensed!", "redone");
    Throws(() => m.SetBytes(0, [0, 0]), "a file that can't be read any more is refused");
    Assert(Run(m) == "Licensed!", "and nothing happened");
    foreach (var node in Shapes().GetStructure()) Assert(Shapes().GetStructureText(node.Id).Length > 20, $"{node.Name} should have something in it");
    var types = Shapes().GetStructureText(Shapes().GetStructure().Single(n => n.Name == "02 TypeDef").Id);
    Assert(types.Contains($"{Type(Shapes(), "Square"):X8}") && types.Contains("\"Square\""), "tables show names and tokens");
    Assert(m.FindNumbers("0x42").Count == 1 && Shapes().FindNumbers("42").Count == 1 && Shapes().FindNumbers("3").Count > 0, "numbers can be searched");
    Assert(Shapes().Disassemble(Type(m = Shapes(), "Square")).Contains(".class") && m.Disassemble(1).Contains(".assembly"), "IL of a whole type and of the module");
    foreach (var version in DecompileOptions.Versions) { m.SetOptions(new(version, [])); Assert(m.Decompile(Type(m, "Pair`1")).Contains("Swap"), "C# " + version); }
    m.SetOptions(new("", [.. DecompileOptions.All.Select(o => o.Name)]));
    Assert(m.Decompile(1).Length > 0, "everything can be switched off");
    m.SetOptions(new("7.3", ["ForEachStatement"]));
    Assert(!m.Decompile(Method(m, "Main")).Contains("foreach") && !m.Decompile(Type(m, "Circle")).Contains("namespace Shapes;"), "options change the C#");
});
Task("21 precompiled files", () =>
{
    var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
    var m = new Engine().Open(Path.Combine(runtime, "System.Collections.Specialized.dll"));
    uint name = m.GetTypes().Single(t => t.Name == "StringDictionary").Members.Single(x => x.Name == "get_Count").Token;
    Good(m.ReplaceBody(name, "return 99;"));
    var saved = new MemoryStream();
    m.Save(saved);
    var context = new System.Runtime.Loader.AssemblyLoadContext("changed", true);
    var type = context.LoadFromStream(new MemoryStream(saved.ToArray())).GetType("System.Collections.Specialized.StringDictionary")!;
    Assert(type.GetProperty("Count")!.GetValue(Activator.CreateInstance(type)) is 99, "a changed copy of a ReadyToRun file should load and run the new code");
});
Console.WriteLine(failed == 0 ? "\nEverything passes." : $"\n{failed} left.");
return failed == 0 ? 0 : 1;

IModule Open() => new Engine().Open(sample);
IModule Shapes() => new Engine().Open(shapes);

IEnumerable<TypeNode> Types(IModule m) { IEnumerable<TypeNode> All(TypeNode t) => t.Nested.SelectMany(All).Prepend(t); return m.GetTypes().SelectMany(All); }
IEnumerable<MemberNode> Members(IModule m) => Types(m).SelectMany(t => t.Members);
uint Type(IModule m, string name) => Types(m).Single(t => t.Name == name).Token;
uint Token(IModule m, string type, string name) => Types(m).Single(t => t.Name == type).Members.First(x => x.Name == name).Token;
void Good(CompileResult r) => Assert(r.Ok, "should compile: " + string.Join("; ", r.Errors));

string Throws(Action action, string what)
{
    try { action(); }
    catch (ArgumentException e) { return e.Message; }
    throw new Exception(what + " should be refused");
}

uint Method(IModule m, string name) =>
    m.GetTypes().SelectMany(t => t.Members).Single(x => x.Kind == "method" && x.Name == name).Token;

// Saves the module next to a runtimeconfig in a temp folder, runs it, returns stdout.
string Run(IModule m, string? target = null)
{
    target ??= sample;
    var dir = Directory.CreateTempSubdirectory("ilforge-check").FullName;
    try
    {
        var dll = Path.Combine(dir, Path.GetFileName(target));
        using (var f = File.Create(dll)) m.Save(f);
        File.Copy(Path.ChangeExtension(target, ".runtimeconfig.json"), Path.ChangeExtension(dll, ".runtimeconfig.json"));
        if (target != sample) File.Copy(Path.Combine(Path.GetDirectoryName(target)!, "Lib.dll"), Path.Combine(dir, "Lib.dll"));
        using var p = Process.Start(new ProcessStartInfo("dotnet", [dll]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd().Trim().ReplaceLineEndings("|");
        p.WaitForExit();
        return text.Length > 0 ? text : err.Result.Trim();
    }
    finally { Directory.Delete(dir, true); }
}

string DotNet(params string[] arguments)
{
    using var p = Process.Start(new ProcessStartInfo("dotnet", arguments) { RedirectStandardOutput = true, Environment = { ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["MSBUILDDISABLENODEREUSE"] = "1" } })!;
    var text = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return text;
}

void Task(string name, Action body)
{
    try { body(); Console.WriteLine($"[pass] {name}"); }
    catch (NotImplementedException) { failed++; Console.WriteLine($"[todo] {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"[FAIL] {name}: {(Environment.GetEnvironmentVariable("TRACE") is null ? e.Message : e)}"); }
}

static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
