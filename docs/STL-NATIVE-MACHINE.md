# STL native machine control — stage 3

Apply after removal of the legacy low-level emulator. These intrinsics exist
only in the Native x64 backend; interpreted execution rejects them explicitly.
This combined patch includes stages 1 and 2. No new dependencies.

## Memory (unmanaged, process-local virtual addresses)

- `memAlloc(size)` returns an exact uint64 address of zero-initialized CRT
  memory; size must be an integer in 1..64 MiB. It is not managed by STL GC.
- `memFree(address)` frees the original allocation (once). A zero address
  is accepted by CRT free.
- `memLoad8/16/32/64(address)` read raw bytes as unsigned integers.
- `memStore8/16/32/64(address value)` store raw bytes; returns the stored
  value, with checked narrowing before the write.
- `memCopy(destination source count)` uses CRT memmove, supports overlap,
  returns the destination address. Count is 0..64 MiB.
- Offsets: use `p + uint64 4`. Store and load use x86-64 little endian.

These are actual process virtual addresses, not physical RAM addresses.
Only use live memory that belongs to your program. Accesses are deliberately
unchecked except for null, integer conversions and allocation/copy size limits:
invalid addresses, out-of-bounds access, double-free and use-after-free can
corrupt the process or crash it. Do not free GC-owned values. Never use an
address after freeing it. No access to other processes or executable mappings
is provided by these intrinsics.

## Contiguous machine register operations

Use an expression block with an optional initial RAX. The default is zero.
The input is evaluated once and must convert exactly to uint64. The result
is the final RAX as uint64. A standalone block discards its result.

    writeln asm64 {
        :eax = 10
        :ebx = 20
        :eax + :ebx
    }

    result = asm64(5) {
        :rcx = :rax
        :rax = 1
        :rcx cmp 0
        je done
        again:
        :rax * :rcx
        :rcx dec
        jnz again
        label done
    }
    writeln result

These print 30 and 120. The parser lowers each instruction to a literal
at compile time. The original form still works, for example
`asm64(0 ":rax = 100" ":rcx = 25" ":rax + :rcx")`. Both forms generate
inline x64 machine code. Use 1..256 instructions including labels.

All accessible registers except RAX start at zero. Flags start as for
TEST RAX,RAX. Register names are lowercase. Integer registers are RAX,
RBX, RCX, RDX, RSI, RDI, R8..R15 and their 32-bit aliases EAX, EBX,
ECX, EDX, ESI, EDI, R8D..R15D. The emitter saves referenced nonvolatile
registers before the block and restores them on normal exit. There is no
exception recovery inside the block. A 32-bit write clears the upper half.
No register binding survives outside the block. RSP and RBP are reserved.

Supported instructions (whitespace separates all tokens):
- `:reg = immediate` or `:reg = :reg`, MOV.
- `:reg + - & | ^ operand` (choose one operation), ADD/SUB/AND/OR/XOR.
- `:reg cmp operand`, CMP.
- `:reg << count`, `:reg >> count`, SHL/SHR with in-range immediate count.
- `:reg not`, `:reg neg`, NOT/NEG.
- `:rax = zf/cf/sf/of` (or EAX), SETcc followed by MOVZX: capture one flag.
  Flags follow the actual CPU semantics, including undefined flags for
  particular instructions/shift counts.
- Integer literals: decimal or hexadecimal (# or 0x); negative decimal
  immediates accepted. For 64-bit arithmetic, immediate operands follow the
  x64 sign-extended imm32 rule; use a register for larger values.
- `nativeRdtsc()` reads the processor timestamp counter with LFENCE
  on each side and returns the raw unsigned 64-bit value. It is not wall time.

## Additional operations

- `:rax * :rcx` or `:rax * 3` uses IMUL and keeps the low half.
  Arithmetic wraps at register width. Use `adc` and `sbb` for carry/borrow.
- `:rax inc`, `:rax dec`, `:eax bswap`, `:rax rol 5`, `:rax ror 1`,
  `:rax sar 3`. Counts are constants from zero to width minus one.
- `label next` or `next:` declares a block-local target. Use a letter
  followed by letters, digits or underscores. Avoid reserved words.
  Jumps include jmp, je/jz, jne/jnz, jb/jc, jae/jnc, ja, jbe, jl, jle,
  jg, jge, jo, jno, js and jns. Backward jumps can loop forever.
- `:r12 spill 0` saves a 64-bit word, `:rax restore 0` reads it.
  Slots 0..31 are local to the block, zeroed on entry and reused after exit.
- SSE2 registers XMM0..XMM5 support register copies, & | ^, paddb/w/d/q
  and psubb/w/d/q (e.g. `:xmm0 paddd :xmm1`). `unpackq` interleaves
  low halves and `highq` interleaves high halves. `:xmm1 = :rax` clears
  the upper half. `:rax = :xmm1` extracts the low 64 bits.
- Inside braces use # for hex. The 0x prefix works only in quoted instructions.
  Registers are scoped to asm64. Calls, arbitrary instruction bytes and
  transfers outside a block are unsupported.

## Windows validation

Build STL in Visual Studio targeting .NET Framework 4.7.2, then run:

    powershell -ExecutionPolicy Bypass -File tests/NativeMachineSmoke.ps1 -AssemblyPath STL/bin/Release/STL.exe

The script runs both NativeMachine and NativeMachineBlocks, comparing each
with its .expected.txt file. You can also open tests/NativeMachineBlocks.stl in the editor, compile via Native
x64 and compare output with tests/NativeMachineBlocks.expected.txt. The F5
interpreter path must reject the native-only calls. Check F6 and Shift+F5.
The test script covers positive and negative cases; it has not been run on
Windows in the patch generation environment.

## Stage 3 — direct register statements and expressions

Requires the machine control and blocks stages. Compile with Native x64.
The interpreter rejects direct register accesses.

    x = int32 100
    :eax = x
    :ebx = 50
    :eax + :ebx
    result = :eax
    writeln result

    :ecx = 0
    while :ecx < 3 {
        writeln :ecx
        :ecx + 1
    }

The output is 150 followed by 0, 1 and 2. As a statement, `:eax + :ebx`
updates EAX. Inside an expression, `writeln :eax + :ebx` computes an ordinary
STL sum without changing either register. An assignment or updating operation
takes the entire expression to its right. Use parentheses to clarify grouping.

| Bits | Names | Read type |
|---|---|---|
| 64 | rax rbx rcx rdx rsi rdi r8..r15 | uint64 |
| 32 | eax ebx ecx edx esi edi r8d..r15d | uint32 |
| 16 | ax bx cx dx si di r8w..r15w | uint16 |
| 8 | al bl cl dl sil dil r8b..r15b | uint8 |

Prefix each name with a colon. High bytes AH/BH/CH/DH, stack and frame
pointers are excluded. Use asm64 blocks for vectors, flags and jumps.

- Direct operations support =, +, -, *, &, |, ^, their compound forms
  (+= etc.), postfix ++ and --, inc, dec, not and neg.
- Right operands must fit the unsigned destination width. Use typed literals
  such as `uint64 18446744073709551615` for large exact values. Negative
  inputs and fractions fail conversion. Direct arithmetic wraps at the
  destination width. Ordinary STL expressions retain their checked rules.
  Compare a 64-bit register with an explicitly unsigned value, e.g.
  `:rax < uint64 100`, to avoid mixed signed/unsigned arithmetic.
- Each referenced register family gets one zero-initialized 8-byte slot
  in the numeric part of the current native frame. The emitter reloads the
  named CPU register for operations and saves the result between statements.
  Values survive calls and loops. Each invocation has its own slots.
  This does not pin the register across STL operations or preserve CPU flags.
  Rootless parallel worker frames do not support this syntax.
- Byte and word writes preserve upper bits. A 32-bit write clears bits 32..63.
  A byte multiply uses a wider scratch product and merges the low byte.
- An asm64 block has independent state. Pass values explicitly, e.g.
  `:rax = asm64(:rax) { :rax rol 1 }`. In blocks, narrow registers support
  moves, addition, subtraction, bitwise operations, cmp, inc, dec, neg, not
  and 16-bit register-to-register multiplication. Register widths must match.

Run tests/NativeMachineSmoke.ps1 as above. It now also checks
tests/NativeDirectRegisters.stl and tests/NativeDirectRegisters.expected.txt.
