# Native HTTPS (patch 25)

The Windows x64 native backend provides blocking HTTPS requests using the
system WinHTTP library. There is no additional runtime DLL to distribute.
The interpreter and restricted native worker/callback expressions do
not implement this API. It is not a general raw TLS or DTLS socket API. Patch 27 adds a separate
raw TLS client (STL-NATIVE-TLS.md).

## Functions

Arguments are separated by spaces, as in the rest of STL.

| Function | Result |
| --- | --- |
| httpsOpen(host port method path) | uint64 request token, 0 on OS failure |
| httpsSetTimeouts(s resolve connect send receive) | uint1 success |
| httpsAddHeader(s line) | uint1 success; add or replace one request header |
| httpsSend(s buffer count) | uint1 success; send the entire body and receive response headers |
| httpsStatus(s) | int32 HTTP status, -1 when no usable response is available |
| httpsAvailable(s) | int64 currently available body bytes, or -1 on failure; may block |
| httpsRead(s buffer count) | int64 body bytes read, 0 at EOF, -1 on failure |
| httpsHeadersSize(s) | int64 bytes needed for all response headers (including UTF-16 NUL), or -1 |
| httpsHeaderSize(s name) | int64 bytes needed for named response header (including UTF-16 NUL), or -1 |
| httpsHeaders(s buffer capacity) | int64 bytes written excluding NUL, or -1 |
| httpsHeader(s name buffer capacity) | int64 bytes written excluding NUL, or -1 |
| httpsClose(s) | uint1 success; failed close retains token for retry |
| httpsCount() | uint64 live requests |
| httpsCloseAll() | uint64 number closed; fatal if a close fails |
| httpsError() | uint32 cached WinHTTP/Win32 error, zero after successful I/O/close |

host, method, path, line and name are strings. Host is a plain hostname
or IP address (no scheme, slash, credentials, query or fragment).
Port is a positive uint16, normally 443. Methods are nonempty uppercase
ASCII letters/hyphens (e.g. GET, POST, PUT, DELETE). Path starts with
slash and can include a query but no fragment. The caller constructs and
encodes the path/query. Header names consist of ASCII letters, digits,
hyphens and underscores; values are printable ASCII. Line breaks,
control characters and caller-controlled transport/framing headers
(Host, Content-Length, Transfer-Encoding, Connection, Proxy-Connection,
Proxy-Authorization, Expect, Upgrade, TE, Trailer) are rejected.
WinHTTP takes care of content length and HTTP formatting.

## Example

```stl
s = httpsOpen("example.com" 443 "GET" "/")
if s != uint64 0 {
    if httpsSend(s 0 0) == uint1 1 {
        writeln httpsStatus(s)
        p = memAlloc(4096)
        n = httpsRead(s p 4096)
        while n > int64 0 {
            writeln n
            n = httpsRead(s p 4096)
        }
        if n < int64 0 {
            writeln httpsError()
        }
        memFree(p)
    } else {
        writeln httpsError()
    }
    httpsClose(s)
} else {
    writeln httpsError()
}
```

For POST, write the encoded body into a live manual allocation and
supply its address and byte count to httpsSend. For a bodyless request,
pass 0 0. Read writes bytes into the caller's manual allocation and does
not add a terminator. Header queries instead return NUL-terminated
UTF-16LE strings; capacities must be even and at least 2 bytes. Query
the required size before allocation. Named header queries return the
first matching occurrence; raw headers include status and all headers
in CRLF format. A missing header is an OS error (usually 12150).
The caller owns and frees every buffer.

## Security and behavior

- Uses synchronous WinHTTP, WINHTTP_FLAG_SECURE, and explicitly enables
  TLS 1.2/1.3. If the OS does not accept the combined protocol mask,
  retries TLS 1.2 only. Never retries using an older protocol or HTTP.
  Actual TLS versions depend on Windows and its Schannel configuration.
- Uses Windows certificate validation (hostname, time, trusted chain),
  with certificate revocation checking required. No bypass switch.
  Automatic redirects, cookies and authentication are disabled. No
  automatic proxy discovery or configured proxy; direct connection only.
  Explicit user-provided authorization headers are possible.
- Session defaults: 10000 ms each for DNS resolution, connect, send and
  receive. httpsSetTimeouts accepts 1..2147483647 ms per phase before
  send; these are not a total deadline. The API is blocking.
- Open allocates handles; send initiates network traffic. Every request
  is one-shot. A completed non-2xx status is not a transport error.
  After a send or read failure close the request; do not reuse it.
  httpsAvailable is not a total size/EOF guarantee. Only read zero
  marks EOF; subsequent reads and availability queries return zero.
- Body and read sizes are limited to INT_MAX and checked against a
  live manual allocation. A positive body length requires a valid
  buffer; zero-length bodies do not access the pointer. Send handles
  partial writes and treats a successful zero-byte write as failure.
- OS failure returns the function's documented failure sentinel. Read
  httpsError immediately (before a successful operation clears it).
  httpsStatus, httpsCount and httpsError do not clear the cached error.
  Argument errors (type, bounds, invalid token, wrong state, registry
  capacity, unsafe header) are fatal Native errors, not OS failures.

## Lifetime

Each of 32 request slots holds a session, connection and request
handle. The main/owner thread alone can use the API. Tokens have high
four bits 1110 and a monotonically increasing low-60-bit sequence
(since patch 27; raw TLS tokens use 1111).
Since patch 28, synchronous TCP/UDP tokens use high four bits 1100;
IOCP sockets use 11010 and operations 11011. Synchronization tokens
still use high two bits 10 and thread tokens have their high bit clear.
Tokens are process-local and not raw OS handles. A stale or cross-API
token is rejected. Partial opens clean up their handles and preserve
the original error; inability to release them terminates the process.
Close releases request, connection, session in that order, retaining
the token and unclosed handles on failure for retry. Normal program
exit closes all HTTPS requests after joining native workers.

## Validation

On Windows x64, after building STL.exe (normal build, not a special
single-file packaging step):

```powershell
powershell -ExecutionPolicy Bypass -File tests/NativeHttpsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
powershell -ExecutionPolicy Bypass -File tests/NativeHttpsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe -Online
```

The default suite tests local handle creation, policy, limits, bounds,
stale/foreign tokens, compiler arity/type validation, interpreter
rejection and a TLS handshake attempt against a local TCP listener
that deliberately does not complete the handshake. It requires no
external network. The opt-in online suite expects a valid response from
example.com and a certificate validation error from expired.badssl.com
and may fail if Internet access or PKI services are unavailable.

The independent Linux x86-64 ABI mirror exercises full-width handles,
Win64 stack arguments, TLS protocol flags/fallback, partial writes,
zero progress and status query:

```sh
gcc -Wall -Wextra -Werror -O2 tests/NativeHttpsAbiFixture.c tests/NativeHttpsAbiFixture.S -o /tmp/stl-https-abi
/tmp/stl-https-abi
```

The mirror mocks WinHTTP; it does not run the STL-generated Windows
executable or demonstrate real certificate validation. Windows build
and integration testing remain necessary.

WinHTTP documentation:
- https://learn.microsoft.com/en-us/windows/win32/winhttp/option-flags
- https://learn.microsoft.com/en-us/windows/win32/api/winhttp/nf-winhttp-winhttpopenrequest
- https://learn.microsoft.com/en-us/windows/win32/api/winhttp/nf-winhttp-winhttpsendrequest
- https://learn.microsoft.com/en-us/windows/win32/api/winhttp/nf-winhttp-winhttpwritedata
- https://learn.microsoft.com/en-us/windows/win32/api/winhttp/nf-winhttp-winhttpqueryheaders
