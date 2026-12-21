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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-ipv6-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native IPv6 test timeout.' }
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
    Test-Run 'function v6() { s=udpOpen6() p=threadNetBuffer() atomicStore8(p+uint64 15 1) if udpBind6(s p) { return uint64 netFamily(s) } return uint64 0 } writeln threadJoin(threadStart("v6"))' "6"
    foreach ($name in @('NativeIpv6Tcp','NativeIpv6Udp','NativeIpv6DualStack')) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.stl'))
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host "PASS $name"
    }
    Test-Run 's=tcpOpen6() tcpBind(s ipv4(127 0 0 1) 0)' 'incompatible address family' 2
    Test-Run 's=tcpOpen() p=memAlloc(24) ipv6Endpoint("::1" 0 0 p) tcpBind6(s p)' 'incompatible address family' 2
    Test-Run 's=tcpOpen6() tcpLocalAddress(s)' 'incompatible address family' 2
    Test-Run 's=udpOpen6() p=memAlloc(1) udpReceiveFrom(s p 1)' 'incompatible address family' 2
    Test-Run 's=udpOpen() p=memAlloc(1) udpReceiveFrom6(s p 1)' 'incompatible address family' 2
    Test-Run 's=udpOpen6() udpSetBroadcast(s 1)' 'incompatible address family' 2
    Test-Run 's=tcpOpen() netSetV6Only(s 0)' 'incompatible address family' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) tcpBind6(s p)' 'incompatible socket kind' 2
    Test-Run 'p=memAlloc(23) ipv6Endpoint("::1" 0 0 p)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(24) memFree(p) ipv6Text(p)' 'address not in a live STL allocation' 2
    Test-Run 'p=memAlloc(47) netResolve6("::1" p 2)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(24) netResolve6("::1" p 0)' 'count must be 1..64' 2
    Test-Run 'p=memAlloc(24) netResolve6("::1" p 65)' 'count must be 1..64' 2
    Test-Run 'p=memAlloc(24) ipv6Endpoint("::1" uint32 65536 0 p)' 'integer overflow' 2
    Test-Run 'p=memAlloc(24) ipv6Endpoint("::1" 0 0 p) memStore16(memSlice(p 18 2) uint16 1) s=tcpOpen6() tcpBind6(s p)' 'reserved word must be zero' 2
    Test-Run 's=tcpOpen6() p=memAlloc(24) ipv6Endpoint("::1" 1234 42 p) writeln tcpPeerEndpoint6(s p) writeln tcpError()>int32 0 writeln memLoad32(memSlice(p 20 4))' "0`n1`n42"
    Test-Run 's=udpOpen6() udpClose(s) netFamily(s)' 'invalid or closed token' 2
    Test-Run 'i=0 while i<32 { tcpOpen() udpOpen6() i=i+1 } writeln tcpCount() writeln udpCount() writeln udpCloseAll() writeln tcpCloseAll()' "32`n32`n32`n32"
    Test-Run 'i=0 while i<32 { tcpOpen6() udpOpen() i=i+1 } udpOpen6()' 'limit of 64 live sockets' 2
    Write-Host 'PASS address families, checked endpoint buffers, errors, stale tokens, shared capacity'
    foreach ($bad in @(
        'ipv6Endpoint("::1" 0 0)', 'ipv6Endpoint(1 0 0 1)', 'ipv6Text()', 'netResolve6(1 2 3)',
        'tcpOpen6(1)', 'tcpBind6(1)', 'udpSendTo6(1 2 3)', 'netFamily()',
        'function ipv6Text(x) { return x }',
        'extern("netFamily" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('tcpOpen6()', 'ipv6Text(1)', 'netResolve6("::1" 1 1)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted a Native-only IPv6 intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compile-time restrictions and interpreter rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
