# STL Native — atomic memory and word operations (patch 18)

Requires patch 17 and earlier prerequisites. All functions below are real
Native x64 intrinsics, not interpreter simulations. They are reserved names
and generate inline machine code; no additional DLL is needed.

## Atomic memory

Use the suffix 8, 16, 32 or 64 to select an unsigned word width in bits.
For example, atomicFetchAdd32 operates on exactly four bytes and returns
uint32. The address argument is an exact uint64; numeric operands must
convert exactly to the unsigned width (no negative or out-of-range values).

| Function (replace N with 8, 16, 32 or 64) | Result |
| --- | --- |
| atomicLoadN(address) | Current word |
| atomicStoreN(address value) | Written value |
| atomicExchangeN(address value) | Previous word |
| atomicCompareExchangeN(address expected replacement) | Observed previous word; replacement is written only if previous == expected |
| atomicFetchAddN(address value) | Previous word; memory += value |
| atomicFetchSubN(address value) | Previous word; memory -= value |
| atomicFetchAndN(address mask) | Previous word; memory AND mask |
| atomicFetchOrN(address mask) | Previous word; memory OR mask |
| atomicFetchXorN(address mask) | Previous word; memory XOR mask |

Atomic addition/subtraction deliberately wraps modulo 2^N, as in hardware.
This is independent of STL's checked ordinary typed arithmetic. The bitwise
RMW operations use a compare/exchange retry loop so they return the actual
previous word even under contention. Compare/exchange itself attempts exactly
one RMW operation; compare the observed result with expected to detect success.

Atomic operations provide sequentially consistent ordering for ordinary,
coherent, cacheable x64 memory when all competing accesses use the same
size and atomics. Loads use an aligned scalar load with full fences; stores
use a memory XCHG; other RMW operations use locked instructions. Do not use
these operations on MMIO/device memory, overlapping atomic words of different
sizes, read-only locations for writes/RMW or concurrently freed memory.

All addresses must be nonzero and naturally aligned (1, 2, 4, 8 bytes
respectively). The caller owns access and lifetime validation. These
intrinsics do not traverse the manual-heap registry (which is still NOT
thread-safe). They work with valid externally owned process memory as
well as STL-owned memory. For STL-owned memory, the main thread can use
memCheck(address N/8) before use. Do not free or reallocate a shared
allocation until all users have finished. Plain memLoad/memStore and
structBitsWrite are not substitutes for atomic shared access.

```stl
p = memAlloc(8)
atomicStore64(p uint64 10)
writeln atomicFetchAdd64(p uint64 5)
writeln atomicLoad64(p)
old = atomicCompareExchange64(p uint64 15 uint64 99)
writeln old
writeln atomicLoad64(p)
memFree(p)
```

Expected output: 10, 15, 15, 99. To change a word only if a CAS succeeds,
compare the returned previous word to the expected word; do not interpret
it as a boolean.

`atomicFence()` emits MFENCE. `cpuPause()` emits PAUSE (a spin-loop hint,
not a delay or OS sleep). Both return uint64 zero.

Patch 18 provides the memory-operation foundation. Patch 19 introduces
[dedicated native workers](STL-NATIVE-THREADS.md) that can use these
operations; existing parallelPair/parallelMap workers intentionally
remain restricted to local numeric computation. The GC and manual
allocation registry are still not concurrent.

## Unsigned bit words

The suffix fixes the logical width here too. Input must fit uintN.
The result is uintN except the three counts, which return uint8 (0..64).

| Function | Meaning |
| --- | --- |
| bitPopCountN(x) | Number of set bits |
| bitClzN(x) | Leading zero count in N bits; zero returns N |
| bitCtzN(x) | Trailing zero count; zero returns N |
| bitRotlN(x count) | Rotate left by count modulo N |
| bitRotrN(x count) | Rotate right by count modulo N |
| bitByteSwapN(x) | Reverse the byte order; identity for 8 bits |

The rotate count must convert exactly to uint64; it can exceed N.
No optional POPCNT, BMI or LZCNT feature is assumed. Zero scans are handled
before BSR/BSF to avoid their undefined zero-input result. Existing band,
bor, bxor, bnot, bshl and bshr retain their prior, distinct semantics.

```stl
writeln bitPopCount8(uint8 #F0)
writeln bitClz16(uint16 1)
writeln bitCtz32(uint32 0)
writeln bitRotl8(uint8 #80 1)
writeln bitByteSwap16(uint16 #1234)
```

Expected output: 4, 15, 32, 1, 13330.

## Tests

After your ordinary Windows development build, in 64-bit Windows PowerShell 5.1:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeAtomicWordsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The expanded validation runner also includes previous typed-bitwise, array
memory, binary files, raw/composite layouts and tracked memory suites.
Provide `-AggregateFixture <path-to-x64-dll>` to include the patch 17 ABI
suite and `-Bootstrap` for the experimental self-hosting smoke test.
Omission of these options explicitly skips those suites, not proof of passing.
See STL-AGGREGATE-ABI.md for building the optional C fixture. The existing
Managed and DesktopGui switches retain their behavior.

On Linux x86-64:

```bash
python3 tests/verify_atomic_words.py
```

The isolated verifier checks the operation opcode sequences with fixed
boundaries and random inputs, checks adjacent storage, and races real
native atomic adds and compare/exchange-based XORs from four host threads.
It does not run the actual STL compiler, the interpreter or generated
Windows executables. The Windows smoke suite must still be run.
