# Removal of the legacy CPU/memory emulator

This patch deletes the dictionary-backed AX/BX/CX/DX registers, fake address
space and comparison flags, and the interpreted assembly statements, labels and
jumps. It removes the built-in aliases for these features and their editor
completion/highlighting. The native compiler no longer treats AX/BX/CX/DX as
reserved simulated-register names. They are ordinary case-sensitive variables;
they are not implicitly initialized, and do not refer to machine registers.

Removed built-ins: getReg, setReg, mov, regAdd, regSub, regAnd, regOr, regXor,
regShl, regShr, regNot, ptr, load, store, ld, st. Legacy ASM syntax (MOV, ADD,
CMP, JMP, labels, memory operands, etc.) is no longer parsed as assembly.
Old code using these features needs migration. User-defined functions may use
the old names; there is no automatic emulation fallback.

Unchanged: high-level execution, numeric/bitwise operations, memory used
internally by arrays and other values, native PE generation and existing FFI.
The interpreter is still an interpreter; removing the old CPU emulator does
not turn it into a native compiler. Direct programmer-controlled registers,
raw memory and inline x64 assembly are not implemented by this patch.
Compiler-internal LLVM SSA registers and x64 emitter machine registers are
unrelated to the removed interpreter state and must remain.

## Verification on Windows

Build STL in Visual Studio (.NET Framework 4.7.2). With the modernized editor:

    powershell -ExecutionPolicy Bypass -File tests/NoEmulatedLowLevelSmoke.ps1 -Exe STL/bin/Debug/STL.exe

Adjust the executable path for the active build configuration. Open
tests/NoEmulatedLowLevel.stl in STL Editor, select STL Native x64, compile and
run the output and compare it with tests/NoEmulatedLowLevel.expected.txt.
Try compiling MOV AX 10 and getReg("AX"); they must not compile as old
emulator operations. Also run the existing native regression suite.

Patch application and removed source references were checked against the
GitHub branch. Windows compilation and execution were not available.
