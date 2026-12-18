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

    $worker = 'function worker() { return uint64 7 } '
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
        'function worker(x) { memAlloc(8) return x } threadStart("worker" 1)',
        'function worker(x) { memFree(x) return x } threadStart("worker" 1)',
        'function worker(x) { gcCollect() return x } threadStart("worker" 1)',
        'function worker(x) { threadCount() return x } threadStart("worker" 1)',
        'function worker(x) { threadStart("worker" x) return x } threadStart("worker" 1)',
        'function inner(x) { return x } function worker(x) { return inner(x) } threadStart("worker" 1)',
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
