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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-comprehension-' + [Guid]::NewGuid().ToString('N'))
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
    $exe = Join-Path $root 'comprehension.exe'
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
        if (!$p.WaitForExit(10000)) { throw 'Native array comprehension timed out.' }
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
    $program = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'ArrayComprehension.stl')
    $expected = Normalize (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'ArrayComprehension.expected.txt'))
    Test-Interpreter $program $expected
    Test-Native $program $expected

    # Exercise explicit update assignments, as well as optional prior features.
    Test-Interpreter 'a = i = 0 i < 6 i = i + 2 i writeln len(a) writeln a[2]' "3`n4"
    Test-Native 'a = i = 0 i < 6 i = i + 2 i writeln len(a) writeln a[2]' "3`n4"
    if ($null -ne $assembly.GetType('STL.Expressions.TernaryExpression', $false)) {
        $mixed = 'a = i = 0 i < 3 i++ i == 0 ? "first" ; "other" writeln a[0] writeln a[2]'
        Test-Interpreter $mixed "first`nother"
        Test-Native $mixed "first`nother"
    }
    if ($null -ne $assembly.GetType('STL.Expressions.LambdaExpression', $false)) {
        $mixed = 'square = x => x * x a = i = 1 i < 4 i++ square(i) writeln a[2]'
        Test-Interpreter $mixed '9'
        Test-Native $mixed '9'
    }

    Reject-Interpreter 'a = i = 0 i < 2 j++ i' 'update must assign its loop variable'
    Reject-Interpreter 'a = i = "x" i < 2 i++ i' 'requires a numeric loop variable'
    Reject-Interpreter 'a = i = 0 i < 2 i++' 'EOF'
    Reject-Native 'a = i = 0 i < 2 i = uint8 1 i' 'update must preserve the loop variable type'
    Reject-Native 'a = i = 0 i < 2 i++ null' 'unsupported array comprehension element type'
    Write-Host 'PASS: array comprehension grammar, local scope, growth, exact uint64, text, nested arrays, call order and diagnostics.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
