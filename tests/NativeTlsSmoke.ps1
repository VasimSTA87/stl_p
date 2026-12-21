param([Parameter(Mandatory=$true)][string]$AssemblyPath, [switch]$Online, [string]$ServerThumbprint)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-tls-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
function Test-Run([string]$source,[string]$expected,[int]$exitCode=0,[scriptblock]$OnStarted=$null,[switch]$ReadPort) {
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
        if ($ReadPort) {
            $line = $p.StandardOutput.ReadLineAsync()
            if (!$line.Wait(8000)) { throw 'No port received from STL server' }
            if ($line.Result -notmatch '^[0-9]{1,5}$' -or [int]$line.Result -lt 1 -or [int]$line.Result -gt 65535) {
                throw "STL did not return a valid listener port ($($line.Result))"
            }
        }
        $out = $p.StandardOutput.ReadToEndAsync()
        $err = $p.StandardError.ReadToEndAsync()
        if ($ReadPort) { & $OnStarted ([int]$line.Result) }
        elseif ($null -ne $OnStarted) { & $OnStarted }
        if (!$p.WaitForExit(30000)) { throw 'Native TLS test timeout.' }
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
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTlsLifecycle.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTlsLifecycle.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS TLS ownership transfer, invalid hostname, counts and errors'

    Test-Run 'writeln tlsServerReady("invalid") writeln tlsErrorDomain() writeln tlsError() writeln tlsServerReady13("bad")' "0`n4`n11`n0"
    foreach ($name in @('tlsAccept','tlsAccept13')) {
        Test-Run ('s=tcpOpen() writeln '+$name+'(s "bad") writeln tlsErrorDomain() writeln tlsError() writeln tcpCount() writeln tlsCount()') "0`n4`n11`n0`n0"
    }
    Test-Run 'writeln tlsIsServer(1)' 'invalid or closed token' 2
    if ($ServerThumbprint) {
        if ($ServerThumbprint -cnotmatch '\A[0-9a-fA-F]{40}\z') { throw 'Expected exactly 40 hexadecimal digits.' }
        $demo = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTlsServer.stl')
        $demo = $demo.Replace('0123456789ABCDEF0123456789ABCDEF01234567',$ServerThumbprint)
        Test-Run $demo "1`n2048`n1`n1`n0`n0`n0" 0 {
            param($port)
            $client = [Net.Sockets.TcpClient]::new()
            try {
                if (!$client.ConnectAsync([Net.IPAddress]::Loopback,$port).Wait(5000)) { throw 'Connect timeout' }
                $client.ReceiveTimeout = 8000
                $client.SendTimeout = 8000
                $tls = [Net.Security.SslStream]::new($client.GetStream(),$false)
                try {
                    $auth = $tls.AuthenticateAsClientAsync('localhost',[Security.Cryptography.X509Certificates.X509CertificateCollection]::new(),[Security.Authentication.SslProtocols]::Tls12,$true)
                    if (!$auth.Wait(15000)) { throw 'TLS timeout' }
                    if ($tls.RemoteCertificate.GetCertHashString() -ne $ServerThumbprint) { throw 'Unexpected certificate' }
                    $tls.WriteByte(42)
                    if ($tls.ReadByte() -ne 42) { throw 'Wrong echo byte' }
                    if ($tls.ReadByte() -ne -1) { throw 'Unexpected trailing data' }
                } finally { $tls.Dispose() }
            } finally { $client.Dispose() }
        } -ReadPort
        Write-Host 'PASS local Schannel TLS 1.2 server and authenticated echo'
    }

    # A local TCP server that never completes TLS. The first bytes must
    # be a TLS handshake record, then a bare TCP close is an error.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
        $snippet = 's=tcpOpen() writeln tcpConnect(s ipv4(127 0 0 1) '+$port+') t=tlsUpgrade(s "localhost") writeln t==uint64 0 writeln tcpCount() writeln tlsCount() writeln tlsErrorDomain()>uint8 0 writeln tlsError()>uint32 0'
        Test-Run $snippet "1`n1`n0`n0`n1`n1" 0 {
            $accept = $listener.AcceptTcpClientAsync()
            if (!$accept.Wait(5000)) { throw 'No TCP connection reached loopback listener.' }
            $client = $accept.Result
            try {
                $client.ReceiveTimeout = 5000
                $stream = $client.GetStream()
                $head = New-Object byte[] 3
                $got = 0
                while ($got -lt $head.Length) {
                    $n = $stream.Read($head,$got,$head.Length-$got)
                    if ($n -le 0) { throw 'Unexpected EOF before TLS handshake.' }
                    $got += $n
                }
                if ($head[0] -ne 22 -or $head[1] -ne 3) { throw 'Expected TLS handshake record.' }
            } finally { $client.Dispose(); $listener.Stop() }
        }
    } finally { $listener.Stop() }
    Write-Host 'PASS actual Schannel wire attempt and failed handshake cleanup'

    Test-Run 's=tcpOpen() tlsUpgrade(s "bad/name") tcpClose(s)' 'invalid or closed token' 2
    Test-Run 's=udpOpen() tlsUpgrade(s "localhost")' 'incompatible socket kind' 2
    Test-Run 's=tcpOpen() tlsClose(s)' 'invalid or closed token' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") tlsClose(s)' 'invalid or closed token' 2
    Test-Run 'tlsProtocol(uint64 #F000000000000001)' 'invalid or closed token' 2
    Test-Run 'p=memAlloc(1) tlsRead(1 p 0)' 'read length must be positive' 2
    Test-Run 'p=memAlloc(1) tlsRead(1 p 2)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(1) memFree(p) tlsWrite(1 p 1)' 'address not in a live STL allocation' 2
    Test-Run 'tlsWrite(1 0 0)' 'invalid or closed token' 2
    Write-Host 'PASS stale/foreign tokens, buffer ranges and zero-size guards'
    foreach ($bad in @(
        'tlsAccept(1)', 'tlsAccept13(1 2)', 'tlsIsServer()', 'tlsServerReady(1)', 'tlsServerReady13()',
        'tlsUpgrade(1)', 'tlsUpgrade(1 2)', 'tlsRead(1 2)', 'tlsSetTimeouts(1 2)',
        'tlsCount(1)', 'tlsErrorDomain(1)', 'tlsClose()', 'tlsProtocol()',
        'function tlsCount() { return uint64 1 }',
        'function bad() { tlsCount() return uint64 0 } threadStart("bad")',
        'extern("tlsClose" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('tlsCount()', 'tlsUpgrade(1 "localhost")', 'tlsRead(1 2 3)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted Native-only TLS intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compile-time and interpreter restrictions'
    if ($Online) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTlsOnline.stl')
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTlsOnline.expected.txt')).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host 'PASS real validated TLS 1.2, raw encrypted write/read and cleanup'
        Test-Run 'ip=tcpResolve4("expired.badssl.com") s=tcpOpen() writeln tcpConnect(s ip 443) writeln tlsUpgrade(s "expired.badssl.com") writeln tlsCount() writeln tlsErrorDomain() writeln tlsError()>uint32 0' "1`n0`n0`n2`n1"
        Write-Host 'PASS expired certificate rejected'
    } else { Write-Host 'SKIP real public TLS tests (use -Online)' }
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
