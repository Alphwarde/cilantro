using dnlib.DotNet;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.IL;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.Output;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;
using Ilforge.Core;
using IMemberDef = dnlib.DotNet.IMemberDef;
using IType = ICSharpCode.Decompiler.TypeSystem.IType;
using IMethod = ICSharpCode.Decompiler.TypeSystem.IMethod;
using IField = ICSharpCode.Decompiler.TypeSystem.IField;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>Notes what every name stands for while the C# is written.</summary>
    sealed class LinkWriter(Module home, StringWriter text, TokenWriter inner) : DecoratingTokenWriter(inner)
    {
        readonly Stack<AstNode> nodes = new();
        readonly Dictionary<object, int> ids = [];
        readonly CSharpAmbience tips = new()
        {
            ConversionFlags = ConversionFlags.ShowAccessibility | ConversionFlags.ShowModifiers | ConversionFlags.ShowReturnType | ConversionFlags.ShowDefinitionKeyword | ConversionFlags.ShowDeclaringType
                | ConversionFlags.ShowParameterList | ConversionFlags.ShowParameterNames | ConversionFlags.ShowParameterModifiers | ConversionFlags.ShowTypeParameterList | ConversionFlags.UseFullyQualifiedTypeNames,
        };
        public List<CodeLink> Links { get; } = [];

        public override void StartNode(AstNode node) { nodes.Push(node); base.StartNode(node); }
        public override void EndNode(AstNode node) { base.EndNode(node); nodes.Pop(); }

        public override void WriteIdentifier(Identifier identifier)
        {
            base.WriteIdentifier(identifier);
            Note(identifier.Name.Length);
        }

        public override void WriteKeyword(string keyword)
        {
            base.WriteKeyword(keyword);
            // new(), this(...) and base(...) lead to constructors
            if (keyword is "this" or "base" && nodes.Peek() is ConstructorInitializer) Note(keyword.Length);
        }

        void Note(int length)
        {
            var end = text.GetStringBuilder().Length;
            var node = nodes.Peek();
            // A name can be one level below what knows its meaning: the type in new T(), the T.M in T.M()
            if (node is Identifier) node = node.Parent;
            var symbol = Meaning(node);
            if (symbol is null) return;
            if (symbol is IEntity entity) Links.Add(OfEntity(entity, end - length, length));
            else if (symbol is ILVariable v) Links.Add(new(end - length, length, null, 0, "local", $"{Tip(v.Type)} {v.Name}", Id((object?)(v.Kind == VariableKind.Parameter ? (v.Function, v.Index) : v) ?? v)));
        }

        object? Meaning(AstNode? node)
        {
            if (node is null) return null;
            if (node is IdentifierExpression i && i.GetILVariable() is { } used) return used;
            if (node is VariableInitializer d && d.GetILVariable() is { } declared) return declared;
            if (node is ForeachStatement f && f.GetILVariable() is { } item) return item;
            if (node is ParameterDeclaration or DeclarationExpression or SingleVariableDesignation && node.Annotation<ILVariableResolveResult>()?.Variable is { } p) return p;
            var symbol = node.GetSymbol();
            if (symbol is null && node.Parent is InvocationExpression call && call.Target == node) symbol = call.GetSymbol();
            if (symbol is null && node is SimpleType or MemberType) symbol = (node.GetResolveResult() as TypeResolveResult)?.Type.GetDefinition();
            // `new Box()` means the constructor, though the name is that of a type
            if (node is AstType && node.Parent is ObjectCreateExpression made && made.Type == node && made.GetSymbol() is IMethod constructor && !constructor.MetadataToken.IsNil) return constructor;
            return symbol switch
            {
                IMember m => m.MemberDefinition,
                IType t => t.GetDefinition(),
                _ => symbol,
            };
        }

        CodeLink OfEntity(IEntity entity, int start, int length)
        {
            if (entity is IMethod { AccessorOwner: { } owner }) entity = owner;
            var kind = entity switch { ITypeDefinition => "type", IMethod { IsConstructor: true } => "constructor", IMethod => "method", IField => "field", IProperty => "property", IEvent => "event", _ => "" };
            uint token = entity.MetadataToken.IsNil ? 0 : (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(entity.MetadataToken);
            var file = entity.ParentModule?.MetadataFile;
            bool own = file == home.decompiledFile;
            return new(start, length, own ? null : file?.FileName, own || file is not null ? token : 0, kind, Tip(entity), Id(entity));
        }

        int Id(object key) { if (!ids.TryGetValue(key, out var id)) ids[key] = id = ids.Count + 1; return id; }

        string Tip(IEntity entity)
        {
            try { return tips.ConvertSymbol(entity); }
            catch (Exception) { return entity.FullName; }
        }
        string Tip(IType type) => tips.ConvertType(type);
    }

    public string Disassemble(uint token)
    {
        lock (gate)
        {
            var file = Decompiler().TypeSystem.MainModule.MetadataFile;
            var output = new PlainTextOutput();
            var writer = new ICSharpCode.Decompiler.Disassembler.ReflectionDisassembler(output, default) { ShowMetadataTokens = true, AssemblyResolver = resolver };
            if (token == module.MDToken.Raw)
            {
                writer.WriteAssemblyReferences(file.Metadata);
                if (file.Metadata.IsAssembly) writer.WriteAssemblyHeader(file);
                output.WriteLine();
                writer.WriteModuleHeader(file, false);
                return output.ToString();
            }
            switch (Handle(token))
            {
                case { Kind: System.Reflection.Metadata.HandleKind.TypeDefinition } h: writer.DisassembleType(file, (System.Reflection.Metadata.TypeDefinitionHandle)h); break;
                case { Kind: System.Reflection.Metadata.HandleKind.MethodDefinition } h: writer.DisassembleMethod(file, (System.Reflection.Metadata.MethodDefinitionHandle)h); break;
                case { Kind: System.Reflection.Metadata.HandleKind.FieldDefinition } h: writer.DisassembleField(file, (System.Reflection.Metadata.FieldDefinitionHandle)h); break;
                case { Kind: System.Reflection.Metadata.HandleKind.PropertyDefinition } h: writer.DisassembleProperty(file, (System.Reflection.Metadata.PropertyDefinitionHandle)h); break;
                case { Kind: System.Reflection.Metadata.HandleKind.EventDefinition } h: writer.DisassembleEvent(file, (System.Reflection.Metadata.EventDefinitionHandle)h); break;
            }
            return output.ToString();
        }
    }

    public void SetOptions(DecompileOptions options)
    {
        lock (gate)
        {
            var version = options.Version == "" ? LanguageVersion.Latest
                : Enum.TryParse<LanguageVersion>("CSharp" + options.Version.Replace(".0", options.Version.Split('.')[0] is "7" ? "" : "_0").Replace('.', '_'), out var v) ? v : throw new ArgumentException($"There is no C# {options.Version}.");
            var made = new ICSharpCode.Decompiler.DecompilerSettings(version) { ThrowOnAssemblyResolveErrors = false };
            foreach (var (name, _) in DecompileOptions.All.Where(o => options.Off.Contains(o.Name))) typeof(ICSharpCode.Decompiler.DecompilerSettings).GetProperty(name)!.SetValue(made, false);
            settings = made;
            decompiler = null; // the file stays the same
            if (decompiledFile is not null && resolver is not null) decompiler = new CSharpDecompiler(decompiledFile, resolver, settings);
        }
    }
}
