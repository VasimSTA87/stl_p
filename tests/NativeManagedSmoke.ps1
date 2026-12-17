param(
    [Parameter(Mandatory=$true)] [string] $AssemblyPath,
    [string] $BridgeDirectory = (Join-Path $PSScriptRoot '..\examples\managed')
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-managed-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
function Test-Managed([string]$name,[string]$source,[string]$expected,[int]$exitCode=0) {
    $exe = Join-Path $root ($name + '.exe')
    $compile.Invoke($null,[object[]]@($source,$exe,$root,$null)) | Out-Null
    $process = New-Object Diagnostics.Process
    $process.StartInfo.FileName = $exe
    $process.StartInfo.WorkingDirectory = $root
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.RedirectStandardOutput = $true
    $process.StartInfo.RedirectStandardError = $true
    $process.StartInfo.CreateNoWindow = $true
    try {
        [void]$process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) {
            $process.Kill(); $process.WaitForExit(); throw "$name timed out"
        }
        $actual = $stdout.GetAwaiter().GetResult().Replace("`r`n","`n").TrimEnd([char]10)
        if ($actual -cne $expected -or $process.ExitCode -ne $exitCode) {
            throw "$name expected '$expected' exit=$exitCode; got '$actual' exit=$($process.ExitCode) stderr=$($stderr.GetAwaiter().GetResult())"
        }
    } finally { $process.Dispose() }
    Write-Host "PASS $name"
}
try {
    foreach ($dll in @('stlmanaged.dll','ManagedDemo.dll')) {
        Copy-Item -LiteralPath (Join-Path $BridgeDirectory $dll) -Destination $root
    }
    $examples = Join-Path $PSScriptRoot '..\examples\managed'
    Copy-Item -LiteralPath (Join-Path $examples 'stlmanaged.stl') -Destination $root
    $sample = Get-Content -LiteralPath (Join-Path $examples 'main.stl') -Raw -Encoding UTF8
    Test-Managed 'sample' $sample "0`n3`n0`n-42"
    Test-Managed 'boundaries' 'import stlmanaged stl a=managedCall("ManagedDemo.dll","ManagedDemo.Entry","Minimum","") b=managedCall("ManagedDemo.dll","ManagedDemo.Entry","Maximum","") writeln a[0] writeln a[1] writeln b[0] writeln b[1]' "0`n-2147483648`n0`n2147483647"
    # Construct source with Unicode without depending on PS 5.1 script encoding.
    $word = -join @([char]0x0421,[char]0x0422,[char]0x041B)
    Test-Managed 'unicode' ('import stlmanaged stl r=managedCall("ManagedDemo.dll","ManagedDemo.Entry","Length","'+$word+'") writeln r[0] writeln r[1]') "0`n3"
    Test-Managed 'missing' 'import stlmanaged stl r=managedCall("Missing.dll","ManagedDemo.Entry","Length","STL") writeln r[0] != 0 writeln r[1]' "1`n0"
    Test-Managed 'after-failure' 'import stlmanaged stl r=managedCall("Missing.dll","ManagedDemo.Entry","Length","STL") r=managedCall("ManagedDemo.dll","ManagedDemo.Entry","Length","STL") writeln r[0] writeln r[1]' "0`n3"
    $decl = 'extern("invoke","stlmanaged.dll","StlManagedInvoke","i32","utf16","utf16","utf16","utf16","outbytes") '
    Test-Managed 'short-buffer' ($decl+'a=newArray(3) invoke("ManagedDemo.dll","ManagedDemo.Entry","Length","STL",a)') 'STL runtime error: extern managed result buffer requires at least 4 bytes' 2
    $bad = 'extern("invoke","stlmanaged.dll","StlManagedInvoke","i32","utf16")'
    $rejected = $false
    try { $compile.Invoke($null,[object[]]@($bad,(Join-Path $root 'bad.exe'),$root,$null)) | Out-Null }
    catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        if ($e.Message -notmatch 'StlManagedInvoke requires') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'Invalid managed signature was accepted' }
    Write-Host 'PASS invalid-signature'
    # The regular native executable must not import stlmanaged.dll.
    Test-Managed 'no-managed-dependency' 'writeln 42' '42'
    $image = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $root 'no-managed-dependency.exe')))
    if ($image.Contains('stlmanaged.dll')) { throw 'Unexpected managed bridge import' }
    Write-Host 'PASS no managed dependency'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
