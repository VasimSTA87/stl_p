param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$compile = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true).GetMethod('CompileToFileInProject')
$service = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
try {
    $source = @'
writeln comptime(6 * (2 + 5))
writeln comptime(7 / 2) * 2
writeln comptime(uint64 18446744073709551614 + uint64 1)
writeln comptime((uint8 42 & uint8 15) == uint8 10)
writeln comptime(comptime(4 + 4) * 8)
'@
    $expected = "42`n7`n18446744073709551615`n1`n64"
    $result = Invoke-StlExecute -Service $service -Source $source -BaseDirectory $root -CurrentFile '<main>'
    if ($result.Error -or ($result.Output.Trim() -replace "`r","") -cne $expected) {
        throw "Interpreter mismatch $($result.Error) $($result.Output)"
    }
    $exe = Join-Path $root 'test.exe'
    Invoke-StlCompile -Method $compile -Source $source -OutputPath $exe -BaseDirectory $root
    $actual = (& $exe) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $actual.Trim() -cne $expected) { throw "Native mismatch $actual" }
    $bad = Join-Path $root 'invalid.exe'
    foreach ($expr in 'x + 1','1 / 0','uint8 255 + uint8 1','sin(0)','1 2','') {
        try {
            Invoke-StlCompile -Method $compile -Source "x = 3`nwriteln comptime($expr)" -OutputPath $bad -BaseDirectory $root
        } catch {
            if ($_.Exception.ToString() -notmatch 'comptime' -or (Test-Path $bad)) { throw }
            continue
        }
        throw "Invalid expression compiled successfully [$expr]"
    }
    Write-Output 'Comptime tests passed'
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
