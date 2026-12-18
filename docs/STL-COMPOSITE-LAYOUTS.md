# STL Native — composite raw layouts (patch 15)

Requires patch 14 (and its prerequisites). The original scalar layout support
from a top-level ordinary `struct` is unchanged. This adds compile-time-only raw
schemas; unlike an ordinary STL structure they create no variables, values or
managed objects.

## Declaration

```stl
rawStruct("Header" 0 "code" "uint8" 1 "length" "uint32" 1)
rawUnion("Value" 0 "word" "uint32" 1 "bytes" "uint8" 4)
rawStruct("Packet" 1 "header" "Header" 1 "payload" "uint8" 16 "values" "Value" 2)
```

First argument: unique schema name (ASCII identifier); second: packing.
Remaining arguments form field-name, type-name, count triples. Names and types
are string literals. Packing and counts must be untyped integer literals.
Counts are positive; 1 denotes a single value. Types may be any of STL's 17
explicit scalar numeric types or another raw layout, including an eligible
ordinary top-level struct. Forward references are allowed. Duplicate, unknown,
cyclic and excessively deep (over 64 levels) schemas are rejected. Layouts and
fields must fit 64 MiB; the allocation limit is unchanged.

Declarations must be standalone at the top level. Imported STL modules can
also declare raw layouts; they share the same schema namespace as the main
file, so names must be globally unique. Imports and extern declarations remain
before executable statements and raw declarations as in the existing compiler.

## Layout

- Packing 0 or 8 uses natural alignment; 1, 2 and 4 cap each member's alignment.
- Packing caps the alignment of a nested record, but **does not repack its
  internal layout**. Its complete size is the array stride.
- Struct fields occupy consecutive non-overlapping ranges with necessary
  padding; union members all start at offset zero and share the same storage.
- Size includes tail padding to the maximum effective member alignment.
- Arrays store elements inline, including arrays of nested schemas.
- uint1 still uses one byte in every raw layout.
- Union accesses reinterpret the same bytes; there is no active-member tag.
  Existing scalar checks still reject invalid uint1 and float bit patterns.

## Field access

All existing functions from patch 14 accept literal dotted paths such as
`"header.length"` and literal zero-based indices, e.g. `"values[1].bytes[2]"`.
The index is checked at compile time. Traversing an array of nested records
requires selecting one element first. Metadata queries return the selected
field's total byte size (one element if indexed).

New intrinsics:

| Function | Result |
| --- | --- |
| structFieldCount(name field) | uint64 number of elements |
| structFieldStride(name field) | uint64 bytes per element |
| structElemAddr(base name field index) | uint64 element address |
| structElemRead(base name field index) | scalar element value |
| structElemWrite(base name field index value) | converted scalar element value |

Element functions accept runtime integer indices and check bounds (including
negative indices through the existing uint64 conversion). Use ordinary
structRead/structWrite for single scalar fields; aggregate values cannot be
read or assigned wholesale. For a dynamic array of records get the element
address, then use that record's schema.

```stl
p = structAlloc("Packet" 1)
structWrite(p "Packet" "header.length" uint32 16)
i = uint32 3
structElemWrite(p "Packet" "payload" i uint8 255)
writeln structElemRead(p "Packet" "payload" i)
v = structElemAddr(p "Packet" "values" 1)
structWrite(v "Value" "word" uint32 #11223344)
writeln structRead(v "Value" "bytes[0]")
memFree(p)
```

Expected output: 255 then 68. All indices are zero-based. Raw memory is
zero-filled and manually owned. Null, arithmetic overflow and field/element
range overflow are checked, but not actual allocation ownership, lifetime or
buffer length. Free only the original allocation once.

## DLLs by pointer

The new extern signature spelling `ptr` is an alias for the existing exact
`uint64` ABI representation on Win64. It accepts and returns full-width
addresses without routing them through the legacy double-based number path.
The DLL receives the raw pointer, not a copy or a managed array.

```stl
extern("getTime" "kernel32.dll" "GetSystemTime" "void" "ptr")
rawStruct("SystemTime" 0 "parts" "uint16" 8)
p = structAlloc("SystemTime" 1)
getTime(p)
writeln structElemRead(p "SystemTime" "parts" 0)
memFree(p)
```

The caller must choose a correct schema, lifetime, ABI signature and buffer
length. `ptr` is not a distinct STL pointer value type and has no automatic
ownership tracking. Existing restricted DLL signatures are unchanged.
Patch 17 adds C-compatible by-value aggregates and explicit unsigned bit
slices; see [aggregate ABI and bit slices](STL-AGGREGATE-ABI.md). Automatic
C bitfield packing, custom alignment larger than 8, flexible arrays and
automatic marshalling remain unsupported.

## Regression

Run the ordinary development build, then from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeCompositeLayoutsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Use the real assembly path and 64-bit Windows PowerShell 5.1. The suite runs the
patch 14 scalar success cases, composite runtime cases, imported layouts,
a pointer-based DLL call and rejection cases. It is supplied for Windows
verification; this patch was not compiled or executed under Windows here.
