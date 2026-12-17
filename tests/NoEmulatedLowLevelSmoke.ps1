param([Parameter(Mandatory=$true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$utf8 = New-Object System.Text.UTF8Encoding($false)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-noemu-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)

function Encode([string]$s) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s)) }
function Run-Source([string]$source) {
    $file = Join-Path $root 'main.stl'
    [IO.File]::WriteAllText($file, $source, $utf8)
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Exe
    $info.Arguments = '--stl-editor-worker ' + (Encode $file) + ' ' + (Encode $root) + ' ' + (Encode $file)
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    $p = [Diagnostics.Process]::Start($info)
    try {
        $out = $p.StandardOutput.ReadToEndAsync()
        $err = $p.StandardError.ReadToEndAsync()
        if (!$p.WaitForExit(15000)) { throw 'Worker timed out.' }
        if (!$out.Wait(5000) -or !$err.Wait(5000)) { throw 'Pipe drain timed out.' }
        [PSCustomObject]@{ ExitCode = $p.ExitCode; Output = $out.Result; Error = $err.Result }
    }
    finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}

try {
    $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NoEmulatedLowLevel.stl')
    $expected = (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NoEmulatedLowLevel.expected.txt')).Trim() -replace "`r`n","`n"
    $actual = Run-Source $source
    if ($actual.ExitCode -ne 0 -or ($actual.Output.Trim() -replace "`r`n","`n") -ne $expected) {
        throw ('Ordinary variables or bitwise operations failed: ' + $actual.Output + $actual.Error)
    }
    $removed = @(
        'getReg("AX")', 'setReg("AX" 1)', 'mov("AX" 1)',
        'regAdd("AX" 1)', 'regSub("AX" 1)', 'regAnd("AX" 1)',
        'regOr("AX" 1)', 'regXor("AX" 1)', 'regShl("AX" 1)',
        'regShr("AX" 1)', 'regNot("AX")', 'ptr(100)',
        'load(100)', 'store(100 1)', 'ld("AX" 100)', 'st(100 1)',
        'MOV AX 10', 'CMP AX BX', 'JMP done', 'done:', 'writeln AX'
    )
    foreach ($snippet in $removed) {
        $result = Run-Source $snippet
        if ($result.ExitCode -eq 0 -or [string]::IsNullOrWhiteSpace($result.Error)) {
            throw ('Legacy feature unexpectedly executed: ' + $snippet)
        }
    }
    Write-Host 'PASS: ordinary variables, bitwise operations, and rejection of legacy emulation.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
