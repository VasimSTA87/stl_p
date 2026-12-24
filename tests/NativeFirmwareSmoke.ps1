param([Parameter(Mandatory=$true)][string]$AssemblyPath,
      [string]$Ovmf, [string]$Qemu='qemu-system-x86_64.exe')
$ErrorActionPreference = 'Stop'
$compiler = (Resolve-Path -LiteralPath $AssemblyPath).Path
$examples = Join-Path $PSScriptRoot '..\examples\firmware'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('stl-bm-' + [Guid]::NewGuid().ToString('N'))
$esp = Join-Path $temp 'esp'
$boot = Join-Path $esp 'EFI\BOOT'
[void][IO.Directory]::CreateDirectory($boot)

function Build-Target([string]$source, [string]$target, [string]$dest, [switch]$reject) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $compiler
    $info.Arguments = 'build "' + $source + '" --target ' + $target + ' --out "' + $dest + '"'
    $info.UseShellExecute = $false
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    $proc = [Diagnostics.Process]::Start($info)
    try {
        $err = $proc.StandardError.ReadToEndAsync()
        if (!$proc.WaitForExit(30000)) { $proc.Kill(); throw 'CLI timeout. Rebuild the patched compiler.' }
        if ($reject) {
            if ($proc.ExitCode -ne 1 -or (Test-Path -LiteralPath $dest)) { throw "Expected rejection of $source" }
        } elseif ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $dest)) {
            throw "Build failed ($target) $($err.Result)"
        }
    } finally { $proc.Dispose() }
}
function Word([int]$i) { [BitConverter]::ToUInt16($bytes,$i) }
function Dword([int]$i) { [BitConverter]::ToUInt32($bytes,$i) }

try {
    $hello = Join-Path $examples 'hello.stl'
    $efi = Join-Path $boot 'BOOTX64.EFI'
    Build-Target $hello uefi $efi
    $bytes = [IO.File]::ReadAllBytes($efi)
    $pe = Dword 60
    $opt = $pe + 24
    $dirs = $opt + 112
    $sections = $opt + 240
    if ((Word 0) -ne 0x5A4D -or (Dword $pe) -ne 0x4550 -or (Word ($pe+4)) -ne 0x8664 -or
        (Word ($pe+6)) -ne 3 -or (Word $opt) -ne 0x20b -or (Word ($opt+68)) -ne 10 -or
        (Dword ($dirs+8)) -ne 0 -or (Dword ($dirs+96)) -ne 0) { throw 'Invalid EFI header or imports' }
    $text = Dword ($sections+20)
    $entry = Dword ($opt+16)
    $data = Dword ($sections+60)
    $dataRva = Dword ($sections+52)
    $reloc = Dword ($sections+100)
    if ((Dword ($dirs+40)) -ne (Dword ($sections+92)) -or (Dword ($dirs+44)) -ne 12 -or
        (Dword $reloc) -ne $dataRva -or (Dword ($reloc+4)) -ne 12 -or (Word ($reloc+8)) -ne 0xA000 -or
        ($entry+38+(Dword ($text+34))) -ne $dataRva -or
        [BitConverter]::ToUInt64($bytes,$data) -ne ([BitConverter]::ToUInt64($bytes,($opt+24))+$entry+74)) {
        throw 'Invalid EFI relocation or entry pointer'
    }
    Write-Host "PASS UEFI x64, no imports, DIR64, $($bytes.Length) bytes"
    $bin = Join-Path $temp 'sum.bin'
    Build-Target (Join-Path $examples 'sum.stl') raw $bin
    $bytes = [IO.File]::ReadAllBytes($bin)
    if ($bytes.Length -lt 40 -or (Word 0) -eq 0x5A4D -or $bytes[19] -ne 0xE8 -or (Dword 20) -ne 13) {
        throw 'Invalid raw entry'
    }
    Write-Host "PASS raw x64 entry, $($bytes.Length) bytes"
    $win = Join-Path $temp 'windows.exe'
    Build-Target $hello windows $win
    $bytes = [IO.File]::ReadAllBytes($win)
    if ((Word ((Dword 60)+24+68)) -ne 3) { throw 'Windows backend regression' }
    Build-Target $hello raw (Join-Path $temp 'io.bin') -reject
    $unsupported = Join-Path $temp 'unsupported.stl'
    [IO.File]::WriteAllText($unsupported,'p = memAlloc(32)')
    Build-Target $unsupported uefi (Join-Path $temp 'heap.efi') -reject
    [IO.File]::WriteAllText($unsupported,'import kernel32 dll Sleep(1)')
    Build-Target $unsupported uefi (Join-Path $temp 'os.efi') -reject
    Write-Host 'PASS Windows target and unsupported feature checks'
    if ($Ovmf) {
        $firmware = (Resolve-Path -LiteralPath $Ovmf).Path
        if ($esp.Contains(',')) { throw 'QEMU drive path must not contain a comma' }
        Write-Host 'Check the VM console for 6 * 7 = 42. Close QEMU to finish.'
        & $Qemu -machine q35 -m 128 -bios $firmware -nic none -drive "format=raw,file=fat:$esp,readonly=on" -no-reboot
        if ($LASTEXITCODE -ne 0) { throw "QEMU exited with $LASTEXITCODE" }
    }
} finally { Remove-Item -LiteralPath $temp -Recurse -Force }
