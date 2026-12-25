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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-to-conversion-' + [Guid]::NewGuid().ToString('N'))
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
        if ($mode -ne 'compileError' -or
            ($e.GetType().FullName -ne 'STL.Compiler.CompilerException' -and
             $e.GetType().FullName -ne 'STL.Parser.StlException')) { throw }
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
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'ToConversion.stl')
    $expected = Normalize (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'ToConversion.expected.txt'))
    Test-Interpreter $source $expected
    Test-Native $source $expected

    $bad = 'a = int8 -1 to uint8 a'
    Test-Interpreter $bad '' $true
    Test-Native $bad 'overflow' 'runtimeError'

    $bad = 'a = uint16 256 to uint8 a'
    Test-Interpreter $bad '' $true
    Test-Native $bad 'overflow' 'runtimeError'

    $bad = 'a = "Привіт" to ascii a'
    Test-Interpreter $bad '' $true
    Test-Native $bad 'invalid text' 'runtimeError'

    $bad = 'a = uint8 1 to nonexistent a'
    Test-Interpreter $bad '' $true
    Test-Native $bad '' 'compileError'

    $bad = 'to int16 missing'
    Test-Interpreter $bad '' $true
    Test-Native $bad '' 'compileError'

    $bad = 'a = uint8 1 to int16 (a + 1)'
    Test-Interpreter $bad '' $true
    Test-Native $bad '' 'compileError'

    Write-Host 'PASS to statements, non-mutating prefixes, checked conversions, text transcoding and aliases'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
