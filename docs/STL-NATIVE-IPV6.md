# STL Native — IPv6 and dual-stack networking (patch 24)

Apply after patch 23. This extends Native Windows x64 networking using
Winsock 2.2 directly, with no additional STL networking DLL or runtime
installation. All existing IPv4 calls keep their signatures. Patch 33 adds
[worker-local TCP and UDP](STL-NATIVE-THREAD-NETWORK.md). Text conversion and DNS require the owner.

## Functions

| Intrinsic | Result / purpose |
| --- | --- |
| ipv6Endpoint(text port scope output) | uint1: parse an IPv6 literal and write one endpoint record; 0 on invalid text/API failure |
| ipv6Text(endpoint) | String: IPv6 address only; empty string on OS failure |
| netResolve6(host output capacity) | int32: number of IPv6 endpoints written, or -1 |
| tcpOpen6(), udpOpen6() | uint64 socket token, or 0 on failure |
| tcpBind6(s endpoint), udpBind6(s endpoint) | uint1 bind success / failure |
| tcpConnect6(s endpoint), udpConnect6(s endpoint) | uint1 connect/default-peer success / failure |
| tcpLocalEndpoint6(s output), tcpPeerEndpoint6(s output) | uint1: write TCP local/peer endpoint |
| udpLocalEndpoint6(s output), udpPeerEndpoint6(s output) | uint1: write UDP local/peer endpoint |
| udpSendTo6(s buffer count endpoint) | int32 sent bytes, or -1 |
| udpReceiveFrom6(s buffer count) | int32 received bytes, or -1; saves sender endpoint |
| udpSenderEndpoint6(s output) | uint1: copy saved IPv6 sender endpoint, or 0 if unavailable |
| netFamily(s) | uint8: 4 or 6, for TCP or UDP |
| netSetV6Only(s enabled) | uint1: set IPV6_V6ONLY on an IPv6 TCP or UDP socket |

## Endpoint representation

All IPv6 endpoints reside in caller-owned **24-byte tracked allocations**.
The records are not operating system sockaddr structures. The layout is:

| Offset | Size | Contents |
| --- | --- | --- |
| 0 | 16 | IPv6 address bytes in network order |
| 16 | 2 | uint16 port, host order |
| 18 | 2 | Reserved, must be zero on bind/connect/sendto |
| 20 | 4 | uint32 scope ID, host order |

The native backend constructs/reads the 28-byte Win64 sockaddr_in6,
sets flowinfo to zero, swaps the port and preserves the scope ID.
You may use memLoad16(memSlice(ep 16 2)) to read the port or
memStore16(memSlice(ep 16 2) uint16 443) to set the port after DNS lookup.

ipv6Endpoint accepts normal IPv6 literal spelling (including ::1 and
compressed/mapped addresses). Do not include brackets, a port or a %zone
suffix in the text. Supply scope separately: 0 for global/loopback
addresses, or the appropriate interface scope ID for scoped addresses.
Port 0 requests an ephemeral port when binding. ipv6Text does not append
the scope ID or port. For a complete textual endpoint format the scope
and port separately, with brackets around the IPv6 address.

netResolve6 uses GetAddrInfoW with AF_INET6, SOCK_STREAM, IPPROTO_TCP,
requesting up to 64 records. Capacity must be 1..64 and the entire
capacity * 24 bytes must fit in the tracked allocation. There is no
service name; returned ports are zero, and scope IDs are preserved.
Use each returned 24-byte record independently, including for UDP.
The resolver is synchronous; it is not a guarantee of reachability or
a timeout-bounded DNS call. It may return fewer than capacity records,
including duplicates. It frees the original result list exactly once
on a successful OS query and caches direct resolver errors. The IPv4
resolver tcpResolve4/tcpResolveAll4 is unchanged.

## Existing operations and family rules

- tcpOpen/udpOpen create IPv4; tcpOpen6/udpOpen6 create IPv6. All use the
  common limit of 64 live sockets and retain protocol-specific counts.
- tcpListen, tcpAccept, tcpSend, tcpReceive, tcpShutdown, socket options,
  local/peer **port** queries, polling, closing and counts work with either
  family. Accepted sockets inherit the listener's address family.
- udpSend, udpReceive, timeouts, nonblocking mode, pending-byte queries,
  SO_ERROR, udpSenderPort and closing work with either family.
  tcpPollMany and udpPollMany accept both families of the corresponding
  protocol; netPollMany accepts all four combinations.
- IPv4-specific address operations (tcpBind/tcpConnect,
  udpBind/udpConnect/udpSendTo/udpReceiveFrom, the scalar address getters,
  udpSenderAddress, udpSetBroadcast) require IPv4 socket tokens. Their
  IPv6 counterparts require IPv6 tokens. Mismatched family or protocol
  is a fatal programmer error rather than an OS networking error.
- On Windows Vista and later IPv6 sockets are IPv6-only by default.
  Call netSetV6Only(s 0) before bind if a dual-stack socket is desired.
  Accepted IPv4 clients on such a socket retain family 6, with
  IPv4-mapped IPv6 peer addresses (::ffff:...). The family exposed by
  netFamily is the socket's family, not a determination of client origin.
  Binding :: can expose both IPv6 and IPv4 interfaces when dual-stack
  is enabled; bind ::1 for IPv6-only local tests.
- The existing conservative UDP payload limit 65507 and zero-length
  datagram behavior apply to IPv6 too. No IPv6 jumbogram support.
  On WSAEMSGSIZE the receive fails, remaining packet bytes are discarded,
  and sender metadata becomes unavailable.

## Error and lifetime contracts

The shared tcpError()/udpError() cache stores the last Winsock API
error. ipv6Endpoint returns 0 and caches WSAEINVAL (10022) for invalid
literal syntax; an OS API error is captured with WSAGetLastError.
Successful parse, format, DNS, endpoint queries and socket operations
clear the error. Failed parse/endpoint queries do not modify the output
record. netFamily and udpSenderEndpoint6 are metadata queries; they
do not change the cache. An unavailable sender leaves the output
unchanged. Every receive attempt invalidates the previous sender
metadata, including a failed receive or a connected udpReceive.
Only successful udpReceiveFrom6 restores it, including an empty packet.
Use the tracked-buffer lifetime rules already described in the TCP/UDP
docs. No worker may mutate an endpoint or I/O buffer concurrently.

## Example: IPv6 UDP on the local machine

```stl
ep = memAlloc(24)
p = memAlloc(4)
receiver = udpOpen6()
sender = udpOpen6()

if receiver != uint64 0 && sender != uint64 0 {
    if ipv6Endpoint("::1" 0 0 ep) == uint1 1 {
        if udpBind6(receiver ep) == uint1 1 {
            if udpLocalEndpoint6(receiver ep) == uint1 1 {
                writeln ipv6Text(ep)
                memStore32(p uint32 123456)
                if udpSendTo6(sender p 4 ep) == int32 4 {
                    if udpPoll(receiver 1 2000) == int32 1 {
                        if udpReceiveFrom6(receiver p 4) == int32 4 {
                            writeln memLoad32(p)
                            if udpSenderEndpoint6(receiver ep) == uint1 1 {
                                writeln ipv6Text(ep)
                            }
                        }
                    }
                }
            }
        }
    }
}

udpCloseAll()
memFree(p)
memFree(ep)
```

Expected output on success: ::1, 123456, ::1, on separate lines.

## Validation

After your normal Windows x64 developer build (IPv6 must be enabled):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeIpv6Smoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -NoProfile -ExecutionPolicy Bypass -File tests/RunNativeValidation.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The tests exercise numeric IPv6/IPv4 lookup, literal parse and formatting,
scope/port layout, loopback TCP and UDP, empty/truncated datagrams,
mixed-family readiness, dual-stack TCP, buffer bounds/permissions,
family/protocol checks, stale tokens, capacity and interpreter rejection.
The full Windows suite is required before release.

Independent Linux x86-64 checks:

```bash
python3 tests/verify_ipv6_endpoint.py
gcc -std=c11 -O2 -Wall -Wextra -Werror tests/NativeIpv6AbiFixture.c tests/NativeIpv6AbiFixture.S -o /tmp/stl-ipv6-abi
/tmp/stl-ipv6-abi
```

The Python test executes extracted emitter opcodes on randomized
address/port/scope records and checks canaries. The handwritten assembly
mirror calls ms_abi Linux shims for real loopback IPv6/dual-stack
sockets, full-width and zero-valued handles, Windows sockaddr_in6
layout and fifth/sixth arguments; it tests 64-slot registry indexing.
Neither test runs the C# compiler or emitted Windows PE.

Patch 25 provides separate HTTPS requests via WinHTTP (see STL-NATIVE-HTTPS.md).
Patch 26 adds multicast membership, source filters and options (see STL-NATIVE-MULTICAST.md).
Patch 27 provides a separate TLS 1.2 client for connected IPv4/IPv6 TCP sockets (STL-NATIVE-TLS.md).
See patches 28–33 for IOCP, DNS, TLS 1.3, TLS servers and worker-local sockets. IPv6 networking alone is not encrypted or
authenticated.

Microsoft API references:
- https://learn.microsoft.com/en-us/windows/win32/api/ws2tcpip/nf-ws2tcpip-inetptonw
- https://learn.microsoft.com/en-us/windows/win32/api/ws2tcpip/nf-ws2tcpip-inetntopw
- https://learn.microsoft.com/en-us/windows/win32/api/ws2tcpip/nf-ws2tcpip-getaddrinfow
- https://learn.microsoft.com/en-us/windows/win32/api/ws2def/ns-ws2def-addrinfow
- https://learn.microsoft.com/en-us/windows/win32/winsock/dual-stack-sockets
- https://learn.microsoft.com/en-us/windows/win32/winsock/link-local-and-site-local-addresses-2
- https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ipv6-socket-options
