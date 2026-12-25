# Native TLS client (patch 27)

> Patch 31 adds asynchronous client TLS, batch completions and explicit
> TLS 1.3 entry points. See [STL-NATIVE-ASYNC-TLS.md](STL-NATIVE-ASYNC-TLS.md)
> for the current contract. Earlier sections describe the original API.


This is a blocking, binary TLS client layer for an already connected TCP
socket. Unlike the WinHTTP HTTPS API, it does not implement HTTP or any
other application protocol. It uses SSPI/Schannel from Windows and requires
Windows 10 1809 / Server 2019 or newer with TLS 1.2 enabled in system policy.
Only the owner thread may use it; there is no additional STL runtime DLL.

## Functions

| Function | Result and behavior |
|---|---|
| tlsUpgrade(tcp hostname) | uint64 TLS token, 0 on failure; consumes TCP token |
| tlsRead(tls buffer capacity) | int64 decrypted bytes, 0 verified peer shutdown, -1 failure |
| tlsWrite(tls buffer count) | int64 entire plaintext count, -1 failure |
| tlsSetTimeouts(tls send receive) | uint1, 1 success / 0 failure |
| tlsClose(tls) | uint1, attempts graceful TLS shutdown then releases resources |
| tlsCount() | uint64 occupied TLS slots |
| tlsCloseAll() | uint64 number of released connections; immediate transport cleanup |
| tlsError() | uint32 cached error code |
| tlsErrorDomain() | uint8 error domain |
| tlsProtocol(tls) | uint32 Schannel negotiated protocol flag, currently 2048 (TLS 1.2 client) |
| tlsPending(tls) | uint64 bytes in the private decrypted buffer, not queued ciphertext |

Use an already-connected TCP token from tcpOpen/tcpConnect or
tcpOpen6/tcpConnect6. The runtime switches it to blocking mode and sets
send/receive timeouts to 10000 ms per socket operation. These are not a
total handshake deadline (certificate validation can require additional
system network operations). Once tlsUpgrade takes a valid TCP token it
owns the underlying socket, closes it on handshake failure and never
returns it. Do not close/use the old TCP token. IPv4 and IPv6 TCP can both
be used; hostname is a nonempty ASCII DNS name (Punycode for IDNs) or
IPv4 certificate name, at most 253 characters, not a URL or an IPv6
literal. Use the actual expected certificate hostname, not an unrelated
resolved address.

tlsRead requires a positive length, tlsWrite permits count 0. Length
must not exceed INT_MAX; the supplied pointer range must be inside a
live manually tracked allocation. No automatic NUL termination or
text encoding is performed. A positive read can be shorter than
capacity. A write either returns the entire plaintext count or -1;
on failure some earlier records may have been sent. Never retry a
failed connection. Close it and establish a new one. All sends/reads
are synchronous, and callers must not mutate/free a buffer concurrently.

## Security policy and limitations

- Uses modern SCH_CREDENTIALS version 5 with TLS_PARAMETERS; only TLS 1.2
  client is supported. Older protocols and TLS 1.3 are disabled for this
  implementation; the negotiated flag and at least 128-bit cipher
  strength are checked before publishing a token. System policy prevails.
- Schannel performs server certificate and hostname validation, with
  strong crypto and chain revocation checking (except the root). There
  is no trust-bypass API, custom trust store, default client certificate,
  automatic plaintext fallback or custom implementation of encryption.
- Retains incomplete handshake/application records and Schannel EXTRA
  bytes; splits writes according to negotiated stream sizes. Authenticated
  close_notify is EOF; a bare transport EOF is a truncation error.
- Rejects renegotiation/post-handshake control messages (except verified
  shutdown), client certificate authentication and unsupported statuses.
  TLS 1.3, TLS server, DTLS, ALPN, asynchronous operations and concurrent
  TLS access remain future work. This initial raw TLS API is experimental
  until the Windows-specific suite has been run against Schannel.
- Fixed 16 simultaneous TLS records, private 64 KiB encrypted input,
  output and decrypted buffers per connection; individual handshake input
  is bounded by 64 KiB and each handshake/read decode loop by 128 steps.
  Very large certificate messages may fail rather than expanding buffers.
  Normal tlsClose attempts to send our close_notify (without waiting
  for the peer); it consumes the token even if that attempt fails.
  Faulted contexts close without an alert. tlsCloseAll and normal process
  exit release all remaining TLS resources without sending close_notify;
  explicitly tlsClose individual sessions when graceful shutdown matters.

## Error and lifetime rules

A TLS error domain and code remain available until the next I/O/open/close
operation. Count, protocol, pending and error queries do not clear them.
Retrieve errors before closing. Domains:

| Domain | Meaning |
|---|---|
| 0 | No error |
| 1 | Winsock WSAGetLastError |
| 2 | SSPI SECURITY_STATUS bit pattern |
| 3 | Win32 GetLastError |
| 4 | STL internal guard |

Domain 4 codes: 1 truncated stream, 2 zero progress, 3 input capacity,
4 unexpected provider buffer, 5 invalid hostname, 6 invalid timeout
(zero), 7 security policy/negotiated attributes, 8 step limit,
9 TLS capacity/sequence exhaustion. Compiler/runtime argument guards,
invalid token or faulted-state I/O, and critical cleanup failures are
fatal programming/runtime errors (not recoverable TLS error codes).
Positive timeouts must be at most INT_MAX ms. If setting receive timeout
fails after the send timeout has succeeded, the new send timeout remains.

TLS tokens use prefix 1111; HTTPS tokens use 1110. Since patch 28,
synchronous TCP/UDP tokens use 1100, IOCP socket tokens 11010 and
IOCP operation tokens 11011; synchronization 10 and threads the high bit clear. Tokens are process-local
opaque uint64s. TLS tokens cannot be passed to TCP/UDP/HTTPS APIs.
On normal exit TLS cleanup precedes WSACleanup. The TLS runtime uses three
private buffers/connection released through VirtualFree; they do not
count as tracked user allocations. Sockets are created with the overlapped
attribute so Winsock blocking send/receive timeouts can take effect.

## Example

```stl
ip = tcpResolve4("example.com")
if ip >= int64 0 {
    s = tcpOpen()
    if s != uint64 0 {
        if tcpConnect(s ip 443) == uint1 1 {
            t = tlsUpgrade(s "example.com")
            if t != uint64 0 {
                writeln tlsProtocol(t)
                // Use tlsWrite/tlsRead with a live manual byte buffer.
                tlsClose(t)
            } else {
                writeln tlsErrorDomain()
                writeln tlsError()
            }
        } else {
            tcpClose(s)
        }
    }
}
```

See tests/NativeTlsOnline.stl for a full binary HTTP/1.1 request over
tlsWrite/tlsRead. Applications that only need HTTPS can continue to use
the more convenient WinHTTP API.

## Runtime construction and validation

native/runtime/tls_client.c is a small freestanding C runtime using the
Win64 ABI at its entry point and at every imported OS call. The generator
compiles it to a position-independent x86-64 text blob, links and checks
for no unresolved symbols/relocations, then emits a checked-in C# byte
array with source and blob SHA-256. The native emitter copies the bytes
into the PE .text section with the required alignment and constructs a
private imported-function table. No C compiler or new DLL is needed
when building STL.exe or compiling user programs. The generated helper
does not currently carry Windows SEH unwind metadata; normal call/return
ABI is tested, but Windows stack unwinding through this helper is not
supported. Cross-boundary exception recovery/debug unwinding is future work.

On Linux x86-64, regenerate only when changing the C runtime:

```sh
python3 native/runtime/generate_tls_blob.py
python3 tests/verify_tls_blob.py
```

The fixture executes the exact checked-in generated machine bytes, with
Win64 mock SSPI and Winsock functions. It covers the calling convention,
policy fields, fragment/EXTRA handling, partial writes, decrypted buffering,
error paths, shutdown, full-width handles and resource lifetime. Mock
records are synthetic, not a cryptographic implementation and cannot
prove actual certificate validation.

After your ordinary Windows x64 developer build:

```powershell
powershell -ExecutionPolicy Bypass -File tests/NativeTlsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -ExecutionPolicy Bypass -File tests/NativeTlsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe -Online
```

Default suite includes a loopback TCP listener that verifies TLS handshake
record bytes then closes without negotiating TLS. Optional online suite
uses example.com and expired.badssl.com; it requires direct IPv4 network
access, Windows PKI and TLS 1.2, and checks certificate rejection.
Regenerate/test scripts do not build STL.exe. Full Windows integration
has not yet been tested in the development environment.

References:
- https://learn.microsoft.com/en-us/windows/win32/api/schannel/ns-schannel-sch_credentials
- https://learn.microsoft.com/en-us/windows/win32/api/schannel/ns-schannel-tls_parameters
- https://learn.microsoft.com/en-us/windows/win32/secauthn/initializesecuritycontext--schannel
- https://learn.microsoft.com/en-us/windows/win32/secauthn/decryptmessage--schannel
- https://learn.microsoft.com/en-us/windows/win32/secauthn/shutting-down-an-schannel-connection
- https://learn.microsoft.com/en-us/windows/win32/winsock/sol-socket-socket-options
