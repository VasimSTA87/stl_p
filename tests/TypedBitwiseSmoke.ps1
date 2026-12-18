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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-bitwise-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)

function Normalize([string]$text) { return (($text -replace "`r`n","`n").Trim()) }

function Test-Interpreter([string]$source, [string]$expected, [bool]$fail=$false) {
    $result = Invoke-StlExecute -Service $service -Source $source -BaseDirectory $root -CurrentFile '<main>'
    if ($fail) {
        if ($null -eq $result.Error) { throw "Interpreter unexpectedly accepted: $source" }
    } elseif ($null -ne $result.Error -or (Normalize $result.Output) -cne $expected) {
        throw "Interpreter mismatch for $source : $($result.Output) $($result.Error)"
    }
}

function Test-Native([string]$source, [string]$expected, [string]$mode='ok') {
    $exe = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.exe')
    try {
        Invoke-StlCompile -Method $compile -Source $source -OutputPath $exe -BaseDirectory $root
    } catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        if ($mode -ne 'compileError' -or $e.GetType().FullName -ne 'STL.Compiler.CompilerException') { throw }
        if (Test-Path -LiteralPath $exe) { throw 'Compilation failure left an executable.' }
        return
    }
    if ($mode -eq 'compileError') { throw "Native unexpectedly compiled: $source" }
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
        if (!$p.WaitForExit(30000)) { throw 'Native test timeout.' }
        if (!$out.Wait(5000) -or !$err.Wait(5000)) { throw 'Pipe drain timeout.' }
        $actual = Normalize $out.Result
        if ($mode -eq 'runtimeError') {
            if ($p.ExitCode -ne 2 -or !$actual.Contains($expected)) {
                throw "Expected Native runtime error: $expected; got exit=$($p.ExitCode), output=$actual"
            }
        } elseif ($p.ExitCode -ne 0 -or $actual -cne $expected) {
            throw "Native mismatch: exit=$($p.ExitCode), output=$actual, stderr=$($err.Result)"
        }
    } finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}

try {
    $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'TypedBitwise.stl')
    $expected = Normalize (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'TypedBitwise.expected.txt'))
    Test-Interpreter $source $expected
    Test-Native $source $expected
    Write-Host 'PASS bitwise values, type preservation, specialization, runtime numeric branch, alignment'

    foreach ($case in @(
        @{source='writeln bshl(uint8 1 8)'; message='shift count outside operand width'},
        @{source='writeln bshr(int8 -1 8)'; message='shift count outside operand width'},
        @{source='writeln bshl(uint64 1 -1)'; message='right bitwise operand'},
        @{source='writeln bshl(uint64 1 1.5)'; message='right bitwise operand'},
        @{source='writeln ptrAlignUp(100 3)'; message='alignment must be a nonzero power of two'},
        @{source='writeln ptrAlignDown(100 0)'; message='alignment must be a nonzero power of two'},
        @{source='writeln ptrAlignUp(uint64 18446744073709551615 2)'; message='pointer alignment overflow'}
    )) {
        Test-Interpreter $case.source '' $true
        Test-Native $case.source $case.message 'runtimeError'
    }

    foreach ($bad in @('writeln band(uint64 1 int64 1)', 'writeln bnot(float32 1)',
        'writeln band(uint8 1 float32 1)', 'writeln ptrAlignUp(float32 1 4)',
        'writeln band(1)', 'writeln bnot(1 2)', 'writeln ptrAlignDown(8)')) {
        Test-Interpreter $bad '' $true
        Test-Native $bad '' 'compileError'
    }
    Write-Host 'PASS error and arity checks'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
