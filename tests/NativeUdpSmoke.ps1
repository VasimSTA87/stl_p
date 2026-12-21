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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-udp-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native UDP test timeout.' }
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
    Test-Run 'function one() { return udpOpen() } a=threadStart("one") b=threadStart("one") writeln threadJoin(a)!=threadJoin(b) writeln udpCount()' "1`n0"
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeUdp.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeUdp.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS UDP loopback, empty datagrams, truncation, endpoint tracking, connected UDP and mixed readiness'

    Test-Run 's=udpOpen() udpBind(s ipv4(127 0 0 1) 0) udpSetReceiveTimeout(s 50) p=memAlloc(1) writeln udpReceiveFrom(s p 1) writeln udpError()>int32 0 memFree(p)' "-1`n1"
    Test-Run 'a=udpOpen() udpClose(a) b=udpOpen() writeln a!=b writeln udpCount()' "1`n1"
    Test-Run 'i=0 while i<32 { tcpOpen() udpOpen() i=i+1 } writeln tcpCount() writeln udpCount() writeln udpCloseAll() writeln tcpCount() writeln udpCount() writeln tcpCloseAll()' "32`n32`n32`n32`n0`n32"
    Test-Run 'i=0 while i<32 { tcpOpen() udpOpen() i=i+1 } udpOpen()' 'limit of 64 live sockets' 2
    Test-Run 'a=udpOpen() udpClose(a) b=udpOpen() udpClose(a)' 'invalid or closed token' 2
    Test-Run 'a=udpOpen() tcpClose(a)' 'incompatible socket kind' 2
    Test-Run 'a=tcpOpen() udpClose(a)' 'incompatible socket kind' 2
    Test-Run 'a=udpOpen() tcpPoll(a 1 0)' 'incompatible socket kind' 2
    Test-Run 'a=tcpOpen() udpPoll(a 1 0)' 'incompatible socket kind' 2
    Test-Run 'a=udpOpen() p=memAlloc(16) memStore64(p a) memStore32(memSlice(p 8 4) uint32 1) tcpPollMany(p 1 0)' 'incompatible socket kind' 2
    Test-Run 'a=tcpOpen() p=memAlloc(16) memStore64(p a) memStore32(memSlice(p 8 4) uint32 1) udpPollMany(p 1 0)' 'incompatible socket kind' 2
    Test-Run 'a=udpOpen() p=memAlloc(16) memStore64(p a) memStore32(memSlice(p 8 4) uint32 0) netPollMany(p 1 0)' 'mask must be 1..7' 2
    Test-Run 'a=udpOpen() p=memAlloc(32) memStore64(p a) memStore32(memSlice(p 8 4) uint32 1) memStore64(memSlice(p 16 8) a) memStore32(memSlice(p 24 4) uint32 2) netPollMany(p 2 0)' 'duplicate token' 2
    Test-Run 'a=udpOpen() p=memAlloc(1) udpSendTo(a p 2 0 0)' 'range exceeds allocation' 2
    Test-Run 'a=udpOpen() p=memAlloc(1) udpReceiveFrom(a p 0)' 'receive length must be positive' 2
    Test-Run 'a=udpOpen() p=memAlloc(1) udpSendTo(a p 65508 0 0)' 'length exceeds 65507' 2
    Test-Run 'a=udpOpen() p=memAlloc(1) memFree(p) udpSendTo(a p 0 0 0)' 'address not in a live STL allocation' 2
    Test-Run 'a=udpOpen() udpSetBroadcast(a uint8 2)' 'integer overflow' 2
    Test-Run 'a=udpOpen() udpBind(a 0 uint32 65536)' 'integer overflow' 2
    Write-Host 'PASS timeouts, shared capacity, selective close, stale/wrong kind, duplicate records and bounds'

    foreach ($bad in @(
        'udpOpen(1)', 'udpSendTo(1 2 3 4)', 'udpReceiveFrom(1 2)', 'udpSenderPort()', 'udpError(1)',
        'udpBind(1 "localhost" 80)', 'udpSetBroadcast(1 "yes")', 'netPollMany(1 2)',
        'function udpOpen() { return uint64 1 }',
        'extern("udpSendTo" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('udpOpen()', 'udpCount()', 'udpSenderPort(1)', 'netPollMany(1 1 0)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted a Native-only UDP intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compile-time restrictions and interpreter rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
