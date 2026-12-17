[CmdletBinding()]
param([string]$Repository = (Get-Location).Path)
$ErrorActionPreference = 'Stop'
$root = & git -C $Repository rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'Run from the STL Git repository.' }
$root = [string]$root
$files = @(
    'STL/Compiler/Native/NativeCompiler.cs',
    'STL/Compiler/Native/X64Emitter.cs',
    'tests/NativeNullAndTextArray.expected.txt',
    'tests/NativeNullAndTextArray.stl'
)
$lines = New-Object 'System.Collections.Generic.List[string]'
$lines.Add('Repository: ' + $root)
$lines.Add('Comparison: checkpoint 39 -> local files')
foreach ($file in $files) {
    $reference = Join-Path (Join-Path $PSScriptRoot 'checkpoint39') $file
    $local = Join-Path $root $file
    if (-not (Test-Path -LiteralPath $reference -PathType Leaf)) { throw "Missing reference: $file" }
    $lines.Add('')
    $lines.Add('===== ' + $file + ' =====')
    if (-not (Test-Path -LiteralPath $local -PathType Leaf)) {
        $lines.Add('Local file missing.')
        continue
    }
    # git diff --no-index returns 1 for ordinary differences.
    $oldPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = & git -c core.safecrlf=false --no-pager diff --no-index --no-ext-diff --no-textconv --no-color --ignore-cr-at-eol -- $reference $local 2>&1
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $oldPreference }
    foreach ($line in $output) { $lines.Add([string]$line) }
    $lines.Add('Diff exit code: ' + $code)
}
$report = Join-Path $PSScriptRoot 'STL-39-differences.txt'
[IO.File]::WriteAllLines($report, $lines.ToArray(), (New-Object Text.UTF8Encoding($false)))
Write-Host "Report: $report"
Write-Host 'Source files were not changed. Send the report for review.'
