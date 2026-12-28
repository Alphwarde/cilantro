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
    var wrong = m.AddMembers(Type(m, "Counter"), "public int One() => 1;\npublic Counter(long c) { nope = 1; }");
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
Task("22 whole types", () =>
{
    // Editing text the way a person would
    void Edit(IModule m, string type, params (string From, string To)[] changes)
    {
        var text = m.GetTypeText(Type(m, type));
        foreach (var (from, to) in changes)
        {
            Assert(text.Contains(from), $"{type} should contain {from}:\n{text}");
            text = from == "}" ? text[..text.LastIndexOf('}')] + to + "\n}" : text.Replace(from, to);
        }
        Good(m.ReplaceType(Type(m, type), text));
    }
    var m = Shapes();
    var untouched = m.GetBytes(m.Info is var _ ? 1u : 0).Data;
    foreach (var t in m.GetTypes().Where(t => t.Name is not "<Module>" && t.Namespace == "Shapes")) Good(m.ReplaceType(t.Token, m.GetTypeText(t.Token)));
    Assert(!m.IsEdited && m.UndoName is null, "the same text changes nothing");

    // New members that use each other, a changed field value, code that was there before
    Edit(m, "Counter", ("int count;", "int count = Start * 2; private static readonly int Start = Compute(); static int Compute() { return 20; }"),
        ("count++", "count += Step(this)"), ("}", "public static int Step(Counter c) => c.Next().Size; Counter Next() { Size++; return this; } public int Size { get; private set; } = 4;"));
    Assert(Run(m, shapes) == Before.Replace("changed 1", "changed 45"), "a class: " + Run(m, shapes));
    Assert(m.UndoName == "Edit Counter", "it is one change");
    m.Undo();
    Assert(m.UndoName is null && Run(m, shapes) == Before && m.GetBytes(1).Data.SequenceEqual(untouched), "which undo takes back whole");
    m.Redo();
    Assert(Run(m, shapes) == Before.Replace("changed 1", "changed 45"), "and redo brings back");
    Edit(m, "Counter", ("int Start = Compute()", "int Start = 7"), ("Size { get; private set; } = 4;", "Size { get; set; }"));
    Assert(Run(m, shapes) == Before.Replace("changed 1", "changed 15"), "added members can be edited again: " + Run(m, shapes));

    // Another signature: everything in the class that uses it has to follow
    m = Shapes();
    Edit(m, "Program", ("int Safe(string text)", "long Safe(string text, int otherwise = -5)"), ("return -1;", "return otherwise;"), ("Answer = 42", "Answer = 43"), ("Triple(42)", "Triple(Answer)"));
    Assert(Run(m, shapes) == Before.Replace("126", "129").Replace("|-1|", "|-5|"), "another signature and constant: " + Run(m, shapes));
    var refused = m.ReplaceType(Type(m, "Pair`1"), m.GetTypeText(Type(m, "Pair`1")).Replace("Swap()", "Turn()"));
    Assert(!refused.Ok && refused.Errors[0].Contains("Pair`1.Swap is still used by Program.Main"), "what others use can't go: " + string.Join(" ", refused.Errors));

    // Structs, generic classes, interfaces
    m = Shapes();
    Edit(m, "Point", ("}", """
        public static readonly Point Zero = new Point(0, 0);
        public Point(int both) : this(both, both + 1) { X++; }
        public Point(string s) { X = s.Length; }
        public static Point operator +(Point a, Point b) => new Point(a.X + b.X, a.Y + b.Y);
        public static bool operator true(Point a) => a.X != 0;
        public static bool operator false(Point a) => a.X == 0;
        public static implicit operator Point(int n) => new Point(n);
        public static explicit operator int(Point p) => p.X * p.Y;
        public static explicit operator long(Point p) => p.X;
        public int this[int i] { get => i == 0 ? X : Y; set { if (i == 0) X = value; else Y = value; } }
        public readonly int Sum => X + Y;
        public struct Part { public int A = 3; public Part() { } public int Twice() => A * 2; }
        public Part GetPart() => new Part();
        """));
    Edit(m, "Pair`1", ("}", "public static int Made = 1; public T Pick<U>(U which, Func<U, bool> first) where U : notnull { Made++; return first(which) ? First : Second; } public Pair(T one) : this() { First = one; } "),
        ("public T First", "public Pair() { Second = default(T); }\n public T First"));
    Edit(m, "IShape", ("}", "string Name => Describe().ToUpper() + Kind(this); static string Kind(IShape s) => s.Area > 10 ? \"big\" : \"small\";"));
    Good(m.ReplaceBody(Method(m, "Main"), """
        var p = new Point(1) + 5; p[1] = 40;
        Console.WriteLine($"{p} {p[0]} {(int)p} {(long)p} {p.Sum} {new Point("abc")} {Point.Zero} {p.GetPart().Twice()} {(p ? "yes" : "no")}");
        var pair = new Pair<string>("one") { Second = "two" };
        Console.WriteLine(pair.Pick(3, n => n > 2) + pair.Pick("x", s => s == "y") + Pair<string>.Made + Pair<int>.Made);
        Console.WriteLine(((IShape)new Square(4)).Name);
        """));
    Assert(Run(m, shapes) == "8,40 8 320 8 48 3,0 0,0 6 yes|onetwo31|SQUARE 16big", "structs, operators, generics, interfaces: " + Run(m, shapes));
    var shown = m.Decompile(Type(m, "Point"));
    Assert(shown.Contains("operator +(Point a, Point b)") && shown.Contains("implicit operator Point(int n)") && shown.Contains("explicit operator long(Point p)") && shown.Contains("this[int i]"), "the decompiler sees them as what they are:\n" + shown);

    // await, yield and base in structs, which work on a copy
    m = Shapes();
    Edit(m, "Point", ("}", """
        public async Task<string> Later(int n) { X += n; await Task.Delay(1); Y += X; return X + " " + this + base.ToString() + Twice(Y); }
        static int Twice(int n) => n * 2;
        public IEnumerable<int> Both(int more) { yield return X; X += more; yield return X; yield return this.Y; }
        public override bool Equals(object o) => base.Equals(o) && base.GetHashCode() == ((ValueType)this).GetHashCode();
        """));
    Edit(m, "IShape", ("}", "async Task<double> Soon() { await Task.Yield(); return Area; }"));
    Good(m.AddTypes("namespace Shapes; public struct Two<T> { public T First, Second; }"));
    Edit(m, "Two`1", ("}", "public async Task<string> Wait() { await Task.Yield(); Second = First; return base.ToString() + base.GetType().Name + Second; } public IEnumerable<T> All() { yield return First; yield return Second; }"));
    Good(m.ReplaceBody(Method(m, "Main"), """
        var p = new Point(1, 2);
        Console.WriteLine(p.Later(4).Result + " " + p + " " + string.Join(",", p.Both(10)) + " " + p.Equals(new Point(1, 2)) + p.Equals(new Point(1, 3)));
        var pair = new Two<string> { First = "a", Second = "b" };
        Console.WriteLine(pair.Wait().Result + string.Concat(pair.All()) + ((IShape)new Square(4)).Soon().Result);
        """));
    Assert(Run(m, shapes) == "5 5,7Shapes.Point14 1,2 1,11,2 TrueFalse|Shapes.Two`1[System.String]Two`1aab16", "copies of structs: " + Run(m, shapes));
    var later = m.Decompile(Method(m, "Later"));
    Assert(later.Contains("await Task.Delay(1)") && later.Contains("base.ToString()") && !later.Contains("__"), "shown as it was written:\n" + later);
    Good(m.ReplaceBody(Method(m, "Later"), "await Task.Yield();\nreturn base.Equals(X) + \"\" + base.Equals(this);")); // the same once more
    Good(m.ReplaceBody(Method(m, "Main"), "Console.WriteLine(new Point(1, 2).Later(1).Result);"));
    Assert(Run(m, shapes) == "FalseTrue", "edited again: " + Run(m, shapes));
    Assert(m.ReplaceBody(Method(m, "Later"), "await Task.Yield(); return base.X;") is { Ok: false } nothing && nothing.Errors[0].Contains("base can only"), "base has nothing else");

    // Interfaces of a class, base calls, attributes, async, iterators, events, extension methods
    m = Shapes();
    Edit(m, "Counter", ("public class Counter", "public sealed class Counter : List<string>, IDisposable, IEnumerable<int>, IComparable<Counter>"), ("}", """
        public Counter(string first) : base(new string[] { first, Tail }) { count = Count; }
        public Counter() { }
        const string Tail = "tail";
        public void Dispose() { Add("disposed"); Other?.Invoke(this, EventArgs.Empty); }
        IEnumerator<int> IEnumerable<int>.GetEnumerator() { for (int i = 0; i < count; i++) yield return i; }
        int IComparable<Counter>.CompareTo(Counter other) => count - other.count;
        public new void Add(string s) { base.Add(s + "!"); }
        public override string ToString() => string.Join("+", this.Select((string s) => s + Tail.Length));
        public async Task<int> Later(int n) { await Task.Delay(1); return n + count; }
        public async Task Nothing() { }
        public event EventHandler Other;
        [Obsolete("no")] [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] public static void Old() { }
        """));
    Edit(m, "Program", ("}", "public static int Half(this int n, int by = 2) => n / by;"));
    Good(m.ReplaceBody(Method(m, "Main"), """
        var c = new Counter("head"); c.Other += (s, e) => Console.WriteLine("other");
        using (c) Console.WriteLine(((IEnumerable<int>)c).Sum() + " " + ((IComparable<Counter>)c).CompareTo(new Counter()) + " " + c.Later(5).Result.Half());
        c.Nothing().Wait();
        Console.WriteLine(c + " " + typeof(Counter).GetMethod("Old").IsDefined(typeof(ObsoleteAttribute), false) + typeof(Counter).GetMethod("Old").MethodImplementationFlags);
        """));
    Assert(Run(m, shapes) == "1 2 3|other|head4+tail4+disposed!4 TrueNoInlining", "interfaces and the rest: " + Run(m, shapes));
    Assert(m.Decompile(Method(m, "Main")).Contains(".Half("), "an extension method is called like one");
    Edit(m, "Counter", ("}", "public string? Maybe(string sure, List<string?> many) => null; public string Sure = \"\"; public object? Unsure { get; set; }"));
    foreach (var part in new[] { "string? Maybe(string sure, List<string?> many)", "string Sure =", "object? Unsure", "event EventHandler Other", "Action<int>? Changed" })
        Assert(m.GetTypeText(Type(m, "Counter")).Contains(part), $"what can be null is kept: {part}\n" + m.GetTypeText(Type(m, "Counter")));
    Edit(m, "Counter", ("[Obsolete(\"no\")]", "[Obsolete(\"yes\")]"), ("public async Task<int> Later", "private protected async Task<int> Later"), ("return n + count", "return n * count"));
    Assert(m.GetTypeText(Type(m, "Counter")).Contains("Obsolete(\"yes\")") && m.GetTypeText(Type(m, "Counter")).Contains("private protected async Task<int> Later"), "attributes and visibility");

    // Enums, nested types
    m = Shapes();
    Good(m.AddTypes("namespace Shapes; public enum Size : byte { Small, Big = 4 } public class Outer { int secret = 3; public class In { public int V = 1; } }"));
    Edit(m, "Size", ("Small = 0", "Tiny, Small"), ("Big = 4", "Big = 9, Huge"));
    Edit(m, "Outer", ("V = 1;", "V = 5; public In(Outer o) { V += o.secret + new Later { N = 2 }.Get(o); }"), ("secret = 3;", "secret = 4; public class Later { public int N { get; set; } public int Get(Outer o) => N + o.Mine(); } int Mine() => secret * 100;"));
    Good(m.ReplaceBody(Method(m, "Main"), "Console.WriteLine($\"{(int)Size.Small} {(int)Size.Huge} {new Outer.In(new Outer()).V}\");"));
    Assert(Run(m, shapes) == "1 10 411", "enums and nested types: " + Run(m, shapes));

    // Properties that only a constructor may set
    m = Shapes();
    Good(m.AddTypes("namespace Shapes; public class Fixed<T> { public T Only { get; } public static int Count { get; } public T Init { get; init; } public Fixed(T x) { Only = x; } static Fixed() { Count = 1; } }"));
    Edit(m, "Fixed`1", ("Only = x;", "Only = x; Init = Only; Again = Init;"), ("Count = 1", "Count = 2; Count += 3"), ("}", "public T Again { get; init; }"));
    Good(m.ReplaceBody(Method(m, "Main"), "var f = new Fixed<int>(7); var g = new Fixed<string>(\"s\") { Again = \"t\" }; Console.WriteLine($\"{f.Only} {f.Init} {f.Again} {Fixed<int>.Count} {g.Init} {g.Again}\");"));
    Assert(Run(m, shapes) == "7 7 7 5 s t", "properties without set: " + Run(m, shapes));

    // Mistakes point at the right place and leave nothing behind
    m = Shapes();
    var original = m.GetTypeText(Type(m, "Counter"));
    var lines = original.Split('\n').ToList();
    int at = lines.FindIndex(l => l.Contains("count++"));
    lines[at] = lines[at].Replace("count++", "count = nope");
    lines[lines.FindIndex(l => l.Contains("int count"))] += " public int Two() => missing;";
    var wrong = m.ReplaceType(Type(m, "Counter"), string.Join("\n", lines));
    Assert(!wrong.Ok && !m.IsEdited, "mistakes are refused");
    Assert(wrong.Errors.Any(e => e.StartsWith($"({at + 1},{lines[at].IndexOf("nope") + 1}): ") || e.Contains("missing") && e.StartsWith($"({lines.FindIndex(l => l.Contains("missing")) + 1},{lines.Single(l => l.Contains("missing")).IndexOf("missing") + 1}): ")), "with their place: " + string.Join(" ", wrong.Errors));
    foreach (var (from, to, says) in new[] { ("class Counter", "class Counter : IDisposable", "needs Dispose"), ("class Counter", "class Counter : string", "derived from"), ("class Counter", "class Counter : Nope", "Nope"), ("class Counter", "class Other", "rename"), ("int count;", "int count", "error"), ("int count;", "int count; Missing x;", "Missing") })
        Assert(m.ReplaceType(Type(m, "Counter"), original.Replace(from, to)) is { Ok: false } r && string.Join(" ", r.Errors).Contains(says) && !m.IsEdited, $"{to} should be refused with a word about {says}: {string.Join(" ", m.ReplaceType(Type(m, "Counter"), original.Replace(from, to)).Errors)}");
    Assert(m.ReplaceType(Type(m, "Circle"), m.GetTypeText(Type(m, "Square")).Replace("Square", "Circle")) is { Ok: false }, "a class has to keep what its interface needs");
});
Task("23 base calls into generic classes", () =>
{
    var m = Shapes();
    Good(m.AddTypes("""
        namespace Shapes;
        public class Low<T> { public virtual string Say(T x, List<T> all) => "low " + x + all.Count; }
        public class Mid<A, B> : Low<B> { }
        public class Top : Mid<int, string> { public override string Say(string x, List<string> all) => "top"; }
        public class Words : List<string> { public override string ToString() => "words"; }
        """));
    Good(m.ReplaceBody(m.GetTypes().Single(t => t.Name == "Top").Members.Single(x => x.Name == "Say").Token, "return base.Say(x + \"?\", all) + base.ToString().Length;"));
    Good(m.ReplaceBody(Method(m, "Main"), "Console.WriteLine(new Top().Say(\"a\", [\"b\"]));"));
    Assert(Run(m, shapes) == "low a?110", "base should be the generic class: " + Run(m, shapes));
});
Task("24 Visual Basic", () =>
{
    var m = Shapes();
    var type = m.DecompileToBasic(Type(m, "Counter"));
    Assert(type.Contains("Public Class Counter") && type.Contains("Public Sub Raise()") && type.Contains("RaiseEvent Changed(count)"), type);
    var method = m.DecompileToBasic(Method(m, "Raise"));
    Assert(method.Contains("Public Sub Raise()") && method.Contains("RaiseEvent Changed(count)") && !method.Contains("Class") && !method.Contains("Ilforge"), "one method, with what its class knows:\n" + method);
    Assert(m.DecompileToBasic(m.GetTypes().Single(t => t.Name == "Counter").Members.Single(x => x.Name == "count").Token).Contains("Private count As Integer"), "one field");
    Assert(m.DecompileToBasic(1).Contains("<Assembly:"), "the file's attributes");
    foreach (var t in m.GetTypes().Where(t => t.Namespace == "Shapes")) foreach (var x in t.Members)
        Assert(m.DecompileToBasic(x.Token) is { Length: > 0 } text && !text.Contains("   at ") && !text.Contains("Ilforge"), $"{t.Name}.{x.Name}");
});
Task("25 scripts", () =>
{
    var m = Shapes();
    var output = new System.Text.StringBuilder();
    var script = new Scripting(new ScriptGlobals(s => output.Append(s), new Engine().Open, (_, t) => output.Append($"show {t:X}")) { Files = [m], File = m });
    string Do(string code, CancellationToken stop = default) { output.Clear(); var wrong = script.Run(code, stop).GetAwaiter().GetResult(); return wrong + output; }
    Assert(Do("var all = Types().ToList(); int n = 2;") == "", "declarations say nothing");
    Assert(Do("all.Count(t => t.Name == \"Counter\") + n") == "3\n", "variables stay, and a value is printed: " + output);
    Assert(Do("Print(1);\nPrint(nope);") is var e && e.StartsWith("(2,7): error CS0103"), "mistakes have a place: " + e);
    Assert(Do("throw new Exception(\"oh\");") == "Exception: oh", "exceptions are shown");
    Assert(Do("foreach (var x in new[] { 1, 2, 3 }) { if (x == 2) continue; Print(x); }\nfor (int i = 0; ; i++) if (i > 3) { Print(i); break; }\nwhile (n < 5) n++;\ndo n++; while (n < 9);\nn") == "1\n3\n4\n9\n", "loops work as before: " + output);
    foreach (var loop in new[] { "while (true) ;", "for (;;) { }", "int f() { do { } while (true); } f()", "a: goto a;" })
        Assert(Do(loop, new CancellationTokenSource(400).Token) == "Stopped.", $"{loop} can be stopped");

    // Everything a script changes is one change
    m.BeginGroup("Script");
    Assert(Do("var c = all.Single(t => t.Name == \"Counter\"); File.AddMembers(c.Token, \"public int One() => 1;\"); File.AddMembers(c.Token, \"public int Two() => One() + 1;\"); File.Rename(c.Token, \"Meter\"); File.Undo(); File.Undo(); File.Undo(); File.Undo()") == "", "Undo stops where the script began: " + output);
    Assert(!m.EndGroup() && !m.IsEdited, "nothing is left of it");
    m.Rename(Type(m, "Counter"), "Meter");
    m.BeginGroup("Script");
    m.AddMembers(Type(m, "Meter"), "public int One() => 1;");
    m.SetBytes(0x40, [1, 2, 3]);
    m.Rename(Type(m, "Meter"), "Gauge");
    Assert(m.EndGroup() && m.UndoName == "Script", "a group is one change");
    Assert(new Engine().Open(Saved(m)).GetTypes().Any(t => t.Name == "Gauge"), "with what came after the bytes");
    m.Undo();
    Assert(m.UndoName!.Contains("Meter") || m.UndoName.Contains("Counter"), "and one to take back: " + m.UndoName);
    Assert(m.GetTypes().Any(t => t.Name == "Meter") && m.GetBytes(1).Data[0x40] != 1, "to where it was");
    m.Redo();
    Assert(m.GetTypes().Any(t => t.Name == "Gauge"), "and again");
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
        return text.Length > 0 && p.ExitCode == 0 ? text : (text + " " + err.Result).Trim();
    }
    finally { Directory.Delete(dir, true); }
}

string Saved(IModule m)
{
    var path = Path.Combine(Directory.CreateTempSubdirectory("ilforge-check").FullName, "Saved.dll");
    using (var f = File.Create(path)) m.Save(f);
    return path;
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
