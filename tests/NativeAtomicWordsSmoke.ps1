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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-atomic-words-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(10000)) { throw 'Native atomic test timeout.' }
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
    foreach ($width in @(8,16,32,64)) {
        $name = 'NativeAtomicWords' + $width
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.stl'))
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host "PASS $name"
    }
    Test-Run 'writeln atomicLoad64(0)' 'atomic: null address' 2
    Test-Run 'p=memAlloc(16) writeln atomicExchange16(ptrIndex(p 1 1) 2)' 'atomic: misaligned address' 2
    Test-Run 'p=memAlloc(16) writeln atomicFetchAdd32(ptrIndex(p 1 1) 2)' 'atomic: misaligned address' 2
    Test-Run 'p=memAlloc(16) writeln atomicCompareExchange64(ptrIndex(p 1 1) 0 1)' 'atomic: misaligned address' 2
    Test-Run 'p=memAlloc(8) atomicStore8(p uint16 256)' 'integer overflow' 2
    Test-Run 'p=memAlloc(8) atomicCompareExchange8(p 0 uint16 256)' 'integer overflow' 2
    Test-Run 'p=memAlloc(8) atomicFetchAdd8(p int8 -1)' 'integer overflow' 2
    Test-Run 'writeln bitPopCount8(uint16 256)' 'integer overflow' 2
    Test-Run 'writeln bitRotr64(1 int32 -1)' 'integer overflow' 2
    foreach ($bad in @(
        'atomicFence(1)', 'cpuPause(1)', 'atomicLoad8()', 'atomicFetchAnd32(1)',
        'atomicCompareExchange64(1 2)', 'atomicStore64(1 "x")',
        'atomicExchange16(1 float32 2)', 'bitClz32()', 'bitRotr16(1)',
        'bitRotl8(1 "x")', 'bitByteSwap64(float64 2)',
        'function atomicLoad8(x) { return x }',
        'extern("bitClz64" "kernel32.dll" "GetTickCount64" "uint64")',
        'function worker(x) { return atomicLoad64(x) } writeln parallelPair("worker" 1 2)'
    )) { Test-Rejected $bad }
    foreach ($snippet in @('writeln atomicLoad8(1)', 'atomicFence()', 'writeln bitPopCount64(1)')) {
        $result = Invoke-StlExecute -Service $service -Source $snippet -BaseDirectory $root -CurrentFile '<main>'
        if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
            throw "Interpreter accepted native-only intrinsic: $snippet"
        }
    }
    Write-Host 'PASS atomic guards, narrowing, arity, worker and native-only rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
