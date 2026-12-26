# Cilantro
dnSpy for linux, more or less, alongside a gef clone.
A small .NET decompiler and assembly editor for Linux, in the spirit of dnSpy.

**Status:** loading, IL view, search, IL patching, decompiling to C# and compiling C# back
into a method all work. Next: a hex view, a resource viewer and a debugger.

**Not supported yet** when replacing a method with C#: instance methods of structs, methods in
interfaces, and `base` calls into a generic base class. Edit the IL for those.

## Install on Linux

```bash
git clone https://github.com/Alphwarde/cilantro.git
cd cilantro
./build
```

Then open a new terminal and run `cilantro`, or `cilantro target.dll`. The script installs only into
your home folder, no sudo needed. If you don't have .NET 10, it downloads it to `~/.dotnet`.

To update: `git pull && ./build`. To remove: `rm -r ~/.local/share/cilantro ~/.local/bin/cilantro`.

It is a native window, with no Wine involved.

## Use

For a modern .NET app, open the `.dll` next to the program, not the program itself. Files you
open are read, never executed, and saving writes a patched copy, so the original is never changed.

Replacing a method with C# still needs the .NET version the target was built for on the machine.

### Without installing

Needs the .NET 10 SDK. Works on Windows too.

```bash
dotnet run --project src/Ilforge.Desktop -- target.dll
```

### In the browser

The same engine also has a small local web UI at http://localhost:5151. It only listens on this machine.

```bash
dotnet run --project src/Ilforge.Web -- target.dll    # add --demo for canned data
```

Options: `--port N`, `--no-browser`.

## Keys

| Key | Action |
|---|---|
| Ctrl+O / Ctrl+S | Open / save patched copy |
| Ctrl+K | Search names, tokens and strings |
| Ctrl+E | Edit the method in C# (desktop) |
| X | Find references to the selected item |
| Alt+Left / Alt+Right | Back / forward |
| Double-click an IL line | Edit the instruction |

## Layout

| Path | What |
|---|---|
| `src/Ilforge.Core` | `IModule`, the contract between UI and engine |
| `src/Ilforge.Engine` | Loading, IL, search, patching, decompiling, compiling |
| `src/Ilforge.Desktop` | The desktop app (Avalonia) |
| `src/Ilforge.Web` | Local server and web UI |
| `samples/CrackMe` | Test target |
| `tests/Check` | Progress checker |
| `tests/DesktopCheck` | Drives the desktop app without a screen |
