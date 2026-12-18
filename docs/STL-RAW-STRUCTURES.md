# STL Native — raw scalar structure layouts (patch 14)

Requires patches 08–13 (10 v2). No new declaration syntax is required.
The existing top-level struct syntax remains an ordinary STL structure.
When every declared field has an explicit numeric type prefix, the Native
compiler also derives immutable layout metadata from the declaration.

```stl
struct Record {
    code = uint8 0
    value = uint64 0
    active = uint1 0
}
```

The declared ordinary values remain accessible as Record.code, Record.value,
etc. They are not pointers into a raw allocation. A later change to an
ordinary field's value or type does not modify its original raw layout.
An empty structure or one containing an untyped, string, array or other
non-explicitly-numeric field is not eligible. Such ordinary structures
continue to work as before.

## Layout rules

- Field order is declaration order.
- Each scalar field is naturally aligned to its byte width (1, 2, 4 or 8).
- The structure alignment is the maximum field alignment.
- The total size is rounded up to the structure alignment.
- uint1 is a separate byte (0 or 1), unlike bit-packed uint1 arrays.
- Integers use little endian and two's complement; floats use STL's existing
  packed representation (E4M3 for float8, binary16/32/64 for the others).
- A raw read validates uint1 bytes and rejects invalid/nonfinite or
  out-of-range floating-point representations under existing STL rules.

For Record above, the offsets are 0, 8, 16; alignment 8; size 24.
This is a natural scalar layout compatible with common x64 scalar C layouts,
not a complete foreign ABI implementation: nested structures, inline arrays,
unions, bitfields, custom packing, calling-convention classification and
automatic FFI marshalling are not implemented by this patch.

## Intrinsics

All schema and field names must be quoted compile-time literals.
All operations are Native-only, including the four metadata queries.

| Function | Return |
| --- | --- |
| structSize(name) | uint64 total record bytes, including padding |
| structAlign(name) | uint64 record alignment |
| structOffset(name field) | uint64 byte offset |
| structFieldSize(name field) | uint64 field byte width |
| structAlloc(name count) | uint64 address of zero-initialized records |
| structAt(base name index) | uint64 address of record at index |
| structAddr(base name field) | uint64 field address |
| structRead(base name field) | Value with the declared scalar type |
| structWrite(base name field value) | Written value, in the declared type |

Layout queries can be used in functions and even before the ordinary
structure declaration executes because layouts are collected at compile
time. The structure declaration itself must be top-level as before.

structAlloc requires a positive record count and a total allocation at most
64 MiB. It zeroes the records and padding; it does not copy ordinary
structure initializer values. Use structWrite to initialize fields.
The returned allocation must be freed once with memFree. Interior record
and field addresses must not be freed separately.

structAt checks multiplication, addition and record-end overflow.
structAddr, structRead and structWrite check null and field-range overflow.
They do not prove allocation ownership, actual bounds or alignment; the
programmer must supply live, properly aligned buffers of sufficient size.
Writes perform checked conversion using STL's existing scalar type rules.

## Example

```stl
p = structAlloc("Record" 2)
r = structAt(p "Record" 1)
structWrite(r "Record" "value" uint64 18446744073709551615)
writeln structRead(r "Record" "value")
writeln structSize("Record")
memFree(p)
```

Outputs: 18446744073709551615, then 24.

## Regression tests

After the ordinary development build, run from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeRawStructuresSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Use actual assembly path and 64-bit Windows PowerShell 5.1. The suite checks
all 17 scalar types, natural padding, immutable layout, ordinary structure
compatibility, function specialization, independent records, raw float bits
and invalid address/type/size cases.
