# Native TLS server (patch 32, experimental)

Windows x64 native compiler only. The owner thread selects an existing
server certificate in CurrentUser/My. List candidates in PowerShell.

    Get-ChildItem Cert:\CurrentUser\My -SSLServerAuthentication |
        Where-Object HasPrivateKey | Select-Object Subject,Thumbprint,NotAfter

Use exactly 40 hexadecimal characters without separators. The SHA-1
thumbprint identifies a local store entry. The peer must still verify
the certificate chain, name and validity. The account running the program
needs access to the private key. STL does not export the key, install
certificates, alter trust, request client certificates or select by SNI.

| TLS 1.2 | TLS 1.3 | Result |
|---|---|---|
| tlsServerReady(id) | tlsServerReady13(id) | uint1, local lookup, validity and inbound credential acquisition |
| tlsAccept(peer id) | tlsAccept13(peer id) | uint64 TLS token or zero |
| netAsyncTlsAccept(s id) | netAsyncTlsAccept13(s id) | uint64 operation token or zero |

Readiness is a snapshot. It cannot guarantee peer trust, key use at
handshake time or protocol availability. The runtime looks up the entry
again on each accept. TLS 1.3 needs a supporting OS and policy. The
version is enforced without fallback. See the [client API](STL-NATIVE-TLS.md)
for timeouts, payload limits and ownership rules.

Pass a connected socket returned by tcpAccept, never the listener.
A synchronous accept consumes the TCP token even on handshake failure.
On success tlsIsServer(session) returns 1 for inbound and 0 for outbound.
tlsProtocol and netAsyncTlsProtocol return 2048 for TLS 1.2 and 8192
for TLS 1.3 in both roles. Use tlsRead, tlsWrite and tlsClose as usual.
The [one-byte echo example](../tests/NativeTlsServer.stl) listens only on
loopback and prints its assigned port. Replace the sample id first.

For asynchronous use, pass the connected token from netAsyncTake after
AcceptEx or from netAsyncAttach. If submission returns zero, inspect
netAsyncErrorDomain() and netAsyncError(). Once queued, the socket
cannot return to plain TCP. The worker owns a copy of the identifier.
Wait for the matching completion (kind 6), check netAsyncStatus(op)==1
and release the operation before submitting further I/O. On error,
read netAsyncTlsErrorDomain(op) and netAsyncOpError(op) before release,
then netAsyncClose(s). On success use netAsyncTlsRead/Write, then
netAsyncTlsShutdown, release its completion and netAsyncClose(s).
See [IOCP rules](STL-NATIVE-ASYNC-TLS.md) for timeouts and cancellation.

For synchronous failures read tlsErrorDomain() and tlsError() immediately.
Domain 4 adds codes 11 (malformed thumbprint), 12 (not yet valid) and
13 (expired). Domain 3 covers Windows store errors and domain 2 covers SSPI.

## Focused tests

Run tests/NativeTlsSmoke.ps1 and tests/NativeAsyncSmoke.ps1 with
-AssemblyPath STL/bin/Debug/STL.exe in Windows PowerShell x64 after rebuilding.
Add -ServerThumbprint to NativeTlsSmoke.ps1 for a TLS 1.2 loopback exchange
with an existing trusted localhost certificate. The client checks revocation,
the selected certificate and the echoed byte. Without that parameter no
server certificate is needed. The Linux fixtures use simulated Win64 APIs
and do not establish the interoperability of Schannel.
