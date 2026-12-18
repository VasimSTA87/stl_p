param([Parameter(Mandatory=$true)][string]$Path)
$ErrorActionPreference = 'Stop'
$b = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Path).Path)
function U16([int]$p) { [BitConverter]::ToUInt16($b,$p) }
function U32([int]$p) { [BitConverter]::ToUInt32($b,$p) }
function Require($ok,[string]$message) { if (-not $ok) { throw $message } }
Require ($b.Length -ge 64) 'Truncated DOS header'
Require ((U16 0) -eq 0x5A4D) 'Missing MZ signature'
$p = [long](U32 60)
Require ($p + 24 -le $b.Length) 'Invalid PE offset'
Require ((U32 $p) -eq 0x4550) 'Missing PE signature'
Require ((U16 ($p+4)) -eq 0x8664) 'Expected AMD64'
$n = U16 ($p+6)
$o = $p+24
$size = U16 ($p+20)
Require ($size -ge 240 -and $o+$size+40*$n -le $b.Length) 'Truncated PE headers'
Require ((U16 $o) -eq 0x20B) 'Expected PE32+'
$entry = U32 ($o+16)
$fa = U32 ($o+36)
$sa = U32 ($o+32)
Require ($fa -gt 0 -and $sa -gt 0) 'Invalid alignment'
$entryFound = $false
for ($i=0; $i -lt $n; $i++) {
    $s = $o+$size+40*$i
    $vs = U32 ($s+8)
    $va = U32 ($s+12)
    $rs = U32 ($s+16)
    $rp = U32 ($s+20)
    $flags = U32 ($s+36)
    Require ($va % $sa -eq 0) 'Unaligned section RVA'
    if ($rs -gt 0) {
        Require ($rp % $fa -eq 0 -and [long]$rp+$rs -le $b.Length) 'Invalid section raw range'
    }
    if ($entry -ge $va -and [long]$entry -lt ([long]$va+[Math]::Min($vs,$rs)) -and ($flags -band 0x20000000)) { $entryFound = $true }
}
Require $entryFound 'Entry point is not in executable file-backed section'
Write-Host 'PASS: basic AMD64 PE32+ structure'
