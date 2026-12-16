# STL native compiler — release candidate

**Status: experimental, pending full Windows x64 validation.** See the
[Ukrainian user guide](../../../docs/STL-NATIVE-UK.md) and
[release checklist](../../../docs/STL-NATIVE-RELEASE.md). The following
sections record the incremental implementation history; later sections
supersede earlier descriptions where features have been extended.

Experimental Windows x64 backend. It uses the existing `Lexer` and `Parser` and
reads their AST directly through read-only accessors. The interpreter and the
LLVM/Clang build commands remain available. The interpreter closes the file
stream created by `writef` immediately, so subsequent operations can open it.

## Build and use

Build the existing `STL` project in Visual Studio (its existing .NET Framework
4.7.2 and NuGet requirements still apply). In the editor, choose **Build →
Native EXE (STL x64, experimental)** and select an output file. Open a terminal
in that directory and execute the generated program.

Example:

```stl
a = 1
b = a + 2
writeln b
```

Expected output: `3`. No assembler, linker, Clang, LLVM, STL interpreter or .NET
runtime is required by the generated executable itself. It imports the Windows system libraries `msvcrt.dll` and `kernel32.dll`.

## Tests

From the repository root, after building STL (adjust the path for your build):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\NativeCompilerSmoke.ps1 -AssemblyPath STL\bin\Debug\STL.exe
```

This runs generated executables on Windows, checks PE32+/AMD64 headers and
expected output, and checks rejection of unsupported constructs. No test has
been executed on Windows during preparation of this patch.

## Current scope and limitations

- Numeric literals, variables, assignments, numeric `+ - * /`, unary minus,
  parentheses, `write`, `writeln`, and initial `pi`, `e`, `zero`.
- Numeric operations use SSE2 binary64 (`double`), not integer arithmetic.
- Windows x64 calling convention, shadow space and unwind metadata.
- Numeric output uses CRT `%.15g`; exact .NET formatting and locale parity
  (particularly nonfinite values and exponent formatting) are not implemented.
- String literals, assignment, copying and output are supported. Strings are
  stored as UTF-8; use `chcp 65001` in CMD for non-ASCII output. `+` concatenates
  strings and numbers (numbers use CRT `%.15g` formatting). Comparisons of two
  strings, or a string on the left and number on the right, use ordinal UTF-8
  byte ordering rather than the interpreter's culture-sensitive comparison.
  `len(s)` counts UTF-16 code units, and `s[i]` returns a single BMP character
  as a string; indices truncate toward zero. Selecting either surrogate of a
  supplementary character or an invalid index exits with code 2. A string may
  contain up to 64 MiB of UTF-8 bytes; dynamic strings are tracked by the
  native garbage collector. `len(number)` uses the CRT-formatted number. Embedded NUL,
  repetition, indexed string assignment, numeric-left/string-right comparison,
  and exact .NET locale formatting are not supported.
- Numeric comparisons (`== != < <= > >=`), eager logical `&& ||`, unary `!`,
  `if/else`, `while`, `do/while`, `for`, nested loops, `break`, `continue`.
  Use the existing STL grammar (e.g. `for i = 0 i < 3 i++ { ... }`).
- Variables must be definitely assigned before use. Both branches of an if
  can initialize the same variable. A variable first assigned inside a loop
  is not considered definitely assigned after the loop or in its increment
  or post-test condition, even if the loop is guaranteed to execute.
  Changes between numeric, string and array types inside control flow are rejected;
  straight-line reassignments remain supported.
- Top-level user functions with numeric, string and array arguments
  and return values, standalone calls, recursion, mutual recursion and
  forward calls. For example:

  ```stl
  function factorial(n) {
      if n <= 1 { return 1 }
      return n * factorial(n - 1)
  }
  writeln factorial(6)
  ```

  Expected output: `720`. Function declarations use the existing parser's
  space-separated parameter names (`function add(a b)`). Calls can use commas.
  Falling through the body returns zero. Arguments are evaluated left to right.
  Each call has its own stack frame; arguments and locals are isolated from
  callers and top-level variables. This is intentionally different from the
  current interpreter's scope lookup, which may update existing outer names.
  `pi`, `e`, `zero` are initialized independently in each function. Globals,
  dynamic declarations and external functions are not implemented. Recursion
  uses the finite Windows stack. Each frame has its own PE exception/unwind
  record. Internal calls use a private pointer-to-arguments ABI with 64-bit
  values; imported CRT calls still use Windows x64 ABI.

  Types are inferred at compile time from call sites. Each argument-type
  combination gets a separate machine-code specialization (up to 256 per
  program). For example, `function id(x) { return x }` accepts numbers,
  strings and arrays at different call sites. Arrays are passed by
  reference; strings are immutable pointers. Returning a local heap array or
  string is safe while it is reachable from an active root slot. Every return in a specialization must
  have the same type, including implicit numeric zero if the function may
  fall through. Return inference is conservative for loops and recursive
  cycles need a concrete inferred return type. Uncalled functions are not
  emitted or fully checked; duplicate declarations and invalid parameter
  names are still rejected. Dynamic runtime type changes, mixed return types
  and user-defined overload declarations are not supported.
- Tagged mixed arrays: `newArray(n)` allocates n uninitialized elements,
  `newArray()` creates an empty array, and `newArray(a,b,...)` initializes two
  or more elements of any supported type (number, string, array). Element
  assignment `a[i] = x` supports all three types; copying an array variable
  shares its reference. `len(a)` returns its length. `a[i]` and `arrGet(a,i)`
  read numeric elements, as before. Use `arrGetString(a,i)` and
  `arrGetArray(a,i)` to read other types explicitly; a type mismatch is a
  runtime error rather than interpreting pointer bits as a number. All three
  getters accept multiple indices, following nested arrays at each step.
  `arrSet(a,i,...,x)` stores and returns x with its original type. The two
  typed getters are also available in the interpreter with the array compatibility patch. `newNDArray(d1,...,dn)`
  creates nested arrays with unset leaf elements, for 1..8 dimensions.
  `newMatrix(rows,cols[,fill])` creates nested arrays with numeric zero or
  the given fill value; `matrixGet`, `matrixSet`, `matrixRows`, `matrixCols`
  are supported (matrixGet is numeric; use arrGetString for text).
  Dimensions and indices truncate toward zero. Invalid sizes, indices,
  uninitialized reads, wrong element types or failed allocation terminate
  with runtime error and exit code 2. Each array is limited to 10,000,000
  elements; the total tree size is limited by available memory. Array cells
  are 16 bytes (64-bit value plus 64-bit type tag), plus an 8-byte array
  header and a 16-byte GC allocation header. Direct array output, append,
  foreach, automatic dynamic-type dispatch and matrix arithmetic remain unsupported.
- **Native heap collector (experimental).** All dynamic strings and arrays
  are tracked by a linked list with a 16-byte allocation header. Each active
  STL function links its zero-initialized stack slots into a root-frame chain.
  The collector conservatively matches root words to allocation pointers,
  then traces string/array tagged cells in marked arrays to a fixed point.
  Only unmarked blocks are freed, including unreachable reference cycles.
  Allocation pressure triggers collection before the cumulative budget
  reaches 8 MiB (each allocation is charged at least 128 KiB, so small-object
  workloads collect about every 64 allocations). Statement temporaries are
  cleared after use. Numeric bit patterns in stack slots may conservatively
  retain otherwise unused objects; numeric array cells are not traced.
  This is a nonmoving, single-threaded collector; the fixed-point scan can
  be expensive for large object graphs. No manual free or finalizers.
  `gcLiveBytes()` reports tracked allocated bytes (including headers, excluding
  static literals and CRT overhead). `gcCollect()` forces collection and
  returns the same statistic afterward. Both diagnostics are native-only.
  This statistic is not the Windows working-set size; the CRT may retain pages.
- Named `struct` and `enum` declarations use the existing parser. Fields
  are persistent, GC-rooted slots distinct from ordinary variables. Numeric,
  string and array fields support reads, updates, new fields, and use as
  function arguments/results (pass the field value, not the whole structure).
  Initializers are evaluated in order before the structure becomes visible.
  Existing fields can be updated inside branches and loops without changing
  their type there; new fields must be definitely assigned before reading.
  Declarations must be outside functions, conditions and loops. Global field
  access from inside a function, nested structures, first-class structure
  values and dynamic field names are not implemented. The interpreter's
  existing named structures are not first-class values either. Enums are
  mutable named fields, like in the interpreter.
- Standard library (first part): `sin`, `cos`, `tan` take a number or
  decimal numeric string and use the system CRT (radians). `toNum` accepts
  numbers and ASCII decimal strings with optional sign, exponent and ASCII
  whitespace. Invalid strings or decimal overflow produce runtime error 2.
  NaN/Infinity spellings and non-ASCII whitespace are not supported in native
  numeric-string conversion. Native floating-point rounding and formatting
  can differ slightly from .NET Framework. `input()` reads one CRT text-mode
  line (up to 65535 bytes, no embedded NUL) into a GC-managed buffer, flushing
  pending output first. EOF before any bytes is a runtime error; the interpreter
  currently wraps a null string in that case. Input bytes are interpreted as
  UTF-8; use a UTF-8 console or UTF-8 redirected input. Bare CR line endings
  and Windows CRT Ctrl-Z handling can differ from Console.ReadLine. File I/O: `readf(path)` reads UTF-8 text (optional BOM, up to 64 MiB);
  `writef(path)` creates/truncates a file; `appendText(path,text)` appends
  UTF-8 text (or a formatted number) without inserting a newline.
  `existsFile`, `copy`, `move`, `del` use Unicode Windows paths.
  Copy/move fail if the destination exists. A missing file is ignored by
  `del` if its parent exists. Write/copy/move/delete are statements, not
  expressions. Paths must be strings. Errors exit with code 2; relative
  paths resolve against the executable process's current working directory.
  Native readf rejects NUL, invalid UTF-8 and UTF-16/32 files, which the
  interpreter may accept. Concurrent file modification is not supported.
  No file operation is performed at compile time. The executable imports
  Windows kernel32.dll and msvcrt.dll; neither LLVM nor .NET is required.
- Signed 32-bit bitwise operators `&`, `|`, `^`, `~`, `<<`, `>>` and the
  corresponding `band`, `bor`, `bxor`, `bnot`, `bshl`, `bshr` functions
  accept numbers; fractional inputs truncate toward zero and shift counts
  are masked to five bits. Results are STL doubles. Out-of-range/NaN casts
  follow the target x86 conversion instruction; do not rely on these casts.
- Static STL modules: put imports before other statements; both `import math stl`
  and `import stl math` are accepted. The compiler parses `math.stl` in the
  project root (or the current source directory outside a project) and links
  its public function definitions into the EXE. Nested imports use the same
  root. Duplicate file imports are skipped; missing files, cycles, duplicate
  function names and imports inside functions or control flow are rejected.
  Modules may contain only imports followed by `public function` declarations.
  Private helpers, module state, initialization code and separate compilation
  are not yet supported. No module source is executed during compilation.
  `CompileToFileInProject(source, outputPath, baseDirectory, sourceFile)`
  supplies the source context; the existing two-argument API remains available.
  Imported STL source files are not required when the generated EXE runs.
- Explicit `import kernel32 dll` supports only `GetTickCount64()`,
  `GetCurrentProcessId()`, `GetCurrentThreadId()` and `Sleep(ms)` in both modes.
  Sleep truncates its numeric argument, requires 0..60000 milliseconds and
  returns zero. The Windows ABI signatures are fixed, not inferred from DLLs.
  Imports are static; runtime DLL discovery, arbitrary native DLL calls,
  .NET/managed DLL imports (including Game2D), graphics and simulated registers
  remain unsupported by the native compiler. Unsupported nodes fail compilation.
  The interpreter still supports its existing managed DLL import mechanism.
  Its function registry persists across editor runs, as before.
- Each variable and binary expression uses a stack slot. The stack frame is
  limited to 4088 bytes to avoid the need for stack probing (including 32 bytes
  shadow space and 16 bytes root metadata).
- Fixed image base, NX enabled; relocations/ASLR and optimization are future work.
- Errors from the backend lack individual AST source locations for now.
- Existing parser limitations are inherited. This backend does not change its
  grammar or interpreter behavior.


## Explicit native DLL imports (FFI)

Declare the exact fixed-arity Win64 signature **before any ordinary statement**:

```stl
extern("power", "msvcrt.dll", "pow", "f64", "f64", "f64")
extern("ticksPid", "kernel32.dll", "GetCurrentProcessId", "u32")
extern("showMessage", "user32.dll", "MessageBoxW", "i32", "nullptr", "utf16", "utf16", "u32")

writeln power(2, 10)
writeln ticksPid()
showMessage(0, "Hello STL!", "STL", 0)
```

The first four declaration strings are alias, DLL basename, exact exported
symbol, and result type. Up to twelve additional strings are parameter types.
All declaration fields must be literal strings. Supported types:

| Type | Native ABI | STL value |
| --- | --- | --- |
| `i32` | signed 32-bit integer | number |
| `u32` | unsigned 32-bit integer | number |
| `f64` | IEEE 754 double | number |
| `f32` | IEEE 754 float | number, rounded to binary32 for input |
| `i64` | signed 64-bit integer | exact integer in −(2^53−1)..2^53−1 |
| `u64` | unsigned 64-bit integer | exact integer in 0..2^53−1 |
| `handle` | pointer-sized opaque Windows handle | exact nonnegative integer in 0..2^53−1 |
| `utf8` | borrowed `const char*`, UTF-8 with NUL terminator | string input |
| `utf16` | borrowed `const wchar_t*`, UTF-16LE with NUL terminator | string input |
| `outbytes` | borrowed writable `uint8_t*` | numeric array, zero-filled before the call |
| `inoutbytes` | borrowed writable `uint8_t*` | numeric array, copied in and out |
| `nullptr` | null pointer | numeric zero only, input |
| `void` | no return value | STL numeric zero, return only |

Integer arguments truncate toward zero and are checked against the respective
32-bit range. 64-bit integer and handle arguments must be integral and in
the exact range above; results are checked too. The first four arguments use
positional registers (RCX/RDX/R8/R9 or XMM0..3); arguments 5–12 use the
reserved outgoing stack area, separate from GC root metadata. The native EXE uses normal
PE imports, not a CLR bridge. The interpreter uses a typed unmanaged delegate;
run the editor as x64. It retains loaded modules until the editor exits and
clears alias bindings before each editor execution. Custom native DLLs must be
available to the Windows loader (e.g. next to the generated EXE and separately
next to the editor EXE for interpreter use). A missing export/DLL prevents
native process startup; the interpreter reports a load/lookup error. The native
compiler does not open DLLs or infer signatures. `extern` can also appear at the
start of an imported STL module. Declare at most 128 aliases per program.

**ABI contract:** only trust DLLs you intend to run, and verify signatures
against their headers. An incorrect signature can crash the process or corrupt
memory. String pointers are read-only, borrowed for the duration of the call;
DLLs must not modify, retain or free them. UTF-16 arguments are limited to 32767
code units. Handles are unmanaged: retain/release them as required by the DLL; the GC
does not own them. Negative pseudo-handles and large pointer values are not
supported. Do not use handles to retain borrowed STL strings. No general
pointer dereferencing, string returns, struct-by-value,
callbacks, variadic calls, >12 arguments, x86 or managed .NET DLLs yet. Ordinary DLL loading/search rules differ between the native EXE and
interpreter. In the interpreter, dynamic foreign calls use Windows default
safe search directories. The native EXE uses the OS loader's normal import
resolution. Signature declaration order is enforced in the compiler; use the
same top-level declaration order when interpreting.

### Example: query the Windows display

```stl
extern("getDC", "user32.dll", "GetDC", "handle", "handle")
extern("getCaps", "gdi32.dll", "GetDeviceCaps", "i32", "handle", "i32")
extern("releaseDC", "user32.dll", "ReleaseDC", "i32", "handle", "handle")

dc = getDC(0)
if dc != 0 {
    writeln getCaps(dc, 8)
    writeln getCaps(dc, 10)
    releaseDC(0, dc)
}
```

This queries display dimensions in device units and releases the acquired DC.
It is not a window toolkit; a custom message loop is future work.

`tests/NativeFfiWindow.stl` is a manual desktop test of the 12-argument
`CreateWindowExW` API with a built-in window class. Expected output on success
is `1` then `1` (the window is hidden and immediately destroyed). It does not
register a custom window class or provide a message loop.

### Mutable byte buffers

`outbytes` and `inoutbytes` are parameter types, not return types. Each
accepts an existing one-dimensional STL array with 1..1,048,576 cells.
`outbytes` allocates a zero-filled contiguous byte buffer without reading
old cells. `inoutbytes` requires every input cell to contain an exact numeric
integer 0..255 and copies these bytes into the temporary buffer. On a normal
return, both modes copy every byte back as a numeric cell (including zeros).
An aliased STL array therefore sees the same changes. The native GC roots both
objects while preparing the call; the interpreter frees its unmanaged buffer
in a `finally` block. At most one mutable buffer per foreign declaration is
supported. Arguments are evaluated left to right before marshaling.

**Buffer contract:** the DLL must write at most `len(array)` bytes, and must
not retain or free the temporary pointer. STL cannot check writes performed
inside arbitrary native DLL code. Always pass the correct capacity in the
units required by the external API. The buffer is bytes, not UTF-16 code units;
there is no automatic terminator, length argument, or text decoding. Do not
reuse a pointer returned into the borrowed buffer. Asynchronous writes and retaining callbacks are not supported. Use trusted, correctly declared DLLs only.

```stl
extern("upperBytes", "user32.dll", "CharUpperBuffA", "u32", "inoutbytes", "u32")
buf = newArray(97, 98, 99)
writeln upperBytes(buf, len(buf))
writeln buf[0]
writeln buf[1]
writeln buf[2]
```

Expected output: `3`, `65`, `66`, `67` (ASCII uppercase ABC). See
`tests/NativeCompilerSmoke.ps1` for copy-back and invalid-input regression tests.


### Synchronous window-enumeration callbacks

`enumcallback` is a restricted FFI parameter. It accepts a literal name of
an STL function with exactly two numeric parameters. The function returns a
number: zero stops enumeration, any nonzero value continues. The backend
emits a Windows x64 ABI adapter which calls the existing STL function ABI.
The interpreter uses a rooted managed delegate and reports a callback
exception after the DLL returns, never unwinding it across native code.

Supported declarations (exact signatures only):

```stl
extern("enumTop", "user32.dll", "EnumWindows", "i32", "enumcallback", "handle")
extern("enumChild", "user32.dll", "EnumChildWindows", "i32", "handle", "enumcallback", "handle")
extern("enumThread", "user32.dll", "EnumThreadWindows", "i32", "u32", "enumcallback", "handle")
```

For example:

```stl
extern("enumTop", "user32.dll", "EnumWindows", "i32", "enumcallback", "handle")
function onWindow(hwnd context) {
    writeln hwnd > 0
    writeln context
    return 0
}
writeln enumTop("onWindow", 42)
```

On an interactive desktop with at least one enumerated top-level window,
expected output is `1`, `42`, `0`. `EnumChildWindows`'s return value is not
meaningful; use it as a statement. The context and handles must fit STL's
nonnegative exact-integer range (0..2^53-1). Callback names are resolved at
compile time. Existing differences in interpreter/native variable scopes
still apply, so use local parameters and values. Only synchronous,
caller-thread enumeration is supported. Do not use a callback as a saved
function pointer, WNDPROC, timer callback or worker-thread callback. No
message loop or arbitrary callback signature is provided.

See `tests/NativeFfiCallbacks.stl` for a manual desktop test. Set
`STL_TEST_DESKTOP_CALLBACKS=1` before running the smoke tests on a desktop
with visible windows to enable the callback parity and GC tests. Headless
runs still include compilation rejection cases.


### Modal Windows dialogs (experimental)

`dialogcallback` extends the synchronous callback mechanism to the exact
`DialogBoxIndirectParamW` signature below. The OS owns the modal message loop;
STL provides a four-argument DLGPROC returning numeric truth. This is not a
custom WNDPROC or a modeless window framework.

```stl
extern("dialogBox", "user32.dll", "DialogBoxIndirectParamW", "i64", "handle", "inoutbytes", "nullptr", "dialogcallback", "handle")
extern("dialogEnd", "user32.dll", "EndDialog", "i32", "handle", "i64")
function onDialog(hwnd msg wparam lparam) {
    if msg == 272 { return 1 }
    if msg == 273 || msg == 16 {
        dialogEnd(hwnd, 0)
        return 1
    }
    return 0
}
```

The callback name is a literal and must identify a user-defined function with
four numeric parameters and a numeric result. The adapter forwards only these
messages:

| Message | Value | wparam | lparam |
| --- | ---: | --- | --- |
| WM_INITDIALOG | 272 | focus HWND | nonnegative numeric context |
| WM_COMMAND | 273 | low 32 bits (control ID in low 16) | control HWND or zero |
| WM_CLOSE | 16 | zero | zero |

Other messages return FALSE without calling STL. Handles and context must fit
0..2^53-1. Nonzero callback results map to TRUE. The call is synchronous on the
current Windows thread; the managed callback is rooted until the API returns.
Managed callback failures attempt EndDialog before reporting the exception.
Do not run another program in the editor while a modal STL dialog is active.
The native callback and GC still support only the caller thread.

See `tests/NativeFfiDialog.stl` for a complete dialog template with an OK button
and `tests/NativeFfiDialogAuto.stl` for a self-closing test. The template is a
standard, DWORD-aligned DLGTEMPLATE with embedded UTF-16 strings and must be
passed as initialized bytes. **Only use correctly constructed templates:** as
with other raw FFI buffers, the DLL may read beyond a malformed/truncated
buffer, and STL cannot make arbitrary native memory access safe. The owner
parameter is restricted to zero. The interpreter must run as Windows x64.
The demo returns 1 for OK, 0 for closing, or -1 for dialog creation failure.

The smoke test compiles both samples and tests invalid declarations and
callback signatures by default. On an interactive desktop, opt in to executing
the auto-closing test in both modes with `STL_TEST_DESKTOP_DIALOGS=1`. Do not
run the interactive manual sample in an unattended test runner.

### Nonmodal windows and a message pump (experimental)

`tests/NativeFfiMessageLoop.stl` creates an overlapped, nonmodal window using
Windows' built-in STATIC class. It polls the queue with `PeekMessageW`,
translates and dispatches each retrieved message, and updates the window title
once per second using `SetTimer` and WM_TIMER. Closing the window stops the
loop. Run this **compiled EXE** on an interactive desktop; the manual example
is not intended to pump the host editor's UI thread.

`tests/NativeFfiMessageLoopAuto.stl` creates a hidden window, posts a WM_APP+1
message with wParam=42, retrieves and dispatches it, and destroys the window.
The smoke suite compiles both examples by default. Set
`STL_TEST_DESKTOP_MESSAGE_LOOP=1` to run the hidden test in both modes on
Windows x64. The polling loop is bounded in the automated sample.

For the following user32.dll exports both FFI paths now enforce the listed
signature and a minimum buffer length of 48 bytes (Windows x64 MSG size).
This prevents undersized buffers before entering the external function.

| Export | Result | Parameters |
| --- | --- | --- |
| PeekMessageW/A | i32 | outbytes, handle, u32, u32, u32 |
| GetMessageW/A | i32 | outbytes, handle, u32, u32 |
| TranslateMessage | i32 | inoutbytes |
| DispatchMessageW/A | i64 | inoutbytes |

Allocate `newArray(48)` for PeekMessage/GetMessage. Check the return before
reading the MSG; GetMessage returns -1 on error, 0 on WM_QUIT, and positive
for a message. PeekMessage returns zero if no matching message is available.
The message ID is a little-endian UINT at offset 8, and wParam starts at 16.
Only dispatch MSG buffers obtained from Windows, not manually forged pointers.
This restriction does not validate arbitrary FFI buffers or pointer contents.

This example handles queued messages in STL, not all messages sent directly
to a window procedure. The system class still provides WndProc. A custom
window class, synchronous WM_COMMAND/WM_PAINT handling and long-lived
callbacks require separate lifetime and reentrancy support. The examples
remain PE32+ console executables with GUI windows, not GUI-subsystem binaries.


### Custom native window class and WndProc (experimental)

```stl
extern("registerWindow", "user32.dll", "RegisterClassW", "u32", "windowclass")
function onWindow(hwnd message wParam lParam) {
    return 0
}
atom = registerWindow("onWindow")
```

The compiler constructs a zero-initialized 72-byte WNDCLASSW and registers
class `STL_onWindow` with the executable module as hInstance. Use that class
name and the same module handle with CreateWindowExW. A zero atom means
registration failed. This FFI type accepts only a literal name of a numeric
four-argument STL function and the exact signature above. The ATOM result
is zero-extended from 16 bits. The class name and callback address are
stored in the executable, not on the garbage-collected heap. Destroy all
windows before calling UnregisterClassW with the same name and module.

The adapter forwards only WM_DESTROY (2), WM_PAINT (15), WM_CLOSE (16), WM_KEYDOWN/UP
(256/257), WM_COMMAND (273), WM_TIMER (275), WM_MOUSEMOVE (512),
WM_LBUTTONDOWN/UP (513/514), and WM_APP+1 (32769). Return nonzero to consume
an event (Windows receives LRESULT=0), or zero to invoke DefWindowProcW with
the **original** native arguments. WM_PAINT/CLOSE/DESTROY expose zero wParam/lParam;
WM_COMMAND exposes a low DWORD wParam and a control handle lParam; WM_TIMER
exposes an exact timer ID and zero lParam; keyboard, mouse and WM_APP+1 expose
only the low DWORD of each argument. Decode packed signed coordinates as
needed. Unknown messages, pointer-bearing initialization messages and
callbacks on other threads are delegated directly to DefWindowProcW.

Native only: the interpreter explicitly rejects `windowclass` rather than
retaining a managed delegate beyond an execution. Existing FFI and dialog
features remain available in both modes. There is no arbitrary LRESULT,
custom cursor, general callback signature or thread-safe runtime.
Do not create secondary-thread windows of this class or retain arbitrary
STL runtime pointers in native code. The binary is still a console PE.

`tests/NativeFfiWndProc.stl` creates a visible window with a child button;
`tests/NativeFfiWndProcAuto.stl` checks a hidden window, default dispatch,
WM_APP+1, callback allocations and GC roots. The smoke suite compiles both
samples and checks invalid declarations by default; set
`STL_TEST_DESKTOP_WNDPROC=1` on a Windows desktop to execute the hidden test.


### Native STL GUI library (experimental)

`examples/gui/stlgui.stl` is a reusable source module, with examples in
`examples/gui/main.stl` and `examples/gui/auto.stl`. Open `main.stl` directly
in the STL editor (or set the project root to `examples/gui`), then compile
using Native EXE. The import is resolved relative to the project root; the
resulting executable does not require `stlgui.stl` at runtime.

```stl
import stlgui stl
function onWindow(hwnd message wParam lParam) { return 0 }
if guiRegister("onWindow") != 0 {
    window = guiWindow("onWindow", "STL", 100, 100, 480, 300)
    if window != 0 {
        guiButton(window, 101, "OK", 20, 20, 100, 32)
        guiShow(window)
        guiRun(window)
        if guiExists(window) != 0 { guiClose(window) }
    }
    guiUnregister("onWindow")
}
```

`guiRegister` requires a literal callback name, while `guiWindow` and
`guiUnregister` take the same name without the `STL_` prefix. All GUI work
must run on the registering thread. A zero window or control handle denotes
failure. `guiShow` returns previous visibility, not a success flag. Use
unique control IDs (1..65535) within a parent. `guiSetText` sets a control's
text; `guiTextLength` returns its UTF-16 length. Text retrieval is not yet
provided. `guiRun` pumps all messages on this thread until the main window
is destroyed or WM_QUIT is received. The caller owns cleanup.

WM_PAINT (15) is now delivered to the STL handler with zero wParam/lParam.
Use a 72-byte STL array for PAINTSTRUCT and pair each successful
`guiBeginPaint(hwnd, paint)` with `guiEndPaint(hwnd, paint)` in the same
handler. Return nonzero after processing the paint (the adapter returns
LRESULT=0); return zero to delegate painting to DefWindowProcW instead.
Never keep the HDC or paint buffer for later drawing. `guiInvalidate`
requests a repaint; `guiUpdate` can dispatch it synchronously.

The library provides `guiLine`, `guiRectangle`, `guiEllipse`, `guiPixel`,
`guiDrawText`, `guiTextColor`, `guiTransparentText`, and `guiRgb` (COLORREF).
Shapes use the default GDI pen/brush. `guiClientRect` fills a 16-byte array
of four signed little-endian 32-bit integers; decode using `guiReadSigned32`.
The FFI checks both PAINTSTRUCT/RECT signatures and minimum buffer sizes
before calling the WinAPI. This extends the existing MSG checks and does
not change the FFI's one-buffer rule. The GUI module is native-only until
persistent interpreter callbacks are supported; it still produces a console
PE, not a GUI-subsystem PE. No layout manager, arbitrary drawing resources,
text retrieval, or background GUI threads are provided.

The smoke suite compiles both examples and tests buffer validation by
default. Set `STL_TEST_DESKTOP_GUI=1` to execute the hidden control test on
an interactive Windows desktop.

### Extended GUI controls and UTF-16 decoding

`examples/gui/controls.stl` demonstrates same-process Unicode edit text,
a checkbox, single-selection list box and combo box, menu commands, colored
lines and filled rectangles/ellipses. `controls_auto.stl` is the hidden-window
smoke test (enable `STL_TEST_DESKTOP_GUI=1` in Windows PowerShell).

`guiGetText(hwnd)` returns a string of up to 32767 UTF-16 code units, using
`GetWindowTextW`; empty text or a failed read produces an empty string.
The caller must use the control on its owning thread. `utf16Decode(bytes,count)`
is available in both modes: count is the number of UTF-16LE code units, not
bytes. For nonzero counts the entire source array must contain initialized
integer bytes (0..255) and fit within 1 MiB. Invalid UTF-16 and embedded NUL
are rejected. The native runtime uses strict `WideCharToMultiByte` conversion.
The exact GetWindowTextW signature and capacity (including terminator) are
checked in both modes before the DLL writes to the temporary buffer.

List and combo indices start at zero; no selection is -1. Menu and control IDs
are available via `guiCommandId(wParam)`; `guiCommandCode` reads notifications.
Use the string-backed, non-owner-drawn controls from the library. Menus are
owned by the window after successful attachment; destroy only unattached menus.
Drawing helpers select temporary GDI pens/brushes, restore the previous object
before deleting them, and must be called with a valid DC (e.g. during WM_PAINT).
The GUI remains native-only because `windowclass` is not implemented in the
interpreter. General FFI callers are responsible for correct message-specific
signatures and pointer lifetimes; the new SendMessageW wrappers are synchronous.

### GUI resources, file dialogs and PE subsystem selection

Place `// @stl subsystem=windows` on the first physical line of the main
source to build a Windows GUI subsystem (PE32+ subsystem 2), instead of
console subsystem 3. It is an ordinary comment to the parser/interpreter;
imported modules do not select the mode. The entry point and runtime are
unchanged. GUI executables do not automatically open a console; use GUI
controls for output and do not rely on `input()`/`write` in that mode.

`guiDefaultFont()` returns a borrowed stock font (never delete it).
`guiCreateFont(height,weight,italic)` creates an owned Segoe UI font with
height 1..512 logical pixels and weight 0..1000. Use `guiSetFont` on controls
or `guiSelectFont` on an HDC, retaining the font until controls are destroyed
or the previous font is restored. Delete owned fonts with `guiDeleteGdiObject`.
`CreateFontIndirectW` requires a 92-byte initialized LOGFONTW byte buffer;
the FFI rejects a wrong signature or short buffer in either mode.

`guiLoadBitmap(path,width,height)` loads an owned BMP, optionally scaled by
LoadImageW (zero dimensions preserve the original). `guiDrawBitmap` copies
pixels with BitBlt from a temporary compatible DC, restoring the previous
bitmap and deleting the DC. Supply a rectangle within the actual bitmap
size. Delete the bitmap after drawing or when no DC has it selected.
PNG/JPEG and alpha blending are not implemented.

`guiOpenFile()` and `guiSaveFile()` return one UTF-8 STL path, or an empty
string on cancellation/error. `guiFileDialogError()` may be called immediately
on failure (zero indicates cancellation). Save selects a path only; it does
not write or create a file. The dialogs use the legacy Unicode Windows common
file-dialog API, without an owner, filter, hook, multiselect or custom default
extension. They run synchronously on the GUI thread. Avoid nested invocations.

`filedialog` is a special FFI parameter, restricted to the exact declaration
`extern("choose", "comdlg32.dll", "GetOpenFileNameW", "i32", "filedialog")`
(or GetSaveFileNameW). It accepts an output byte array of even length 512..65536
and fills it with a NUL-terminated UTF-16LE path on success. No raw pointer is
returned; the native runtime/managed bridge creates a zero-filled 152-byte
OPENFILENAMEW with internal pointers, using size in WCHAR units, and holds the
path buffer alive through the modal call. The save dialog requests overwrite
confirmation, but the actual file write remains the caller's responsibility.
The special FFI type works in both modes; stlgui itself remains native-only.

Open `examples/gui/resources.stl` in a project rooted at `examples/gui` to
try the GUI-subsystem example: select a BMP or a save path. The smoke suite
checks both subsystem headers, signature/length rejection and path decoding.
Set `STL_TEST_DESKTOP_GUI=1` for the hidden font/BMP resource test. Real file
selection is a manual test, not an unattended smoke test.

### Experimental native parallel numeric computation

`parallelPair("worker", a, b)` calls a named one-argument numeric STL
function twice, once in the default Windows thread pool and once on the original
thread. It waits for the callback to finish, releases the work object, and
returns a two-element array in input order. The function name must be a
literal. The worker may use only numeric literals, local variables,
arithmetic/comparisons, assignments, loops, branches and return; no calls
(including recursion), IO, arrays, strings, structures or external state.
The compiler checks this restriction and definite assignment before emission.
Only the verified numeric specialization omits GC root registration. Both
computations have separate stacks; the context is two words in the caller
frame and survives until join. Only the original thread allocates the result.
CreateThreadpoolWork/SubmitThreadpoolWork/WaitForThreadpoolWorkCallbacks/
CloseThreadpoolWork are imported only when needed. Allocation failure terminates
the process with the native runtime diagnostic; the other APIs return void.

This is fork/join, not general STL multithreading: no detached tasks, locks,
shared mutable values, cancellation, or parallel GC. A nonterminating worker
prevents completion. Small tasks may run slower because of scheduling overhead.
The interpreter executes the same validated worker twice, serially. See
`tests/NativeParallelPair.stl` and `tests/NativeCompilerSmoke.ps1`.

### Parallel numeric array mapping

`parallelMap("worker", array, 4)` returns a new numeric array in input
order, preserving the input. The worker must meet the same numeric-only
restrictions as `parallelPair`. The third argument is a numeric expression
that must evaluate to an exact integer 1..8, including the owner thread.
Invalid literals are rejected at compile time; invalid dynamic counts fail
with a runtime diagnostic, even for empty arrays. All cells must be initialized numbers;
empty arrays return immediately. Before submitting work, the owner
allocates the output, roots both arrays, and validates every input tag.
Workers process disjoint index stripes (`i`, `i+count`, ...); they read the
input and write only their own output cells. No heap operations or GC
occur until every callback finishes and its work object is closed. One worker runs
on the owner thread. The effective count is capped by the input length;
empty arrays create no work objects, and single-element arrays or a count
of 1 execute serially without scheduling pool work.

The default process thread pool is managed by Windows and can reuse threads
across calls. Individual work objects and contexts remain scoped to each
invocation. The count is a maximum number of logical worker stripes, not a
guarantee of physical concurrency: Windows schedules the callbacks. No shared
mutable STL state or asynchronous tasks are exposed. Nonterminating functions
block the entire operation. Small arrays may not benefit from scheduling. The interpreter runs
`parallelMap` serially with the same input checks. See `tests/NativeParallelMap.stl` and the smoke suite.

Stage 14 supported scope: synchronous numeric fork/join and array mapping,
with automatic work-object joining and cleanup. Shared mutable memory,
general atomic operations and concurrent GC are intentionally not exposed
in this release; no new thread may allocate STL heap objects. This avoids
advertising a general-purpose threading API that the runtime cannot safely
support. The interpreter implements the same fork/join operations serially.

## .NET Framework 4.x DLL bridge (optional)

Ordinary native EXEs still have no CLR dependency. For managed calls, build
`tools/managed/build.cmd` from an x64 Native Tools Command Prompt for Visual
Studio (Desktop development with C++, Windows SDK, .NET Framework 4.x).
The script builds `stlmanaged.dll` and `ManagedDemo.dll` in `examples/managed`
(or in the directory supplied as its first argument). No /clr build is used.

Open `examples/managed/main.stl` with `examples/managed` as the source root,
compile its EXE into the same directory, and run it with that working directory.
The expected output is 0, 3, 0, -42 on separate lines. For editor execution,
copy `stlmanaged.dll` next to the x64 STL editor executable; managed assembly
paths are resolved against the process working directory, so use an absolute
path when running inside the editor if necessary.

```text
import stlmanaged stl
r = managedCall("ManagedDemo.dll", "ManagedDemo.Entry", "Length", "STL")
writeln r[0]
writeln r[1]
```

The optional module uses the existing FFI. The exact bridge declaration is
`i32(utf16,utf16,utf16,utf16,outbytes)`; the compiler and interpreter enforce
at least four writable bytes for its result. `managedCall` returns a two-cell
numeric array: signed HRESULT and signed Int32 method result. Only status 0
indicates success. Nonzero status leaves the value zero. A negative method
result is valid when status is zero.

The bridge starts CLR v4 via ICLRMetaHost/ICLRRuntimeInfo/ICLRRuntimeHost and
uses ExecuteInDefaultAppDomain. Methods must be public static `int Method(string)`
in a trusted .NET Framework 4.x assembly; no arbitrary reflection signatures,
.NET (Core/5+) support, unloading, or sandboxing. The assembly and its dependencies
must be accessible at run time. The bridge stays loaded and does not stop CLR.
The old managed `import name dll` remains interpreter-only; use the new module
explicitly for native code. Embedded NULs in the UTF-16 FFI strings are not supported.

Run `tests/NativeManagedSmoke.ps1` after building the bridge to exercise native
success/failure and signed results. Windows testing is required.


## Stage 16: conservative code generation optimizations

The native compiler folds literal-only integer arithmetic when all operands and
results are exactly representable in binary64 (nonzero results within
±(2^53−1)). Negation preserves the raw sign bit. Fractional or zero-producing
arithmetic, overflow, and operations involving variables or calls are not
constant-folded. Arithmetic with a numeric literal on the right uses a
RIP-relative operand in an aligned, bitwise-deduplicated constant pool; a known
numeric local on the right uses its stack slot directly. Left-to-right evaluation,
string concatenation, compile-time errors, and GC root handling are unchanged.
Small nonnegative raw binary64 bit patterns use a shorter MOV encoding, including
positive zero. No fast-math, unsafe reassociation, or changes to the PE ABI.

The smoke suite covers folding, signed zero, NaN, fractional results, operand
order, undefined variables and 520 consecutive increments (which previously
exhausted the fixed-size frame). Actual EXE size and speed are workload-dependent;
run the Windows tests to validate the integrated compiler.


## Stage 17: interpreter compatibility

`parallelPair` and `parallelMap` now work in editor execution. Both share the
native worker AST restrictions and definite-assignment / code-generation checks.
The editor evaluates workers serially because its AST, variable state, and
output are not thread-safe. Each invocation starts with independent numeric
locals and fresh `pi`, `e`, `zero`; global reads and writes, calls and registers
are not permitted. All map cells and the worker count are checked before running
a worker. The input array is preserved. This is result compatibility, not
parallel speedup. The native compiler still uses Windows thread-pool work.

Ordinary interpreted function parameters now shadow same-named caller variables
and recursive frames instead of overwriting them. Other legacy dynamic-scope
assignments remain unchanged. The native compiler still isolates all locals.
Native GC allocation counters, native `windowclass` / GUI and old managed
reflection imports remain mode-specific. Complete language parity is not claimed.

The smoke suite compares both modes for successful workers, parameter shadowing,
recursion and local isolation, and rejects unsupported workers and invalid map
inputs in the interpreter. Run it on Windows x64 after rebuilding STL.

## Stage 18: validation and execution isolation

The editor now resets STL variables, functions (including overridden built-ins),
access metadata, simulated registers/memory/flags, structures and imports at the
start of each run. A process-wide execution guard prevents a modal callback or
other concurrent editor request from clearing active interpreter state. Native
DLL module handles and their own internal state are still retained; resetting STL
state is not a sandbox and does not undo external side effects.

After rebuilding the editor, run the complete available smoke suite with 64-bit
Windows PowerShell 5.1 from the repository root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\RunNativeValidation.ps1 -AssemblyPath STL\bin\Release\STL.exe
```

Use the actual freshly built assembly path. Add `-DesktopGui` on an interactive
Windows desktop to enable the optional desktop tests, and `-Managed` after
building the optional .NET bridge with `tools\managed\build.cmd`. The runner
isolates suites in child PowerShell processes, uses a per-suite timeout, saves
stdout/stderr and a JSON summary under `tests/validation-logs`, and returns a
nonzero exit code for failed suites. A failure stops the corresponding smoke
suite; the logs include its last successful checks and diagnostic output. A
skipped desktop or managed suite is not evidence of success for those features.
The smoke suite checks fresh editor runs, error recovery, UTF-8 fixtures, and
existing native/interpreter cases. No release should be considered Windows-tested
until the relevant suites have passed on a real Windows x64 installation.
