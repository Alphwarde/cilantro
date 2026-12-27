using System.Text;
using System.Text.RegularExpressions;
using ICSharpCode.CodeConverter;
using ICSharpCode.CodeConverter.Common;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Basic = Microsoft.CodeAnalysis.VisualBasic;
using Decompiled = ICSharpCode.Decompiler.CSharp.Syntax;

namespace Ilforge.Engine;

// Visual Basic is translated from the C#. That needs to know what the names mean, so a member is translated
// inside its type, where the other members are there but have no code.
public sealed partial class Module
{
    const uint ModuleToken = 1;
    const string Wanted = "__IlforgeWanted", WasStruct = "__IlforgeStruct";

    public string DecompileToBasic(uint token)
    {
        string text;
        string? single = null; // the C# of just the member
        PortableExecutableReference[] known;
        lock (gate)
        {
            // Visual Basic never got what C# has had since version 7
            var old = settings.Clone();
            old.SetLanguageVersion(ICSharpCode.Decompiler.CSharp.LanguageVersion.CSharp6);
            old.LocalFunctions = settings.LocalFunctions;
            old.ShowXmlDocumentation = false;
            CSharpDecompiler Make(DecompilerSettings s) { Decompiler(); return new(decompiledFile!, resolver!, s); }

            // get, set, add and remove are only something as a part of their property or event
            if (Resolve(token) is dnlib.DotNet.MethodDef { DeclaringType: var owner } accessor
                && owner.Properties.Concat<dnlib.DotNet.IMemberDef>(owner.Events).FirstOrDefault(p => MethodsOf(p).Contains(accessor)) is { } whole) token = whole.MDToken.Raw;

            if (token == module.MDToken.Raw) text = Make(old).DecompileModuleAndAssemblyAttributesToString();
            else if (Resolve(token) is dnlib.DotNet.IMemberDef { DeclaringType: { IsEnum: false } type } and not dnlib.DotNet.TypeDef && InType(type, Make) is { } inside) (text, single) = inside;
            else text = Make(old).DecompileAsString(Handle(token));

            try { References(); } catch (CompileException) { } // then without them. Fewer names are understood
            known = [.. references?.Metadata.OfType<PortableExecutableReference>() ?? [], MetadataReference.CreateFromImage(CurrentBytes())];

            (string, string)? InType(dnlib.DotNet.TypeDef type, Func<DecompilerSettings, CSharpDecompiler> make)
            {
                var member = make(old).Decompile(Handle(token));
                if (member.Children.LastOrDefault(c => c is Decompiled.EntityDeclaration) is not { } entity) return null;
                var bare = old.Clone();
                bare.DecompileMemberBodies = false;
                bare.UsePrimaryConstructorSyntax = bare.UsePrimaryConstructorSyntaxForNonRecordTypes = false;
                var around = make(bare).Decompile(Handle(type.MDToken.Raw));
                var shown = around.Descendants.OfType<Decompiled.TypeDeclaration>().FirstOrDefault(t => Token(t) == type.MDToken.Raw);
                var root = CSharpSyntaxTree.ParseText(around.ToString(), PatchSource.ParseOptions).GetCompilationUnitRoot();
                var declared = root.DescendantNodes().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                var now = SyntaxFactory.ParseMemberDeclaration(entity.ToString(), options: PatchSource.ParseOptions);
                if (shown is null || declared is null || now is null) return null;
                var items = Written.Items(declared).ToList();
                int at = shown.Members.ToList().FindIndex(m => Token(m) == token);
                if (at < 0 || items.Count != shown.Members.Count || items[at].Syntax is not { } place || place.Parent != declared) return null;
                now = now.WithAttributeLists(now.AttributeLists.Insert(0, SyntaxFactory.AttributeList([SyntaxFactory.Attribute(SyntaxFactory.IdentifierName(Wanted))]).WithTrailingTrivia(SyntaxFactory.LineFeed)));
                root = root.ReplaceNode(place, now);
                var there = root.Usings.Select(u => u.ToString()).ToHashSet();
                var more = member.Children.OfType<Decompiled.UsingDeclaration>().Select(u => u.ToString().Trim()).Where(u => !there.Contains(u));
                return (string.Concat(more.Select(u => u + "\n")) + root.ToFullString(), entity.ToString().Trim());
            }
        }

        text = PatchSource.SpellBackingFields(NullableMark().Replace(text.ReplaceLineEndings("\n"), ""));
        // Nor generic structs, which are classes for the time being
        var tree = CSharpSyntaxTree.ParseText(text, PatchSource.ParseOptions).GetRoot();
        text = tree.ReplaceNodes(tree.DescendantNodes().OfType<StructDeclarationSyntax>().Where(s => s.TypeParameterList is not null), (_, s) => SyntaxFactory.ClassDeclaration(s.AttributeLists.Insert(0,
                SyntaxFactory.AttributeList([SyntaxFactory.Attribute(SyntaxFactory.IdentifierName(WasStruct))]).WithTrailingTrivia(SyntaxFactory.LineFeed)), s.Modifiers,
            SyntaxFactory.Token(SyntaxKind.ClassKeyword).WithTriviaFrom(s.Keyword), s.Identifier, s.TypeParameterList, s.BaseList, s.ConstraintClauses, s.OpenBraceToken, s.Members, s.CloseBraceToken, s.SemicolonToken)).ToFullString();
        // The converter can't do a file with nothing but attributes, so they go on a class for the time being
        if (token == ModuleToken && CSharpSyntaxTree.ParseText(text, PatchSource.ParseOptions).GetCompilationUnitRoot() is { AttributeLists.Count: > 0 } file)
        {
            var targets = file.AttributeLists.Select(l => l.Target?.Identifier.ValueText == "module" ? "Module" : "Assembly").ToList();
            var root = Basic.VisualBasicSyntaxTree.ParseText(Convert(string.Concat(file.Usings.Select(u => u + "\n")) + string.Concat(file.AttributeLists.Select(l => l.WithTarget(null) + "\n")) + $"class {Wanted} {{ }}")).GetRoot();
            var lists = root.DescendantNodes().OfType<Basic.Syntax.AttributeListSyntax>().ToList();
            if (lists.Count == targets.Count) return string.Concat(root.DescendantNodes().OfType<Basic.Syntax.ImportsStatementSyntax>().Select(i => i.ToString().Trim() + "\n"))
                + "\n" + string.Concat(lists.Zip(targets, (l, t) => $"<{t}: {l.Attributes}>\n"));
        }
        var basic = Convert(text);
        return Structs(single is null ? basic : Pick(basic) ?? Quote(NullableMark().Replace(single.ReplaceLineEndings("\n"), "").Split('\n'), ""));

        string Convert(string text)
        {
            var result = Task.Run(() => CodeConverter.ConvertAsync(new CodeWithOptions(text).WithTypeReferences(known).SetFromLanguage("C#").SetToLanguage("Visual Basic"))).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(result.ConvertedCode)) throw new InvalidOperationException($"This can't be shown as Visual Basic. {result.Exceptions.FirstOrDefault()?.Split('\n')[0]}");
            return Tidy(result.ConvertedCode.ReplaceLineEndings("\n"));
        }
    }

    /// <summary>string? does not exist there, and the attributes that it is made of say nothing to people.</summary>
    [GeneratedRegex(@"^[ \t]*\[(return: )?Nullable(Context)?\([^\n\]]*\)\][ \t]*\n|\[(return: )?Nullable(Context)?\([^\n\]]*\)\][ ]?", RegexOptions.Multiline)] private static partial Regex NullableMark();

    /// <summary>The converter leaves its own stack trace where it gave up.</summary>
    static string Tidy(string text) => GaveUp().Replace(text, m =>
    {
        var pad = NextIndent().Match(text, m.Index + m.Length) is { Success: true } next ? next.Groups[1].Value : "";
        var lines = m.Groups["input"].Value.TrimEnd().Split('\n').Select(l => l.StartsWith("''' ") ? l[4..] : l.TrimStart('\'')).ToList();
        return Quote(lines, pad);
    });

    static string Quote(IEnumerable<string> lines, string pad) => string.Concat(lines.Prepend("Visual Basic can't say this. In C#:").Select(l => $"{pad}' {l}\n"));

    static string Structs(string text)
    {
        if (text.Contains(WasStruct))
        {
            var root = Basic.VisualBasicSyntaxTree.ParseText(text).GetRoot();
            var words = root.DescendantNodes().OfType<Basic.Syntax.ClassBlockSyntax>().Where(c => c.ClassStatement.AttributeLists.ToString().Contains(WasStruct))
                .SelectMany(c => new[] { c.ClassStatement.DeclarationKeyword, c.EndClassStatement.BlockKeyword }).Select(w => w.Span).OrderByDescending(s => s.Start);
            foreach (var w in words) text = string.Concat(text.AsSpan(0, w.Start), "Structure", text.AsSpan(w.End));
            text = StructMark().Replace(text, "");
        }
        return ParameterField().Replace(text, "$1");
    }
    [GeneratedRegex($@"[ \t]*<{WasStruct}>[ ]?\n?|{WasStruct},[ ]?|,[ ]?{WasStruct}|' \[{WasStruct}\]\n")] private static partial Regex StructMark();
    [GeneratedRegex(@"\u01C0(\w+?)\u01C0P")] private static partial Regex ParameterField();
    [GeneratedRegex(@"^[ \t]*'''[ ]?Cannot convert [^\n]*\n(?:'''[^\n]*\n)*?'''[ ]Input:[^\n]*\n(?<input>(?:'''[^\n]*(?:\n|$))*)", RegexOptions.Multiline)] private static partial Regex GaveUp();
    [GeneratedRegex(@"\G(?:\s*\n)*([ \t]*)")] private static partial Regex NextIndent();

    /// <summary>The marked member without the type around it.</summary>
    static string? Pick(string text)
    {
        var root = Basic.VisualBasicSyntaxTree.ParseText(text).GetRoot();
        var mark = root.DescendantNodes().OfType<Basic.Syntax.AttributeListSyntax>().FirstOrDefault(a => a.ToString().Contains(Wanted));
        SyntaxNode? found = mark?.Parent;
        while (found?.Parent is not (null or Basic.Syntax.TypeBlockSyntax or Basic.Syntax.CompilationUnitSyntax)) found = found.Parent;
        if (mark is null || found is null) return null;
        var lines = found.ToFullString().Split('\n').Select(l => MarkText().Replace(l, "")).ToList();
        lines = [.. lines.SkipWhile(string.IsNullOrWhiteSpace)];
        int pad = lines.Where(l => l.Trim() != "").Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        var sb = new StringBuilder();
        foreach (var i in root.DescendantNodes().OfType<Basic.Syntax.ImportsStatementSyntax>()) sb.Append(i.ToString().Trim()).Append('\n');
        if (sb.Length > 0) sb.Append('\n');
        return sb + string.Join("\n", lines.Select(l => l.Length > pad ? l[pad..] : l.TrimStart())).TrimEnd() + "\n";
    }
    [GeneratedRegex($"<{Wanted}>[ ]?|{Wanted},[ ]?|,[ ]?{Wanted}")] private static partial Regex MarkText();
}
