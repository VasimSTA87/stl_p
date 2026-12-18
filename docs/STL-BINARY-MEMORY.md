# STL Native: binary memory operations (patch 11)

This patch extends the existing Native machine intrinsics. No managed-memory
emulation is added. The interpreter explicitly rejects these operations.

## Signed and unsigned access

Names are case-sensitive. All accesses operate on process-local virtual
addresses carried as exact uint64. For each load/store pair:

| Value type | Little endian | Big endian |
| --- | --- | --- |
| uint8 | memLoad8 / memStore8 | same (one byte) |
| int8 | memLoadI8 / memStoreI8 | same (one byte) |
| uint16 | memLoad16 / memStore16 | memLoad16BE / memStore16BE |
| int16 | memLoadI16 / memStoreI16 | memLoadI16BE / memStoreI16BE |
| uint32 | memLoad32 / memStore32 | memLoad32BE / memStore32BE |
| int32 | memLoadI32 / memStoreI32 | memLoadI32BE / memStoreI32BE |
| uint64 | memLoad64 / memStore64 | memLoad64BE / memStore64BE |
| int64 | memLoadI64 / memStoreI64 | memLoadI64BE / memStoreI64BE |

Loads read exactly the indicated width and return the indicated type. Signed
loads sign-extend the value. Stores perform checked integer conversion before
writing and return the original converted value, not the byte-swapped word.
No intermediate conversion to binary64 is performed for typed integer values.
Explicit floating-point operands are not accepted by these intrinsics.

Example:

```stl
p = memAlloc(8)
memStore32BE(p uint32 #12345678)
writeln memLoad8(p)
writeln memLoad32BE(p)
memStoreI16BE(p int16 -2)
writeln memLoadI16BE(p)
memFree(p)
```

Outputs: 18, 305419896, -2 (one per line).

## Byte operations

- `memReverse(address count)`: reverses count bytes in place and returns the
  original address as uint64. Counts zero and one leave memory unchanged.
- `memCount(address value count)`: counts bytes equal to value (0..255),
  returns uint64.
- `memFindLast(address value count)`: returns the zero-based offset of the
  last occurrence as uint64, or 18446744073709551615 if not found.
- `memFind` keeps its existing first-match behavior; its loop now uses the
  same label-based emitter as the new scans.

Count must be in 0..64 MiB. A null address is rejected even for zero count
(as in earlier memory-search functions). The scan/reverse functions check
for unsigned address-range wraparound. They cannot validate whether a
non-null pointer refers to an actual allocated region. The caller is
responsible for allocation ownership, lifetime and bounds.

## Testing

After the normal STL development build, from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeMachineSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Use actual assembly path and 64-bit Windows PowerShell 5.1. The suite now also
includes patch 08/09 memory regression programs and patch 11 binary-memory
tests, including incorrect arity and runtime error cases.
