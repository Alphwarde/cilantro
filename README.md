# Cilantro
dnSpy for linux, more or less, alongside a gef clone.
A small .NET decompiler and assembly editor for Linux, in the spirit of dnSpy.

**Status:** decompiling to C#, Visual Basic, IL and hex views, analysis, search across files, editing in C#, IL or bytes with
undo, changing types, members, attributes and resources, C# scripts, exporting a whole C# project, and debugging .NET, Mono
and Unity programs all work. A separate terminal debugger, `coriander`, covers native and .NET programs.

**Not supported yet:** .NET Framework programs on Windows and Unity games built with IL2CPP in the debugger, and changing code
while a program runs. In C# you write yourself: extension blocks. Edit the IL for those.

## Install on Linux

```bash
git clone https://github.com/Alphwarde/cilantro.git
cd cilantro
./build
```

Then open a new terminal and run `cilantro`, or `cilantro target.dll`. The script installs only into
your home folder, no sudo needed. If you don't have .NET 10, it downloads it to `~/.dotnet`.
It also installs `coriander`, the [terminal debugger](#coriander-the-terminal-debugger).

To update: `git pull && ./build`. To remove: `rm -r ~/.local/share/{cilantro,coriander} ~/.local/bin/{cilantro,coriander} ~/.cache/coriander ~/.config/cilantro`.

It is a native window, with no Wine involved.

## Use

For a modern .NET app, open the `.dll` next to the program, not the program itself. Files you
open are only read, unless you press **Debug**, and saving writes a patched copy, so the original is never changed.

| | |
|---|---|
| Tabs | Middle-click or Ctrl+click a name, in the tree or in C#, to open it in a new tab. Ctrl+W closes, Ctrl+Tab switches |
| VB | The same code as Visual Basic, to read. Editing is in C# |
| Names in C# | Click one to go there, also into other files, which open by themselves. Pointing at it shows what it is. All mentions of the one under the caret are marked |
| Analyze | What uses something, creates it, overrides it or assigns it, and what it uses itself, in all open files. Open the arrows to go on from there |
| Search | Pick a kind next to the box: types, strings, numbers and so on. Text between slashes, like `/^get_/`, is a regular expression |
| IL | Double-click a line to edit it. Right-click inserts, removes, replaces with `nop` or reverses a branch. **Edit method in IL** changes the whole method as text, locals and exception handlers included. For a type, IL shows all of it |
| Hex | The file's bytes, with the selected method or member marked. Double-click a line to change it, Ctrl+F finds bytes or text |
| References, File structure | In the tree: the assemblies a file uses, and its headers, sections and metadata tables |
| Resources | Text, images, WPF windows as XAML and the entries of `.resources` files. The XAML is rougher without the WPF libraries, so on Linux click handlers are missing. Right-click to add, replace or delete. **Save to file** takes one out |
| Bookmarks | Ctrl+B marks a line, Ctrl+Shift+B lists them. They are kept for next time |
| View menu | The C# version and which language features to use, and light or dark colors |
| Export project | Decompiles everything, patches included, into a folder with a `.csproj`. Large or obfuscated programs may need fixes before they build |

### Scripts

Ctrl+Alt+S opens a window for C# scripts that work with the open files, for things like renaming everything that matches a
pattern. It comes with an example. What a script changes can be undone in one step. Scripts are ordinary programs
with all your rights, so only run ones you trust.

### Changing a program

Right-click something in the tree or in the code, or use the Edit menu. Methods can be rewritten in C# or IL, and **Edit C#** on a
type opens the whole class as one text, where members can be changed, added and removed together. Types and members
can be added, renamed and deleted, and **Properties** and **Attributes** change the rest. Renaming also renames
overrides and everything in the same file that uses the name, but not other files. Deleting refuses if something still uses it.
Ctrl+Z takes back any change, all the way to the original.

Writing C# needs the .NET version the target was built for on the machine.

### Debugging

Click left of a line number, or press F9, to set a breakpoint. No source code or symbols are needed. There are three ways to begin:

- **Start** (F5): Cilantro asks for arguments first, and then **really runs the program**, so do this with programs
  you don't trust in a virtual machine. Patches you made but didn't save are included.
- **Attach** (Ctrl+Alt+P): picks a .NET program that runs already. Stopping only lets go of it, and it runs on.
- **Connect to Mono or Unity** (Ctrl+Alt+Shift+P): for programs started with `--debugger-agent`, as the dialog shows, Unity
  development builds with script debugging, and the Unity editor. On Linux those on the same computer are in the Attach list too.
  Tested with Mono itself, but not with a Unity game yet.

| | |
|---|---|
| C# and IL | Both show breakpoints and the current line. A breakpoint in IL goes to the start of its C# line |
| Variables | Open objects with the arrow. Double-click changes a value. Red ones changed since the last stop. Pointing at a variable in the C# shows its value too. Type an expression below to watch it, Delete removes it |
| Set next statement | Ctrl+Shift+F10 lets the program go on from the line under the caret instead, forward or back in the same method |
| Call stack, Threads | Click one to see its code and variables |
| Breakpoints | Click to go there, Delete to remove, the box switches one off. Right-click for a condition like `i == 3`, stopping only from the third hit, or printing something like `i is {i}` instead of stopping |
| Exceptions | The start dialog can stop at all of them or only some |
| Files | Every .NET file the program has loaded. Double-click opens one |
| Output | What the program prints. Type below it to send input |

The program's own libraries open by themselves when it stops in one. For a downloaded library, open its `.dll`
from the program's folder before you start. A program that was started here
has no real terminal, so ones that read single keys or draw the whole screen work better when you start them yourself and attach.
It also runs from a temporary copy, so one that checks its own file may refuse to start. Attaching doesn't have that problem,
but a program that wasn't built for debugging may not show all of its variables then.

On Windows, programs started here write in the system's old console encoding unless they choose UTF-8 themselves, so letters it
doesn't have come out as `?`.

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
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+K | Search |
| Ctrl+E / Ctrl+Shift+E | Edit the method or type in C# / the method in IL |
| Ctrl+Alt+S | C# scripts |
| Alt+Enter / F2 / Delete | Properties / rename / delete (in the tree) |
| X / Ctrl+R | Find references / analyze |
| F12 or a click | Go to where a name is defined |
| Ctrl+G | Go to a token |
| Ctrl+B / Ctrl+Shift+B | Bookmark / list bookmarks |
| Alt+Left / Alt+Right | Back / forward |
| In IL: Enter, Insert, N, Delete | Edit, insert, replace with nop, remove |
| In hex: Enter, Ctrl+F, F3 | Edit, find, find next |
| F5 / Shift+F5 / Ctrl+Shift+F5 | Debug or continue / stop / restart |
| Ctrl+Alt+P / Ctrl+Alt+Shift+P | Attach / connect to Mono or Unity |
| F9 | Set or remove a breakpoint |
| F10 / F11 / Shift+F11 | Step over / into / out |
| Ctrl+F10 / Ctrl+Shift+F10 | Run to the cursor / set next statement |
| F6 | Pause |

## Layout

| Path | What |
|---|---|
| `src/Ilforge.Core` | `IModule`, the contract between UI and engine |
| `src/Ilforge.Engine` | Loading, IL, search, patching, decompiling, compiling |
| `src/Ilforge.Desktop` | The desktop app (Avalonia) |
| `src/Ilforge.Live` | The desktop app's debugger, for .NET and Mono |
| `src/Ilforge.Debug` | Makes lines and symbols from decompiled code, and drives GDB and netcoredbg for `coriander` |
| `src/Ilforge.Terminal` | `coriander`, the terminal debugger |
| `src/Ilforge.Web` | Local server and web UI |
| `samples` | Test targets |
| `tests/Check` | Progress checker |
| `tests/DebugCheck` | Debugs small native and .NET programs (Linux) |
| `tests/LiveCheck` | Debugs running .NET and Mono programs |
| `tests/DesktopCheck` | Drives the desktop app without a screen |

## License

[MIT](LICENSE)
