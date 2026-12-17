param([Parameter(Mandatory=$true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-editor-smoke-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
$utf8 = New-Object System.Text.UTF8Encoding($false)
function Encode([string]$s) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s)) }
function Start-Worker([string]$source) {
    $file = Join-Path $root 'main.stl'
    [IO.File]::WriteAllText($file, $source, $utf8)
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Exe
    $info.Arguments = '--stl-editor-worker ' + (Encode $file) + ' ' + (Encode $root) + ' ' + (Encode $file)
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    [Diagnostics.Process]::Start($info)
}
$p = $null
try {
    $p = Start-Worker "writeln `"ready`"`nwriteln input()"
    $err = $p.StandardError.ReadToEndAsync()
    $line = $p.StandardOutput.ReadLineAsync()
    if (!$line.Wait(15000) -or $line.Result -ne 'ready') { throw 'No live output before input.' }
    $p.StandardInput.WriteLine('hello')
    $p.StandardInput.Flush()
    $rest = $p.StandardOutput.ReadToEndAsync()
    if (!$p.WaitForExit(15000)) { throw 'Worker did not exit after input.' }
    if (!$rest.Wait(5000) -or !$err.Wait(5000)) { throw 'Pipe drain timeout.' }
    if ($p.ExitCode -ne 0 -or $rest.Result.Trim() -ne 'hello') { throw ('Input/output failed: ' + $err.Result) }
    $p.Dispose(); $p = $null
    Write-Host 'PASS: streaming output and input'

    $p = Start-Worker "writeln `"running`"`nwhile 1 == 1 { x = 1 }"
    $line = $p.StandardOutput.ReadLineAsync()
    if (!$line.Wait(15000) -or $line.Result -ne 'running') { throw 'Loop worker did not start.' }
    if ($p.WaitForExit(500)) { throw 'Loop worker exited unexpectedly.' }
    $p.Kill()
    if (!$p.WaitForExit(5000)) { throw 'Worker did not stop.' }
    Write-Host 'PASS: worker termination'
    $p.Dispose(); $p = $null

    $p = Start-Worker 'if {'
    $err = $p.StandardError.ReadToEndAsync()
    $out = $p.StandardOutput.ReadToEndAsync()
    if (!$p.WaitForExit(15000)) { throw 'Invalid syntax worker timed out.' }
    if (!$err.Wait(5000) -or !$out.Wait(5000)) { throw 'Pipe drain timeout.' }
    if ($p.ExitCode -eq 0 -or [string]::IsNullOrWhiteSpace($err.Result)) { throw 'Failure was not reported.' }
    Write-Host 'PASS: syntax error and nonzero exit code'
}
finally {
    if ($null -ne $p) {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
    Remove-Item -LiteralPath $root -Recurse -Force
}
