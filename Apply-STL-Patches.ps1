[CmdletBinding()]
param(
    [ValidateRange(1,50)][int]$StartAt = 1,
    [ValidateRange(1,50)][int]$EndAt = 50,
    [string]$Repository = (Get-Location).Path
)
$ErrorActionPreference = 'Stop'
if ($StartAt -gt $EndAt) { throw 'StartAt must not exceed EndAt.' }
$root = & git -C $Repository rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'Run from the STL Git repository or pass -Repository.' }
$patches = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'ORDER.txt') | Where-Object { $_.Trim() -ne '' })
if ($patches.Count -ne 50) { throw 'Invalid ORDER.txt: expected 50 patches.' }
$hashes = @{}
foreach ($line in (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'SHA256SUMS.txt'))) {
    if ($line -match '^([0-9a-fA-F]{64})  (.+)$') { $hashes[$Matches[2]] = $Matches[1] }
}
# Validate all selected patch files before changing the repository.
for ($i = $StartAt; $i -le $EndAt; $i++) {
    $rel = $patches[$i - 1]
    $file = Join-Path $PSScriptRoot $rel
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing patch: $rel" }
    if (-not $hashes.ContainsKey($rel)) { throw "Missing checksum: $rel" }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $hashes[$rel]) { throw "Checksum mismatch: $rel" }
}
Write-Host "Repository: $root"
Write-Host "Applying patches $StartAt through $EndAt. Previously applied patches must not be reapplied."
Push-Location -LiteralPath $root
try {
    for ($i = $StartAt; $i -le $EndAt; $i++) {
        $rel = $patches[$i - 1]
        $file = Join-Path $PSScriptRoot $rel
        Write-Host "[$i/50] $rel"
        & git apply --check -- $file
        if ($LASTEXITCODE -ne 0) { throw "Check failed at patch $i. Earlier patches remain applied. Resolve before resuming at $i." }
        & git apply -- $file
        if ($LASTEXITCODE -ne 0) { throw "Apply failed at patch $i. Earlier patches remain applied. Inspect git status before resuming." }
        Write-Host 'OK' -ForegroundColor Green
    }
    Write-Host "Done: $($EndAt - $StartAt + 1) patches applied. Rebuild STL and run tests." -ForegroundColor Green
} finally { Pop-Location }
