param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-tcp-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native TCP test timeout.' }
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
    Test-Run 'function closeLocal() { tcpOpen() return tcpCloseAll() } a=tcpOpen() writeln threadJoin(threadStart("closeLocal")) writeln tcpCount() tcpClose(a)' "1`n1"
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTcpLoopback.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTcpLoopback.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS loopback client/server, ephemeral port, endpoint byte order, tracked buffers and EOF'

    # Winsock errors are recoverable, cached, and cleared by a successful socket operation.
    Test-Run 's=tcpOpen() writeln tcpPeerPort(s) writeln tcpError()>int32 0 writeln tcpPeerAddress(s) writeln tcpError()>int32 0 writeln tcpCount() writeln tcpClose(s) writeln tcpError()' "-1`n1`n-1`n1`n1`n1`n0"
    Test-Run 's=tcpOpen() p=memAlloc(1) writeln tcpReceive(s p 1) writeln tcpError()>int32 0 memFree(p) tcpClose(s)' "-1`n1"
    Test-Run 's=tcpOpen() tcpBind(s ipv4(127 0 0 1) 0) tcpListen(s 1) c=tcpOpen() tcpConnect(c ipv4(127 0 0 1) tcpLocalPort(s)) a=tcpAccept(s) tcpSetReceiveTimeout(a 50) p=memAlloc(1) writeln tcpReceive(a p 1) writeln tcpError()>int32 0 memFree(p)' "-1`n1"
    Test-Run 'i=0 while i<64 { tcpOpen() i=i+1 } writeln tcpCount() writeln tcpCloseAll() writeln tcpCount()' "64`n64`n0"
    Test-Run 'a=tcpOpen() tcpClose(a) b=tcpOpen() writeln a!=b writeln tcpCount()' "1`n1"
    Test-Run 'i=0 while i<65 { tcpOpen() i=i+1 }' 'limit of 64 live sockets' 2
    Test-Run 'a=tcpOpen() tcpClose(a) b=tcpOpen() tcpClose(a)' 'invalid or closed token' 2
    Test-Run 'tcpClose(0)' 'invalid or closed token' 2
    Test-Run 'a=eventCreate(1 0) tcpClose(a)' 'invalid or closed token' 2
    Test-Run 's=tcpOpen() syncPoll(s)' 'invalid or closed token' 2
    Test-Run 's=tcpOpen() p=memAlloc(1) tcpSend(s p 2)' 'range exceeds allocation' 2
    Test-Run 's=tcpOpen() p=memAlloc(1) memFree(p) tcpReceive(s p 1)' 'address not in a live STL allocation' 2
    Test-Run 's=tcpOpen() p=memAlloc(1) tcpSend(s p 0)' 'transfer length must be positive' 2
    Test-Run 's=tcpOpen() p=memAlloc(1) tcpReceive(s p uint32 2147483648)' 'transfer length exceeds INT_MAX' 2
    Test-Run 's=tcpOpen() tcpListen(s 0)' 'backlog must be positive' 2
    Test-Run 's=tcpOpen() tcpListen(s uint32 2147483648)' 'backlog exceeds INT_MAX' 2
    Test-Run 's=tcpOpen() tcpShutdown(s 3)' 'invalid direction' 2
    Test-Run 's=tcpOpen() tcpBind(s 0 uint32 65536)' 'integer overflow' 2
    Test-Run 'ipv4(uint16 256 0 0 1)' 'integer overflow' 2
    Write-Host 'PASS recoverable error cache, timeout, cleanup, capacity, stale tokens and range checks'

    foreach ($bad in @(
        'ipv4(1 2 3)', 'tcpOpen(1)', 'tcpBind(1 2)', 'tcpConnect(1 2 3 4)', 'tcpError(1)',
        'tcpListen(1)', 'tcpAccept()', 'tcpSend(1 2)', 'tcpReceive(1 2 3 4)',
        'tcpShutdown(1)', 'tcpLocalAddress()', 'tcpSetReceiveTimeout(1)', 'tcpSetSendTimeout(1 "x")',
        'tcpConnect(1 "localhost" 80)', 'tcpCloseAll(1)',
        'function tcpOpen() { return uint64 1 }',
        'extern("tcpSend" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('tcpOpen()', 'tcpCount()', 'ipv4(127 0 0 1)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted a Native-only TCP intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compile-time restrictions and interpreter rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
