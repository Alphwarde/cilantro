using System.Collections;
using System.Reflection;
using Ilforge.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;

namespace Ilforge.Engine;

/// <summary>What a script can use by name.</summary>
public class ScriptGlobals
{
    readonly Action<string> print;
    readonly Func<string, IModule> open;
    readonly Action<IModule, uint> show;

    public ScriptGlobals(Action<string> print, Func<string, IModule> open, Action<IModule, uint> show) => (this.print, this.open, this.show) = (print, open, show);

    /// <summary>All open files.</summary>
    public IReadOnlyList<IModule> Files { get; set; } = [];
    /// <summary>The file on screen.</summary>
    public IModule File { get => file ?? throw new InvalidOperationException("No file is open."); set => file = value; }
    IModule? file;
    /// <summary>What is on screen.</summary>
    public uint Token { get; set; }
    /// <summary>Sets File and Token.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public void Use(IModule? file, uint token) => (this.file, Token) = (file, token);
    /// <summary>Set when Stop is pressed.</summary>
    public CancellationToken Stop { get; set; }

    public void Print(object? value = null) => print(Scripting.Show(value) + "\n");
    public IModule Open(string path) => open(path);
    public void Show(uint token) => show(File, token);
    public void Show(IModule file, uint token) => show(file, token);

    /// <summary>Every type, also nested ones.</summary>
    public IEnumerable<TypeNode> Types(IModule? file = null) => (file ?? File).GetTypes().SelectMany(All);
    static IEnumerable<TypeNode> All(TypeNode t) => t.Nested.SelectMany(All).Prepend(t);
    /// <summary>Every member of every type.</summary>
    public IEnumerable<MemberNode> Members(IModule? file = null) => Types(file).SelectMany(t => t.Members);
    public IEnumerable<MemberNode> Methods(IModule? file = null) => Members(file).Where(m => m.Kind == "method");

    /// <summary>Loops ask this each time round, so that Stop can end them.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool __Go() { Stop.ThrowIfCancellationRequested(); return true; }
}

/// <summary>Runs C# that works with the open files. Variables stay until it is made anew.</summary>
public sealed class Scripting(ScriptGlobals globals)
{
    static readonly CSharpParseOptions Parsing = new(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview, kind: SourceCodeKind.Script);
    static readonly Lazy<ScriptOptions> Options = new(() => ScriptOptions.Default.WithLanguageVersion(Parsing.LanguageVersion).WithAllowUnsafe(true)
        .WithReferences(((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator)
            .Where(f => Path.GetFileName(f) is var n && (n.StartsWith("System.") || n is "netstandard.dll" or "mscorlib.dll" or "Microsoft.CSharp.dll" or "dnlib.dll" or "Ilforge.Core.dll" or "Ilforge.Engine.dll")).Select(f => MetadataReference.CreateFromFile(f)))
        .WithImports("System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Text", "System.Text.RegularExpressions", "Ilforge.Core"));

    ScriptState<object>? state;

    /// <returns>What is wrong, or nothing.</returns>
    public async Task<string> Run(string code, CancellationToken stop)
    {
        globals.Stop = stop;
        try
        {
            Script<object> Next(string text) => state is null ? CSharpScript.Create(text, Options.Value, typeof(ScriptGlobals)) : state.Script.ContinueWith(text, Options.Value);
            // Checked as written, so that errors are in the right place
            var wrong = Next(code).Compile(stop).Where(d => d.Severity == DiagnosticSeverity.Error).Take(20).Select(d => d.Location.GetLineSpan().StartLinePosition is var p ? $"({p.Line + 1},{p.Character + 1}): error {d.Id}: {d.GetMessage()}" : "").ToList();
            if (wrong.Count > 0) return string.Join("\n", wrong);

            var tree = CSharpSyntaxTree.ParseText(code, Parsing, cancellationToken: stop);
            var script = Next(new Stoppable().Visit(tree.GetRoot(stop)).ToFullString());
            var next = state is null ? await script.RunAsync(globals, _ => true, stop) : await script.RunFromAsync(state, _ => true, stop);
            state = next; // also after an exception, since what came before it was done
            if (next.Exception is OperationCanceledException && stop.IsCancellationRequested) return "Stopped.";
            if (next.Exception is { } e) return Explain(e);
            if (next.ReturnValue is { } value) globals.Print(value);
            return "";
        }
        catch (OperationCanceledException) { return "Stopped."; }
        catch (CompilationErrorException e) { return e.Message; }
    }

    static string Explain(Exception e)
    {
        while (e is TargetInvocationException or AggregateException { InnerExceptions.Count: 1 } && e.InnerException is { } inner) e = inner;
        return $"{e.GetType().Name}: {e.Message}";
    }

    /// <summary>while (x) becomes while (__Go() &amp;&amp; (x)), and so on.</summary>
    sealed class Stoppable : CSharpSyntaxRewriter
    {
        static readonly ExpressionSyntax Go = SyntaxFactory.ParseExpression("__Go()");
        static ExpressionSyntax And(ExpressionSyntax? x) => x is null ? Go : SyntaxFactory.ParseExpression($"__Go() && ({x.ToFullString()}\n)");
        static StatementSyntax First(StatementSyntax body) => SyntaxFactory.ParseStatement($"{{ __Go(); {body.ToFullString()}\n}}", options: Parsing);

        // Not into static functions, which can't use it
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax n) => n.Modifiers.Any(SyntaxKind.StaticKeyword) ? n : base.VisitLocalFunctionStatement(n);
        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax n) => n.Modifiers.Any(SyntaxKind.StaticKeyword) ? n : base.VisitParenthesizedLambdaExpression(n);
        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax n) => n.Modifiers.Any(SyntaxKind.StaticKeyword) ? n : base.VisitSimpleLambdaExpression(n);
        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax n) => n.Modifiers.Any(SyntaxKind.StaticKeyword) ? n : base.VisitMethodDeclaration(n);
        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax n) => n;
        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax n) => n;
        public override SyntaxNode? VisitRecordDeclaration(RecordDeclarationSyntax n) => n;

        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax n) { n = (WhileStatementSyntax)base.VisitWhileStatement(n)!; return n.Condition.IsKind(SyntaxKind.TrueLiteralExpression) ? n.WithStatement(First(n.Statement)) : n.WithCondition(And(n.Condition)); }
        public override SyntaxNode? VisitDoStatement(DoStatementSyntax n) { n = (DoStatementSyntax)base.VisitDoStatement(n)!; return n.WithStatement(First(n.Statement)); }
        public override SyntaxNode? VisitForStatement(ForStatementSyntax n) { n = (ForStatementSyntax)base.VisitForStatement(n)!; return n.Condition is null ? n.WithStatement(First(n.Statement)) : n.WithCondition(And(n.Condition)); }
        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax n) { n = (ForEachStatementSyntax)base.VisitForEachStatement(n)!; return n.WithStatement(First(n.Statement)); }
        public override SyntaxNode? VisitGotoStatement(GotoStatementSyntax n) => SyntaxFactory.ParseStatement($"{{ __Go(); {n} }}");
    }

    /// <summary>Lists show what is in them.</summary>
    internal static string Show(object? value) => value switch
    {
        null => "null",
        string s => s,
        byte[] b => BitConverter.ToString(b, 0, Math.Min(b.Length, 256)).Replace('-', ' ') + (b.Length > 256 ? $" ... ({b.Length} bytes)" : ""),
        IEnumerable list => List(list),
        _ => value.ToString() ?? "",
    };

    static string List(IEnumerable list)
    {
        const int Most = 1000;
        var shown = list.Cast<object?>().Take(Most + 1).Select(x => x is null ? "null" : x.ToString() ?? "").ToList();
        if (shown.Count == 0) return "(nothing)";
        return string.Join("\n", shown.Take(Most)) + (shown.Count > Most ? "\n... and more" : "");
    }
}
