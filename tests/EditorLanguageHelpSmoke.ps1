param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$static = [Reflection.BindingFlags]'NonPublic,Static'
$instance = [Reflection.BindingFlags]'NonPublic,Instance'
$editor = $assembly.GetType('STL.Editor.Editor', $true)
$helpType = $assembly.GetType('STL.Editor.EditorLanguageHelp', $true)
$signatureType = $assembly.GetType('STL.Editor.EditorSignature', $true)
$catalogType = $assembly.GetType('STL.Editor.EditorBuiltinCatalog', $true)
$regex = $editor.GetField('Tokens', $static).GetValue($null)
$catalog = $catalogType.GetField('Entries', $static).GetValue($null)
if ($catalog.Count -lt 486) { throw 'Incomplete builtin catalog' }
foreach ($name in @('sizeof','comptime','encode','textLength','atomicStore64','tcpConnect','gcDisable','sharedLoad32','reduce','arrSet')) {
    if (!$catalog.ContainsKey($name)) { throw "Missing signature: $name" }
}
$names = $editor.GetField('BuiltinSet', $static).GetValue($null)
foreach ($name in $names) {
    if (!$catalog.ContainsKey($name)) { throw "Builtin without a signature: $name" }
}
$keys = $editor.GetField('KeywordSet', $static).GetValue($null)
$types = $editor.GetField('TypeSet', $static).GetValue($null)
if (!$keys.Contains('comptime') -or !$types.Contains('utf8') -or $names.Contains('newArray')) { throw 'Incorrect highlighting catalog' }
Write-Host "PASS catalog ($($catalog.Count) signatures)"

$constructor = $helpType.GetConstructors($instance)[0]
$callAt = $helpType.GetMethod('CallAt', $instance)
$nameField = $signatureType.GetField('Name', $instance)
function Test-Call([string]$source, [string]$expected, [int]$argument) {
    $help = $constructor.Invoke([object[]]@($source, $regex))
    $argsForCall = [object[]]@([int]$source.Length, [int]0, [int]0)
    $result = $callAt.Invoke($help, $argsForCall)
    if ($expected -eq '') {
        if ($null -ne $result) { throw "Unexpected call tip: $source" }
    } else {
        if ($null -eq $result -or $nameField.GetValue($result) -cne $expected -or $argsForCall[2] -ne $argument) {
            throw "Wrong call tip for $source (expected $expected argument $argument)"
        }
    }
    Write-Host "PASS call tip: $source"
}
Test-Call 'memCopy(' 'memCopy' 0
Test-Call 'memCopy(p + uint64 4 q ' 'memCopy' 2
Test-Call 'tcpConnect(s ipv4(127 0 ' 'ipv4' 2
Test-Call 'tcpConnect(s ipv4(127 0 0 1) 443' 'tcpConnect' 2
Test-Call 'sizeof(uint8 42' 'sizeof' 0
Test-Call 'arrGet(a[1] 2' 'arrGet' 1
Test-Call 'map(a x => x * 2' 'map' 1
Test-Call 'encode("hello' 'encode' 0
Test-Call 'function sum(a b) { return a+b } sum(4 ' 'sum' 1
Test-Call '// memCopy(' '' -1
Test-Call '"memCopy("' '' -1
Test-Call 'sizeof(42)' '' -1
