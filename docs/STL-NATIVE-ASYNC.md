# Native asynchronous network I/O (patch 28)

> Patch 31 adds asynchronous client TLS, batch completions and explicit
> TLS 1.3 entry points. See [STL-NATIVE-ASYNC-TLS.md](STL-NATIVE-ASYNC-TLS.md)
> for the current contract. Earlier sections describe the original API.


A Windows x64, owner-thread API for TCP and UDP sockets
(IPv4/IPv6). The operating system performs overlapped I/O and reports
results through one private I/O completion port (IOCP). No STL worker
thread, callback, external runtime DLL or compiler at normal build time.

## API

| Function | Result |
|---|---|
| netAsyncAttach(tcpOrUdp) | uint64 socket token, 0 failure; consumes old token |
| netAsyncSend(socket buffer count) | uint64 send operation token, 0 submission failure |
| netAsyncRecv(socket capacity) | uint64 receive operation token, 0 submission failure |
| netAsyncWait(milliseconds) | uint64 completed operation token, 0 no packet/error |
| netAsyncStatus(op) | uint8: 0 pending, 1 success, 2 failed, 3 canceled |
| netAsyncBytes(op) | uint32 bytes on successful completion, otherwise 0 |
| netAsyncOpError(op) | uint32 completion error, 0 while pending/on success |
| netAsyncCopy(op buffer capacity) | int64 received bytes copied, -1 not successful receive/too small |
| netAsyncCancel(op) | uint1 request accepted (not proof of cancellation) |
| netAsyncRelease(op) | uint1 release of a dequeued operation |
| netAsyncClose(socket) | uint1 close if no retained operations |
| netAsyncCount() | uint64 live IOCP sockets |
| netAsyncOpCount() | uint64 all retained operations |
| netAsyncPending() | uint64 operations whose completion has not been dequeued |
| netAsyncError() | uint32 cached immediate API error |
| netAsyncErrorDomain() | uint8 cached error domain |
| netAsyncCloseAll() | uint64 closed sockets; drains completions, frees buffers and port |
| netAsyncSocket(op) | uint64 owning socket token for send/receive, 0 for setup or DNS |
| netAsyncKind(op) | uint8: 1 send, 2 receive, 3 connect, 4 accept, 5 DNS |

## Ownership and limits

- Establish a connected socket through tcpConnect/tcpAccept or udpConnect
  (including their IPv6 versions) before attaching. The token is consumed
  even if attachment subsequently fails: the runtime closes its socket.
  A successful attachment creates a distinct IOCP socket token. Do not
  use the original token, mix it with TLS, or try synchronous operations
  on the new token. For new connections see patches 29 and 30 below.
- 32 live IOCP sockets and 64 retained operations, maximum one send and
  one receive per socket until each completed operation is released.
  Each operation has a private buffer of at most 1 MiB. TCP/UDP's separate
  64-socket synchronous registry remains available.
- netAsyncSend checks the entire supplied range of a live manually tracked
  allocation, copies it synchronously, then submits WSASend. The original
  buffer may be modified or freed once netAsyncSend returns. Do not
  concurrently mutate/free during the copy. A zero-byte send allows
  buffer 0 (useful for empty UDP datagrams).
- netAsyncRecv takes capacity 1..1048576 and receives into its own buffer.
  netAsyncCopy checks the entire supplied destination capacity and copies
  only the successfully received byte count; it does not consume the
  operation. No automatic string encoding or terminating byte. A zero
  capacity may use buffer 0 when the successful read contains zero bytes.
  After release even a completed operation token is stale.
- A successful TCP send/receive can be partial. Submit the remainder if
  needed; TCP is a byte stream. Zero received bytes on a TCP connection
  means graceful peer EOF. Zero UDP bytes means an empty datagram.
  Connected UDP uses its configured peer; oversized/truncated datagrams
  are reported as failed completions, not as successful partial reads.
- Both immediate success and WSA_IO_PENDING submit a valid operation.
  Always wait for its completion packet before accessing results or
  releasing the operation. Non-pending initiation errors return 0 and
  retain no operation.

## Completion loop and cancellation

Use netAsyncWait(0) for a nonblocking poll. Timeout is an unsigned 32-bit
millisecond count; 4294967295 is an infinite wait. If no operations are
pending the function returns 0 immediately, even for infinite timeout.
When there is an outstanding operation and no packet arrives before the
timeout, error domain 2 / code 258 is cached. Completion order is not
assumed. A failed completion still returns its token; inspect
netAsyncStatus and netAsyncOpError.

CancelIoEx requests cancellation of exactly one operation, but cancellation
may lose the race against successful or failed I/O. The runtime marks that
socket faulted as soon as cancel is requested on a pending send or receive.
A failed transfer completion also faults its socket, except for the
addressed UDP truncation cases in patch 30. In both cases the
socket refuses new submissions; drain/cancel existing operations, release
them, and close the socket. Neither cancel nor a close request proves that
the OS has stopped accessing the OVERLAPPED structure.

netAsyncRelease refuses pending operations. netAsyncClose refuses sockets
with any retained operation, including a successful operation awaiting
release. netAsyncCloseAll closes all sockets first, then drains all
outstanding completion packets, frees storage only once the OS is done,
and closes the port. A missing packet after a 30-second wait during
cleanup is a fatal runtime error, never an excuse to free an in-flight
operation. Port recreation preserves sequence counters. Normal program
exit performs the same cleanup before WSACleanup; fatal process exit
relies on the OS to reclaim resources.

## Errors and exact tokens

netAsyncError()/netAsyncErrorDomain() report a cached *immediate* error
until the next submission/wait/copy/cancel/close/release/attach. Other
queries preserve the error. Completed-operation errors are stored separately
on the operation; a failed completion itself is not a queue failure.

| Domain | Meaning |
|---|---|
| 0 | none |
| 1 | Winsock WSAGetLastError (submission, connection, socket close) |
| 2 | Win32 GetLastError (IOCP, allocation, cancel, timeout) |
| 3 | STL internal recoverable error |

Domain 3: 1 registry/sequence limit; 2 invalid transport kind; 3 wrong
operation state/faulted socket; 4 existing operation of same direction;
5 pending/retained operation blocks release/close; 6 copy capacity too
small. Status 3 indicates ERROR_OPERATION_ABORTED (995). A bad/foreign
token, wrong argument width, out-of-range tracked buffer, invalid
completion packet, or resource cleanup failure terminates the program.

Tokens are exact, opaque uint64 words, not raw SOCKETs, pointers, or
HANDLEs. Existing synchronous TCP/UDP tokens now start with 1100
(top four bits), async socket tokens with 11010, operation tokens 11011
(top five bits each). HTTPS 1110, TLS 1111, synchronization 10, threads
high bit clear. Values are unique within a process and must not be
persisted. The old synchronous token space is narrowed to 60 bits.

## Example: submit, wait, copy

```stl
ip = ipv4(127 0 0 1)
l = tcpOpen()
tcpBind(l ip 0)
tcpListen(l 1)
c = tcpOpen()
tcpConnect(c ip tcpLocalPort(l))
p = tcpAccept(l)

s = netAsyncAttach(p)
r = netAsyncRecv(s 1)
buf = memAlloc(1)
memStore8(buf uint8 42)
tcpSend(c buf 1)
memFree(buf)

done = netAsyncWait(5000)
if done == r {
    if netAsyncStatus(r) == uint8 1 {
        out = memAlloc(1)
        netAsyncCopy(r out 1)
        writeln memLoad8(out)
        memFree(out)
    }
    netAsyncRelease(r)
}
netAsyncCloseAll()
tcpClose(c)
tcpClose(l)
```

Expected output: 42 (assuming local setup succeeded).
For fully asynchronous bidirectional examples see tests/NativeAsyncTcp.stl,
NativeAsyncUdp.stl, NativeAsyncIpv6.stl and NativeAsyncCancel.stl.

## Implementation and validation

The small C runtime (native/runtime/net_async.c) is linked into a
position-independent x86-64 code blob, with a checked-in generated C#
byte array and explicit import table. No new runtime dependency for
normal Windows builds. The generator is for maintainers on Linux x86-64;
it checks for no unresolved symbols, relocations or writable global
variables. Like the patch-27 TLS helper it does not have Windows SEH
unwind metadata. Normal ABI has been tested; cross-boundary exception
recovery/unwind debugging is not supported.

```sh
python3 native/runtime/generate_async_blob.py
python3 tests/verify_async_blob.py
python3 tests/verify_async_transfer.py
```

The fixture runs the actual generated machine bytes with deterministic
Win64 API providers. It checks layouts, full-width handles, calls with
5/7 arguments, immediate and delayed completion, ordering, partial sends,
timeouts, faults, cancellation races, empty datagrams, retained storage,
registry limits, stale tokens, cleanup ordering and a stuck provider.
This does not prove the behavior of real Windows drivers.

After your normal Windows build:

```powershell
powershell -ExecutionPolicy Bypass -File tests/NativeAsyncSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The suite uses loopback only and includes real IPv4/IPv6 TCP, connected UDP,
cancellation and cleanup tests. It is included in RunNativeValidation.
Windows integration has not yet been executed in the development
environment. Direct access from user worker threads remains future work.

API references:
- https://learn.microsoft.com/en-us/windows/win32/fileio/createiocompletionport
- https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-getqueuedcompletionstatus
- https://learn.microsoft.com/en-us/windows/win32/fileio/cancelioex-func
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-wsarecv
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-wsasend
- https://learn.microsoft.com/en-us/windows/win32/api/winsock/nf-winsock-closesocket


## Patch 29 — IPv4 DNS and TCP setup

All submissions return uint64 operation tokens or zero on immediate
failure. The existing queue delivers completions in any order. Check
netAsyncStatus(op) and netAsyncOpError(op) after netAsyncWait returns
that operation. Always release each dequeued operation exactly once.
See tests/NativeAsyncSetup.stl for a local client and server exchanging
one byte without requiring internet access.

| Call | Meaning |
|---|---|
| netAsyncResolve4(host) | Submit a name or numeric address for resolution |
| netAsyncAddress4(op) | int64 first IPv4 in host order on success, otherwise -1 |
| netAsyncListen4(ip port backlog) | Synchronously create an IOCP listener, uint64 token or 0 |
| netAsyncPort(listener) | int64 bound port, or -1 on OS error |
| netAsyncAccept(listener) | Submit one AcceptEx without waiting for application data |
| netAsyncConnect4(ip port) | Submit ConnectEx on a new socket bound to a wildcard local address |
| netAsyncTake(op) | Transfer a successful connect/accept result once, uint64 socket token or 0 |

Port zero requests an ephemeral listener port. Backlog is 1..INT_MAX.
A listener can have one retained accept. Release it before posting another.
Canceling an accept leaves the listener available after the completion
has been collected and released. Connect/accept update the Winsock
connection context before reporting success. Each submission reserves a
socket slot. Releasing without taking closes the child, including after
errors. A taken socket survives release and must be closed separately.
Count and close-all include listeners and reserved sockets. Existing
netAsyncAttach still works with established IPv4 and IPv6 connections.

The resolver copies up to 255 UTF-16 code units into private storage.
Each retained lookup occupies one of eight DNS slots and one of the
64 operation slots. It runs GetAddrInfoW on a private Windows thread,
posts to the shared port, and is joined before release. A DNS cancellation
discards the eventual result (status 3, code 995). It cannot interrupt
the system resolver. Shutdown can therefore wait for DNS and retains
the existing fatal cleanup timeout of 30 seconds per missing packet.
A failed completion post is detected by checking a separate worker flag
during waits. No user STL code runs on the DNS thread.

Domain 3 adds error 7 for empty/oversized names and 8 for malformed
provider extension replies. Code 3 also covers a second take or taking
before success. Wrong token classes and invalid backlog are fatal.
The generated code has no Windows SEH unwind tables. The mock
test executes the worker synchronously and cannot prove OS scheduling
or real provider behavior.

### Windows API references

- https://learn.microsoft.com/en-us/windows/win32/api/mswsock/nc-mswsock-lpfn_connectex
- https://learn.microsoft.com/en-us/windows/win32/api/mswsock/nf-mswsock-acceptex
- https://learn.microsoft.com/en-us/windows/win32/api/ws2tcpip/nf-ws2tcpip-getaddrinfow


## Patch 30 — IPv6 setup and addressed UDP

| Call | Result |
|---|---|
| netAsyncResolve6(host) | uint64 DNS operation, 0 on submission failure |
| netAsyncAddress6(op output) | uint1, writes the first IPv6 result with port zero |
| netAsyncListen6(endpoint backlog) | uint64 TCP listener, 0 on failure |
| netAsyncConnect6(endpoint) | uint64 TCP connect operation, 0 on failure |
| netAsyncUdp4(ip port) | uint64 bound IPv4 UDP socket, 0 on failure |
| netAsyncUdp6(endpoint) | uint64 bound IPv6 UDP socket, 0 on failure |
| netAsyncSendTo4(socket data count ip port) | uint64 send operation, 0 on failure |
| netAsyncSendTo6(socket data count endpoint) | uint64 send operation, 0 on failure |
| netAsyncRecvFrom(socket capacity) | uint64 receive operation, 0 on failure |
| netAsyncSender4(op) | int64 host-order IPv4 or -1 |
| netAsyncSenderPort(op) | int64 sender port for either family or -1 |
| netAsyncSender6(op output) | uint1, writes the IPv6 sender endpoint on success |

Use the tracked 24-byte record from STL-NATIVE-IPV6.md for all IPv6
inputs and outputs. The first 16 bytes hold the address, the next two
hold the host-order port, bytes 18 and 19 must be zero, and the last
four hold the host-order scope ID. A successful DNS query preserves
scope. Set the destination port with memStore16(memSlice(ep 16 2) port)
before connecting. DNS v4 and v6 share eight slots. Use netAsyncAccept,
netAsyncTake and netAsyncRelease for either listener family as in patch 29.
Binding to port zero lets the system choose a port. Use netAsyncPort on
listeners and on sockets returned by netAsyncUdp4 or netAsyncUdp6.

The new UDP bind calls create unconnected sockets. Post a positive-size
receive with netAsyncRecvFrom. Send using the matching family and a
destination per packet. A mismatch returns zero with domain 3 and code 9.
For connected sockets transferred with netAsyncAttach, keep using the
original netAsyncSend and netAsyncRecv. Each socket allows one retained
send and one retained receive. Operations keep the original kind values
1 and 2. Both the payload and destination are copied before send returns.
An empty datagram can be sent with buffer and length zero.

Process completion tokens in any order. Check netAsyncStatus(op) == 1
before netAsyncCopy and the sender queries. The sender belongs to that
receive operation until netAsyncRelease, including when the packet is
empty. An unavailable or wrong-family sender returns -1 or 0, leaving
the output buffer untouched. A truncated receive with completion error
234 or 10040 discards that packet. Release the failed operation and post
another receive. Other transfer failures retain the existing fault policy.

The Windows loopback cases NativeAsyncSetup6, NativeAsyncDatagrams and
NativeAsyncDatagrams6 run in NativeAsyncSmoke.ps1. The Linux mock checks
the emitted runtime bytes, the nine Win64 arguments for each addressed
UDP operation, private storage, limits, scope and byte order. The Windows
suite still needs execution on a host with IPv6 loopback enabled.

- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-wsasendto
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-wsarecvfrom
