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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-threads-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native thread test timeout.' }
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
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeThreads.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeThreads.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS dedicated threads, wait, exact results, owner GC, atomic sharing and token reuse'

    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeGcControl.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeGcControl.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Test-Run 'writeln gcThreshold() writeln gcSetThreshold(262144) writeln gcThreshold() writeln gcSetThreshold(8388608)' "8388608`n8388608`n262144`n262144"
    Test-Run 'writeln gcRequest() a=newArray(uint8 1 2) writeln gcCompleted() writeln gcBudgetBytes() writeln a[1]' "1`n1`n131072`n2"
    Test-Run 'gcRequest() gcCollect() writeln gcCompleted() writeln gcPoll() writeln gcBudgetBytes()' "1`n0`n0"
    Test-Run 'function issue() { t=gcRequest() if gcPending() { return gcRequested() } return gcCompleted() } a=threadStart("issue") writeln threadJoin(a) writeln gcCompleted()' "1`n1"
    Test-Run 'function dropArray() { a=newArray(uint8 1 2) return 0 } dropArray() gcCollect() writeln gcLastFreedBytes()>uint64 0 writeln gcFreedBytes()>=gcLastFreedBytes()' "1`n1"
    Test-Run 'writeln gcEnabled() writeln gcDisable() writeln gcDisable() writeln gcEnabled() writeln gcEnable() writeln gcEnable() writeln gcEnabled()' "1`n1`n0`n0`n0`n1`n1"
    Test-Run 'gcDisable() gcSetThreshold(131072) a=newArray(uint8 1 2) gcRequest() b=newArray(uint8 3 4) writeln gcCollections() writeln gcPending() writeln gcPoll() gcCollect() writeln gcCollections() writeln gcEnabled() writeln a[1] writeln b[1]' "0`n1`n1`n2`n0`n2`n4"
    Test-Run 'function ask() { if gcEnabled() { return uint64 0 } return gcRequest() } function job() { return ask() } gcDisable() t=threadStart("job") writeln threadJoin(t) writeln gcPending() gcEnable() writeln gcPending() a=newArray(uint8 1 2) writeln gcCompleted()' "1`n1`n1`n1"
    Test-Run 'function twice(x) { return x+x } function plusOne(x) { return twice(x)+uint64 1 } function job(x) { return plusOne(x) } writeln twice(uint64 21) writeln threadJoin(threadStart("job" 20))' "42`n41"
    Test-Run 'function localRead(x) { p=memAlloc(8) memStore64(p x) return memLoad64(p) } function job(x) { return localRead(x) } writeln threadJoin(threadStart("job" 42)) writeln memLiveCount()' "42`n0"
    Test-Run 'gcSetThreshold(131071)' 'threshold below 128 KiB' 2
    Test-Run 'gcSetThreshold(67108865)' 'threshold above 64 MiB' 2
    foreach ($bad in @('gcRequest(1)', 'gcDisable(1)', 'gcEnable(1)', 'gcEnabled(1)',
        'function bad() { gcDisable() return uint64 1 } threadStart("bad")',
        'function hidden() { gcEnable() return uint64 1 } function bad() { return hidden() } threadStart("bad")',
        'function cycle(x) { return cycle(x) } threadStart("cycle" 1)',
        'function one(x) { return two(x) } function two(x) { return one(x) } threadStart("one" 1)',
        'function helper(x) { return x } function bad() { return helper() } threadStart("bad")', 'gcPoll(1)', 'gcSetThreshold()', 'gcCompleted(1)',
        'function gcRequest() { return uint64 1 }',
        'function bad() { gcPoll() return uint64 1 } threadStart("bad")',
        'function bad() { gcSetThreshold(262144) return uint64 1 } threadStart("bad")',
        'function bad() { return gcLiveObjects() } threadStart("bad")')) { Test-Rejected $bad }
    Write-Host 'PASS GC tickets, polling, thresholds, telemetry, live roots and worker restrictions'

    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeSharedMemory.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeSharedMemory.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Test-Run 'h=sharedAlloc(8) sharedRelease(h) t=sharedAlloc(8) writeln sharedValid(h) writeln sharedValid(t) writeln sharedRetain(h)' "0`n1`n0"
    Test-Run 'h=sharedAlloc(8) writeln sharedFill(h 0 255 8) writeln sharedFetchAdd8(h 7 1) writeln sharedLoad8(h 7) writeln sharedLoad16(h 1) writeln sharedLoad32(h 3)' "8`n255`n0`n65535`n4294967295"
    Test-Run 'function publish() { h=sharedAlloc(8) sharedStore64(h 0 42) return h } h=threadJoin(threadStart("publish")) writeln sharedLoad64(h 0) writeln sharedRelease(h)' "42`n1"
    Test-Run 'h=sharedAlloc(4) sharedStore32(h 1 1)' 'shared: invalid handle or range' 2
    Test-Run 'h=sharedAlloc(8) sharedRelease(h) sharedLoad64(h 0)' 'shared: invalid handle or range' 2
    Test-Run 'h=sharedAlloc(8) sharedCopy(h 0 h 7 2)' 'shared: invalid handle or range' 2
    Test-Run 'h=sharedAlloc(1) sharedStore8(h 0 uint16 256)' 'integer overflow' 2
    Test-Rejected 'sharedLoad64(1)'
    Test-Rejected 'sharedCompareExchange32(1 0 42)'
    Test-Rejected 'sharedRelease("not a handle")'
    Test-Rejected 'function sharedAlloc(n) { return n }'
    Write-Host 'PASS shared memory handles, concurrent additions, bounds, lifetime and GC isolation'

    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeWorkerMemory.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeWorkerMemory.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Test-Run 'function outside(p) { memFree(p) return uint64 0 } p=memAlloc(8) threadStart("outside" p)' 'worker heap requires a live allocation base' 2
    Test-Run 'function bad() { p=memAlloc(8) memFree(p) memFree(p) return uint64 0 } threadStart("bad")' 'worker heap requires a live allocation base' 2
    Test-Run 'function bad() { p=memAlloc(7) return memLoad64(p) } threadStart("bad")' 'worker memory range invalid' 2
    Test-Run 'function bad() { p=memAlloc(8) memStore16(p+uint64 7 42) return p } threadStart("bad")' 'worker memory range invalid' 2
    Test-Run 'function bad() { p=memAlloc(8) return memSlice(p uint64 18446744073709551615 1) } threadStart("bad")' 'worker memory range invalid' 2
    Test-Run 'function bad() { memFree(threadNetBuffer()) return uint64 1 } threadStart("bad")' 'worker heap requires a live allocation base' 2
    Test-Run 'function bad() { return memAlloc(67108865) } threadStart("bad")' 'worker heap allocation failed' 2
    Test-Run 'function local() { p=memAlloc(8) memStore64(p 42) return memLoad64(p) } writeln threadJoin(threadStart("local")) writeln memLiveCount()' "42`n0"
    Test-Run 'function borrow() { p=threadNetBuffer() memStore8(p 123) q=memClone(p 1) return uint64 memLoad8(q) } writeln threadJoin(threadStart("borrow"))' '123'
    Write-Host 'PASS per-worker memory, owner GC, checked access, ownership and cleanup'

    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeThreadNetwork.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeThreadNetwork.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Test-Run 'function take(x) { s=tcpOpen() tcpClose(x) return s } a=tcpOpen() threadJoin(threadStart("take" a))' 'invalid or closed token' 2
    Test-Run 'function stale() { return tcpOpen() } a=threadJoin(threadStart("stale")) b=tcpOpen() tcpClose(a)' 'invalid or closed token' 2
    Test-Run 'function big() { s=tcpOpen() tcpSend(s threadNetBuffer()+uint64 65535 2) return uint64 0 } threadStart("big")' 'range exceeds threadNetBuffer' 2
    Test-Run 'function outside(x) { s=udpOpen() udpReceive(s x 1) return x } p=memAlloc(1) threadStart("outside" p)' 'expected an address inside threadNetBuffer' 2
    Test-Run 'function full() { i=uint64 0 while i<uint64 64 { udpOpen() i=i+uint64 1 } return udpCount() } a=threadStart("full") b=threadStart("full") writeln threadJoin(a) writeln threadJoin(b) writeln udpCount()' "64`n64`n0"
    Test-Run 'function cached() { s=udpOpen() udpBind(s ipv4(127 0 0 1) 0) udpSetBlocking(s 0) udpReceiveFrom(s threadNetBuffer() 1) return uint64 udpError() } writeln threadJoin(threadStart("cached")) writeln udpError()' "10035`n0"
    Test-Rejected 'threadNetBuffer()'
    Test-Rejected 'threadNetCapacity()'
    Test-Rejected 'function bad() { return threadNetBuffer(1) } threadStart("bad")'
    Write-Host 'PASS worker TCP/UDP, private ranges, tokens, error cache, capacity and automatic close'

    $worker = 'function worker() { return uint64 7 } '
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeThreadGroup.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeThreadGroup.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Test-Run ($worker + 'i=0 while i<64 { threadStart("worker") i=i+1 } writeln threadWaitAll(10000) writeln threadCount() total=uint64 0 while threadCount()>uint64 0 { t=threadReadyAny() total=total+threadJoin(t) } writeln total writeln threadCount()') "1`n64`n448`n0"
    Test-Run ($worker + 'a=threadStart("worker") b=threadStart("worker") threadJoin(a) writeln threadWaitAny(10000)==b c=threadStart("worker") threadJoin(b) writeln threadWaitAny(10000)==c writeln threadJoinAll()') "1`n1`n1"
    Test-Run ($worker + 't=threadStart("worker") threadJoin(t) threadResult(t)') 'invalid or consumed token' 2
    Test-Run 'threadWaitAny(uint64 4294967296)' 'integer overflow' 2
    Test-Run 'threadWaitAll(int32 -1)' 'integer overflow' 2
    foreach ($bad in @('threadReadyAny(0)', 'threadReadyAll(1)', 'threadWaitAll()', 'threadWaitAny(0 0)', 'threadResult()',
        'function threadResult(x) { return x }',
        'function bad() { return threadReadyAny() } threadStart("bad")',
        'function bad(x) { return threadResult(x) } threadStart("bad" 1)')) { Test-Rejected $bad }
    Write-Host 'PASS thread groups, exact results, timeouts, sparse and full registry'

    Test-Run ($worker + 'i=0 while i<64 { threadStart("worker") i=i+1 } writeln threadCount() writeln threadJoinAll() writeln threadCount()') "64`n64`n0"
    Test-Run ($worker + 'i=0 while i<65 { threadStart("worker") i=i+1 }') 'limit of 64 unjoined workers' 2
    Test-Run ($worker + 'a=threadStart("worker") threadJoin(a) threadJoin(a)') 'invalid or consumed token' 2
    Test-Run ($worker + 'a=threadStart("worker") threadJoin(a) b=threadStart("worker") threadReady(a)') 'invalid or consumed token' 2
    Test-Run ($worker + 'a=threadStart("worker") threadJoinAll() threadWait(a 0)') 'invalid or consumed token' 2
    Test-Run 'threadJoin(0)' 'invalid or consumed token' 2
    Test-Run 'threadReady(uint64 18446744073709551615)' 'invalid or consumed token' 2
    Test-Run 'threadSleep(60001)' 'milliseconds must be 0..60000' 2
    Test-Run ($worker + 'a=threadStart("worker") threadWait(a uint64 4294967296)') 'integer overflow' 2
    Test-Run ($worker + 'a=threadStart("worker") threadWait(a int32 -1)') 'integer overflow' 2

    # A deliberately delayed worker failure also tests normal-main auto-join:
    # if main returned without waiting, the worker could never report it.
    Test-Run 'function broken() { threadSleep(150) atomicLoad64(0) return uint64 0 } threadStart("broken")' 'atomic: null address' 2
    Write-Host 'PASS limit, cleanup, stale token rejection, guards and automatic shutdown wait'

    foreach ($bad in @(
        'threadStart()', 'threadStart("missing")', 'threadStart("missing" 1 2 3 4 5)',
        ($worker + 'name="worker" threadStart(name)'), ($worker + 'writeln threadStart("worker" 1)'),
        'threadJoin()', 'threadWait(1)', 'threadReady(1 2)', 'threadId(0)', 'threadCount(1)',
        'threadSleep(float32 2)',
        'function worker() { return 1 } threadStart("worker")',
        'function worker() { if 1 { return uint64 1 } } threadStart("worker")',
        'function worker(x) { return x } threadStart("worker" "text")',
        'function worker(x) { writeln x return x } threadStart("worker" 1)',
        'function worker(x) { memAlloc() return x } threadStart("worker" 1)',
        'function worker(x) { memFree(x x) return x } threadStart("worker" 1)',
        'function worker(x) { gcCollect() return x } threadStart("worker" 1)',
        'function worker(x) { threadCount() return x } threadStart("worker" 1)',
        'function worker(x) { threadStart("worker" x) return x } threadStart("worker" 1)',
        'function inner(x) { writeln x return x } function worker(x) { return inner(x) } threadStart("worker" 1)',
        'function worker(x) { a = newArray(1 2) return x } threadStart("worker" 1)',
        'function worker(x) { return uint64 "text" } threadStart("worker" 1)',
        'function worker(x) { threadSleep(0) return x } writeln parallelPair("worker" 1 2)',
        'function threadStart(x) { return x }',
        'extern("threadJoin" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('threadStart("worker")', 'threadCount()', 'writeln threadId()', 'threadSleep(0)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted native-only thread intrinsic: $snippet"
        }
    }
    Write-Host 'PASS worker isolation, exact interface, reserved names and interpreter rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
