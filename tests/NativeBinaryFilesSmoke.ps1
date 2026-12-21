param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell 5.1.'
}
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-binary-file-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
function Test-Run([string]$source,[string]$expected,[int]$exitCode=0) {
    $exe = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.exe')
    Invoke-StlCompile -Method $compile -Source $source -OutputPath $exe -BaseDirectory $root
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $exe
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [Diagnostics.Process]::Start($info)
    try {
        $out = $p.StandardOutput.ReadToEndAsync()
        $err = $p.StandardError.ReadToEndAsync()
        if (!$p.WaitForExit(10000)) { throw 'Native binary file test timeout.' }
        if (!$out.Wait(5000) -or !$err.Wait(5000)) { throw 'Pipe drain timeout.' }
        $actual = $out.Result.Trim() -replace "`r`n","`n"
        if ($p.ExitCode -ne $exitCode -or ($exitCode -eq 0 -and $actual -cne $expected) -or
            ($exitCode -ne 0 -and !$actual.Contains($expected))) {
            throw "Expected exit=$exitCode, output=$expected; got exit=$($p.ExitCode), output=$actual, stderr=$($err.Result)"
        }
    } finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}
try {
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeBinaryFiles.stl')
    $expected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativeBinaryFiles.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    # Verify actual bytes independently of STL's load/read implementation.
    $files = @(Get-ChildItem -LiteralPath $root -Filter '*.bin')
    if ($files.Count -ne 1) { throw 'Expected one binary file.' }
    $bytes = [IO.File]::ReadAllBytes($files[0].FullName)
    if ([BitConverter]::ToString($bytes) -cne '00-FF-80-01-12-34-56-78-00-00-00-AA-00') {
        throw 'Binary file byte mismatch.'
    }
    Write-Host 'PASS resize, clone, binary bytes, EOF, partial read, append, 64-bit seek'

    # Use absolute paths so the interpreter never relies on the host working directory.
    $template = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativePaths.stl')
    $pathExpected = (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'NativePaths.expected.txt')).Trim() -replace "`r`n","`n"
    foreach ($engine in @('native', 'interpreter')) {
        $folder = Join-Path $root $engine
        [void][IO.Directory]::CreateDirectory($folder)
        $seed = Join-Path $folder 'seed.txt'
        [IO.File]::WriteAllBytes($seed, [byte[]](0,1,255,42))
        [IO.File]::WriteAllText((Join-Path $folder 'other.txt'), 'different')
        $program = $template.Replace('__ROOT__', $folder.Replace('\','/'))
        if ($engine -eq 'native') { Test-Run $program $pathExpected }
        else {
            $result = Invoke-StlExecute -Service $service -Source $program -BaseDirectory $folder -CurrentFile '<main>'
            if ($result.Error) { throw $result.Error }
            $actual = $result.Output.Trim() -replace "`r`n","`n"
            if ($actual -cne $pathExpected) { throw "Interpreter paths mismatch: $actual" }
        }
        $saved = [IO.File]::ReadAllBytes((Join-Path $folder 'saved.txt'))
        if ([BitConverter]::ToString($saved) -cne '00-01-FF-2A') { throw "Unexpected overwrite by $engine" }
        if (@(Get-ChildItem -LiteralPath $folder -Directory -Force).Count) { throw "Directory left by $engine" }
    }
    Test-Run 'writeln createDir("missing/child") writeln fsError()>0 writeln existsDir("missing")' "0`n1`n0"
    Write-Host 'PASS native/interpreter Unicode paths, nonempty directory, no overwrite and error reset'

    # Verify ordinary operations and external imports still resolve after IAT relocation.
    Test-Run 'writeln 42' '42'
    Test-Run ('extern("nativePid" "kernel32.dll" "GetCurrentProcessId" "u32")' + "`n" + 'writeln nativePid() > 0') '1'

    Test-Run 'writeln memRealloc(0 0)' 'zero size' 2
    Test-Run 'writeln memRealloc(0 67108865)' 'size exceeds' 2
    Test-Run 'writeln memClone(0 1)' 'null buffer' 2
    Test-Run 'writeln memClone(1 0)' 'zero size' 2
    Test-Run 'writeln binTell(0)' 'null file handle' 2
    Test-Run 'writeln binClose(0)' 'null file handle' 2
    Test-Run 'writeln binRead(0 1 0)' 'null file handle' 2
    Test-Run 'writeln binWrite(0 0 0)' 'null buffer' 2
    Test-Run 'writeln binSeek(0 0 3)' 'origin must be' 2
    Test-Run 'writeln binRead(0 1 67108865)' 'size exceeds' 2
    Test-Run 'writeln binRead(0 uint64 18446744073709551615 2)' 'address range overflow' 2
    Test-Run 'writeln binOpen("nonexistent-patch12-file.bin" "rb")' 'cannot open file' 2

    foreach ($bad in @('createDir()', 'removeDir(3)', 'fsError(1)', 'tryMovePath("a")',
        'tryCopyFile("a" 2)', 'existsDir("a" "b")', 'pathKind(1)', 'pathHidden()',
        'function bad() { createDir("x") return uint64 1 } threadStart("bad")',
        'binOpen("a" "r")','mode = "rb" binOpen("a" mode)',
        'binOpen("a")','binSeek(1 0)','binWrite(1 2)','memRealloc(1)','memClone(1)')) {
        $exe = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.exe')
        $failed = $false
        try { Invoke-StlCompile -Method $compile -Source $bad -OutputPath $exe -BaseDirectory $root }
        catch {
            $e = $_.Exception
            while ($e.InnerException) { $e = $e.InnerException }
            if ($e.GetType().FullName -ne 'STL.Compiler.CompilerException') { throw }
            $failed = $true
        }
        if (!$failed -or (Test-Path -LiteralPath $exe)) { throw "Unexpected success: $bad" }
    }
    $result = Invoke-StlExecute -Service $service -Source 'writeln binTell(0)' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result,$null)) {
        throw 'Interpreter accepted native-only file handle.'
    }
    Write-Host 'PASS failure modes, native-only enforcement, import relocation'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
