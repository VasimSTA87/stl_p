# STL Native — dedicated threads (patch 19)

Apply after patch 18. This is a separate Native x64 interface; the original
parallelPair/parallelMap interfaces keep their numeric worker subset.
The interpreter rejects the new intrinsics instead of emulating threads.

## API

| Intrinsic | Result |
| --- | --- |
| threadStart("function" a b c d) | uint64 opaque token; 0–4 arguments after the literal worker name |
| threadWait(token milliseconds) | uint1: 1 if finished, 0 if timed out |
| threadReady(token) | uint1: nonblocking threadWait(token 0) |
| threadJoin(token) | uint64 result, waits indefinitely and consumes the token |
| threadJoinAll() | uint64 number of remaining tokens joined; results discarded |
| threadCount() | uint64 number of unjoined threads, including finished threads |
| threadId() | uint32 Windows thread ID of the caller |
| threadSleep(milliseconds) | uint64 zero; delay in 0..60000 ms (zero yields) |

The token is **not** an address, OS thread ID or Windows handle. Each
successful start gets a unique, monotonically increasing nonzero token.
Since patch 20, thread tokens have their high bit clear. Patch 21
separates synchronization tokens (prefix 10) and TCP tokens (prefix 11).
Only the main thread can start, wait for, join or count these workers.
A token is invalid after join/joinAll, even if the underlying slot has
been reused. Unknown tokens, repeated joins, failed creation or failed
OS waits/closes are runtime errors. threadWait takes a uint32 duration;
UINT32_MAX (4294967295) waits indefinitely. It never consumes the token.

The maximum is 64 outstanding (unjoined) tokens per generated process.
This is a deliberate first-stage bound, not a Windows thread limit.
Each worker is a separate native Windows thread, rather than queued work
in the existing parallelPair/parallelMap pool. A finished thread still
occupies its slot until joined. Normal main-program exit implicitly joins
all remaining workers; errors remain process-fatal. No detach, forced
termination, cancellation, priority or affinity API is provided.
Use an atomic shared flag and join for cooperative stopping. A worker
waiting forever can prevent both join and normal shutdown.

## Worker subset and exact results

A worker must be a user function with 0–4 parameters, matching the number
of arguments at its call site. Arguments must be integers representable
as uint64; the worker specialization receives uint64 for each parameter.
Every path must return a uint64 (e.g. return uint64 1, or return a uint64
parameter). Return values are stored as full 64-bit words, not binary64
numbers or DWORD OS exit statuses. The compiler also validates normal
local-variable, branch and numeric rules.

Workers may use:

- Local numeric assignments, arithmetic, comparisons, integer conversions,
  branches, loops, break, continue and return.
- The fixed-width atomic and bit operations of patch 18.
- atomicFence(), cpuPause(), nativeRdtsc(), threadId(), threadSleep().
- Since patch 20: syncWait/syncPoll, eventSet/eventReset, semaphoreRelease,
  mutexRelease, clockTicks/clockFrequency. Object creation/closure/counting
  remain owner-only; see [synchronization](STL-NATIVE-SYNC.md).

They may not call other user functions (including recursive calls), raw
non-atomic memory intrinsics, register/machine blocks, arbitrary DLLs,
console/file/GUI I/O, constructors, structure helpers, array/string
operations, GC, the manual allocator or thread lifecycle operations.

This conservative whitelist keeps worker frames off the global GC root
registry. It does not make GC or the manual allocation registry thread-safe.
Pointers passed to workers must refer to valid caller-owned shared data.
Share only naturally aligned ordinary cacheable words of a consistent
width and access them atomically; create/free/reallocate on the owner, and
never release an allocation before its final worker has joined. The
compiler cannot prove raw pointer lifetime or guard against malicious
raw pointers. Do not pass pointers into managed objects.

## Example

```stl
function addMany(p n amount) {
    i = uint64 0
    while i < n {
        atomicFetchAdd64(p amount)
        i = i + uint64 1
    }
    return n
}

p = memAlloc(8)
a = threadStart("addMany" p uint64 1000 uint64 2)
b = threadStart("addMany" p uint64 1000 uint64 3)

writeln threadJoin(a)
writeln threadJoin(b)
writeln atomicLoad64(p)
memFree(p)
```

Expected: 1000, 1000, 5000. Only the owner prints and frees memory.

## Backend

The registry lives in static PE data, with 64 stable 64-byte slots plus a
small header. Worker arguments, exact result, token and OS handle have
separate fields. Workers only read their arguments and write their own
result. The owner alone updates the token, handle and count. The stack
frame from which threadStart was called can return immediately.

Native start uses kernel32 CreateThread with the standard six-argument
Win64 ABI. The callback converts the incoming context pointer to the
existing private STL argument convention and writes the XMM0 result
bits into its static record. Completion and reclamation use
WaitForSingleObject and CloseHandle; the owner reads the result only
after the thread is terminated. Normal exit joins all active records in
slot order. Since patch 20, synchronization handles are closed only after
that join-all step.

These new worker paths do not introduce a CRT dependency: the restricted
worker has no normal CRT calls and fatal guards print directly to Win32
stdout (best effort) via GetStdHandle/WriteFile and call ExitProcess(2).
This changes only the new worker's error path, not the rest of the
existing native compiler's CRT usage. Thread imports are added only if a
thread intrinsic is used; the registry is reserved only for lifecycle or synchronization APIs.

Microsoft API references:
- https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createthread
- https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-waitforsingleobject
- https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-writefile

## Tests

After your normal Windows development build, run in 64-bit PowerShell 5.1:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeThreadsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

Windows tests include gated concurrent atomic addition, real thread IDs,
zero/four arguments, exact uint64 results, wait/poll, owner GC during
worker execution, lifecycle limits, stale token rejection, implicit
shutdown wait, invalid values and static worker restrictions.

Independent machine-ABI checks on Linux x86-64 with GCC and pthreads:

```bash
gcc -std=c11 -O2 -Wall -Wextra -Werror -pthread tests/NativeThreadAbiFixture.c tests/NativeThreadAbiFixture.S -o /tmp/stl-thread-abi
/tmp/stl-thread-abi
```

The fixture uses a hand-written assembly mirror of the Win64 ABI argument
setup, entry thunk and registry access, with host-side pthread shims for
the Win32 APIs (including wait/close). It checks 514 actual worker
lifecycles and 20000 atomic additions, slot reuse, owner validation,
timeout, token identity, and the worker error-call ABI. It is not a full
STL compiler or Windows PE run. Full Windows verification remains required.
