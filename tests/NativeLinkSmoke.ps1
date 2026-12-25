param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $asm.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-link-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)

function Read-U32([int]$pos) { [BitConverter]::ToUInt32($image, $pos) }
function Read-Name([int]$pos) {
    $end = [Array]::IndexOf($image, [byte]0, $pos)
    if ($end -le $pos) { throw 'Invalid import name' }
    [Text.Encoding]::ASCII.GetString($image, $pos, $end - $pos)
}
function Test-Image([string]$name, [string]$source, [string]$expected,
        [string[]]$need, [string[]]$omit, [int]$exitCode=0, [switch]$small) {
    $path = Join-Path $root ($name + '.exe')
    Invoke-StlCompile -Method $compile -Source $source -OutputPath $path -BaseDirectory $root
    [byte[]]$image = [IO.File]::ReadAllBytes($path)
    $pe = Read-U32 60
    $opt = $pe + 24
    $dirs = $opt + 112
    $text = $opt + 240
    $data = $text + 40
    [int]$bias = [int](Read-U32 ($data+20)) - [int](Read-U32 ($data+12))
    $desc = (Read-U32 ($dirs+8)) + $bias
    $limit = $desc + (Read-U32 ($dirs+12))
    $iat = Read-U32 ($dirs+96)
    $iatEnd = $iat + (Read-U32 ($dirs+100))
    $names = @()
    while ($desc + 20 -lt $limit) {
        $lookup = (Read-U32 $desc) + $bias
        $dll = Read-Name ((Read-U32 ($desc+12)) + $bias)
        $first = Read-U32 ($desc+16)
        if ($first -ne $iat -or ($first % 8)) { throw "$name bad IAT placement" }
        while ($true) {
            $entry = [BitConverter]::ToUInt64($image, $lookup)
            if ($iat -ge $iatEnd -or [BitConverter]::ToUInt64($image, ($iat+$bias)) -ne $entry) {
                throw "$name invalid IAT for $dll"
            }
            $iat += 8
            $lookup += 8
            if (!$entry) { break }
            $names += Read-Name ([int]$entry + $bias + 2)
        }
        $desc += 20
    }
    if ($iat -ne $iatEnd -or $desc + 20 -ne $limit -or (Read-U32 $desc)) {
        throw "$name bad import directory"
    }
    foreach ($fn in $need) { if ($names -cnotcontains $fn) { throw "$name missing $fn" } }
    foreach ($fn in $omit) { if ($names -ccontains $fn) { throw "$name retained $fn" } }
    $pdata = (Read-U32 ($dirs+24)) + $bias
    $size = Read-U32 ($dirs+28)
    if (!$size -or ($size % 12)) { throw "$name bad exception table" }
    $last = Read-U32 ($text+12)
    $end = $last + (Read-U32 ($text+8))
    for ($i = 0; $i -lt $size; $i += 12) {
        $begin = Read-U32 ($pdata+$i)
        $finish = Read-U32 ($pdata+$i+4)
        $unwind = (Read-U32 ($pdata+$i+8)) + $bias
        if ($begin -lt $last -or $finish -le $begin -or $finish -gt $end -or $image[$unwind] -ne 1) {
            throw "$name invalid unwind record"
        }
        $last = $finish
    }
    if ($small -and ($image.Length -ne 1536 -or $size -ne 12 -or $names.Count -ne 2)) {
        throw "$name unexpected size or extra imports/frames"
    }
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $path
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $task = $process.StandardOutput.ReadToEndAsync()
        if (!$process.WaitForExit(10000)) { $process.Kill(); throw "$name timeout" }
        $actual = $task.Result.Replace("`r`n","`n")
        if ($process.ExitCode -ne $exitCode -or $actual -cne $expected) {
            throw "$name exit $($process.ExitCode), unexpected output [$actual]"
        }
    } finally { $process.Dispose() }
    Write-Host "PASS $name $($image.Length) bytes, $($size/12) frames, $($names -join ', ')"
}

try {
    $basic = @('printf','exit')
    $extra = @('calloc','free','realloc','MultiByteToWideChar','sin','cos','Sleep')
    Test-Image 'zero' 'write 0' '0' $basic $extra -small
    Test-Image 'number' 'writeln 42.5' "42.5`n" $basic $extra -small
    Test-Image 'text' 'write "100% ready"' '100% ready' $basic @('Sleep','sin','cos')
    Test-Image 'loop' 'i=0 while i<3 { write i i=i+1 }' '012' $basic $extra
    Test-Image 'calls' 'function twice(x) { return x*2 } write twice(21)' '42' $basic $extra
    Test-Image 'constants' 'write pi>3 write e>2 write zero' '110' $basic $extra
    Test-Image 'manual' 'p=memAlloc(8) memStore8(p 7) write memLoad8(p) memFree(p)' '7' @('calloc','free') @('realloc','MultiByteToWideChar')
    Test-Image 'gc' 'a={uint32 1 2 3} gcCollect() write a[2]' '3' @('calloc','free') @('MultiByteToWideChar')
    Test-Image 'extern' 'extern("absN" "msvcrt.dll" "abs" "i32" "i32") extern("unused" "kernel32.dll" "Sleep" "void" "u32") write absN(-9)' '9' @('abs','exit','printf') @('Sleep')
    Test-Image 'wide' 'extern("wideLen" "kernel32.dll" "lstrlenW" "i32" "utf16") write wideLen("hello")' '5' @('MultiByteToWideChar','lstrlenW') @('Sleep')
    Test-Image 'failure' 'writeln memAlloc(0)' "STL runtime error: memAlloc: zero size`n" $basic @('realloc') 2
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
