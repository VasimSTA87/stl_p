# Regression for Windows PowerShell 5.1's ETS wrappers inside object[].
# Does not load STL.exe or run any network code.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReflectionTestHelpers.ps1')
Add-Type -TypeDefinition @'
public sealed class StlReflectionArgumentFixture
{
    public static string Source, OutputPath, BaseDirectory, SourceFile;
    public static void Compile(string source, string output, string root, string file)
    {
        Source = source; OutputPath = output; BaseDirectory = root; SourceFile = file;
    }
    public string Execute(string source, string root, string file, bool stream)
    {
        return source + "|" + root + "|" + file + "|" + stream.ToString();
    }
}
'@
$root = Join-Path ([IO.Path]::GetTempPath()) ('stl-reflection-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
try {
    $file = Join-Path $root 'test.stl'
    $output = Join-Path $root 'test.exe'
    [IO.File]::WriteAllText($file, 'writeln 42')
    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath $file
    # Force an extended PowerShell object as well as provider-origin strings.
    $source = Add-Member -InputObject $source -MemberType NoteProperty -Name RegressionMarker -Value 1 -PassThru
    $method = [StlReflectionArgumentFixture].GetMethod('Compile')
    Invoke-StlCompile -Method $method -Source $source -OutputPath $output -BaseDirectory $root
    if ([StlReflectionArgumentFixture]::Source -cne 'writeln 42' -or
        [StlReflectionArgumentFixture]::OutputPath -cne $output -or
        [StlReflectionArgumentFixture]::BaseDirectory -cne $root -or
        $null -ne [StlReflectionArgumentFixture]::SourceFile) {
        throw 'Compile argument marshaling returned incorrect values or lost null.'
    }
    Invoke-StlCompile -Method $method -Source $source -OutputPath $output -BaseDirectory $root -SourceFile $file
    if ([StlReflectionArgumentFixture]::SourceFile -cne $file) {
        throw 'Explicit source file was not passed through.'
    }
    $service = New-Object StlReflectionArgumentFixture
    $actual = Invoke-StlExecute -Service $service -Source $source -BaseDirectory $root -CurrentFile '<main>'
    if ($actual -cne ('writeln 42|' + $root + '|<main>|False')) {
        throw 'Interpreter argument marshaling failed.'
    }
    $actual = Invoke-StlExecute -Service $service -Source $source -BaseDirectory $root -CurrentFile '<main>' -StreamOutput $true
    if ($actual -cne ('writeln 42|' + $root + '|<main>|True')) {
        throw 'Interpreter stream flag marshaling failed.'
    }
    Write-Host 'PASS CLR reflection arguments, wrapped strings, source filename and boolean flag'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
