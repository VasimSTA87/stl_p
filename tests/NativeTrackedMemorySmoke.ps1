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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-tracked-memory-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(10000)) { throw 'Native tracked memory test timeout.' }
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
    foreach ($name in @('NativeTrackedMemory','NativeRawStructures','NativeArrayMemory','NativeCompositeLayouts','NativeBinaryFiles','NativeBinaryMemory','NativeMemoryRegression')) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.stl'))
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host "PASS $name"
    }
    Test-Run 'p=memAlloc(8) memFree(p) memFree(p)' 'not a live STL allocation' 2
    Test-Run 'p=memAlloc(8) memFree(ptrIndex(p 1 1))' 'allocation base required' 2
    Test-Run 'memFree(1)' 'not a live STL allocation' 2
    Test-Run 'p=memAlloc(8) memRealloc(ptrIndex(p 1 1) 2)' 'allocation base required' 2
    Test-Run 'p=memAlloc(8) memFree(p) memRealloc(p 2)' 'not a live STL allocation' 2
    Test-Run 'memRealloc(1 2)' 'not a live STL allocation' 2
    Test-Run 'p=memAlloc(8) memCheck(p 9)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(8) memFree(p) memCheck(p 1)' 'not in a live STL allocation' 2
    Test-Run 'memCheck(0 0)' 'not in a live STL allocation' 2
    Test-Run 'p=memAlloc(8) memSlice(p 0 0)' 'zero length' 2
    Test-Run 'p=memAlloc(8) memSlice(p 9 1)' 'offset outside allocation' 2
    Test-Run 'p=memAlloc(8) memSlice(p 7 2)' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(8) ptrCheckedIndex(p 0 0)' 'zero stride' 2
    Test-Run 'p=memAlloc(8) ptrCheckedIndex(p uint64 18446744073709551615 2)' 'multiplication overflow' 2
    Test-Run 'p=memAlloc(8) ptrCheckedIndex(p 2 4)' 'range exceeds allocation' 2
    Test-Run 'rawStruct("R" 0 "x" "uint64" 1) p=memAlloc(4) structCheck(p "R")' 'range exceeds allocation' 2
    Test-Run 'rawStruct("R" 0 "x" "uint64" 1) p=structAlloc("R" 1) structCheckedAt(p "R" 1)' 'range exceeds allocation' 2
    foreach ($bad in @('memLiveBytes(1)','memCheck(1)','ptrCheckedIndex(1 2)','memSlice(1 2)',
        'memBase()','structCheck(1 "Missing")','memContains(1 "2")')) { Test-Rejected $bad }
    $result = Invoke-StlExecute -Service $service -Source 'writeln memLiveCount()' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
        throw 'Interpreter accepted native-only manual heap query.'
    }
    Write-Host 'PASS manual allocation metadata, strict checking and failure modes'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
