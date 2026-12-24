# Engine tasks

Each task is one file in `src/Ilforge.Engine`. The contract is `src/Ilforge.Core/IModule.cs`.
After each one, run:

```bash
dotnet run --project tests/Check
```

It patches and runs the sample crackme for real, so a pass means it works.

Setup:

```bash
dotnet add src/Ilforge.Engine package dnlib
```

---

## 1. Load, tree, save: `Task1_Load.cs`

Add `using dnlib.DotNet;`, keep the `IModule` alias at the top, and replace the `Module` class:

```csharp
public sealed partial class Module : IModule
{
    readonly ModuleDefMD module;

    public Module(string path) =>
        module = ModuleDefMD.Load(File.ReadAllBytes(path)); // bytes, so the file is never locked

    public ModuleInfo Info => new(
        module.Name,
        module.RuntimeVersion,
        module.Machine.ToString(),
        module.EntryPoint?.MDToken.Raw);

    // Used by every later task
    MethodDef Method(uint token) =>
        module.ResolveToken(token) as MethodDef ?? throw new ArgumentException($"No method 0x{token:X8}");

    public void Save(Stream output) => module.Write(output);

    public IReadOnlyList<TypeNode> GetTypes() => module.Types.Select(ToNode).ToList();

    static TypeNode ToNode(TypeDef t) => throw new NotImplementedException("Task 1: ToNode");
}
```

**You write:** `ToNode`. Recurse into `t.NestedTypes`, and turn `t.Methods`, `t.Fields`,
`t.Properties` and `t.Events` into `MemberNode`s. Work out `Kind` from `IsInterface`, `IsEnum`,
`IsValueType` and `IsDelegate`.

**Stretch:** `RuntimeVersion` prints `v4.0.30319` even for .NET 10. Read `TargetFrameworkAttribute` instead.

## 2. IL view: `Task2_IL.cs`

Add `using dnlib.DotNet;` and `using dnlib.DotNet.Emit;`.

```csharp
public IReadOnlyList<ILLine> GetIL(uint methodToken)
{
    var body = Method(methodToken).Body;
    if (body is null) return [];
    body.UpdateInstructionOffsets(); // offsets go stale after a patch
    return body.Instructions.Select((ins, i) =>
        new ILLine(i, ins.Offset, ins.OpCode.Name, Format(ins.Operand), LocalToken(ins.Operand))).ToList();
}
```

**You write:**
- `string Format(object? operand)`: a switch on type. Strings in quotes with escapes, an
  `Instruction` (branch target) as `IL_001A`, an `Instruction[]` (switch) as a comma list.
- `uint? LocalToken(object? operand)`: the token only if the operand is a `TypeDef`, `MethodDef`
  or `FieldDef`. A `MemberRef` lives in another assembly, so return null. For a `MethodSpec`
  (generic call), look at `.Method`.

## 3. Strings and xrefs: `Task3_Search.cs`

**You write both.** They are the same loop over every method (`module.GetTypes()` includes nested
types) with a different filter, so write one private `Scan(Func<ILLine, bool>)` on top of `GetIL`.

This is enough for the "find the flag check" half of most .NET challenges.

## 4. Patch IL: `Task4_Patch.cs`

Opcode lookup by name:

```csharp
static readonly Dictionary<string, OpCode> OpCodesByName =
    typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .GroupBy(o => o.Name).ToDictionary(g => g.Key, g => g.First());
```

**You write:** parse `operand` by `op.OperandType`, then set `OpCode` and `Operand` on the
**existing** `Instruction`. Don't replace the object: branches point at it by reference.

Traps:
- Validate everything before changing anything, so a bad operand leaves the method intact.
- The CLR type of the operand must match: `ldc.i4` wants `int`, `ldc.i4.s` wants `sbyte`, `ldc.i8` wants `long`.
- `ldarg`, `ldloc` and friends want a `Parameter` or `Local`, not a number.
- `br.s` overflows if the target moves too far. Call `body.SimplifyBranches()` then `body.OptimizeBranches()`.

## 5. Decompile: `Task5_Decompile.cs`

```bash
dotnet add src/Ilforge.Engine package ICSharpCode.Decompiler
```

ILSpy's engine reads bytes, not dnlib objects. So write the patched module to memory and decompile that:

```csharp
var ms = new MemoryStream();
SaveKeepingTokens(ms);            // you write this
ms.Position = 0;
var pe = new PEFile(module.Name, ms);
var resolver = new UniversalAssemblyResolver(originalPath, false, pe.Metadata.DetectTargetFrameworkId());
var decompiler = new CSharpDecompiler(pe, resolver, new DecompilerSettings());
return decompiler.DecompileAsString(MetadataTokens.EntityHandle((int)token));
```

**You write:** `SaveKeepingTokens`, using `ModuleWriterOptions` with the `PreserveRids` metadata
flag. Without it dnlib may renumber methods and you decompile the wrong one. Cache the decompiler
and drop the cache after each patch, because rebuilding it per click is slow on big files.

## 6. Compile C# into a method: `Task6_Compile.cs`

This is the hard one.

```bash
dotnet add src/Ilforge.Engine package Microsoft.CodeAnalysis.CSharp
```

1. Build source for a class containing a method with the same signature and the user's body.
2. Compile it with Roslyn, referencing the target module and the framework assemblies. Return
   diagnostics as `CompileResult.Errors`.
3. Load the result with dnlib and take the new method's body.
4. Import every operand into the target with dnlib's `Importer`, and map references to your
   temporary class back to the real type.
5. Swap the body, including locals and exception handlers.

Start with static methods. Then handle `this`, then private members (look up
`IgnoresAccessChecksToAttribute`), then lambdas and `async`, which generate extra types.

---

After this: a hex view, a resource viewer, then the debugger.
