# STL Native — TCP readiness and IPv4 resolution (patch 22)

Apply after 21 and 21a. These Native Windows x64 intrinsics extend the TCP
API of patch 21. Existing TCP sockets start in blocking mode. Patch 33 adds
[worker-local polling](STL-NATIVE-THREAD-NETWORK.md). DNS still requires the owner thread.

## New functions

| Intrinsic | Result |
| --- | --- |
| tcpSetBlocking(socket enabled) | uint1: 1 success, 0 OS failure. enabled is uint1 (1 blocking, 0 nonblocking) |
| tcpPendingBytes(socket) | int64 queued readable bytes (0..4294967295), or -1 |
| tcpSocketError(socket) | int32 socket-specific SO_ERROR (0 no pending error), or -1 if query fails |
| tcpSetNoDelay(socket enabled) | uint1 success/failure; uint1 flag for TCP_NODELAY |
| tcpSetKeepAlive(socket enabled) | uint1 success/failure; uint1 flag for SO_KEEPALIVE |
| tcpPoll(socket mask milliseconds) | int32 readiness mask, 0 timeout, or -1 OS error |
| tcpPollMany(buffer count milliseconds) | int32 number of records with nonzero readiness, 0 timeout, or -1 OS error |
| tcpResolve4(host) | int64 first IPv4 address in host order, or -1 |
| tcpResolveAll4(host buffer capacity) | int32 count of IPv4 addresses copied to buffer, or -1 |

The original tcpError() reports the cached error from a failed socket API
call. It differs from tcpSocketError(), which reads the socket-specific
pending error using getsockopt(SO_ERROR) and can clear that pending
error. A successful SO_ERROR query clears the cached API error even when
its returned socket error is nonzero. Inspect that returned code itself.

TCP_NODELAY disables Nagle's algorithm for latency-sensitive small sends;
SO_KEEPALIVE enables the system's configured idle keepalive behavior.
Neither guarantees delivery or a particular latency. FIONREAD indicates
queued bytes, but 0 may mean no queued data **or** EOF: use tcpPoll and
tcpReceive to distinguish them.

## Readiness masks

| Bit | Value | Meaning |
| --- | --- | --- |
| 0 | 1 | Readable (data, EOF/reset, or pending accept) |
| 1 | 2 | Writable (send or successful nonblocking connect) |
| 2 | 4 | Exceptional state (including failed nonblocking connect) |

Combine bits 1..7. Timeout is a uint32 in milliseconds. 0 checks immediately;
4294967295 waits indefinitely; other values are converted to Win64 timeval
seconds and microseconds. The backend uses Winsock select, not a busy loop.
Readiness is not a guarantee that a large send will never block; use
nonblocking mode for event-loop I/O.

Nonblocking tcpConnect may return 0 with tcpError() == 10035
(WSAEWOULDBLOCK) while the connection is in progress. Do not repeatedly
call connect on that socket. Poll mask 6 (write and exception), then check
tcpSocketError. Connect succeeded if writable and the socket error is 0.
A poll timeout does not cancel the connection: close the socket if abandoning
the attempt. A later connection attempt should use a fresh socket.

A nonblocking tcpReceive/tcpSend/accept may fail with WSAEWOULDBLOCK;
wait for readiness and retry as appropriate. The previous blocking calls
and partial-transfer/error contracts remain unchanged. Set the mode
explicitly on newly accepted connections instead of relying on inheritance.

## Several sockets in one call

tcpPollMany uses a caller-owned tracked allocation containing 1..64
consecutive **16-byte records**:

| Byte offset | Type | Field |
| --- | --- | --- |
| 0 | uint64 | Socket token (input) |
| 8 | uint32 | Requested readiness mask (input, 1..7) |
| 12 | uint32 | Returned readiness mask (output) |

Every token must be live and unique within the call. Duplicate tokens
are rejected, including duplicates with different requested masks.
The compiler checks that the entire record block fits a live allocation
before reading or writing any record. Input fields are preserved; all
output fields are overwritten on success, including zeroes on timeout.
On a Winsock select failure no output field is changed, and tcpError()
returns the cached OS error. A bad token, duplicate token, invalid mask,
count outside 1..64, or invalid memory range is a fatal programming error.

The return value counts distinct ready records, not the sum of the set
membership counts. For example, one socket readable and writable has
returned mask 3 and contributes one to the result count. The three full
Win64 fd_set objects are scoped to a single internal stack frame. Empty
sets are passed as NULL. No system socket handles are exposed to STL.

Example creation of two records (using already connected sockets a and b):

```stl
records = memAlloc(32)
memStore64(records a)
memStore32(memSlice(records 8 4) uint32 1)
memStore64(memSlice(records 16 8) b)
memStore32(memSlice(records 24 4) uint32 3)
n = tcpPollMany(records 2 1000)
if n >= int32 0 {
    writeln n
    writeln memLoad32(memSlice(records 12 4))
    writeln memLoad32(memSlice(records 28 4))
}
memFree(records)
```

The event loop can then perform nonblocking accept/receive/send according
to each returned mask. It must not submit the same socket twice. Output
records, DNS output buffers, and normal I/O buffers must not be accessed or
freed concurrently by workers. No thread may reenter the network runtime
during a blocking Winsock call (e.g. through an asynchronous callback).

## IPv4 host lookup

tcpResolve4 accepts an STL string and uses GetAddrInfoW with IPv4, TCP,
stream hints; Unicode conversion follows the existing Native UTF-8 to
UTF-16 path. Numeric IPv4 addresses work without DNS; a hostname can use
the operating system's configured name resolution (which can perform
network queries and may block).

tcpResolveAll4 writes up to capacity (1..64) consecutive uint32 host-order
IPv4 addresses into a checked manual allocation. The count can be smaller
than capacity. Addresses are in operating-system order and are not
deduplicated. Only the first returned count entries are initialized;
trailing entries remain unchanged. The returned count equals capacity
if the results filled that range, without indicating whether more were
available. On failure no addresses are written. The runtime copies valid
IPv4 results and frees the complete resolver list exactly once. Resolver
errors come directly from GetAddrInfoW, not WSAGetLastError; no usable IPv4
entries yields WSANO_DATA (11004).

```stl
address = tcpResolve4("127.0.0.1")
writeln address
p = memAlloc(16)
n = tcpResolveAll4("localhost" p 4)
if n > int32 0 {
    writeln n
    writeln memLoad32(p)
} else {
    writeln tcpError()
}
memFree(p)
```

The first line prints 2130706433. The other values depend on local name
resolution configuration.

## Validation

After building your normal Windows development assembly:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeTcpReadySmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The smoke suite uses local loopback sockets and a numeric host lookup (no
external DNS required), nonblocking connect, readable/writable masks,
pending bytes, no-delay/keepalive, EOF, immediate/finite/infinite wait,
negative arguments, stale/duplicate tokens, buffer and capacity checks.

Independent host-side Win64 ABI mirror checks on x86-64 Linux:

```bash
gcc -std=c11 -O2 -Wall -Wextra -Werror tests/NativeTcpReadyAbiFixture.c tests/NativeTcpReadyAbiFixture.S -o /tmp/stl-tcp-ready-abi
/tmp/stl-tcp-ready-abi
```

The assembly mirror calls ms_abi C shims around real local TCP sockets,
socket options, select and numeric resolution. It exercises 64 simultaneous
records, mask combinations, distinct readiness counts, Win64 fd_set/timeval
layout, fifth-argument pointers, failed-select output preservation,
ADDRINFOW traversal, truncation, 32-bit address extremes, direct resolver
errors, and freeing the entire list. Some list/error cases use synthetic
resolver responses. It does not run the C# emitter or Windows executable.

Patch 23 adds [UDP and mixed TCP/UDP readiness](STL-NATIVE-UDP.md).
The same record layout is used by udpPollMany and netPollMany; tcpPollMany
remains TCP-only.

Patch 24 adds [IPv6 and dual-stack sockets](STL-NATIVE-IPV6.md); readiness
records may include IPv4 and IPv6 tokens.

Patch 25 provides HTTPS through WinHTTP (see STL-NATIVE-HTTPS.md).
Patch 27 adds raw TLS 1.2 clients (STL-NATIVE-TLS.md). Still pending:
TLS server, TLS 1.3 raw streams, asynchronous DNS, cross-thread socket access,
IOCP and full Windows integrated verification.

Microsoft API references:
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-select
- https://learn.microsoft.com/en-us/windows/win32/api/winsock/ns-winsock-fd_set
- https://learn.microsoft.com/en-us/windows/win32/api/winsock/nf-winsock-__wsafdisset
- https://learn.microsoft.com/en-us/windows/win32/winsock/summary-of-socket-ioctl-opcodes-2
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-getsockopt
- https://learn.microsoft.com/en-us/windows/win32/api/ws2tcpip/nf-ws2tcpip-getaddrinfow
- https://learn.microsoft.com/en-us/windows/win32/api/ws2tcpip/nf-ws2tcpip-freeaddrinfow
- https://learn.microsoft.com/en-us/windows/win32/api/ws2def/ns-ws2def-addrinfow
