param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$serviceType = $assembly.GetType('STL.Editor.StlExecutionService', $true)
$service = [Activator]::CreateInstance($serviceType, $true)
$execute = $serviceType.GetMethod('Execute')
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-ternary-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)

function Normalize([string]$text) { return ($text -replace "`r`n", "`n").TrimEnd([char]10) }

function Test-Interpreter([string]$source, [string]$expected) {
    $result = $execute.Invoke($service, [object[]]@($source, $root, '<main>', $false))
    $failure = $result.GetType().GetProperty('Error').GetValue($result, $null)
    $output = $result.GetType().GetProperty('Output').GetValue($result, $null)
    if ($null -ne $failure) { throw ('Interpreter failed: ' + $failure) }
    if ((Normalize $output) -cne $expected) {
        throw "Interpreter expected '$expected', got '$output'"
    }
}

function Reject-Interpreter([string]$source, [string]$diagnostic) {
    $result = $execute.Invoke($service, [object[]]@($source, $root, '<main>', $false))
    $failure = $result.GetType().GetProperty('Error').GetValue($result, $null)
    if ($null -eq $failure -or !$failure.Message.Contains($diagnostic)) {
        throw "Expected interpreter error '$diagnostic' for '$source', got '$failure'"
    }
}

function Test-Native([string]$source, [string]$expected) {
    $exe = Join-Path $root 'ternary.exe'
    $compile.Invoke($null, [object[]]@($source, $exe, $root, $null)) | Out-Null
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
        if (!$p.WaitForExit(10000)) { throw 'Native ternary timed out.' }
        if (!$out.Wait(5000) -or !$err.Wait(5000)) { throw 'Pipe drain timed out.' }
        if ($p.ExitCode -ne 0 -or (Normalize $out.Result) -cne $expected) {
            throw "Native expected '$expected', got '$($out.Result)' (exit=$($p.ExitCode), stderr=$($err.Result))"
        }
    }
    finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}

function Reject-Native([string]$source, [string]$diagnostic) {
    $exe = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.exe')
    $rejected = $false
    try { $compile.Invoke($null, [object[]]@($source, $exe, $root, $null)) | Out-Null }
    catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        if ($e.GetType().FullName -ne 'STL.Compiler.CompilerException' -or !$e.Message.Contains($diagnostic)) { throw }
        $rejected = $true
    }
    if (!$rejected -or (Test-Path -LiteralPath $exe)) { throw "Expected compiler error '$diagnostic' for '$source'" }
}

try {
    $program = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'Ternary.stl')
    $expected = Normalize (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'Ternary.expected.txt'))
    Test-Interpreter $program $expected
    Test-Native $program $expected

    Test-Interpreter 'writeln false ? 12 ; "mixed"' 'mixed'
    Test-Interpreter 'writeln true ? 12 ; "mixed"' '12'
    Reject-Interpreter 'a = 1 ? 2' 'Expected Semicolon'
    Reject-Interpreter 'a = 1 ? 2 ;' 'EOF'
    Reject-Interpreter 'a = "true" ? 1 ; 0' 'Ternary condition must be numeric'
    Reject-Interpreter 'a = uint8 2 ? 1 ; 0' 'must be 0 or 1'
    Reject-Native 'a = true ? 12 ; "mixed" writeln a' 'ternary results must have the same type'
    Reject-Native 'a = "true" ? 1 ; 0 writeln a' 'ternary condition must be numeric'
    Write-Host 'PASS: ternary selection, branch laziness, nesting, typed values, recursion and diagnostics.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
