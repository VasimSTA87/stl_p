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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-tcp-ready-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native TCP readiness test timeout.' }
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
    Test-Run 'function pollWorker() { s=tcpOpen() tcpBind(s ipv4(127 0 0 1) 0) tcpListen(s 1) p=threadNetBuffer() atomicStore64(p s) atomicStore32(p+uint64 8 1) return uint64 tcpPollMany(p 1 0) } writeln threadJoin(threadStart("pollWorker"))' "0"
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTcpReady.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeTcpReady.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS numeric resolver, nonblocking connect, readiness, pending bytes, socket options and EOF'

    # Output mask is overwritten on timeout and input fields are preserved.
    Test-Run 's=tcpOpen() tcpBind(s ipv4(127 0 0 1) 0) tcpListen(s 1) p=memAlloc(16) memStore64(p s) memStore32(memSlice(p 8 4) uint32 1) memStore32(memSlice(p 12 4) uint32 7) writeln tcpPollMany(p 1 5) writeln memLoad32(memSlice(p 12 4)) writeln memLoad64(p)==s writeln memLoad32(memSlice(p 8 4)) memFree(p)' "0`n0`n1`n1"
    # Infinite wait is deterministic because this connected socket is already writable.
    Test-Run 's=tcpOpen() tcpBind(s ipv4(127 0 0 1) 0) tcpListen(s 1) c=tcpOpen() tcpConnect(c ipv4(127 0 0 1) tcpLocalPort(s)) a=tcpAccept(s) writeln tcpPoll(c 2 uint32 4294967295) writeln tcpSocketError(c)' "2`n0"
    Test-Run 's=tcpOpen() tcpPoll(s 0 0)' 'mask must be 1..7' 2
    Test-Run 's=tcpOpen() tcpPoll(s 8 0)' 'mask must be 1..7' 2
    Test-Run 's=tcpOpen() tcpClose(s) tcpPoll(s 1 0)' 'invalid or closed token' 2
    Test-Run 's=tcpOpen() tcpSetBlocking(s uint8 2)' 'integer overflow' 2
    Test-Run 's=tcpOpen() tcpSetNoDelay(s uint8 2)' 'integer overflow' 2
    Test-Run 'p=memAlloc(16) tcpPollMany(p 0 0)' 'count must be 1..64' 2
    Test-Run 'p=memAlloc(16) tcpPollMany(p 65 0)' 'count must be 1..64' 2
    Test-Run 'p=memAlloc(16) tcpPollMany(p 2 0)' 'range exceeds allocation' 2
    Test-Run 's=tcpOpen() p=memAlloc(16) memStore64(p s) memStore32(memSlice(p 8 4) uint32 256) tcpPollMany(p 1 0)' 'mask must be 1..7' 2
    Test-Run 's=tcpOpen() p=memAlloc(32) memStore64(p s) memStore32(memSlice(p 8 4) uint32 1) memStore64(memSlice(p 16 8) s) memStore32(memSlice(p 24 4) uint32 2) tcpPollMany(p 2 0)' 'duplicate token' 2
    Test-Run 'p=memAlloc(4) tcpResolveAll4("127.0.0.1" p 2)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(4) tcpResolveAll4("127.0.0.1" p 0)' 'count must be 1..64' 2
    Test-Run 'p=memAlloc(4) tcpResolveAll4("127.0.0.1" p 65)' 'count must be 1..64' 2
    Write-Host 'PASS poll timeout/infinite wait, duplicate/stale token, mask, bounds and resolver capacity checks'

    foreach ($bad in @(
        'tcpPoll(1 2)', 'tcpPollMany(1 2)', 'tcpSetBlocking(1)', 'tcpPendingBytes()',
        'tcpSocketError(1 2)', 'tcpResolve4(1)', 'tcpResolveAll4("localhost" 1)',
        'function bad() { tcpResolve4("localhost") return uint64 1 } threadStart("bad")',
        'function tcpPoll(x y z) { return x }',
        'extern("tcpResolve4" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('tcpPoll(1 2 0)', 'tcpResolve4("localhost")', 'tcpSetBlocking(1 0)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted a Native-only TCP readiness intrinsic: $snippet"
        }
    }
    Write-Host 'PASS native-only, arity, reserved names and worker restrictions'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
