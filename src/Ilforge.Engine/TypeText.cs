using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ilforge.Engine;

public sealed partial class Module
{
    /// <summary>Types as people write them in C#, like System.Collections.Generic.List&lt;int&gt;[], and back.</summary>
    /// <param name="owner">The type or method whose generic parameters can be named.</param>
    sealed class TypeText(Module home, IMemberDef? owner)
    {
        static readonly string[] Usual = ["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Text", "System.Threading", "System.Threading.Tasks"];
        readonly Dictionary<string, TypeSig> known = [];

        /// <summary>What Write makes of this type will be read back as exactly this, with parts that C# can't say.</summary>
        public void Remember(TypeSig sig) => known.TryAdd(Write(sig), sig);

        IList<GenericParam> OfType => (owner as TypeDef ?? owner?.DeclaringType)?.GenericParameters ?? [];
        IList<GenericParam> OfMethod => (owner as MethodDef)?.GenericParameters ?? [];

        // ---------- writing ----------

        public string Write(TypeSig? sig) => sig switch
        {
            null => "void",
            CorLibTypeSig c => Keyword(c.ElementType) ?? c.FullName,
            GenericInstSig g => Name(g.GenericType.TypeDefOrRef, g.GenericArguments.Select(Write).ToList()),
            TypeDefOrRefSig t => Name(t.TypeDefOrRef, []),
            GenericVar v => v.Number < OfType.Count ? OfType[(int)v.Number].Name : $"T{v.Number}",
            GenericMVar v => v.Number < OfMethod.Count ? OfMethod[(int)v.Number].Name : $"TM{v.Number}",
            ByRefSig r => "ref " + Write(r.Next),
            PtrSig p => Write(p.Next) + "*",
            PinnedSig p => Write(p.Next) + " pinned",
            SZArraySig or ArraySig => Array(sig),
            ModifierSig m => $"{Write(m.Next)} modified {m.Modifier.Name}",
            _ => sig.FullName,
        };

        string Array(TypeSig sig)
        {
            var ranks = "";
            for (; sig is SZArraySig or ArraySig; sig = sig.Next) ranks += sig is ArraySig a ? $"[{new string(',', (int)a.Rank - 1)}]" : "[]";
            return Write(sig) + ranks;
        }

        string Name(ITypeDefOrRef type, List<string> arguments)
        {
            var chain = new Stack<ITypeDefOrRef>();
            for (var t = type; t is not null; t = t.DeclaringType) chain.Push(t);
            var names = chain.Select(t => t.Name.String.Split('`')[0]).ToList();
            var ns = chain.Peek().Namespace;
            var token = home.TokenOf(type);
            // Obfuscated names may not be possible to type
            if (names.Concat(ns.Length > 0 ? ns.Split('.') : []).Any(n => !PatchSource.IsIdentifier(n)) && token is { } raw)
                return $"0x{raw:X8}" + (arguments.Count > 0 ? $"<{string.Join(", ", arguments)}>" : "");
            int used = 0;
            return (ns.Length > 0 ? ns + "." : "") + string.Join(".", chain.Select((t, i) =>
            {
                int count = ReferenceEquals(t, type) ? arguments.Count - used : t.Name.String.Split('`') is [_, var n] && int.TryParse(n, out var c) ? Math.Min(c, arguments.Count - used) : 0;
                var own = arguments.Skip(used).Take(count).ToList();
                used += own.Count;
                return names[i] + (own.Count > 0 ? $"<{string.Join(", ", own)}>" : "");
            }));
        }

        static string? Keyword(ElementType e) => e switch
        {
            ElementType.Void => "void", ElementType.Boolean => "bool", ElementType.Char => "char", ElementType.I1 => "sbyte", ElementType.U1 => "byte",
            ElementType.I2 => "short", ElementType.U2 => "ushort", ElementType.I4 => "int", ElementType.U4 => "uint", ElementType.I8 => "long", ElementType.U8 => "ulong",
            ElementType.R4 => "float", ElementType.R8 => "double", ElementType.String => "string", ElementType.Object => "object", ElementType.I => "nint", ElementType.U => "nuint", _ => null,
        };

        // ---------- reading ----------

        public TypeSig Read(string text)
        {
            text = text.Trim();
            if (known.TryGetValue(text, out var same)) return same;
            if (text.EndsWith(" pinned")) return new PinnedSig(Read(text[..^7]));
            foreach (var by in new[] { "ref ", "out ", "in " }) if (text.StartsWith(by)) return new ByRefSig(Read(text[by.Length..]));
            // Tokens aren't names in C#, so give them one: 0x02000004 becomes __0x02000004
            var spelled = System.Text.RegularExpressions.Regex.Replace(text, @"\b0x[0-9A-Fa-f]{8}\b", "__$0");
            var syntax = SyntaxFactory.ParseTypeName(spelled);
            if (syntax.ContainsDiagnostics || syntax.FullSpan.Length != spelled.Length) throw new ArgumentException($"'{text}' is not a type. Write it as in C#, like int[] or System.Collections.Generic.List<string>.");
            return Read(syntax);
        }

        TypeSig Read(TypeSyntax syntax)
        {
            var core = home.module.CorLibTypes;
            switch (syntax)
            {
                case PredefinedTypeSyntax p:
                    return p.Keyword.Kind() switch
                    {
                        SyntaxKind.VoidKeyword => core.Void, SyntaxKind.BoolKeyword => core.Boolean, SyntaxKind.CharKeyword => core.Char, SyntaxKind.SByteKeyword => core.SByte,
                        SyntaxKind.ByteKeyword => core.Byte, SyntaxKind.ShortKeyword => core.Int16, SyntaxKind.UShortKeyword => core.UInt16, SyntaxKind.IntKeyword => core.Int32,
                        SyntaxKind.UIntKeyword => core.UInt32, SyntaxKind.LongKeyword => core.Int64, SyntaxKind.ULongKeyword => core.UInt64, SyntaxKind.FloatKeyword => core.Single,
                        SyntaxKind.DoubleKeyword => core.Double, SyntaxKind.StringKeyword => core.String, SyntaxKind.ObjectKeyword => core.Object, _ => Named("System.Decimal", []),
                    };
                case NullableTypeSyntax n: return Read(n.ElementType) is { IsValueType: true } value ? Named("System.Nullable", [value]) : Read(n.ElementType);
                case PointerTypeSyntax p: return new PtrSig(Read(p.ElementType));
                case ArrayTypeSyntax a:
                    var type = Read(a.ElementType);
                    foreach (var r in a.RankSpecifiers.Reverse()) type = r.Rank == 1 ? new SZArraySig(type) : new ArraySig(type, r.Rank, [], Enumerable.Repeat(0, r.Rank).ToList());
                    return type;
                case NameSyntax name:
                    var arguments = new List<TypeSig>();
                    return Named(Flatten(name, arguments), arguments);
                default: throw new ArgumentException($"'{syntax}' is not supported here.");
            }
        }

        /// <summary>A.B&lt;int&gt;.C becomes A.B`1.C, with int added to the arguments.</summary>
        string Flatten(NameSyntax name, List<TypeSig> arguments)
        {
            switch (name)
            {
                case QualifiedNameSyntax q: var left = Flatten(q.Left, arguments); return left + "." + Flatten(q.Right, arguments);
                case AliasQualifiedNameSyntax a: return Flatten(a.Name, arguments);
                case GenericNameSyntax g:
                    arguments.AddRange(g.TypeArgumentList.Arguments.Select(Read));
                    return $"{g.Identifier.ValueText}`{g.TypeArgumentList.Arguments.Count}";
                default: return ((IdentifierNameSyntax)name).Identifier.ValueText;
            }
        }

        TypeSig Named(string name, List<TypeSig> arguments)
        {
            if (arguments.Count == 0)
            {
                if (name == "nint") return home.module.CorLibTypes.IntPtr;
                if (name == "nuint") return home.module.CorLibTypes.UIntPtr;
                if (OfMethod.FirstOrDefault(g => g.Name == name) is { } m) return new GenericMVar(m.Number, owner as MethodDef);
                if (OfType.FirstOrDefault(g => g.Name == name) is { } t) return new GenericVar(t.Number, owner as TypeDef ?? owner?.DeclaringType);
            }
            if (arguments.Count > 0 && !name.Contains('`')) name += $"`{arguments.Count}";
            var type = Find(name) ?? Usual.Select(n => Find($"{n}.{name}")).FirstOrDefault(t => t is not null)
                ?? Only(home.module.GetTypes().Where(t => t.Name == name)) ?? throw new ArgumentException($"There is no type {name.Split('`')[0]}. Write its full name, with the namespace.");
            var sig = type.ToTypeSig();
            if (arguments.Count == 0) return home.module.CorLibTypes.GetCorLibTypeSig(type) ?? sig;
            return new GenericInstSig((ClassOrValueTypeSig)sig, arguments);

            static TypeDef? Only(IEnumerable<TypeDef> found) => found.Take(2).ToList() is [var one] ? one : null;
        }

        static string Dotted(IFullName t) => t.FullName.Replace('/', '.');

        ITypeDefOrRef? Find(string name)
        {
            if (name.StartsWith("__0x")) return TryToken(name[2..].Split('`')[0], out var token) ? home.Resolve(token) as ITypeDefOrRef : null;
            if (home.module.GetTypes().FirstOrDefault(t => Dotted(t) == name) is { } own) return own;
            if (home.module.GetTypeRefs().FirstOrDefault(t => Dotted(t) == name && t.ResolveTypeDef() is not null) is { } used) return used;
            return home.References().Find(name);
        }

        // ---------- members ----------

        /// <summary>System.Console::WriteLine(string), or Type::field. The type can be from any assembly the file can use.</summary>
        public object Member(string text)
        {
            if (text.Contains('(') && !text.EndsWith(')')) throw new ArgumentException("A ) is missing at the end.");
            int mark = text.IndexOf("::", StringComparison.Ordinal), open = text.IndexOf('(', mark + 2);
            var type = Read(text[..mark]);
            var name = (open < 0 ? text[(mark + 2)..] : text[(mark + 2)..open]).Trim();
            var scope = type.ToTypeDefOrRef();
            var definition = (type is GenericInstSig g ? g.GenericType.TypeDefOrRef : scope).ResolveTypeDef() ?? throw new ArgumentException($"Can't find the assembly that has {text[..mark]}.");
            bool local = definition.Module == home.module && type is not GenericInstSig;
            var importer = new Importer(home.module, ImporterOptions.TryToUseDefs, default, new Public(home));
            if (open < 0 && definition.FindField(name) is { } field) return local ? field : new MemberRefUser(home.module, field.Name, importer.Import(field.FieldSig), scope);

            var named = definition.FindMethods(name).Where(m => !m.HasGenericParameters).ToList();
            var wanted = open < 0 ? null : SplitArguments(text[(open + 1)..].TrimEnd()[..^1]);
            var there = new TypeText(home, definition); // which knows what T is in List<T>
            IList<TypeSig> arguments = (type as GenericInstSig)?.GenericArguments ?? [];
            string? Full(string w) { try { return Read(w).FullName; } catch (ArgumentException) { return null; } }
            var found = wanted is null ? named : named.Where(m => m.MethodSig.Params.Count == wanted.Count
                && m.MethodSig.Params.Zip(wanted).All(p => there.Write(p.First) == p.Second || Filled(p.First, arguments) == Full(p.Second))).ToList();
            if (found.Count == 1) return local ? found[0] : new MemberRefUser(home.module, found[0].Name, (MethodSig)importer.Import(found[0].MethodSig), scope);
            throw new ArgumentException(named.Count == 0 ? $"{text[..mark]} has no member {name}." :
                $"Say which {name}: " + string.Join(", ", named.Take(12).Select(m => $"{name}({string.Join(", ", m.MethodSig.Params.Select(there.Write))})")));
        }

        /// <summary>A method of another type, as this module has to refer to it.</summary>
        /// <param name="scope">That type, with its generic arguments.</param>
        public static IMethodDefOrRef Mention(Module home, ITypeDefOrRef scope, MethodDef method) => method.Module == home.module && scope is not TypeSpec ? method
            : new MemberRefUser(home.module, method.Name, (MethodSig)new Importer(home.module, ImporterOptions.TryToUseDefs, default, new Public(home)).Import(method.MethodSig), scope);

        /// <summary>What `base.X()` in a method means: the nearest one that a base class has.</summary>
        /// <param name="complete">All base classes could be looked at.</param>
        public static IMethodDefOrRef? InBase(Module home, MethodDef own, out bool complete)
        {
            complete = true;
            var importer = new Importer(home.module, ImporterOptions.TryToUseDefs, default, new Public(home));
            for (var at = own.DeclaringType.BaseType; at?.ResolveTypeDef() is { } type;)
            {
                var arguments = (at.ToTypeSig() as GenericInstSig)?.GenericArguments ?? [];
                if (Same(type, own, arguments, false) is { } found) return Mention(home, at, found);
                if (type.BaseType is null) return null;
                at = importer.Import(Fill(type.BaseType.ToTypeSig(), arguments)).ToTypeDefOrRef();
            }
            complete = false; // one of them is in a file that isn't here
            return null;
        }

        /// <summary>Puts the arguments of a generic type where it says T.</summary>
        public static TypeSig Fill(TypeSig sig, IList<TypeSig> arguments) => sig switch
        {
            GenericVar v when v.Number < arguments.Count => arguments[(int)v.Number],
            GenericInstSig g => new GenericInstSig(g.GenericType, g.GenericArguments.Select(a => Fill(a, arguments)).ToList()),
            SZArraySig a => new SZArraySig(Fill(a.Next, arguments)),
            ArraySig a => new ArraySig(Fill(a.Next, arguments), a.Rank, a.Sizes, a.LowerBounds),
            PtrSig p => new PtrSig(Fill(p.Next, arguments)),
            ByRefSig b => new ByRefSig(Fill(b.Next, arguments)),
            CModReqdSig m => new CModReqdSig(m.Modifier, Fill(m.Next, arguments)),
            CModOptSig m => new CModOptSig(m.Modifier, Fill(m.Next, arguments)),
            _ => sig,
        };

        /// <summary>Splits at commas that aren't inside brackets.</summary>
        public static List<string> SplitArguments(string text)
        {
            var parts = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i <= text.Length; i++)
            {
                if (i == text.Length || text[i] == ',' && depth == 0) { parts.Add(text[start..i].Trim()); start = i + 1; }
                else if (text[i] is '<' or '[' or '(') depth++;
                else if (text[i] is '>' or ']' or ')') depth--;
            }
            return parts is [""] ? [] : parts;
        }

        /// <summary>Points at the public assembly that offers a type, not at the one that happens to define it.</summary>
        sealed class Public(Module home) : ImportMapper
        {
            public override ITypeDefOrRef? Map(ITypeDefOrRef source) =>
                source is TypeSpec || source.DeclaringType is not null || source.DefinitionAssembly is not { } from || from.Name == home.module.Assembly?.Name ? null
                : new TypeRefUser(home.module, source.Namespace, source.Name, home.References().ScopeFor(source.FullName, from));
        }
    }
}
