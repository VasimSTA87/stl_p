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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-raw-structure-' + [Guid]::NewGuid().ToString('N'))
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
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeRawStructures.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeRawStructures.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS raw layout, all scalar types, raw bytes, records and ordinary struct compatibility'
    $schema = 'struct R { b = uint1 0 wide = uint64 0 }' + "`n"
    Test-Run ($schema + 'writeln structAlloc("R" 0)') 'zero record count' 2
    Test-Run ($schema + 'writeln structAlloc("R" 10000000)') 'allocation exceeds' 2
    Test-Run ($schema + 'writeln structAt(0 "R" 1)') 'null address' 2
    Test-Run ($schema + 'writeln structRead(0 "R" "wide")') 'null address' 2
    Test-Run ($schema + 'writeln structAddr(uint64 18446744073709551615 "R" "wide")') 'field address overflow' 2
    Test-Run ($schema + 'writeln structAt(uint64 18446744073709551615 "R" 0)') 'address range overflow' 2
    Test-Run ($schema + 'p=structAlloc("R" 1) memStore8(p 2) writeln structRead(p "R" "b")') 'invalid uint1 byte' 2
    Test-Run ($schema + 'p=structAlloc("R" 1) structWrite(p "R" "b" 2)') 'integer overflow' 2
    Test-Run ('struct F { x = float32 0 }' + "`n" +
        'p=structAlloc("F" 1) memStore32(p uint32 #7FC00000) writeln structRead(p "F" "x")') 'floating-point overflow' 2
    Test-Run ('struct F { x = float16 0 }' + "`n" +
        'p=structAlloc("F" 1) memStore16(p uint16 #7C00) writeln structRead(p "F" "x")') 'floating-point overflow' 2
    foreach ($bad in @('writeln structSize("Missing")','writeln structSize()',
        ($schema + 'writeln structOffset("R" "missing")'),
        ($schema + 'n = "R" writeln structSize(n)'),
        ('struct Legacy { x = 1 }' + "`n" + 'writeln structSize("Legacy")'),
        ($schema + 'structWrite(1 "R" "b")'))) {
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
    $result = Invoke-StlExecute -Service $service -Source 'writeln structSize("R")' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
        throw 'Interpreter accepted native-only layout.'
    }
    Write-Host 'PASS runtime and compile-time rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
