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
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-machine-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
function Test-Run([string]$source, [string]$expected, [int]$exitCode=0) {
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
        if (!$p.WaitForExit(10000)) { throw 'Native machine test timeout.' }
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
    $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeMachine.stl')
    $expected = (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeMachine.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS memory widths, exact uint64, copy, registers, flags, timestamp'
    $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeMachineBlocks.stl')
    $expected = (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeMachineBlocks.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS asm64 blocks, local jumps, scratch slots, SSE2 and memory integration'
    $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeDirectRegisters.stl')
    $expected = (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'NativeDirectRegisters.expected.txt')).Trim() -replace "`r`n","`n"
    Test-Run $source $expected
    Write-Host 'PASS direct registers, aliases, arithmetic, calls, loops and expressions'
    foreach ($name in @('NativeDirectCpu','NativeMemoryFill','NativeMemorySearch','NativeBinaryMemory')) {
        $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot ($name + '.stl'))
        $expected = (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot ($name + '.expected.txt'))).Trim() -replace "`r`n","`n"
        Test-Run $source $expected
        Write-Host "PASS $name"
    }
    Test-Run 'p=memAlloc(8) memStoreI8(p 128)' 'integer overflow' 2
    Test-Run 'p=memAlloc(8) memStore16BE(p 65536)' 'integer overflow' 2
    Test-Run 'writeln memLoadI32BE(0)' 'null address' 2
    Test-Run 'writeln memReverse(0 0)' 'null address' 2
    Test-Run 'writeln memCount(1 1 67108865)' 'size exceeds' 2
    Test-Run 'writeln memFindLast(0 1 0)' 'null address' 2
    Test-Run 'writeln memReverse(uint64 18446744073709551615 2)' 'address range overflow' 2
    Test-Run ':rsp = 1' 'enable manualStack' 2
    Test-Run 'writeln :rbp' 'enable manualStack' 2
    Test-Run 'pop :rax' 'CPU stack out of bounds' 2
    Test-Run 'ret' 'ret without call' 2
    Test-Run ':eax / 0' 'register division by zero' 2
    Test-Run 'p=memAlloc(2) :eax = [p]' 'range exceeds allocation' 2
    Test-Run 'p=memAlloc(8) :xmm0 = [p]' 'range exceeds allocation' 2
    Test-Run ':al = uint16 256' 'integer overflow' 2
    Test-Run 'writeln memLoad8(0)' 'null address' 2
    Test-Run 'writeln memAlloc(0)' 'zero size' 2
    Test-Run 'p=memAlloc(8) memStore8(p 256)' 'integer overflow' 2
    # The interpreter must refuse native-only instructions.
    $result = Invoke-StlExecute -Service $service -Source 'writeln asm64(0 ":rax = 1")' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result, $null)) { throw 'Interpreter incorrectly accepted native-only code.' }
    $result = Invoke-StlExecute -Service $service -Source ':eax = 1 writeln :eax' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result, $null)) { throw 'Interpreter accepted direct registers.' }
    $result = Invoke-StlExecute -Service $service -Source 'writeln memLoadI16BE(1)' -BaseDirectory $root -CurrentFile '<main>'
    if ($null -eq $result.GetType().GetProperty('Error').GetValue($result, $null)) { throw 'Interpreter accepted native-only memory access.' }
    foreach ($bad in @('writeln memLoadI16BE()','writeln memStore64BE(1)','writeln memReverse(1)',
        'writeln memFindLast(1 2)','writeln memCount(1 2)','writeln memLoad8BE(1)','jmp $missing','$same $same',':ah = 1',':xmm0 = :ymm1','pop :eax','cpuHas("bogus")',':bad = 2',
        'writeln asm64 { :al = 256 }','writeln asm64 { :ax + :bl }',
        'writeln asm64(0 ":rsp = 1")','writeln asm64(0 ":rbp = 1")',
        'writeln asm64 { jmp missing }','writeln asm64 { label again label again }',
        'writeln asm64 { :rax spill 32 }','writeln asm64 { :eax restore 1 }',
        'writeln asm64 { :xmm6 = :rax }','writeln asm64 { :r12 + :eax }',
        'writeln asm64 { :xmm1 = :eax }','writeln asm64 { :rax rol 64 }',
        'writeln asm64(0 ":rax + :ecx")','writeln asm64(0 ":rax << 64")',
        'writeln asm64(0 ":rax + #100000000")',
        's=":rax = 1" writeln asm64(0 s)','writeln memLoad8()')) {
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
    Write-Host 'PASS native-only rejection and instruction validation'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
