# STL Native: typed array serialization and raw record addressing (patch 13)

Requires patches 08–12 (10 v2). The new functions are Native x64 intrinsics,
not interpreter emulation. They do not expose the GC object's address or
header. All unmanaged addresses remain exact uint64.

## Array/buffer transfers

| Function | Result |
| --- | --- |
| arrayByteSize(array) | uint64 payload size, in bytes |
| arrayToMem(array) | uint64 address of an independently allocated copy |
| arrayWriteMem(array address capacity) | uint64 count of bytes copied into existing buffer |
| memToArray(address capacity count typedZero) | Managed, rank-one packed integer array |
| ptrIndex(base index stride) | uint64 checked address base + index * stride |

The four transfer functions accept rank-one arrays of uint1, int8, uint8,
int16, uint16, int32, uint32, int64 or uint64. For a multidimensional array,
a rank-one row may be transferred independently. Legacy, string,
floating-point and higher-rank arrays are rejected.

The binary format is the packed numerical payload, not an STL object
header. Multi-byte integers use little endian with two's-complement signed
values. uint1 uses bit 0 first within each byte; unused high bits of the
last byte are cleared when importing. The format has no type, count,
dimension or version metadata: store those in a separate header if needed.
No conversion through binary64 takes place for integer payloads.

The typedZero parameter is a compile-time explicit zero literal, such as
uint16 0 or int64 0; it selects the result element type, not a fill value.
The count is the element count (not byte count). Capacity is the available
raw-buffer byte count. The payload must fit the stated capacity; the
functions reject null buffers, wrapped address ranges, more than
10 million elements or a payload exceeding 64 MiB. memToArray requires a
positive count, and arrayToMem requires a nonempty payload.

arrayToMem allocates memory that must be released exactly once by memFree.
arrayWriteMem does not allocate and does not modify bytes beyond the payload.
memToArray creates a managed array copy, which must not be passed to memFree.
The source raw buffer must stay valid for the duration of the operation;
the original array and its raw or managed copy are independent. The caller
must supply the actual usable capacity and valid live addresses.

## Serialization example

```stl
a = newArray(uint16 100 200 300)
n = arrayByteSize(a)
p = arrayToMem(a)

f = binOpen("array.bin" "wb")
binWrite(f p n)
binClose(f)

f = binOpen("array.bin" "rb")
writeln binRead(f p n)
binClose(f)

b = memToArray(p n 3 uint16 0)
writeln b[1]
memFree(p)
```

Expected output: 6, then 200.

## Raw record layouts

ptrIndex checks multiplication and addition for unsigned 64-bit overflow.
It does not check memory allocation or dereference the result. It can be
used for manually specified array-of-record layouts. For example, two
records, each 8 bytes, consisting of two uint32 fields at offsets 0 and 4:

```stl
p = memAlloc(16)
record = ptrIndex(p 1 8)
memStore32(record 123)
memStore32(ptrIndex(record 1 4) 456)
writeln memLoad32(ptrIndex(p 3 4))
memFree(p)
```

Output: 456. STL does not infer C ABI structure layouts, alignment or field
offsets in this patch; use explicit offsets and existing ptrAlignDown/Up.

## Windows regression tests

After the ordinary STL development build, from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeArrayMemorySmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Use 64-bit Windows PowerShell 5.1 and the actual assembly path.
Regression programs cover all integer tags, exact uint64 and int64 limits,
copy independence, serialization bytes, uint1 padding, rank-one rows,
structure addressing and invalid sizes/types/addresses.
