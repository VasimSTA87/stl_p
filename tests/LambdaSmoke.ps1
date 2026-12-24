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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-lambda-' + [Guid]::NewGuid().ToString('N'))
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
    $exe = Join-Path $root 'lambda.exe'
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
        if (!$p.WaitForExit(10000)) { throw 'Native lambda timed out.' }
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
    $shared = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeLambdas.stl')
    $sharedExpected = Normalize (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeLambdas.expected.txt'))
    Test-Interpreter $shared $sharedExpected
    Test-Native $shared $sharedExpected

    $closures = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'InterpreterLambdas.stl')
    $closuresExpected = Normalize (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'InterpreterLambdas.expected.txt'))
    Test-Interpreter $closures $closuresExpected

    [IO.File]::WriteAllText((Join-Path $root 'lambdaModule.stl'), 'public addOne = x => x + 1')
    Test-Interpreter 'import stl lambdaModule writeln addOne(5)' '6'
    Test-Native 'import stl lambdaModule writeln addOne(5)' '6'
    [IO.File]::WriteAllText((Join-Path $root 'closureModule.stl'), 'secret = 12 public getSecret = () => secret')
    Test-Interpreter 'import stl closureModule writeln getSecret()' '12'
    Reject-Interpreter 'import stl closureModule writeln secret' 'Access denied'

    Reject-Interpreter 'f = (x x) => x' 'duplicate lambda parameter'
    Reject-Interpreter 'if 1 =>' 'EOF'
    Reject-Interpreter 'for i = 0 i < 1 i++ =>' 'EOF'
    Reject-Interpreter 'f = (x) => x writeln f()' 'Lambda expects 1 argument'
    Reject-Interpreter 'f = () => 1 writeln f(1)' 'Lambda expects 0 argument'
    Reject-Interpreter 'f = (x) => (x + 1' 'Expected RParen'
    Reject-Interpreter 'f = () => { break } f()' 'break cannot leave a lambda'
    Reject-Interpreter 'f = () => 1 writeln f + 2' 'A lambda is a callable value'
    Reject-Interpreter 'f = () => missing function caller(missing) return f() writeln caller(8)' "Variable 'missing' does not exist"
    Test-Interpreter 'f = () => 3 writeln f()' '3'

    $nativeClosures = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeClosures.stl')
    $nativeExpected = Normalize (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeClosures.expected.txt'))
    Test-Interpreter $nativeClosures $nativeExpected
    Test-Native $nativeClosures $nativeExpected

    # The original factory, aliases and scope tests also exercise the native
    # implementation, up to the interpreter-only callable array and arrow cases.
    $nativeCompatible = $closures.Substring(0, $closures.IndexOf('functions = {'))
    $compatibleExpected = ($closuresExpected -split "`n")[0..(($closuresExpected -split "`n").Length - 4)] -join "`n"
    Test-Native $nativeCompatible $compatibleExpected

    Test-Native 'function make(n) return () => n old = make(42) i = 0 while i < 150 { temp = make(i) i++ } gcCollect() writeln old()' '42'
    Reject-Native 'f = (x) => x writeln f()' 'incorrect argument count'
    Reject-Native 'n = 2 f = () => n n = uint64 3 writeln f()' 'must retain a single concrete type'
    Reject-Native 'f = () => 1 a = { f f }' 'storing functions in ordinary STL arrays'
    Reject-Native 'f = () => 1 writeln f + 2' 'a callable is not a numeric'
    Write-Host 'PASS: native closures, shared mutable captures, escaped environments, function values, dispatch and GC diagnostics.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
