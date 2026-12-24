# Cilantro

A small .NET decompiler and assembly editor for Linux, in the spirit of dnSpy.

**Status:** loading, IL view, search, IL patching, decompiling to C# and compiling C# back
into a method all work. Next: a hex view, a resource viewer and a debugger.

**Not supported yet** when replacing a method with C#: instance methods of structs, methods in
interfaces, and `base` calls into a generic base class. Edit the IL for those.

## Run

Needs the .NET 10 SDK.

```bash
dotnet run --project src/Ilforge.Web -- --demo        # canned data, no engine needed
dotnet run --project src/Ilforge.Web -- target.dll    # the real engine
```

It serves the UI at http://localhost:5151 and opens your browser. It only listens on
this machine. Files you open are read, never executed, and saving downloads a patched
copy, so the original is never changed.

Options: `--port N`, `--no-browser`.

## Keys

| Key | Action |
|---|---|
| Ctrl+O / Ctrl+S | Open / save patched copy |
| Ctrl+K | Search names, tokens and strings |
| X | Find references to the selected item |
| Alt+Left / Alt+Right | Back / forward |
| Double-click an IL line | Edit the instruction |

## Layout

| Path | What |
|---|---|
| `src/Ilforge.Core` | `IModule`, the contract between UI and engine |
| `src/Ilforge.Engine` | Loading, IL, search, patching, decompiling, compiling |
| `src/Ilforge.Web` | Local server and UI |
| `samples/CrackMe` | Test target |
| `tests/Check` | Progress checker |
