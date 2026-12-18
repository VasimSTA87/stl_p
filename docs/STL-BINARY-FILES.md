# STL Native — realloc, clone and binary files (patch 12)

Requires patches 08, 09, 10 v2 and 11. These are Native x64 intrinsics, not
interpreter emulation. All addresses and handles are exact uint64 values.

## Unmanaged allocation

| Function | Result | Contract |
| --- | --- | --- |
| memRealloc(address newSize) | uint64 address | CRT realloc; address may be 0; size 1..64 MiB |
| memClone(address size) | uint64 address | Independent allocation with an exact byte-for-byte copy; size 1..64 MiB |

Reallocation preserves the first min(oldSize,newSize) bytes. The extra bytes
on growth are unspecified until initialized. The original address and all
aliases must be considered invalid after successful reallocation, even if
the numeric address did not change. Assign the return value back to your
pointer. Allocation failure terminates the program with a runtime error;
zero size is rejected (use memFree explicitly). A clone must be freed
independently of the original. As of patch 16, only pass exact live STL manual allocation bases (or zero)
to memRealloc/memFree, not arbitrary foreign CRT pointers or STL-managed
strings or arrays. See STL-TRACKED-MEMORY.md.

## Binary files

| Function | Result |
| --- | --- |
| binOpen(path mode) | uint64 FILE* handle |
| binClose(file) | uint1 (1 on success) |
| binRead(file buffer count) | uint64 bytes actually read |
| binWrite(file buffer count) | uint64 bytes written |
| binSeek(file offset origin) | uint64 new position |
| binTell(file) | uint64 current position |
| binSize(path) | uint64 file size |
| binFlush(file) | uint1 (1 on success) |

The path is a string; Unicode paths use the existing wide CRT open routine.
The mode must be one of the literal strings:

- "rb": read existing file.
- "wb": create or truncate, write only.
- "ab": append, create if absent.
- "r+b": read/write existing file.
- "w+b": read/write, create or truncate.
- "a+b": read/append, create if absent.

binRead and binWrite preserve every byte, including NUL and invalid UTF-8.
Count is limited to 0..64 MiB per operation; use repeated operations for
larger files. A short read is valid at EOF (zero means no bytes read);
only actual read bytes are initialized by the operation. binWrite
requires a complete write, otherwise execution terminates. Close the
handle with binClose exactly once, and use binFlush only for output
streams. Follow CRT update-stream rules: seek or flush as required when
switching reading/writing directions.

binSeek accepts an int64 offset, with origin 0 (start), 1 (current),
or 2 (end). binTell / binSize use the 64-bit CRT position API.
binSize opens a separate read-only handle and closes it; flush or close
pending writes before querying file size. A seek beyond EOF does not
itself extend the file.

Null handles/buffers, excessive count, wrapped address ranges, invalid
origins, failed opens, I/O errors and short writes are detected. These raw
operations cannot verify whether a non-null handle or address is live or
whether the buffer is large enough. Do not pass arbitrary pointers,
closed handles, or pointers from a different CRT allocator.

## Example

```stl
p = memAlloc(4)
memStore32BE(p uint32 #12345678)
f = binOpen("data.bin" "wb")
writeln binWrite(f p 4)
binClose(f)
p = memRealloc(p 8)
f = binOpen("data.bin" "rb")
writeln binRead(f p 8)
writeln memLoad32BE(p)
binClose(f)
memFree(p)
```

Outputs: 4, 4, 305419896.

## Native regression tests

From the repository root after the ordinary STL development build:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeBinaryFilesSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Use 64-bit Windows PowerShell 5.1 and the actual assembly path. The suite
checks raw file bytes independently, short reads, EOF, seek above 2 GiB,
Unicode paths, memory resizing, error paths and a foreign import call.
No single-file deployment build is required.
