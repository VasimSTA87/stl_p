# STL Native — UDP/IPv4 and mixed socket readiness (patch 23)

Apply after patch 22 (which includes the patch 21a reflection test fix).
Native Windows x64 uses the system Winsock 2.2 DLL directly. Patch 33 adds
[worker-local sockets](STL-NATIVE-THREAD-NETWORK.md). The interpreter does not emulate them.
No third-party network library is needed. Patch 24 adds
[IPv6 UDP and TCP](STL-NATIVE-IPV6.md), including mixed-family polling.

## API

| Intrinsic | Result |
| --- | --- |
| udpOpen() | uint64 socket token, or 0 on OS failure |
| udpBind(s ip port) | uint1 success (1) / OS failure (0) |
| udpConnect(s ip port) | uint1; set the default peer, no connection handshake |
| udpSend(s buffer count) | int32 bytes sent to default peer, or -1 |
| udpReceive(s buffer count) | int32 bytes received, or -1 |
| udpSendTo(s buffer count ip port) | int32 bytes sent to specified endpoint, or -1 |
| udpReceiveFrom(s buffer count) | int32 bytes received; records source endpoint, or -1 |
| udpSenderAddress(s) | int64 last successful recvfrom source IPv4 address, or -1 |
| udpSenderPort(s) | int32 last successful recvfrom source port, or -1 |
| udpLocalAddress(s), udpPeerAddress(s) | int64 IPv4 address, or -1 |
| udpLocalPort(s), udpPeerPort(s) | int32 port, or -1 |
| udpSetBlocking(s enabled) | uint1; 1 blocking, 0 nonblocking |
| udpSetReceiveTimeout(s ms), udpSetSendTimeout(s ms) | uint1; uint32 milliseconds, 0 disables timeout |
| udpSetBroadcast(s enabled) | uint1; explicitly enable/disable SO_BROADCAST |
| udpPendingBytes(s) | int64 FIONREAD result, or -1 |
| udpSocketError(s) | int32 SO_ERROR value, or -1 if query fails |
| udpPoll(s mask ms) | int32 readiness mask, 0 timeout, or -1 |
| udpPollMany(records count ms) | int32 number of ready UDP records, or -1 |
| netPollMany(records count ms) | int32 number of ready TCP/UDP records, or -1 |
| udpCount() | uint64 live UDP sockets |
| udpClose(s) | uint1; success consumes token, failure retains token |
| udpCloseAll() | uint64 count of UDP sockets closed; fatal on close failure |
| udpError() | int32 cached last Winsock API error |

Use ipv4(a b c d) from the TCP API to build uint32 host-order addresses,
or tcpResolve4(host) / tcpResolveAll4(host buffer capacity) for IPv4 name
resolution. Ports are uint16; binding port 0 asks the OS for an ephemeral
port. Address and port return types leave -1 available as an error sentinel.
The TCP and UDP APIs convert address and port to network order internally.

## Datagram semantics

- UDP retains message boundaries; it is not a reliable byte stream. No
  delivery, ordering, uniqueness, authentication or confidentiality is
  guaranteed. A successful send means the local OS accepted the datagram,
  not that the remote endpoint received it. udpConnect only associates a
  default peer and allows the use of udpSend / udpReceive.
- Buffer arguments must be uint64 addresses within live tracked manual
  allocations and the entire uint32 count must fit. A datagram send accepts
  0..65507 bytes (maximum IPv4 UDP payload); a receive accepts 1..65507.
  Even a zero-byte send requires a live pointer. An empty received datagram
  returns 0, **not EOF**. Do not retry a short datagram send as if it were TCP.
- On WSAEMSGSIZE (10040) the receive returns -1 and the remainder of the
  oversized datagram is discarded; the buffer may contain partial data.
  Use an adequately sized buffer and treat data from failed calls as invalid.
- udpReceiveFrom updates sender metadata on success, including an empty
  datagram. A later receive attempt invalidates the previous metadata;
  udpReceive never populates it. The metadata queries return -1 when
  unavailable and do not modify the cached error. They do not authenticate
  a sender. The next datagram may come from a different peer.
- In nonblocking mode, WSAEWOULDBLOCK (10035) is recoverable. Wait for
  readiness, then retry. FIONREAD for message-oriented Winsock sockets
  reports total queued bytes, not the length of the next datagram. A value
  of zero cannot distinguish empty datagrams from an empty queue.
- Broadcast is off by default. Use loopback for local-only applications.
  Binding every interface can expose a service to other machines; validate
  received input. IPv6 is available from patch 24; separate HTTPS requests from patch 25.
  Multicast is available from patch 26 (see STL-NATIVE-MULTICAST.md). Raw TLS 1.2 for TCP is available from patch 27; DTLS,
  asynchronous DNS and IOCP are not implemented here.

## Lifetime, errors and mixed readiness

There is one 64-slot registry shared by TCP and UDP, with separate counts,
protocol checks and a common monotonically increasing opaque token
sequence. tcpCloseAll() closes TCP only; udpCloseAll() closes UDP only.
Normal exit closes both after workers are joined. A TCP operation on a UDP
token (or the reverse), invalid/closed tokens, invalid masks, duplicate
poll tokens, or out-of-bounds buffers are fatal programming errors.

tcpError() and udpError() return the same cached Winsock API error; read
it immediately after a failed operation. Successful network operations
clear that cache; count/error/sender queries and empty close-all calls do
not change it. udpSocketError reads the socket-specific pending error
instead, and may clear that pending error. As with TCP, worker threads may
not access a buffer concurrently with socket I/O.

udpPoll and udpPollMany use the existing [readiness API](STL-NATIVE-TCP-READY.md).
netPollMany accepts a mixture of TCP and UDP tokens in 1..64 tracked
16-byte records; the protocol-specific variants reject the other kind:

| Offset | Type | Meaning |
| --- | --- | --- |
| 0 | uint64 | socket token |
| 8 | uint32 | requested mask (1 read, 2 write, 4 exception; combine 1..7) |
| 12 | uint32 | returned readiness mask |

Timeout is uint32 milliseconds: 0 immediate, 4294967295 infinite. On
success or timeout the output fields are overwritten (0 = not ready);
on select failure they are unchanged. Return value counts ready records
rather than individual set memberships. A readable UDP socket may contain
an empty datagram. Use nonblocking I/O with readiness in event loops.

## Loopback example

```stl
ip = ipv4(127 0 0 1)
receiver = udpOpen()
sender = udpOpen()
if receiver != uint64 0 && sender != uint64 0 {
    if udpBind(receiver ip 0) == uint1 1 {
        p = memAlloc(1)
        memStore8(p uint8 42)
        if udpSendTo(sender p 1 ip udpLocalPort(receiver)) == int32 1 {
            if udpPoll(receiver 1 2000) == int32 1 {
                if udpReceiveFrom(receiver p 1) == int32 1 {
                    writeln memLoad8(p)
                }
            }
        }
        memFree(p)
    }
}
udpCloseAll()
```

Expected output on success: 42.

## Validation

After a normal Windows developer build:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeUdpSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The smoke suite only uses local IPv4 addresses, ephemeral ports, finite
waits, and tests empty/truncated packets, sender metadata, shared errors,
mixed polling, timeouts, capacity, protocol restrictions and cleanup.
Independent host-side Win64 ABI mirror on x86-64 Linux:

```bash
gcc -std=c11 -O2 -Wall -Wextra -Werror tests/NativeUdpAbiFixture.c tests/NativeUdpAbiFixture.S -o /tmp/stl-udp-abi
/tmp/stl-udp-abi
```

The handwritten assembly mirror calls ms_abi C shims for real UDP loopback
sockets. It tests address order, 5th/6th arguments, full-width and zero
socket handles, empty/truncated receives, mixed registry indexing,
protocol checks, stale tokens, and selective/failed closes. It is not
execution of the C# emitter or generated Windows PE.

Microsoft API references:
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-sendto
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-recvfrom
- https://learn.microsoft.com/en-us/windows/win32/winsock/summary-of-socket-ioctl-opcodes-2
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-setsockopt
- https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-select

Connected UDP/IPv4 or IPv6 sockets can also be transferred to the
owner-only IOCP runtime (patch 28): see STL-NATIVE-ASYNC.md.
