param([Parameter(Mandatory=$true)][string]$AssemblyPath, [switch]$Online, [switch]$Online13)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-async-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
function Test-Run([string]$source,[string]$expected,[int]$exitCode=0) {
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
        if (!$p.WaitForExit(90000)) { throw 'Native IOCP test timeout.' }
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
    foreach ($name in @('NativeAsyncTcp','NativeAsyncUdp','NativeAsyncIpv6','NativeAsyncCancel','NativeAsyncSetup',
                         'NativeAsyncSetup6','NativeAsyncDatagrams','NativeAsyncDatagrams6','NativeAsyncTlsLocal')) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name+'.stl'))
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name+'.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        if ($name -eq 'NativeAsyncTlsLocal') {
            foreach ($accept in @('netAsyncTlsAccept','netAsyncTlsAccept13')) {
                $inbound = $source.Replace('netAsyncAttach(c)','netAsyncAttach(p)').Replace('netAsyncTlsUpgrade',$accept)
                Test-Run $inbound ($expected.Replace("`n4`n5`n","`n4`n11`n"))
            }
        }
        Write-Host "PASS $name"
    }

    Test-Run 'writeln netAsyncCount() writeln netAsyncOpCount() writeln netAsyncWait(0) writeln netAsyncError() writeln netAsyncCloseAll()' "0`n0`n0`n0`n0"
    Test-Run 's=tcpOpen() writeln netAsyncAttach(s) writeln tcpCount() writeln netAsyncCount() writeln netAsyncErrorDomain() writeln netAsyncError()>uint32 0' "0`n0`n0`n1`n1"
    Test-Run 's=tcpOpen() netAsyncAttach(s) tcpClose(s)' 'invalid or closed token' 2
    Test-Run 's=udpOpen() netAsyncAttach(s) udpClose(s)' 'invalid or closed token' 2
    Test-Run 'netAsyncClose(uint64 #D000000000000001)' 'invalid or closed token' 2
    Test-Run 'netAsyncStatus(uint64 #D800000000000001)' 'invalid or closed token' 2
    Test-Run 'netAsyncRecv(1 0)' 'receive capacity must be positive' 2
    Test-Run 'netAsyncRecv(1 1048577)' 'buffer exceeds 1 MiB' 2
    Test-Run 'p=memAlloc(1) netAsyncSend(1 p 2)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(1) memFree(p) netAsyncCopy(1 p 1)' 'address not in a live STL allocation' 2
    Write-Host 'PASS ownership transfer, error domains, stale tokens and checked buffers'

    # Multiple pending operations on a connected socket are canceled and
    # drained at implicit normal shutdown or by explicit netAsyncCloseAll.
    $prefix = 'ip=ipv4(127 0 0 1) l=tcpOpen() tcpBind(l ip 0) tcpListen(l 1) c=tcpOpen() tcpConnect(c ip tcpLocalPort(l)) p=tcpAccept(l) a=netAsyncAttach(p) b=netAsyncAttach(c) r=netAsyncRecv(a 16) q=netAsyncRecv(b 16) writeln netAsyncPending() '
    Test-Run $prefix "2"
    Test-Run ($prefix + 'writeln netAsyncCloseAll() writeln netAsyncPending() writeln netAsyncCount() writeln netAsyncOpCount()') "2`n2`n0`n0`n0"
    Test-Run ($prefix + 'netAsyncCloseAll() netAsyncStatus(r)') 'invalid or closed token' 2
    Write-Host 'PASS explicit and automatic close-all drain, stale operation tokens'

    Test-Run 'd=netAsyncResolve4("localhost") writeln netAsyncCancel(d) writeln netAsyncWait(10000)==d writeln netAsyncStatus(d) writeln netAsyncRelease(d)' "1`n1`n3`n1"
    Test-Run 'l=netAsyncListen4(ipv4(127 0 0 1) 0 2) a=netAsyncAccept(l) writeln netAsyncAccept(l) writeln netAsyncError() writeln netAsyncClose(l) writeln netAsyncCancel(a) writeln netAsyncWait(5000)==a writeln netAsyncStatus(a) writeln netAsyncRelease(a) writeln netAsyncClose(l)' "0`n4`n0`n1`n1`n3`n1`n1"
    Test-Run 'l=netAsyncListen4(ipv4(127 0 0 1) 0 2) a=netAsyncAccept(l) writeln netAsyncCloseAll() writeln netAsyncOpCount()' "2`n0"
    Write-Host 'PASS async DNS discard, accept cancellation and unclaimed socket cleanup'
    Test-Run 'p=memAlloc(23) netAsyncUdp6(p)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(24) memStore16(memSlice(p 18 2) uint16 1) netAsyncConnect6(p)' 'endpoint reserved word must be zero' 2
    Test-Run 'p=memAlloc(1) netAsyncSendTo4(1 p 2 0 1)' 'range exceeds allocation' 2
    Test-Run 'netAsyncRecvFrom(1 0)' 'receive capacity must be positive' 2
    Test-Run 's=netAsyncUdp4(ipv4(127 0 0 1) 0) ep=memAlloc(24) ipv6Endpoint("::1" 7 0 ep) writeln netAsyncSendTo6(s 0 0 ep) writeln netAsyncError() memFree(ep)' "0`n9"
    Write-Host 'PASS IPv6 range, reserved field and UDP family checks'
    Test-Run 'p=memAlloc(8) netAsyncWaitMany(p 2 0)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(8) netAsyncWaitMany(p 65 0)' 'count must be 1..64' 2
    Test-Run 'p=memAlloc(1) netAsyncTlsWrite(1 p 2)' 'range exceeds allocation' 2
    Test-Run 'netAsyncTlsRead(1 0)' 'receive capacity must be positive' 2
    Test-Run 's=tcpOpen() writeln tlsUpgrade13(s "bad/name") writeln tlsErrorDomain() writeln tcpCount()' "0`n4`n0"
    if ($Online -or $Online13) {
        $live = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeAsyncTlsOnline.stl')
        $want = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeAsyncTlsOnline.expected.txt')).Trim() -replace "`r`n","`n"
        if ($Online) {
            Test-Run $live $want
            Write-Host 'PASS async TLS 1.2 public request'
        }
        if ($Online13) {
            Test-Run ($live.Replace('netAsyncTlsUpgrade(', 'netAsyncTlsUpgrade13(')) ($want.Replace('2048','8192'))
            Write-Host 'PASS async TLS 1.3 public request'
        }
    }
    foreach ($bad in @(
        'netAsyncTlsAccept(1)', 'netAsyncTlsAccept13(1 2)', 'tlsUpgrade13(1)', 'netAsyncTlsUpgrade(1 2)', 'netAsyncTlsUpgrade13(1)', 'netAsyncTlsRead(1)',
        'netAsyncTlsWrite(1 2)', 'netAsyncTlsShutdown()', 'netAsyncTlsErrorDomain()', 'netAsyncWaitMany(1 2)',
        'netAsyncTlsSetTimeouts(1 2)', 'netAsyncTlsPending()', 'netAsyncTlsProtocol()',
        'netAsyncResolve6(1)', 'netAsyncAddress6(1)', 'netAsyncListen6(1)', 'netAsyncConnect6()',
        'netAsyncUdp4(1)', 'netAsyncUdp6()', 'netAsyncSendTo4(1 2 3 4)', 'netAsyncSendTo6(1 2 3)',
        'netAsyncRecvFrom(1)', 'netAsyncSender4()', 'netAsyncSenderPort()', 'netAsyncSender6(1)',
        'netAsyncResolve4(1)', 'netAsyncAccept()', 'netAsyncListen4(1 2)', 'netAsyncConnect4(1)',
        'netAsyncTake(1 2)', 'netAsyncAddress4()', 'netAsyncPort()',
        'netAsyncAttach()', 'netAsyncWait(1 2)', 'netAsyncSend(1 2)', 'netAsyncRecv(1)', 'netAsyncCopy(1 2)', 'netAsyncStatus()',
        'netAsyncPending(1)', 'netAsyncSend(1 "text" 2)',
        'function netAsyncCount() { return uint64 1 }',
        'function bad() { netAsyncCount() return uint64 0 } threadStart("bad")',
        'extern("netAsyncWait" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('netAsyncCount()', 'netAsyncAttach(1)', 'netAsyncWait(0)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted Native-only IOCP intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compile-time and interpreter restrictions'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
