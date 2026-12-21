# Native multicast (patch 26)

Native Windows x64 UDP sockets now support group membership, per-source
filters, interface selection, hop limits, local delivery settings and
port sharing. All 28 new intrinsics use the existing Winsock registry
and cached udpError(). No external library installation is needed.
Patch 33 adds [worker-local multicast](STL-NATIVE-THREAD-NETWORK.md).
The interpreter and restricted callbacks do not implement these intrinsics.

## Membership (12 functions)

All return uint1: 1 for success, 0 for an OS failure.

| IPv4 | Meaning |
|---|---|
| udpJoin4(s group local) | Join all sources in an IPv4 multicast group |
| udpLeave4(s group local) | Leave that membership |
| udpJoinSource4(s group source local) | Join only the indicated source |
| udpLeaveSource4(s group source local) | Leave the source-specific membership |
| udpBlockSource4(s group source local) | Block a source in an all-sources membership |
| udpUnblockSource4(s group source local) | Remove the block |

group, source and local are uint32 IPv4 words (use ipv4 to construct
them). group must be in 224.0.0.0/4. source must start with an octet
in 1..223 (the OS can reject addresses not valid on that network).
local is a local IPv4 address, 0 for OS default, or a positive
24-bit interface index: Windows interprets a nonzero 0.x.x.x value
as an encoded interface index. Always use the same membership selector
when joining/leaving; explicit interfaces avoid ambiguity.

| IPv6 | Meaning |
|---|---|
| udpJoin6(s groupEndpoint) | Join all sources in an IPv6 multicast group |
| udpLeave6(s groupEndpoint) | Leave that membership |
| udpJoinSource6(s groupEndpoint sourceEndpoint) | Join a source-specific group |
| udpLeaveSource6(s groupEndpoint sourceEndpoint) | Leave the source-specific membership |
| udpBlockSource6(s groupEndpoint sourceEndpoint) | Block a source |
| udpUnblockSource6(s groupEndpoint sourceEndpoint) | Remove the block |

Each endpoint argument is a tracked pointer to the existing 24-byte
IPv6 endpoint (see STL-NATIVE-IPV6.md). The group must start with ff;
the scope field (offset 20) selects a host-order interface index,
0 meaning OS default. Source must not be multicast or all-zero;
its scope must be 0 or equal to the group's interface index.
Port is ignored for membership (and set to 0 in source-filter requests).
The reserved 16-bit field must be zero. For link-local groups, select
the interface explicitly. Do not mutate buffers concurrently with calls.

Membership is maintained by Winsock, not a duplicate STL table.
Repeated joins, leaves of absent groups, unsupported source filters,
conflicting INCLUDE/EXCLUDE modes, invalid interfaces, etc. follow
the OS result. Close releases the socket and its memberships. An
all-sources join followed by block/unblock is distinct from a
source-specific join/leave. Membership is not authentication or
encryption and does not guarantee delivery.

## Socket options (16 functions)

Setters return uint1 (1 success, 0 OS error).
Getters return int64 (nonnegative value, or -1 OS error), preserving
the entire DWORD range without losing a failure sentinel. Boolean
getters normalize nonzero to 1.

| Set | Get | Input / returned value |
|---|---|---|
| udpSetMulticastInterface4(s local) | udpMulticastInterface4(s) | Set address/encoded index/default 0; get host-order interface index |
| udpSetMulticastTtl4(s ttl) | udpMulticastTtl4(s) | uint8 (0..255) |
| udpSetMulticastLoop4(s enabled) | udpMulticastLoop4(s) | uint1 (0/1) |
| udpSetMulticastInterface6(s index) | udpMulticastInterface6(s) | uint32 host-order index; 0 default |
| udpSetMulticastHops6(s hops) | udpMulticastHops6(s) | uint8 (0..255) |
| udpSetMulticastLoop6(s enabled) | udpMulticastLoop6(s) | uint1 (0/1) |
| udpSetReuseAddress(s enabled) | udpReuseAddress(s) | uint1 (both families) |
| udpSetExclusiveAddressUse(s enabled) | udpExclusiveAddressUse(s) | uint1 (both families) |

Interface setters select outgoing multicast traffic, not membership
interfaces. Windows' IPv4 interface getter returns a numeric interface
index in host order even when the setter was given an IPv4 address.
TTL/hops 0 limits traffic to the local host; 1 limits it to the link.
Windows loopback control applies to the receiving membership socket
(unlike the POSIX IPv4 sender-side option).
Enable address reuse **before bind** only when intentionally sharing
a multicast port. Reuse can allow other sockets to bind and interfere
with unicast traffic; it is disabled by default. For a private unicast
UDP port, use exclusive address use before bind instead; do not enable
both. This API never changes either option implicitly.

Existing udpBind/udpBind6, udpSendTo/udpSendTo6, udpPoll and
udpReceiveFrom/udpReceiveFrom6 are used for multicast I/O. Bind a
receiver to the intended local port (usually the wildcard address,
not the group) before joining. Sender need not join. A receive timeout
or poll is recommended. Use a group appropriate to your network;
this example chooses an administratively scoped group.

## Example — receive one local IPv4 multicast datagram

```stl
group = ipv4(239 255 27 26)
local = uint32 0
s = udpOpen()
if s != uint64 0 {
    if udpBind(s 0 5000) == uint1 1 {
        if udpJoin4(s group local) == uint1 1 {
            p = memAlloc(1024)
            if udpPoll(s 1 3000) == int32 1 {
                writeln udpReceiveFrom(s p 1024)
            }
            memFree(p)
            udpLeave4(s group local)
        } else {
            writeln udpError()
        }
    }
    udpClose(s)
}
```

Equivalent sender: open UDP, set outgoing interface and TTL, allocate a
byte buffer, call udpSendTo(s p size group 5000), free the buffer and
close. For IPv6 use ipv6Endpoint("ff02::26" 5000 index endpoint),
udpSendTo6 and the matching interface/hop setters. Use an actual local
interface index (Windows: Get-NetIPInterface).

## Implementation and error handling

- All setters/membership operations pass a private, aligned, zeroed
  Win64 buffer and exact argument length to setsockopt. The getter
  checks the returned length (4 bytes) and uses getsockopt.
- ip_mreq = 8 bytes, ip_mreq_source = 12 (Windows order: group, source,
  interface), ipv6_mreq = 20, Win64 GROUP_SOURCE_REQ = 264 (interface
  DWORD, padding DWORD, two 128-byte SOCKADDR_STORAGE records).
  IN_ADDRs are network-order; IPv6 address bytes stay network-order,
  interface/scope indices and numeric options are host-order.
- Source filters use IP_ADD/DROP_SOURCE_MEMBERSHIP, IP_BLOCK/UNBLOCK_SOURCE
  for IPv4 and MCAST_* source-filter options for IPv6 at IPPROTO_IPV6.
- A stale, foreign, TCP or wrong-family token, incorrect argument type,
  unsafe endpoint buffer, invalid multicast group/source, nonzero
  reserved field or out-of-range TTL/boolean is a fatal programming
  error. OS failures return the documented sentinel and set udpError.
  Read the cached error before the next successful network operation.

## Validation

After the normal Windows x64 developer build:

```powershell
powershell -ExecutionPolicy Bypass -File tests/NativeMulticastSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
```

The default suite exercises option round-trips, error/cache handling,
type/arity, token/family/source/scope/length guards and cleanup.
No external host or network packet is required. IPv6 must be enabled.

Optional real multicast tests require a multicast-capable interface,
local firewall permission and valid local address/index. List them
with Get-NetIPConfiguration or Get-NetIPInterface, then pass the actual
values, for example:

```powershell
powershell -ExecutionPolicy Bypass -File tests/NativeMulticastSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe -IPv4Interface 192.168.1.23 -IPv6Interface 12
```

The test sends only TTL=0 local IPv4 datagrams; it checks fan-out,
blocking/unblocking and source-specific join/leave. The optional IPv6
test checks scoped join/leave (not actual IPv6 packet delivery). The
specific address/index above are examples, not defaults. Source-filter
support can vary by Windows network configuration.

Independent Linux x86-64 tests:

```sh
python3 tests/verify_multicast_layout.py
gcc -std=c11 -Wall -Wextra -Werror -O2 tests/NativeMulticastAbiFixture.c tests/NativeMulticastAbiFixture.S -o /tmp/stl-multicast-abi
/tmp/stl-multicast-abi
```

Python executes extracted emitter stores for four Win64 option layouts
on randomized inputs and checks canaries. The assembly/C mirror verifies
Win64 argument placement with mock IPv6 calls and translated real IPv4
multicast on Linux loopback. These do not run the C# compiler or
generated Windows PE, nor validate Windows IPv6 source filter behavior.
Windows integration remains to be tested.

References:
- https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ip-socket-options
- https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ipv6-socket-options
- https://learn.microsoft.com/en-us/windows/win32/api/ws2ipdef/ns-ws2ipdef-ip_mreq_source
- https://learn.microsoft.com/en-us/windows/win32/api/ws2ipdef/ns-ws2ipdef-group_source_req
- https://learn.microsoft.com/en-us/windows/win32/winsock/using-so-reuseaddr-and-so-exclusiveaddruse
