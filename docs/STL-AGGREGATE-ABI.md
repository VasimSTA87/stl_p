# STL Native — aggregate ABI and bit slices (patch 17)

Apply after patch 16. This extends the raw layouts introduced in patches
14–16; it does not change ordinary managed structures or scalar externs.

## Win64 DLL declarations

Use the literal type descriptor `"struct:Schema"` in an extern declaration
to pass or return a C-compatible raw record (struct or union) by value.

```stl
extern("transform" "example.dll" "transform" "struct:Pair" "struct:Pair")
rawStruct("Pair" 0 "x" "uint64" 1 "y" "uint64" 1)
p = structAlloc("Pair" 1)
structWrite(p "Pair" "x" uint64 10)
structWrite(p "Pair" "y" uint64 20)
r = transform(p)
writeln structRead(r "Pair" "x")
memFree(r)
memFree(p)
```

Here `example.dll` and its export are illustrative. For a real DLL, the
schema must match the native declaration, including packing,
alignment, nested members and total size. The compiler cannot inspect
the C declaration or verify that the DLL obeys its declared ABI.

- The actual STL argument is an exact uint64 address; the complete
  record must fit inside a live tracked STL allocation.
- 1-, 2-, 4- and 8-byte records use the integer argument slots and RAX
  return register. Other sizes use an independent aligned copy for each
  argument and, for a returned record, a hidden first result pointer.
- Each by-value argument is snapshotted at evaluation time, before the
  next argument evaluates; the private copy is released after the call.
  This is a bytewise copy, not a recursive copy of pointer targets.
- The returned STL value is a new manually owned, tracked uint64
  address. Call memFree when finished. A standalone discarded aggregate
  return is released automatically. Never free a DLL-owned pointer as
  though it were an STL allocation.
- The hidden result pointer counts toward the existing limit of 12 ABI
  argument slots. Floating-point arguments use their shifted positions.
- For a C function taking a pointer rather than a record by value,
  continue to use `"ptr"` instead.

Only Native Win64, C-compatible POD layouts and the ordinary fixed
x64 calling convention are supported. Nontrivial C++ objects, vectorcall,
variable-argument functions, managed buffer/callback adapters mixed
with aggregates, custom alignment above the supported layout limit,
and interpreter execution of aggregate externs are not supported.

ABI reference:
https://learn.microsoft.com/en-us/cpp/build/x64-calling-convention

## Explicit bit slices

```stl
rawStruct("Flags" 0 "word" "uint32" 1)
p = structAlloc("Flags" 1)
structBitsWrite(p "Flags" "word" 4 3 uint64 5)
writeln structBitsRead(p "Flags" "word" 4 3)
writeln structRead(p "Flags" "word")
memFree(p)
```

Prints 5 and 80. The offset (zero is the least significant bit) and width
are compile-time untyped integer literals. Storage must be a scalar
uint8, uint16, uint32 or uint64, including a constant-indexed array field.
Read and write return uint64. A value that does not fit the chosen bit
width is rejected at runtime instead of being truncated. Other bits in the
storage unit are preserved. Access validates the whole record against
tracked memory. These are non-atomic unsigned bit slices; neither signed
bitfield semantics nor automatic MSVC C bitfield packing is provided.

## Regression tests

From an x64 MSVC Developer Command Prompt, after a standard development
build of STL:

```powershell
cl /nologo /O2 /LD /TC tests\NativeAggregateFixture.c /link /OUT:stlaggregatefixture.dll
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeAggregateABISmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe -FixtureDll .\stlaggregatefixture.dll
```

The smoke suite requires Windows PowerShell 5.1 x64 and covers existing
composite layouts and tracked memory, small and indirect aggregate values,
mixed integer/floating-point calls, 12-slot calls, byte snapshots, lifetime
and signature rejections, and bit-slice reads and writes.

A separate portable check for Linux x86-64 with GCC is available:

```bash
python3 tests/verify_aggregate_abi.py
```

It tests isolated machine-code ABI and mask/shift sequences against a GCC
ms_abi fixture; it does not compile STL or validate the complete generated
PE. Full Windows integration tests still need to be run.
