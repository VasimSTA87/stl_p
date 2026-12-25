param([Parameter(Mandatory=$true)][string]$AssemblyPath, [string]$IPv4Interface, [uint32]$IPv6Interface = 0)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-multicast-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native multicast test timeout.' }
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
    Test-Run 'function ttl() { s=udpOpen() udpSetMulticastTtl4(s 7) return uint64 udpMulticastTtl4(s) } writeln threadJoin(threadStart("ttl"))' "7"
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeMulticastOptions.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeMulticastOptions.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS IPv4/IPv6 option round-trips, reuse/exclusive, error cache and cleanup'

    Test-Run 's=udpOpen() udpJoin4(s ipv4(127 0 0 1) 0)' 'IPv4 group must be in 224.0.0.0/4' 2
    Test-Run 's=udpOpen() udpLeave4(s ipv4(240 0 0 1) 0)' 'IPv4 group must be in 224.0.0.0/4' 2
    Test-Run 's=udpOpen() udpJoinSource4(s ipv4(239 255 1 2) 0 0)' 'IPv4 source must be unicast' 2
    Test-Run 's=udpOpen() udpBlockSource4(s ipv4(239 255 1 2) ipv4(224 1 1 1) 0)' 'IPv4 source must be unicast' 2
    Test-Run 's=udpOpen6() udpJoin4(s ipv4(239 255 1 2) 0)' 'incompatible address family' 2
    Test-Run 's=tcpOpen() udpJoin4(s ipv4(239 255 1 2) 0)' 'incompatible socket kind' 2
    Test-Run 's=udpOpen6() udpSetMulticastTtl4(s 1)' 'incompatible address family' 2
    Test-Run 's=udpOpen() udpMulticastHops6(s)' 'incompatible address family' 2
    Test-Run 's=tcpOpen() udpSetReuseAddress(s 1)' 'incompatible socket kind' 2
    Test-Run 's=udpOpen() udpSetMulticastTtl4(s 256)' 'integer overflow' 2
    Test-Run 's=udpOpen() udpSetMulticastLoop4(s 2)' 'integer overflow' 2
    Test-Run 's=udpOpen6() p=memAlloc(23) udpJoin6(s p)' 'range exceeds allocation' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) memFree(p) udpLeave6(s p)' 'address not in a live STL allocation' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) ipv6Endpoint("::1" 0 0 p) udpJoin6(s p)' 'IPv6 group must start with ff' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) ipv6Endpoint("ff02::26" 0 1 p) memStore16(memSlice(p 18 2) uint16 1) udpJoin6(s p)' 'reserved word must be zero' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) q=memAlloc(23) ipv6Endpoint("ff02::26" 0 1 p) udpJoinSource6(s p q)' 'range exceeds allocation' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) q=memAlloc(24) ipv6Endpoint("ff02::26" 0 1 p) ipv6Endpoint("ff02::1" 0 1 q) udpBlockSource6(s p q)' 'IPv6 source must be unicast' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) q=memAlloc(24) ipv6Endpoint("ff02::26" 0 1 p) ipv6Endpoint("::" 0 0 q) udpLeaveSource6(s p q)' 'IPv6 source must be unicast' 2
    Test-Run 's=udpOpen6() p=memAlloc(24) q=memAlloc(24) ipv6Endpoint("ff02::26" 0 1 p) ipv6Endpoint("fe80::1" 0 2 q) udpUnblockSource6(s p q)' 'IPv6 source scope must match group interface' 2
    Test-Run 's=udpOpen() udpClose(s) udpMulticastLoop4(s)' 'invalid or closed token' 2
    Test-Run 's=httpsOpen("localhost" 443 "GET" "/") udpMulticastTtl4(s)' 'invalid or closed token' 2
    Write-Host 'PASS group/source/family/protocol/range/scope/stale-token checks'
    foreach ($bad in @(
        'udpJoin4(1 2)', 'udpJoin6(1)', 'udpJoinSource4(1 2 3)', 'udpJoinSource6(1 2)',
        'udpSetMulticastTtl4(1 "bad")', 'udpMulticastLoop6(1 2)', 'udpSetReuseAddress(1)',
        'function udpMulticastLoop6(x) { return x }',
        'extern("udpReuseAddress" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('udpJoin4(1 2 3)', 'udpSetMulticastHops6(1 2)', 'udpReuseAddress(1)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted Native-only intrinsic: $snippet"
        }
    }
    Write-Host 'PASS compiler and interpreter restrictions'

    # Real multicast is opt-in: the selected NIC, driver and local firewall
    # must support multicast. Only local, TTL=0 datagrams are exchanged.
    if ($IPv4Interface) {
        $ip = [Net.IPAddress]::Parse($IPv4Interface)
        if ($ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork) { throw 'IPv4Interface must be a local IPv4 address.' }
        $literal = 'ipv4(' + ($ip.GetAddressBytes() -join ' ') + ')'
        $source = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeMulticastLocal4.stl')).Replace('ipv4(127 0 0 1)',$literal)
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeMulticastLocal4.expected.txt')).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host 'PASS real IPv4 multicast and source-specific membership'
    } else { Write-Host 'SKIP real IPv4 multicast (pass -IPv4Interface LOCAL_ADDRESS)' }
    if ($IPv6Interface -ne 0) {
        $source = 's=udpOpen6() p=memAlloc(24) writeln ipv6Endpoint("::" 0 0 p) writeln udpBind6(s p) writeln udpSetMulticastInterface6(s '+$IPv6Interface+') writeln udpMulticastInterface6(s)==int64 '+$IPv6Interface+' writeln ipv6Endpoint("ff02::26:2718" 0 '+$IPv6Interface+' p) writeln udpJoin6(s p) writeln udpLeave6(s p) writeln udpClose(s) memFree(p)'
        Test-Run $source "1`n1`n1`n1`n1`n1`n1`n1"
        Write-Host 'PASS real scoped IPv6 membership'
    } else { Write-Host 'SKIP real IPv6 membership (pass -IPv6Interface INDEX)' }
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
