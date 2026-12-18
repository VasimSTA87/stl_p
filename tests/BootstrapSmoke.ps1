param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$dir = (Resolve-Path (Join-Path $PSScriptRoot '..\bootstrap')).Path
$root = Join-Path ([IO.Path]::GetTempPath()) ('stlc-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
$compiler = Join-Path $root 'stlc.exe'
$inputFile = Join-Path $root 'program.stl'
$outputFile = Join-Path $root 'program.exe'
$utf = New-Object Text.UTF8Encoding($false)

function Invoke-Checked([string]$file, [int]$status) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $file
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        if (!$p.WaitForExit(15000)) { throw "Timeout running $file" }
        if (!$stdout.Wait(5000) -or !$stderr.Wait(5000)) { throw 'Pipe timeout' }
        if ($p.ExitCode -ne $status) {
            throw "$file returned $($p.ExitCode) instead of $status. $($stdout.Result) $($stderr.Result)"
        }
        return ($stdout.Result -replace "`r`n","`n")
    } finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}

function Test-Source([string]$source, [string]$expected) {
    [IO.File]::WriteAllText($inputFile,$source,$utf)
    if (Test-Path -LiteralPath $outputFile) { Remove-Item -LiteralPath $outputFile }
    $log = Invoke-Checked $compiler 0
    if ($log.Trim() -cne 'OK program.exe') { throw $log }
    $bytes = [IO.File]::ReadAllBytes($outputFile)
    if ($bytes.Length -ne 17920 -or [BitConverter]::ToUInt16($bytes,132) -ne 34404) {
        throw 'Incorrect PE image'
    }
    $actual = Invoke-Checked $outputFile 0
    if ($actual -cne $expected) { throw "Expected [$expected], got [$actual]" }
}

try {
    $path = Join-Path $dir 'stlc.stl'
    Invoke-StlCompile -Method $compile -Source ([IO.File]::ReadAllText($path)) -OutputPath $compiler -BaseDirectory $dir -SourceFile $path
    Test-Source ([IO.File]::ReadAllText((Join-Path $dir 'program.stl'))) "120`n42`n-10`n"
    Test-Source 'i=0 while i<7 {i=i+1 if i==2 {continue} if i==5 {break} write i}' '134'
    Test-Source 'writeln 7-3-1 writeln -2<0 writeln 4!=4 writeln 1>=2 writeln 2<=2 writeln 2147483647+1' "3`n1`n0`n0`n1`n-2147483648`n"
    Test-Source 'i=3 while i {j=3 while j {if j==2 {break} write j j=j-1} i=i-1 if i==1 {break}}' '33'
    Test-Source ([string][char]0xFEFF + "// comment`nif 0 {write 1} else {write 99}") '99'
    $hash = (Get-FileHash -LiteralPath $outputFile).Hash
    foreach ($bad in @('writeln unknown','break','writeln 2147483648','while 1 {','x=1+',('writeln '+('('*70)+'0'+(')'*70)),"x=1`0")) {
        [IO.File]::WriteAllText($inputFile,$bad,$utf)
        $log = Invoke-Checked $compiler 1
        if ($log -notmatch 'STL bootstrap error at byte [0-9]+' -or (Get-FileHash -LiteralPath $outputFile).Hash -ne $hash) {
            throw "Bad error handling for $bad"
        }
    }
    Write-Host 'PASS STL bootstrap compiler, 5 programs and 7 rejection cases'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
