# Cilantro
dnSpy for linux, more or less, alongside a gef clone.
A small .NET decompiler and assembly editor for Linux, in the spirit of dnSpy.

**Status:** decompiling to C#, IL and hex views, resources, search, patching IL, compiling C# back
into a method, exporting a whole C# project and debugging .NET programs all work. A separate terminal
debugger, `coriander`, covers native and .NET programs.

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
It also installs `coriander`, the [terminal debugger](#coriander-the-terminal-debugger).

To update: `git pull && ./build`. To remove: `rm -r ~/.local/share/{cilantro,coriander} ~/.local/bin/{cilantro,coriander} ~/.cache/coriander`.

It is a native window, with no Wine involved.

## Use

For a modern .NET app, open the `.dll` next to the program, not the program itself. Files you
open are only read, unless you press **Debug**, and saving writes a patched copy, so the original is never changed.

| | |
|---|---|
| Tabs | Middle-click or Ctrl+click a name, in the tree or in C#, to open it in a new tab. Ctrl+W closes, Ctrl+Tab switches |
| Hex | The file's bytes, with the selected method or member marked. Patches show up too. Read only |
| Resources | Text, images and the entries of `.resources` files. Anything else shows as hex. **Save to file** takes it out |
| Export project | Decompiles everything, patches included, into a folder with a `.csproj`. Large or obfuscated programs may need fixes before they build |

Replacing a method with C# still needs the .NET version the target was built for on the machine.

### Debugging

Linux only. Click left of a line number, or press F9, to set a breakpoint, then press F5. Cilantro asks for
arguments first, and then **really runs the program**, so do this with programs you don't trust in a virtual machine.
No source code or symbols are needed, and patches you made but didn't save are included.

| | |
|---|---|
| C# and IL | Both show breakpoints and the current line. A breakpoint in IL goes to the start of its C# line |
| Variables | Open objects with the arrow. Double-click changes a value. Red ones changed since the last stop. Type an expression below to watch it, Delete removes it |
| Call stack, Threads | Click one to see its code and variables |
| Breakpoints | Click to go there, Delete to remove, right-click for a condition like `i == 3` |
| Output | What the program prints. Type below it to send input |

The program's own libraries open by themselves when it stops in one. For a downloaded library, open its `.dll`
from the program's folder before you start. The program has no real terminal, so ones that
read single keys or draw the whole screen work better in `coriander`. The limits listed there for .NET
programs apply here too, and code can't be edited while a program runs.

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

## Coriander, the terminal debugger

Shows code, registers or variables, stack and trace after every step. It debugs native Linux programs
(needs GDB: `sudo apt install gdb`) and .NET programs, which it shows as decompiled C# next to their IL.
No symbols or source code are needed.

```bash
coriander ./program args
coriander target.dll args
coriander -p PID          # attach to a running native program
```

Then `start` stops at the beginning of the program and `run` goes on until something stops it. This
**runs the program**, so open programs you don't trust in a virtual machine.

| Both | |
|---|---|
| `b`, `bl` | Set and list breakpoints: a function, `file:line`, `*address`, or a .NET token, with an optional `if` |
| `c`, `n`, `s`, `fin` | Continue, next line, into a call, out of a function. Enter repeats, Ctrl+C pauses |
| `p`, `set`, `bt`, `f` | Work out a value, change one, show the trace, look at another frame |

| Native | |
|---|---|
| `ni`, `si`, `u` | Step one instruction, disassemble |
| `tele`, `hexdump`, `search`, `write`, `vmmap` | Look through and change memory |
| `checksec`, `got`, `canary`, `pattern` | Protections, imports, stack canary, crash offsets |
| anything else | Goes to GDB: `x/10gx $rsp`, `watch`, `catch syscall` and so on |

| .NET | |
|---|---|
| `locals`, `il`, `list` | Variables, IL and decompiled code |
| `methods`, `files` | Find what to stop at |
| `lib` | Look inside a downloaded library too. The program's own libraries are included already |
| `catch` | Stop as soon as an exception is thrown, even a handled one |
| `threads`, `thread` | See what the other threads are doing |

`display` shows a value after every stop, and `save` / `restore` keep breakpoints and displays for next time.
`Library!Method` picks a library when a name exists in several. `help` lists everything. `-e "command"`, `-x file` and `--batch` run commands from a script.

**Not supported yet:** attaching to running .NET programs, single-file .NET apps, registers and memory
of .NET programs, and languages such as Python. Native programs are tested on x86-64 only. .NET programs
run from a temporary copy with added debug information, so ones that check their own file may refuse to start.

## Keys in Cilantro

| Key | Action |
|---|---|
| Ctrl+O / Ctrl+S | Open / save patched copy |
| Ctrl+K | Search names, tokens and strings |
| Ctrl+E | Edit the method in C# (desktop) |
| X | Find references to the selected item |
| Alt+Left / Alt+Right | Back / forward |
| Double-click an IL line | Edit the instruction |
| F5 / Shift+F5 / Ctrl+Shift+F5 | Debug or continue / stop / restart |
| F9 | Set or remove a breakpoint |
| F10 / F11 / Shift+F11 | Step over / into / out |
| F6 | Pause |

## Layout

| Path | What |
|---|---|
| `src/Ilforge.Core` | `IModule`, the contract between UI and engine |
| `src/Ilforge.Engine` | Loading, IL, search, patching, decompiling, compiling |
| `src/Ilforge.Desktop` | The desktop app (Avalonia) |
| `src/Ilforge.Debug` | Debugging: drives GDB and netcoredbg, makes symbols from decompiled code |
| `src/Ilforge.Terminal` | `coriander`, the terminal debugger |
| `src/Ilforge.Web` | Local server and web UI |
| `samples` | Test targets |
| `tests/Check` | Progress checker |
| `tests/DebugCheck` | Debugs small native and .NET programs (Linux) |
| `tests/DesktopCheck` | Drives the desktop app without a screen |

## License

[MIT](LICENSE)
