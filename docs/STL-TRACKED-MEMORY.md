# STL Native — tracked manual memory and checked pointers (patch 16)

Requires patch 15 and the earlier compiler patches. No new STL value type
or interpreter emulation is introduced. Addresses are still exact uint64
machine words.

## Ownership

These rules describe the owner thread. Patch 34 provides a separate
[private heap for threadStart workers](STL-WORKER-MEMORY.md).

All successful allocations made via memAlloc, memRealloc(0 n), memClone,
structAlloc and arrayToMem are registered in a separate manual-heap list.
The actual payload remains an ordinary CRT allocation at its original address,
so existing DLL calls still receive a real pointer. The registry stores a
separate 24-byte node per live allocation and two counters. The manual heap is
not traced or reclaimed by the STL garbage collector.

- memFree(0) is still a no-op. memFree(p) requires the exact live allocation
  base and removes the registry entry. Passing an interior address, an unknown
  pointer or a previously freed (not reused) address is a runtime error.
- memRealloc(p n) requires a live allocation base or zero. On success it updates
  the same registry node and the byte count. The first min(oldSize,newSize)
  bytes are preserved; new bytes after growing are unspecified. With p=0
  it now uses the zeroed allocator. The old address and aliases must not be
  used after reallocation; get new interior addresses.
- Allocation sizes remain 1..64 MiB. Registry nodes are released on memFree.

**Compatibility change:** memFree and memRealloc no longer accept arbitrary
CRT pointers that were not allocated through STL. Free external allocations
with their original DLL's appropriate deallocator. Never pass a tracked STL
allocation to an external free/realloc: doing so bypasses the registry.
Existing raw loads/stores, copies, raw structure accesses and FFI pointers
remain available for manually managed external addresses.

## Intrinsics (Native only)

| Function | Result |
| --- | --- |
| memBase(address) | uint64 base of the live block, or 0 |
| memSize(address) | uint64 total block size, or 0 |
| memRemaining(address) | uint64 bytes from address to block end, or 0 |
| memContains(address count) | uint1 whether the full range is in a live block |
| memCheck(address count) | uint64 input address after validation, or runtime error |
| memSlice(address offset count) | uint64 address+offset within the same block |
| ptrCheckedIndex(address index stride) | uint64 address+index*stride, whole stride must fit |
| memLiveBytes() | uint64 sum of live manual payload bytes |
| memLiveCount() | uint64 number of live manual blocks |
| structCheck(address name) | uint64 address if a complete raw record fits |
| structCheckedAt(address name index) | uint64 indexed record address if the record fits |

Address queries accept interior addresses. One-past-end is not a live byte
of the original block (the same numeric address could belong to another block).
A count of zero is permitted by memContains/memCheck only for a live interior
or base address. memSlice and ptrCheckedIndex require a positive length/stride.
Offsets, indices and counts are checked uint64 integers. The range checks use
subtraction against the available byte count, not an unchecked sum. Checked
index multiplication is unsigned and checked for 64-bit overflow. Both
struct functions use the existing compile-time raw schema metadata.

memLiveBytes counts payload only, not node/CRT allocator overhead, not GC
objects. Lookup cost is proportional to the number of live manual allocations;
allocation and insertion are O(1), excluding CRT costs, and freeing/resizing
perform a lookup. No registry storage or helper code is included in a program
that never uses manual heap operations or queries.

## Example

```stl
p = memAlloc(32)
q = ptrCheckedIndex(p 2 4)
memStore32(memCheck(q 4) uint32 123)
writeln memLoad32(q)
writeln memSize(q)
writeln memRemaining(q)
writeln memLiveCount()
memFree(p)
writeln memLiveCount()
```

Expected: 123, 32, 24, 1, 0. The plain memLoad/memStore operations do not
automatically enforce tracking: for checked access call memCheck immediately
before the operation (use the full width in bytes), or derive an address with
memSlice/ptrCheckedIndex. A validation is a snapshot, not a durable
capability. No generation-based stale-pointer detection exists; if the CRT
reuses an address, the numeric pointer cannot distinguish the two lifetimes.

This is not a security sandbox. Raw writes/assembly/DLLs can bypass all
checks or damage arbitrary memory. The registry is not thread-safe and is
intended for the main STL thread and existing permitted synchronous callbacks;
do not access it from foreign-created threads. Do not rely on the registry
after external code has deallocated tracked memory.

Patch 18 adds naturally aligned atomic word access without consulting this
registry. See [atomic memory and words](STL-ATOMIC-WORDS.md) for the separate
lifetime and concurrency rules. Patch 19's [dedicated native workers](STL-NATIVE-THREADS.md)
can share owner-allocated raw words via that atomic interface, but cannot
call allocation or registry functions. The owner must keep the blocks live
until the last worker joins. Neither patch makes the registry thread-safe.

## Regression

After an ordinary development build, from the repository root run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeTrackedMemorySmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Use 64-bit Windows PowerShell 5.1 and the actual assembly path. Tests include
past successful native programs, live stats, interior and unknown addresses,
checked sizes and offsets, realloc and free invalid bases/double free, and
checked raw record indexing. The separate Linux x64 script tests an isolated
registry machine-code model with real libc allocations; it is not a full
C# or Windows PE test.
