param([Parameter(Mandatory=$true)][string]$AssemblyPath, [switch]$Online)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-https-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
function Test-Run([string]$source,[string]$expected,[int]$exitCode=0,[scriptblock]$OnStarted=$null) {
    $exe = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.exe')
    Invoke-StlCompile -Method $compile -Source $source -OutputPath $exe -BaseDirectory $root
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $exe
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [Diagnostics.Process]::Start($info)
    try {
        $out = $p.StandardOutput.ReadToEndAsync()
        $err = $p.StandardError.ReadToEndAsync()
        if ($null -ne $OnStarted) { & $OnStarted }
        if (!$p.WaitForExit(30000)) { throw 'Native HTTPS test timeout.' }
        if (!$out.Wait(5000) -or !$err.Wait(5000)) { throw 'Pipe drain timeout.' }
        $actual = $out.Result.Trim() -replace "`r`n","`n"
        if ($p.ExitCode -ne $exitCode -or ($exitCode -eq 0 -and $actual -cne $expected) -or
            ($exitCode -ne 0 -and !$actual.Contains($expected))) {
            throw "Expected exit=$exitCode, output=$expected; got exit=$($p.ExitCode), output=$actual, stderr=$($err.Result)"
        }
    } finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}

function Test-Rejected([string]$bad) {
    $exe = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.exe')
    $failed = $false
    try { Invoke-StlCompile -Method $compile -Source $bad -OutputPath $exe -BaseDirectory $root }
    catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        if ($e.GetType().FullName -ne 'STL.Compiler.CompilerException') { throw }
        $failed = $true
    }
    if (!$failed -or (Test-Path -LiteralPath $exe)) { throw "Unexpected success: $bad" }
}

try {
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeHttpsLifecycle.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeHttpsLifecycle.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS HTTPS handles, status, safe headers, timeouts, counts and selective cleanup'

    # A local TCP listener deliberately does not implement TLS. Verify the
    # first three bytes are a TLS handshake record, not a plaintext request.
    # Then close it to exercise the error path without Internet or PKI changes.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
        $snippet = 's=httpsOpen("127.0.0.1" '+$port+' "GET" "/") writeln s!=uint64 0 writeln httpsSetTimeouts(s 1000 1000 1000 1000) writeln httpsSend(s 0 0) writeln httpsError()>uint32 0 writeln httpsStatus(s) writeln httpsClose(s)'
        Test-Run $snippet "1`n1`n0`n1`n-1`n1" 0 {
            $accept = $listener.AcceptTcpClientAsync()
            if (!$accept.Wait(5000)) { throw 'No TLS connection reached the loopback listener.' }
            $client = $accept.Result
            try {
                $client.ReceiveTimeout = 3000
                $stream = $client.GetStream()
                $head = New-Object byte[] 3
                $got = 0
                while ($got -lt $head.Length) {
                    $n = $stream.Read($head,$got,$head.Length-$got)
                    if ($n -le 0) { throw 'Unexpected EOF before TLS record.' }
                    $got += $n
                }
                if ($head[0] -ne 22 -or $head[1] -ne 3) { throw 'Expected TLS handshake record.' }
            } finally { $client.Dispose(); $listener.Stop() }
        }
    } finally { $listener.Stop() }
    Write-Host 'PASS secure-wire attempt and recoverable local handshake failure'

    Test-Run 'i=0 while i<32 { httpsOpen("localhost" 443 "GET" "/") i=i+1 } writeln httpsCount() writeln httpsCloseAll() writeln httpsCount()' "32`n32`n0"
    Test-Run 'i=0 while i<32 { httpsOpen("localhost" 443 "GET" "/") i=i+1 } httpsOpen("localhost" 443 "GET" "/")' 'limit of 32 live requests' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") httpsClose(s) httpsClose(s)' 'invalid or closed token' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") tcpClose(s)' 'invalid or closed token' 2
    Test-Run 's=udpOpen6() httpsClose(s)' 'invalid or closed token' 2
    Test-Run 'httpsOpen("http://localhost" 443 "GET" "/")' 'host must be a plain name' 2
    Test-Run 'httpsOpen("localhost" 0 "GET" "/")' 'port must be positive' 2
    Test-Run 'httpsOpen("localhost" 443 "get" "/")' 'method must use uppercase ASCII' 2
    Test-Run 'httpsOpen("localhost" 443 "GET" "http://localhost")' 'path must start with /' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") httpsSetTimeouts(s 0 1000 1000 1000)' 'timeout must be positive' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") httpsAddHeader(s "cOnTeNt-LeNgTh: 1")' 'header controlled by HTTP transport' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") httpsAddHeader(s "Transfer-Encoding: chunked")' 'header controlled by HTTP transport' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") httpsAddHeader(s "Host: other.example")' 'header controlled by HTTP transport' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") httpsAddHeader(s "Bad Name: x")' 'invalid header name' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") p=memAlloc(1) httpsSend(s p 2)' 'range exceeds allocation' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") p=memAlloc(1) memFree(p) httpsSend(s p 1)' 'address not in a live STL allocation' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") p=memAlloc(1) httpsRead(s p 1)' 'response is not available' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") p=memAlloc(1) httpsRead(s p 0)' 'read length must be positive' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") p=memAlloc(3) httpsHeaders(s p 3)' 'header buffer size must be even' 2
    Write-Host 'PASS stale/foreign tokens, capacity, invalid headers, bounds and state checks'
    foreach ($bad in @(
        'httpsOpen("localhost" 443 "GET")', 'httpsOpen(1 443 "GET" "/")',
        'httpsAddHeader(1 2)', 'httpsSend(1 2)', 'httpsHeader(1 "Content-Type" 2)',
        'httpsStatus()', 'httpsCount(1)',
        'function bad() { httpsOpen("localhost" 443 "GET" "/") return uint64 1 } threadStart("bad")',
        'function httpsCount() { return uint64 1 }',
        'extern("httpsStatus" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('httpsOpen("localhost" 443 "GET" "/")', 'httpsCount()', 'httpsRead(1 1 1)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted a Native-only HTTPS intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compile-time restrictions and interpreter rejection'
    if ($Online) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeHttpsOnline.stl')
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeHttpsOnline.expected.txt')).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host 'PASS verified public HTTPS response, header sizing, status, body and EOF'
        # This public test endpoint intentionally has an expired certificate.
        # A reachable endpoint must fail validation (ERROR_WINHTTP_SECURE_FAILURE).
        Test-Run 's=httpsOpen("expired.badssl.com" 443 "GET" "/") httpsSetTimeouts(s 5000 5000 5000 5000) writeln httpsSend(s 0 0) writeln httpsError()' "0`n12175"
        Write-Host 'PASS expired certificate rejected'
    } else { Write-Host 'SKIP public network tests (use -Online)' }
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
