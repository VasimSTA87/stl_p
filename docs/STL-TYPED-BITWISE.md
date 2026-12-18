# STL: typed bitwise operations and pointer alignment (patch 10, revision 2)

This patch extends the six pre-existing functions; it does not add aliases such
as bitAnd, bitOr or bitNot.

| Function | Operator |
| --- | --- |
| band(a b) | a & b |
| bor(a b) | a \| b |
| bxor(a b) | a ^ b |
| bnot(a) | ~a |
| bshl(a n) | a << n |
| bshr(a n) | a >> n |

Both the interpreter and Windows x64 native compiler support the integer types
uint1, int8, uint8, int16, uint16, int32, uint32, int64 and uint64.

- When neither operand has a declared numeric type, the historical int32
  behavior remains, including modulo-32 shift counts.
- For typed AND/OR/XOR, use the existing Native integer promotion rules:
  same signedness selects the larger width; mixed signedness selects
  a sufficiently wide signed type. An untyped operand counts as int64.
  Mixing uint64 and signed operands is rejected; use an explicitly unsigned mask.
- NOT preserves the operand type. Shifts preserve the left type (int64 if only
  the count is typed). The count is independent of the left type and must
  be integral, nonnegative and strictly less than the left operand width.
- Signed right shift fills with the sign bit; unsigned right shift fills
  with zero. Left shift truncates to the declared width, unlike checked
  integer arithmetic. No typed bitwise result is passed through binary64.
- Explicit floating-point types are rejected; a legacy double mixed with a
  typed integer must be an exactly representable integral value in range.
- Runtime-tagged numeric expressions use the same rules in Native contexts
  that support runtime numeric values. Existing restrictions on directly
  returning/passing such values still apply.

Example:

```stl
flags = uint64 9223372036854775808
writeln bor(flags uint64 1)
writeln bshr(flags 63)
writeln bnot(uint8 0)
writeln int8 -128 >> 7
```

Output:

```text
9223372036854775809
1
255
-1
```

## Alignment

`ptrAlignDown(address alignment)` and `ptrAlignUp(address alignment)`
are pure integer operations that return uint64. Both arguments must be
nonnegative integral values within uint64; alignment must be a nonzero
power of two. Align-up fails on overflow rather than wrapping.
These functions do not allocate, dereference, or validate a memory address.

```stl
writeln ptrAlignDown(4099 4096)
writeln ptrAlignUp(4099 4096)
```

Output: 4096, 8192 on separate lines.

## Windows regression tests

Run from the repository root after the normal development build:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/TypedBitwiseSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Change AssemblyPath to the actual path of the compiled assembly, if different.
Use 64-bit Windows PowerShell 5.1. The test executes the interpreter and
compiles individual temporary native programs, not a single-file STL release.
