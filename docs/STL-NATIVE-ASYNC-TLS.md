# Patch 31 — asynchronous TLS clients and batch completions

The native x64 owner thread submits work and dequeues completion tokens.
Each submitted TLS operation runs the existing blocking Schannel helper
on a private Windows thread. The thread posts its result to the same
IOCP queue as DNS, TCP and UDP. This is a worker per operation. It can
cost more than overlapped I/O on each encrypted record. No user STL code,
GC or manual memory registry runs on the worker.

## Interface

| Call | Result |
|---|---|
| netAsyncTlsUpgrade(socket host) | uint64 handshake operation requiring TLS 1.2 |
| netAsyncTlsUpgrade13(socket host) | uint64 handshake operation requiring TLS 1.3 |
| netAsyncTlsWrite(socket data bytes) | uint64 write operation, private plaintext snapshot |
| netAsyncTlsRead(socket capacity) | uint64 read operation, capacity 1 to 1048576 |
| netAsyncTlsShutdown(socket) | uint64 operation attempting close_notify and transport release |
| netAsyncTlsProtocol(socket) | uint32 negotiated flag, 2048 or 8192 |
| netAsyncTlsPending(socket) | uint64 remaining buffered plaintext bytes |
| netAsyncTlsSetTimeouts(socket sendMs receiveMs) | uint1, set positive per-call timeouts up to INT_MAX |
| netAsyncTlsErrorDomain(op) | uint8 domain for a dequeued TLS result |
| netAsyncWaitMany(output capacity timeoutMs) | uint32 number of completed tokens written |
| tlsUpgrade13(tcp host) | synchronous TLS 1.3 variant of tlsUpgrade, consumes ordinary TCP token |

Use an **IOCP connected TCP socket** returned by netAsyncTake or
netAsyncAttach for asynchronous upgrade. Release any previous operations
first. Pass the expected certificate DNS name, with Punycode as needed.
The initial upgrade copies the name before submission returns. A zero
operation token means submission failed. Inspect netAsyncErrorDomain and
netAsyncError and close the socket. Never send application data on a
connection whose handshake has not succeeded.

After successful submission the socket token stays the same. Raw I/O
is disabled irreversibly, even if authentication fails. Wait for that
operation, check status, then release it. Do not call netAsyncTake for a
TLS result. Kinds 6, 7, 8 and 9 mean handshake, write, read and shutdown.
netAsyncSocket returns the original async token. netAsyncStatus values
are unchanged. On failure use netAsyncOpError and netAsyncTlsErrorDomain
before release. Domains 1, 2, 3 and 4 identify Winsock, Schannel, Win32
and STL respectively. Internal error 10 means invalid TLS state.
Immediate domain 3 code 11 is an invalid timeout pair.

One retained operation per upgraded socket is allowed, including completed
operations awaiting release. Queries and timeout changes also require
an idle, established session. Different sockets can make progress at the
same time. Each has its own private context and error state. The async
limit of 32 sockets includes upgraded connections. tlsCount and tlsCloseAll
only target synchronous sessions.

On an upgraded socket netAsyncSend and netAsyncRecv route through TLS.
Prefer the explicit TLS functions because they also reject plain sockets.
The existing 1 MiB transfer bound applies. Use netAsyncBytes and
netAsyncCopy to retrieve a completed TLS read. Successful zero bytes
mean authenticated shutdown. A bare TCP EOF is an error. A failed write
may already have sent a prefix. Close a failed connection.

Cancellation discards the eventual result and faults the socket. It
cannot interrupt a blocking system call or retract data already sent.
netAsyncTlsShutdown attempts a graceful close. After its completion call
netAsyncRelease then netAsyncClose to retire the token. netAsyncClose
without a shutdown releases the session immediately when idle.
netAsyncCloseAll drains workers before releasing their memory. Its existing
30-second limit per missing completion can terminate cleanup if a server
or certificate check stalls. Socket timeouts are not total deadlines.

## Batch wait

Allocate 8 * capacity tracked bytes for 1 to 64 exact uint64 tokens.
Only the first dequeue waits up to timeoutMs. Subsequent dequeues poll.
The result may be smaller than capacity. Read only the returned entries.
A failed operation also has a completion token. Check each status and
release each token exactly once after handling it. Zero may indicate an
empty queue, timeout (domain 2, code 258), or error. A subsequent queue
error preserves the returned prefix. This call works without TLS.

## Protocol policy

The original tlsUpgrade and netAsyncTlsUpgrade select TLS 1.2. The new
13 entry points require TLS 1.3, available with Schannel on Windows 11
and Server 2022 or later when enabled. Unsupported versions fail without
automatic downgrade. Both modes retain hostname, certificate chain and
revocation checks. TLS 1.3 post-handshake messages re-enter the existing
client context and recheck its negotiated attributes. Unexpected plaintext
during that transition is rejected. TLS 1.2 renegotiation remains disabled.
See [patch 32](STL-NATIVE-TLS-SERVER.md) for server sessions using existing Windows certificates.

## Validation

Run tests/verify_async_tls.py on Linux x86-64 to exercise the exact two
generated code blobs together using mock providers and a separate pthread.
The fixture deliberately gates worker execution at dequeue. It verifies
handoff and lifetime but cannot establish real Windows scheduling, PKI
or Schannel interoperability. Generated helpers lack Windows SEH unwind
metadata. Keep these features experimental pending Windows validation.

The normal NativeAsyncSmoke.ps1 suite adds an offline failure path.
Its optional -Online and -Online13 switches run a public example.com
request for each version. See NativeAsyncTlsOnline.stl for an end-to-end
example with DNS, connection, upgrade, write, read and shutdown. It is a
test fixture that expects connectivity and successful setup.

- https://learn.microsoft.com/en-us/windows/win32/secauthn/renegotiating-an-schannel-connection
- https://learn.microsoft.com/en-us/windows/win32/secauthn/protocols-in-tls-ssl--schannel-ssp-
- https://learn.microsoft.com/en-us/windows/win32/api/schannel/ns-schannel-tls_parameters
