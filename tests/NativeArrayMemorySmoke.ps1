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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-array-memory-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(10000)) { throw 'Native binary file test timeout.' }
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
try {
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeArrayMemory.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeArrayMemory.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    $bytes = [IO.File]::ReadAllBytes((Join-Path $root 'array13.bin'))
    if ([BitConverter]::ToString($bytes) -cne 'FF-FF-FF-FF-FF-FF-FF-FF-10-32-54-76-98-BA-DC-FE') {
        throw 'Serialized bytes mismatch.'
    }
    Write-Host 'PASS integer payloads, independent copies, serialization, bit padding, row transfer and record addressing'

    Test-Run 'p=memAlloc(8) memToArray(p 1 2 uint64 0)' 'buffer capacity too small' 2
    Test-Run 'a=newArray(uint32 1 2) p=memAlloc(8) writeln arrayWriteMem(a p 7)' 'buffer capacity too small' 2
    Test-Run 'a=newArray(uint8 1 2) writeln arrayWriteMem(a 0 2)' 'null buffer' 2
    Test-Run 'memToArray(1 0 0 uint8 0)' 'zero element count' 2
    Test-Run 'memToArray(1 1 10000001 uint8 0)' 'element count exceeds' 2
    Test-Run 'memToArray(1 1 10000000 uint64 0)' 'payload exceeds' 2
    Test-Run 'memToArray(uint64 18446744073709551615 2 2 uint8 0)' 'address range overflow' 2
    Test-Run 'writeln ptrIndex(0 uint64 18446744073709551615 2)' 'multiplication overflow' 2
    Test-Run 'writeln ptrIndex(uint64 18446744073709551615 1 1)' 'address overflow' 2

    foreach ($bad in @('writeln arrayByteSize()', 'writeln arrayToMem(newArray(1 2))',
        'writeln arrayByteSize(newArray(float32 1 float32 2))',
        'writeln arrayByteSize(newNDArray(2 3 uint8 0))',
        'memToArray(1 2 2 uint8 1)', 'memToArray(1 2 2 float32 0)',
        'memToArray(1 2 2 0)', 'memToArray(1 2 2 uint8 256)', 'ptrIndex(1 2)')) {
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
    $result = Invoke-StlExecute -Service $service -Source 'writeln ptrIndex(0 0 0)' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
        throw 'Interpreter accepted native-only pointer arithmetic.'
    }
    Write-Host 'PASS failure modes and native-only enforcement'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
