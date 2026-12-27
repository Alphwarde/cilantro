using dnlib.DotNet;
using dnlib.DotNet.Writer;
using Ilforge.Core;
using IModule = Ilforge.Core.IModule;

namespace Ilforge.Engine;

public sealed class Engine : IEngine{
  public IModule Open(string path) => new Module(path);
}

public sealed partial class Module: IModule{
  ModuleDefMD module; // replaced when bytes are edited
  readonly string originalPath;      // where to look for dependencies
  readonly object gate = new();      // the web server calls in from several threads
  public Module(string path){
    originalPath = Path.GetFullPath(path);
    original = File.ReadAllBytes(path);
    module = Load(original);
  }

  /// <summary>Lets dnlib look into the assemblies this one refers to. Nothing in them is run.</summary>
  ModuleDefMD Load(byte[] bytes){
    var context = new ModuleContext(new Neighbors(this));
    var loaded = ModuleDefMD.Load(bytes, context);
    context.Resolver = new Resolver(context.AssemblyResolver) { ProjectWinMDRefs = false };
    // Stand-ins that a file with removed members was written with, see SaveKeepingTokens
    foreach (var t in loaded.Types.Where(t => t.Namespace == "dummy" || t.Namespace == "dummy_ptr").Where(t => Guid.TryParse(t.Name.String.Trim('{','}'), out _)).ToList()) loaded.Types.Remove(t);
    return loaded;
  }

public ModuleInfo Info => new(module.Name,module.RuntimeVersion,module.Machine.ToString(),module.EntryPoint?.MDToken.Raw);
MethodDef Method(uint token) => Resolve(token) as MethodDef
?? throw new ArgumentException($"No method 0x{token:X8}");

public void Save(Stream output){ lock(gate) { if (done.Count == baked) output.Write(original); else Write(output); } }

public IReadOnlyList<TypeNode>
GetTypes(){ lock(gate) return module.Types.Select(ToNode).ToList(); }

static TypeNode ToNode(TypeDef t){
  var members = new List<MemberNode>
    ();
foreach(var m in t.Methods){
  var args = string.Join(", ",m.MethodSig.Params.Select(p => p.TypeName));
  members.Add(new(m.MDToken.Raw,m.Name,"method",$"{m.Name}({args}) : {m.MethodSig.RetType.TypeName}"));
}
foreach (var f in t.Fields)
            members.Add(new(f.MDToken.Raw, f.Name, "field",
                $"{f.Name} : {f.FieldType.TypeName}"));

        foreach (var p in t.Properties)
            members.Add(new(p.MDToken.Raw, p.Name, "property",
                $"{p.Name} : {p.PropertySig.RetType.TypeName}"));

        foreach (var e in t.Events)
            members.Add(new(e.MDToken.Raw, e.Name, "event",
                $"{e.Name} : {e.EventType.Name}"));

        return new(t.MDToken.Raw, t.Namespace, t.Name, KindOf(t),
            members, t.NestedTypes.Select(ToNode).ToList());
    }

    static string KindOf(TypeDef t) =>
        t.IsInterface ? "interface" :
        t.IsEnum      ? "enum" :      // before IsValueType: enums are value types too
        t.IsValueType ? "struct" :
        t.IsDelegate  ? "delegate" :
                        "class";
}
