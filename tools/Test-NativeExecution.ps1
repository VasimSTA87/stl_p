param(
    [Parameter(Mandatory=$true)][string]$Path,
    [Parameter(Mandatory=$true)][AllowEmptyString()][string]$ExpectedOutput,
    [int]$ExpectedExitCode = 0,
    [ValidateRange(1,300)][int]$TimeoutSeconds = 10
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Path).Path
$validator = Join-Path $PSScriptRoot 'Test-NativePE.ps1'
if (-not (Test-Path -LiteralPath $validator)) { throw 'Install STL patch 02 first.' }
& $validator -Path $exe
$dir = Join-Path ([IO.Path]::GetTempPath()) ('stl-test-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($dir) | Out-Null
$p = $null
try {
    $stdout = Join-Path $dir 'stdout.txt'
    $stderr = Join-Path $dir 'stderr.txt'
    $p = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
        & (Join-Path $env:SystemRoot 'System32\taskkill.exe') /PID $p.Id /T /F 2>&1 | Out-Null
        [void]$p.WaitForExit(5000)
        throw "FAIL: execution timed out after $TimeoutSeconds seconds"
    }
    $p.Refresh()
    $actual = [IO.File]::ReadAllText($stdout).Replace("`r`n", "`n")
    $expected = $ExpectedOutput.Replace("`r`n", "`n")
    $errors = [IO.File]::ReadAllText($stderr)
    if ($p.ExitCode -ne $ExpectedExitCode) { throw "FAIL: exit code $($p.ExitCode), expected $ExpectedExitCode. stderr: $errors" }
    if ($errors.Length -ne 0) { throw "FAIL: unexpected stderr: $errors" }
    if ($actual -cne $expected) { throw "FAIL: expected output [$expected], actual [$actual]" }
    Write-Host 'PASS: native execution, exit code and exact output'
} finally {
    if ($null -ne $p) { $p.Dispose() }
    Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue
}
