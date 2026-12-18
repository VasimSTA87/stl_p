param([Parameter(Mandatory=$true)][string]$AssemblyPath,
      [Parameter(Mandatory=$true)][string]$FixtureDll)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-aggregate-abi-' + [Guid]::NewGuid().ToString('N'))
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
        if (!$p.WaitForExit(10000)) { throw 'Native aggregate test timeout.' }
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
    Copy-Item -LiteralPath (Resolve-Path -LiteralPath $FixtureDll).Path -Destination (Join-Path $root 'stlaggregatefixture.dll')
    foreach ($name in @('NativeAggregateABI','NativeRawBits','NativeCompositeLayouts','NativeTrackedMemory')) {
        $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.stl'))
        $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot ($name + '.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host "PASS $name"
    }
    $schema = 'rawStruct("R" 0 "q" "uint64" 1)' + "`n"
    Test-Run ($schema + 'p=structAlloc("R" 1) structBitsWrite(p "R" "q" 0 3 8)') 'value exceeds bit width' 2
    Test-Run ($schema + 'p=memAlloc(4) writeln structBitsRead(p "R" "q" 0 1)') 'range exceeds allocation' 2
    Test-Run ($schema + 'p=structAlloc("R" 1) memFree(p) writeln structBitsRead(p "R" "q" 0 1)') 'not in a live STL allocation' 2
    $ffi = 'extern("f" "stlaggregatefixture.dll" "turn8" "struct:R" "struct:R")' + "`n" + $schema
    Test-Run ($ffi + 'p=memAlloc(4) writeln f(p)') 'range exceeds allocation' 2
    Test-Run ($ffi + 'p=structAlloc("R" 1) memFree(p) writeln f(p)') 'not in a live STL allocation' 2
    foreach ($bad in @(
        'extern("f" "stlaggregatefixture.dll" "turn8" "struct:Missing" "uint64")',
        'extern("f" "stlaggregatefixture.dll" "turn8" "struct:" "uint64")',
        ($ffi + 'writeln f(uint32 1)'),
        ($ffi + 'writeln f("abc")'),
        ($ffi + 'writeln f()'),
        ('extern("f" "stlaggregatefixture.dll" "turn8" "struct:R" "outbytes")' + "`n" + $schema),
        ('extern("f" "stlaggregatefixture.dll" "turn8" "struct:R") extern("f" "stlaggregatefixture.dll" "turn8" "struct:S")' + "`n" + $schema),
        ('extern("f" "stlaggregatefixture.dll" "mix11" "struct:R" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64" "uint64") rawStruct("R" 0 "q" "uint64" 3)'),
        ($schema + 'writeln structBitsRead(1 "R" "q" 64 1)'),
        ($schema + 'writeln structBitsRead(1 "R" "q" 63 2)'),
        ($schema + 'writeln structBitsRead(1 "R" "q" 0 0)'),
        ($schema + 'o=1 writeln structBitsRead(1 "R" "q" o 1)'),
        ('rawStruct("R" 0 "q" "int64" 1) writeln structBitsRead(1 "R" "q" 0 1)'),
        ('rawStruct("R" 0 "q" "uint8" 2) writeln structBitsRead(1 "R" "q" 0 1)')
    )) { Test-Rejected $bad }
    $result = Invoke-StlExecute -Service $service -Source 'extern("f" "stlaggregatefixture.dll" "turn8" "struct:R")' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
        throw 'Interpreter accepted native-only aggregate signature.'
    }
    Write-Host 'PASS signature, bounds, bit range and native-only rejection'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
