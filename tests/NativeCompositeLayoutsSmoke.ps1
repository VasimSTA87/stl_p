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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-composite-layout-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(10000)) { throw 'Native composite layout test timeout.' }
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
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeCompositeLayouts.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeCompositeLayouts.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    # Re-run the original scalar suite to detect layout regressions.
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeRawStructures.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeRawStructures.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS scalar compatibility, composite layouts, packing and pointer FFI'
    [IO.File]::WriteAllText((Join-Path $root 'layouts.stl'),
        'rawStruct("Imported" 0 "values" "uint16" 5)' + "`n" + 'public function layoutSize() { return structSize("Imported") }')
    Test-Run ('import stl layouts' + "`n" + 'writeln layoutSize() writeln structFieldCount("Imported" "values")') ("10`n5")
    $schema = 'rawStruct("R" 0 "a" "uint32" 3 "b" "uint1" 2)' + "`n"
    Test-Run ($schema + 'p=structAlloc("R" 1) writeln structElemRead(p "R" "a" 3)') 'element index out of bounds' 2
    Test-Run ($schema + 'p=structAlloc("R" 1) structElemWrite(p "R" "a" uint64 18446744073709551615 1)') 'element index out of bounds' 2
    Test-Run ($schema + 'writeln structElemAddr(0 "R" "a" 0)') 'null address' 2
    Test-Run ($schema + 'writeln structElemAddr(uint64 18446744073709551615 "R" "a" 0)') 'address range overflow' 2
    Test-Run ($schema + 'p=structAlloc("R" 1) memStore8(structAddr(p "R" "b") 2) writeln structElemRead(p "R" "b" 0)') 'invalid uint1 byte' 2
    foreach ($bad in @(
        'rawStruct("Empty" 0)',
        'rawStruct("A" 3 "x" "uint8" 1)',
        'rawStruct("A" 0 "x" "uint8" 0)',
        'rawStruct("A" 0 "x" "uint8" 1.5)',
        'rawStruct("A" 0 "x" "uint64" 67108864)',
        'rawStruct("A" 0 "x" "uint8" 67108864 "y" "uint8" 1)',
        'rawUnion("A" 0 "x" "uint8" 1 "x" "uint16" 1)',
        'rawStruct("uint8" 0 "x" "uint8" 1)',
        'rawStruct("A" 0 "x" "Missing" 1)',
        'rawStruct("A" 0 "x" "A" 1)',
        'rawStruct("A" 0 "x" "B" 1) rawUnion("B" 0 "y" "A" 1)',
        'rawStruct("A" 0 "x" "uint8" 1) rawUnion("A" 0 "x" "uint8" 1)',
        'struct A { x = 1 } rawStruct("A" 0 "x" "uint8" 1)',
        'if 1 { rawStruct("A" 0 "x" "uint8" 1) }',
        'a = rawStruct("A" 0 "x" "uint8" 1)',
        ($schema + 'writeln structRead(1 "R" "a")'),
        ($schema + 'writeln structRead(1 "R" "a[3]")'),
        ($schema + 'writeln structRead(1 "R" "a[-1]")'),
        ($schema + 'writeln structRead(1 "R" "a[0].z")'),
        ($schema + 'writeln structElemRead(1 "R" "a")'),
        'rawStruct("A" 0 "x" "B" 2) rawStruct("B" 0 "y" "uint8" 1) writeln structOffset("A" "x.y")',
        'rawStruct("A" 0 "x" "B" 1) rawStruct("B" 0 "y" "uint8" 1) writeln structRead(1 "A" "x")'
    )) { Test-Rejected $bad }
    $result = Invoke-StlExecute -Service $service -Source 'rawStruct("A" 0 "x" "uint8" 1)' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
        throw 'Interpreter accepted native-only schema declaration.'
    }
    Write-Host 'PASS module schema, bounds, declaration, recursive type and path rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
