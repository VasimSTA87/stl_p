# STL Native — synchronization and performance clocks (patch 20)

Apply after patch 19. These are native Windows x64 intrinsics, not
interpreter emulations, and require no added STL DLL.

## API

| Intrinsic | Result and meaning |
| --- | --- |
| eventCreate(manualReset initialState) | uint64 token; two uint1 arguments |
| eventSet(token) | uint1 1; signal event |
| eventReset(token) | uint1 1; clear event |
| semaphoreCreate(initial maximum) | uint64 token; uint32 initial and maximum |
| semaphoreRelease(token amount) | uint32 previous count; positive uint32 amount |
| mutexCreate() | uint64 token; initially unowned |
| mutexRelease(token) | uint1 1; release one acquisition by its owner |
| syncWait(token milliseconds) | uint8 status (see below); uint32 milliseconds |
| syncPoll(token) | uint8 status; same as syncWait(token 0) |
| syncClose(token) | uint1 1; close one object |
| syncCount() | uint64 number of live synchronization objects |
| syncCloseAll() | uint64 number of synchronization objects closed |
| clockTicks() | uint64 monotonic performance counter ticks |
| clockFrequency() | uint64 counter ticks per second |

For the event flags, 0/false and 1/true select the two states.
A manual-reset event remains signaled until explicitly reset. An
auto-reset event releases one waiter per signaled state and automatically
resets. Repeated sets of an already signaled event do not accumulate.

A semaphore holds a count. Each successful wait takes one unit;
release adds units. Require 1 <= maximum <= 2147483647, 0 <= initial <=
maximum and 1 <= amount <= 2147483647. Release past maximum is an error,
not silent saturation.

A mutex has thread ownership and is recursive: a successful wait by the
current owner increases the acquisition count, and each acquisition
needs a matching release. Release by another thread is an error.

## Waiting

| Status | Meaning |
| --- | --- |
| 0 | Timeout: object not acquired |
| 1 | Signaled or successfully acquired |
| 2 | Abandoned mutex acquired by this caller |

A timeout of 4294967295 (uint32 max) means infinite wait. A status of 2
means a previous mutex owner terminated without releasing it. Protected
data may be inconsistent: recover or reject that data, then release the
mutex. Do not treat 2 as an ordinary timeout. Other OS wait failures,
invalid arguments, wrong object kinds and unknown/closed tokens are
process-fatal runtime errors. In particular, **syncPoll is not a peek**:
it takes a semaphore unit, consumes an auto-reset event or acquires a
mutex just like a successful zero-timeout wait.

## Lifetime and concurrency

There can be at most 64 live synchronization objects per generated
process, separate from the limit of 64 unjoined workers. They use an
unnamed, noninheritable Win32 handle internally. The exposed token has
its high bit set. Since patch 21, synchronization tokens have prefix 10
and a unique low-62-bit sequence; socket tokens have prefix 11, and
thread tokens have the high bit clear. These are not raw pointers or
operating-system handles.
A slot may be reused but its token never is.

Only the owner (main thread) can create, close and count objects.
Creation and closure are permitted only when all dedicated workers
have been joined, even if an unjoined worker has already finished.
Create every needed object before starting the workers, and close
it after joining all workers. The registry is immutable while workers
are unjoined, so lookup can run concurrently without allocation or GC.
Both owner and dedicated workers may wait, poll, set/reset events,
release semaphores, release their own mutexes and read the performance
clock. parallelPair/parallelMap do not gain these intrinsics.

Release mutexes before close. Normal main-program exit automatically
joins all unjoined workers before closing any remaining synchronization
objects. Closing an object is not a cancellation or wakeup operation.
An indefinitely blocked worker can prevent shutdown, so signal gates
and release locks before joining. There is no deadlock detection.
GC and the manual allocator remain owner-only.

## Example

```stl
function update(ev m p n) {
    if syncWait(ev uint32 4294967295) != uint8 1 {
        return uint64 0
    }
    i = uint64 0
    while i < n {
        if syncWait(m uint32 4294967295) != uint8 1 {
            return uint64 0
        }
        old = atomicLoad64(p)
        atomicStore64(p old + uint64 1)
        mutexRelease(m)
        i = i + uint64 1
    }
    return i
}

ev = eventCreate(1 0)
m = mutexCreate()
p = memAlloc(8)
a = threadStart("update" ev m p 1000)
b = threadStart("update" ev m p 1000)
eventSet(ev)
writeln threadJoin(a)
writeln threadJoin(b)
writeln atomicLoad64(p)
syncCloseAll()
memFree(p)
```

Expected output: 1000, 1000, 2000, with all shared data protected by
the mutex. This deliberately simple example uses atomic memory access
even within the critical section because the dedicated-worker
whitelist does not permit raw non-atomic memory operations.

Clock readings preserve the full exact unsigned 64-bit word from
QueryPerformanceCounter and QueryPerformanceFrequency. Ticks are not
milliseconds, UTC or CPU cycles. Subtract the starting tick from the
ending tick before converting to a floating-point type. Elapsed seconds
are the tick difference divided by the frequency. These clocks may be
used independently of the synchronization or thread registry.

## Validation

After a regular Windows development build:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeSyncSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The smoke tests cover event modes, wait statuses, semaphores, recursive
and abandoned mutexes, token namespaces, capacity, worker restrictions,
argument checks, native-only enforcement and performance clocks.
Independent host-side verification (Linux x86-64, GCC and pthreads):

```bash
gcc -std=c11 -O2 -Wall -Wextra -Werror -pthread tests/NativeSyncAbiFixture.c tests/NativeSyncAbiFixture.S -o /tmp/stl-sync-abi
/tmp/stl-sync-abi
```

The hand-written assembly mirror checks Win64 arguments/results via
host shims, including 8000 increments protected by a recursive mutex,
64 live slots and token reuse, abandoned mutex status and exact clock
values. It does not run the C# emitter or a Windows PE; full verification
on Windows is still required.

Microsoft API references:
- https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createeventw
- https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createsemaphorew
- https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createmutexw
- https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-waitforsingleobject
- https://learn.microsoft.com/en-us/windows/win32/api/profileapi/nf-profileapi-queryperformancecounter
- https://learn.microsoft.com/en-us/windows/win32/api/profileapi/nf-profileapi-queryperformancefrequency
