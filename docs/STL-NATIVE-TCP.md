# STL Native — TCP/IPv4 (patch 21)

Apply after patch 20. The native Windows x64 compiler imports Winsock 2.2
directly from the system ws2_32.dll; no additional STL networking DLL is
required. The intrinsics are Native-only (including the pure IPv4 helper)
and are not emulated by the interpreter. Sockets initially use blocking
IPv4/TCP and belong to the creating scope. Patch 22 adds
[nonblocking readiness and IPv4 name resolution](STL-NATIVE-TCP-READY.md).
Patch 23 adds [UDP and mixed TCP/UDP readiness](STL-NATIVE-UDP.md).
Patch 24 adds [IPv6 and dual-stack sockets](STL-NATIVE-IPV6.md); the generic
TCP calls (including local/peer port queries) also work with IPv6.

## Functions

| Intrinsic | Result |
| --- | --- |
| ipv4(a b c d) | uint32 IPv4 address in host order (four uint8 octets) |
| tcpOpen() | uint64 socket token, or 0 on OS failure |
| tcpBind(s ip port) | uint1: 1 success, 0 OS failure |
| tcpListen(s backlog) | uint1: 1 success, 0 OS failure |
| tcpConnect(s ip port) | uint1: 1 success, 0 OS failure |
| tcpAccept(s) | uint64 connected socket token, or 0 on OS failure |
| tcpSend(s buffer count) | int32 actual bytes sent, or -1 |
| tcpReceive(s buffer count) | int32 actual bytes read, 0 EOF, or -1 |
| tcpShutdown(s direction) | uint1: 1 success, 0 OS failure |
| tcpSetReceiveTimeout(s ms) | uint1: 1 success, 0 OS failure |
| tcpSetSendTimeout(s ms) | uint1: 1 success, 0 OS failure |
| tcpLocalPort(s) | int32 port (0..65535), or -1 |
| tcpPeerPort(s) | int32 remote port, or -1 |
| tcpLocalAddress(s) | int64 IPv4 address (0..4294967295), or -1 |
| tcpPeerAddress(s) | int64 remote IPv4 address, or -1 |
| tcpClose(s) | uint1: 1 success (consumes token), 0 OS failure (retains token) |
| tcpCount() | uint64 number of live TCP socket tokens |
| tcpCloseAll() | uint64 number of TCP sockets closed; fatal if any close fails |
| tcpError() | int32 cached Winsock error (0 if none) |

Addresses are unsigned host-order words, e.g. ipv4(127 0 0 1) ==
uint32 #7F000001. The backend converts the IPv4 address and uint16 port
to network byte order in a private 16-byte sockaddr_in. Binding port
0 requests an ephemeral port, retrievable with tcpLocalPort. Use loopback
for local-only services. Binding ipv4(0 0 0 0) allows listening on every
local IPv4 interface, subject to OS network/firewall rules. Listen backlog
is a positive uint32 not greater than INT_MAX.

Operation failures from Winsock are ordinary return values, **not** fatal
programming errors. Check each operation, then read tcpError() immediately
if it failed. For example, a failed connect returns 0, a failed read
returns -1. The runtime obtains WSAGetLastError before another imported
function can overwrite it and caches the result. Successful individual
socket operations clear the cache; tcpCount, tcpError, ipv4 and an empty
tcpCloseAll do not change it. From patch 23 udpError shares the same
cache; successful UDP calls also clear it. Endpoint query results are signed to leave
-1 distinguishable from the entire valid unsigned address/port domain.

Invalid tokens, using a token from another API, exceeded registry limit,
wrong argument types/ranges, invalid buffer lifetimes and failed runtime
initialization/cleanup are programming/runtime errors. Argument checking does
not replace validation of application-level messages received from a peer.

## Data transfer and blocking

- The buffer is a uint64 address into a live manual allocation (memAlloc,
  structAlloc, arrayToMem, etc.). An interior address is accepted only if
  the entire positive byte count fits in that allocation. Counts are uint32
  and must not exceed INT_MAX; no zero-length transfer is accepted.
- Send and receive can both transfer fewer bytes than requested. Loop and
  advance the pointer by the actual successful count when a complete
  message is required. TCP is a byte stream: it has no intrinsic message
  boundaries. A zero receive with a nonzero request means end of stream.
- Send/receive timeouts use uint32 milliseconds (0 means no timeout).
  They are set separately. A timed-out operation may leave a connection
  unusable; close it if the application cannot safely resume. These options
  are not timeouts for blocking connect or accept.
- Direction for tcpShutdown is 0 (receive), 1 (send) or 2 (both).
  It does not close the token; call tcpClose afterward.
- Patch 21 has no TLS/encryption, DNS, IPv6, UDP, asynchronous I/O or
  connect/accept timeout. Patch 22 adds DNS and nonblocking mode/readiness
  waits. Do not send confidential data over unencrypted network connections
  or block the GUI event loop on network I/O.
- No worker may access or modify a buffer during socket I/O. The compiler
  cannot establish shared raw-pointer ownership; enforce that in the caller.
  Patch 33 adds [worker-local sockets and buffers](STL-NATIVE-THREAD-NETWORK.md).

## Lifetime and implementation

WSAStartup(0x0202, WSADATA*) runs once when a program uses socket APIs.
The opaque token is neither an operating-system SOCKET nor a pointer.
Since patch 28, the high four bits of a synchronous TCP/UDP token are
1100 with a unique low-60-bit sequence. IOCP socket tokens use 11010
and IOCP operation tokens 11011. HTTPS tokens use 1110 and raw TLS
tokens use 1111.
Synchronization tokens have high two bits 10 and thread tokens have the high bit clear.
The 64 records are shared with UDP from patch 23 and are reused, but
their tokens never are. TCP calls reject UDP tokens and vice versa. Zero and foreign or
stale tokens are rejected before socket operations. Failed open/accept
does not consume a record; failed close retains it.

The Win64 SOCKET is a full machine word, and INVALID_SOCKET is all ones,
not zero. The emitter never converts it to binary64 or returns it directly.
Since patch 27, WSASocketW requests WSA_FLAG_OVERLAPPED to make socket
timeouts effective; ordinary send/recv still block unless explicitly
switched to nonblocking mode. WSASocketW requests a non-inheritable socket using the
Windows 7 SP1-or-later flag. Win64 shadow space and fifth/sixth arguments
are handled directly. On normal program exit, unjoined workers are joined,
remaining synchronization objects and sockets are closed, and WSACleanup
runs once. Fatal errors terminate the process; normal cleanup is not a
guarantee after process termination. Connected socket ownership can be
transferred to IOCP using netAsyncAttach (see STL-NATIVE-ASYNC.md).

## Local example

The following compact example uses a listening socket and a client in
a single process. The client connects to the listening backlog before
accept; no external service is needed. It transfers one byte; real
applications should handle every failure return and loop for larger
transfers.

```stl
ip = ipv4(127 0 0 1)
server = tcpOpen()
if server != uint64 0 {
    if tcpBind(server ip 0) == uint1 1 {
        if tcpListen(server 4) == uint1 1 {
            port = tcpLocalPort(server)
            client = tcpOpen()
            if client != uint64 0 {
                if tcpConnect(client ip port) == uint1 1 {
                    peer = tcpAccept(server)
                    if peer != uint64 0 {
                        p = memAlloc(1)
                        memStore8(p uint8 42)
                        if tcpSend(client p 1) == int32 1 {
                            if tcpReceive(peer p 1) == int32 1 {
                                writeln memLoad8(p)
                            }
                        }
                        memFree(p)
                    }
                }
            }
        }
    }
}
tcpCloseAll()
```

Expected output on success: 42.

## Validation

After your regular Windows developer build run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeTcpSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The suite uses loopback only, an OS-assigned port, byte transfers, endpoint
queries and EOF. It checks recovery and error caching, receive timeout,
registry limits, stale/foreign tokens, tracked allocation guards,
intrinsic arity, worker restrictions and interpreter rejection.

Independent host checks on x86-64 Linux with GCC:

```bash
gcc -std=c11 -O2 -Wall -Wextra -Werror tests/NativeTcpAbiFixture.c tests/NativeTcpAbiFixture.S -o /tmp/stl-tcp-abi
/tmp/stl-tcp-abi
```

The hand-written assembly mirror calls Win64 ABI C shims for real local
TCP sockets. It tests 256 binary bytes, network-order fields, exact
64-bit and zero-valued SOCKET handles, stack arguments 5 and 6, timeouts,
EOF, error capture, failed-close retention, capacity and stale tokens.
This is not execution of the C# emitter or generated Windows PE; Windows
verification is still required.

Microsoft API references:
- https://learn.microsoft.com/en-us/windows/win32/api/winsock/nf-winsock-wsastartup
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-wsasocketw
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-connect
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-listen
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-send
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-recv
- https://learn.microsoft.com/en-us/windows/win32/api/winsock/nf-winsock-setsockopt
- https://learn.microsoft.com/en-us/windows/win32/api/winsock/nf-winsock-shutdown
