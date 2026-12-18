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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-sync-objects-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(30000)) { throw 'Native sync test timeout.' }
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
    foreach ($name in @('NativeSyncObjects','NativeSyncWorkers','NativeSyncAbandoned')) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.stl'))
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host "PASS $name"
    }
    Test-Run 'i=0 while i<64 { eventCreate(1 0) i=i+1 } writeln syncCount() writeln syncCloseAll() writeln syncCount()' "64`n64`n0"
    Test-Run 'i=0 while i<65 { mutexCreate() i=i+1 }' 'limit of 64 live objects' 2
    Test-Run 'a=eventCreate(1 0) syncClose(a) b=eventCreate(1 1) syncWait(a 0)' 'invalid or closed token' 2
    Test-Run 'a=mutexCreate() syncCloseAll() syncClose(a)' 'invalid or closed token' 2
    Test-Run 'syncPoll(1)' 'invalid or closed token' 2
    Test-Run 'syncPoll(uint64 18446744073709551615)' 'invalid or closed token' 2
    Test-Run 'a=mutexCreate() eventSet(a)' 'incompatible object kind' 2
    Test-Run 'a=eventCreate(1 0) semaphoreRelease(a 1)' 'incompatible object kind' 2
    Test-Run 'a=mutexCreate() mutexRelease(a)' 'caller does not own mutex' 2
    Test-Run 'a=semaphoreCreate(1 1) semaphoreRelease(a 1)' 'maximum exceeded' 2
    Test-Run 'semaphoreCreate(1 0)' 'maximum must be positive' 2
    Test-Run 'semaphoreCreate(2 1)' 'initial exceeds maximum' 2
    Test-Run 'semaphoreCreate(0 uint32 2147483648)' 'maximum exceeds LONG' 2
    Test-Run 'a=semaphoreCreate(0 1) semaphoreRelease(a 0)' 'count must be positive' 2
    Test-Run 'a=semaphoreCreate(0 1) semaphoreRelease(a uint32 2147483648)' 'count exceeds LONG' 2
    Test-Run 'eventCreate(uint8 2 0)' 'integer overflow' 2
    Test-Run 'a=eventCreate(1 0) syncWait(a uint64 4294967296)' 'integer overflow' 2
    $worker = 'function idle() { return uint64 0 } '
    Test-Run ($worker + 'a=threadStart("idle") eventCreate(1 0)') 'create/close requires all threads joined' 2
    Test-Run ($worker + 'a=mutexCreate() t=threadStart("idle") syncClose(a)') 'create/close requires all threads joined' 2
    Test-Run ($worker + 'a=eventCreate(1 0) t=threadStart("idle") syncCloseAll()') 'create/close requires all threads joined' 2
    Test-Run ($worker + 't=threadStart("idle") syncPoll(t)') 'invalid or closed token' 2
    Test-Run 'a=eventCreate(1 0) threadJoin(a)' 'invalid or consumed token' 2
    # The shared lookup is CRT-free; the worker guard must route to Win32.
    Test-Run 'function invalid() { syncPoll(0) return uint64 1 } threadStart("invalid")' 'invalid or closed token' 2
    Write-Host 'PASS lifetime, namespace, invalid values, capacity and worker error path'

    foreach ($bad in @(
        'eventCreate()', 'eventSet()', 'syncWait(1)', 'syncPoll(1 2)', 'syncCount(0)',
        'mutexCreate(1)', 'semaphoreCreate(0 "x")', 'semaphoreRelease(1)',
        'clockTicks(1)', 'clockFrequency(1)', 'eventCreate(float32 1 0)',
        'function bad() { eventCreate(1 0) return uint64 1 } threadStart("bad")',
        'function bad(x) { syncClose(x) return x } threadStart("bad" 1)',
        'function bad() { syncCount() return uint64 1 } threadStart("bad")',
        'function bad() { syncCloseAll() return uint64 1 } threadStart("bad")',
        'function bad(x) { syncPoll(x) return x } writeln parallelPair("bad" 1 2)',
        'function syncWait(x y) { return x }',
        'extern("clockTicks" "kernel32.dll" "GetTickCount64" "uint64")'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('eventCreate(1 0)', 'syncPoll(1)', 'clockTicks()', 'mutexCreate()')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted a Native-only sync/clock intrinsic: $snippet"
        }
    }
    Write-Host 'PASS reservation, arity, worker restrictions and interpreter rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
