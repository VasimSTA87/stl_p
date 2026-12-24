# sizeof(value)

`sizeof(value)` is a built-in in both the interpreter and Native x64.
It returns an exact `uint64` byte count. The count describes STL's
native data representation, not CLR objects, executable size, padding
in a managed heap allocation, stack allocation overhead or retained memory.

| Operand | Result |
| --- | --- |
| Unsized number | 8 (binary64) |
| Sized integer or float | Declared width in bytes, rounded up |
| Scalar uint1 | 1 |
| Rank-one typed array | Element count times packed element width |
| uint1 array | ceil(element count / 8) |
| Multidimensional typed array | Sum of packed leaf rows, with each uint1 row rounded separately |
| Ordinary/legacy or string array | 16 per immediate cell (8-byte payload and 8-byte tag) |
| Text | UTF-8 byte length, without the terminator |
| Named ordinary structure | Sum of field sizes, without ABI alignment |
| Native rawStruct/rawUnion schema name | Raw layout size including ABI padding |
| Direct register name | Its supported x64 register width in bytes; no register read |

The query is shallow for ordinary arrays: child allocations are not
followed and references do not count as the data they refer to. Typed
multidimensional arrays count numeric leaf data, not intermediate
reference cells. Array headers and GC metadata are excluded.
Use `structSize("Name")` when the aligned raw layout of an ordinary
structure is needed, and `memSize(address)` for a tracked raw allocation.

A raw address stored as uint64 has size 8; sizeof does not dereference
it. Null, callable values, unsupported registers and wrong arities are
errors. Raw schema declarations are Native-only. Interpreter register
size queries need no machine-instruction emulation.

```stl
a = uint8 100
writeln sizeof(a)
a = int32 100
writeln sizeof(a)
nums = { uint16 10 20 30 }
writeln len(nums)
writeln sizeof(nums)
writeln sizeof(:rax)
```

Output: 1, 4, 3, 6, 8 (one per line).

Native scalar/register widths are constant results where statically
known; control-flow-dependent numeric types are resolved using their
runtime tags. Except for register names and named structures/schemas,
the operand expression is evaluated exactly once (including side effects).

Regression test on Windows after the normal development build:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/SizeOfSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```
