param(
    [Parameter(Mandatory=$true)] [string] $AssemblyPath,
    [switch] $DesktopGui,
    [switch] $Managed,
    [string] $BridgeDirectory = (Join-Path $PSScriptRoot '..\examples\managed'),
    [string] $LogDirectory = (Join-Path $PSScriptRoot 'validation-logs'),
    [ValidateRange(30,3600)] [int] $TimeoutSeconds = 600,
    [string] $AggregateFixture,
    [switch] $Bootstrap
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::Is64BitProcess) {
    throw 'Run with 64-bit Windows PowerShell 5.1 (powershell.exe).'
}
$assembly = (Resolve-Path -LiteralPath $AssemblyPath).Path
if (-not (Test-Path -LiteralPath $assembly -PathType Leaf)) { throw 'STL assembly not found.' }
if ([IO.Path]::GetExtension($assembly) -ine '.exe') { throw 'Pass the built STL.exe; editor worker tests require an executable.' }
$logRoot = [IO.Path]::GetFullPath($LogDirectory)
[IO.Directory]::CreateDirectory($logRoot) | Out-Null
$run = Join-Path $logRoot (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
[IO.Directory]::CreateDirectory($run) | Out-Null
$ps = Join-Path $PSHOME 'powershell.exe'
$guiFlags = @('STL_TEST_DESKTOP_GUI','STL_TEST_DESKTOP_CALLBACKS','STL_TEST_DESKTOP_DIALOGS','STL_TEST_DESKTOP_MESSAGE_LOOP','STL_TEST_DESKTOP_WNDPROC')
$oldFlags = @{}
foreach ($flag in $guiFlags) {
    $oldFlags[$flag] = [Environment]::GetEnvironmentVariable($flag, 'Process')
    [Environment]::SetEnvironmentVariable($flag, $(if ($DesktopGui) { '1' } else { '0' }), 'Process')
}
function Invoke-Suite([string]$name,[string]$script,[string]$extra,[ValidateSet('AssemblyPath','Exe')][string]$pathParameter = 'AssemblyPath') {
    $stdout = Join-Path $run ($name + '.stdout.txt')
    $stderr = Join-Path $run ($name + '.stderr.txt')
    # Windows filenames cannot contain quotation marks. Quote every path for
    # Start-Process, whose ArgumentList is passed as one command-line string.
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $script + '" -' + $pathParameter + ' "' + $assembly + '"' + $extra
    $process = Start-Process -FilePath $ps -ArgumentList $arguments -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $timedOut = $false
    try {
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $timedOut = $true
            # Terminate this suite and any generated EXE it is waiting for.
            & (Join-Path $env:SystemRoot 'System32\taskkill.exe') /PID $process.Id /T /F 2>&1 | Out-Null
            [void]$process.WaitForExit(5000)
        }
        $code = if ($timedOut) { -1 } else { $process.ExitCode }
    } finally { $process.Dispose() }
    $passes = @(Get-Content -LiteralPath $stdout | Where-Object { $_ -match '^PASS(?:\s|:)' }).Count
    $state = if ($timedOut) { 'TIMEOUT' } elseif ($code -eq 0 -and $passes -gt 0) { 'PASS' } else { 'FAIL' }
    $record = [PSCustomObject]@{ Suite=$name; Status=$state; PassLines=$passes; ExitCode=$code; Stdout=$stdout; Stderr=$stderr }
    Write-Host "$name : $state ($passes PASS lines)"
    if ($state -ne 'PASS') {
        Get-Content -LiteralPath $stdout -Tail 12 | ForEach-Object { Write-Host $_ }
        Get-Content -LiteralPath $stderr -Tail 12 | ForEach-Object { Write-Host $_ }
    }
    return $record
}
$results = @()
try {
    $results += Invoke-Suite 'native-link' (Join-Path $PSScriptRoot 'NativeLinkSmoke.ps1') ''
    $results += Invoke-Suite 'native' (Join-Path $PSScriptRoot 'NativeCompilerSmoke.ps1') ''
    $results += Invoke-Suite 'lambda' (Join-Path $PSScriptRoot 'LambdaSmoke.ps1') ''
    $results += Invoke-Suite 'machine' (Join-Path $PSScriptRoot 'NativeMachineSmoke.ps1') ''
    $results += Invoke-Suite 'editor-worker' (Join-Path $PSScriptRoot 'EditorWorkerSmoke.ps1') '' 'Exe'
    $results += Invoke-Suite 'no-emulated-lowlevel' (Join-Path $PSScriptRoot 'NoEmulatedLowLevelSmoke.ps1') '' 'Exe'
    $results += Invoke-Suite 'typed-bitwise' (Join-Path $PSScriptRoot 'TypedBitwiseSmoke.ps1') ''
    $results += Invoke-Suite 'sizeof' (Join-Path $PSScriptRoot 'SizeOfSmoke.ps1') ''
    $results += Invoke-Suite 'text-arrays' (Join-Path $PSScriptRoot 'TextArraysSmoke.ps1') ''
    $results += Invoke-Suite 'empty-typed-arrays' (Join-Path $PSScriptRoot 'EmptyTypedArraysSmoke.ps1') ''
    $results += Invoke-Suite 'ternary' (Join-Path $PSScriptRoot 'TernarySmoke.ps1') ''
    $results += Invoke-Suite 'array-memory' (Join-Path $PSScriptRoot 'NativeArrayMemorySmoke.ps1') ''
    $results += Invoke-Suite 'array-comprehension' (Join-Path $PSScriptRoot 'ArrayComprehensionSmoke.ps1') ''
    $results += Invoke-Suite 'binary-files' (Join-Path $PSScriptRoot 'NativeBinaryFilesSmoke.ps1') ''
    $results += Invoke-Suite 'raw-structures' (Join-Path $PSScriptRoot 'NativeRawStructuresSmoke.ps1') ''
    $results += Invoke-Suite 'composite-layouts' (Join-Path $PSScriptRoot 'NativeCompositeLayoutsSmoke.ps1') ''
    $results += Invoke-Suite 'tracked-memory' (Join-Path $PSScriptRoot 'NativeTrackedMemorySmoke.ps1') ''
    $results += Invoke-Suite 'atomic-words' (Join-Path $PSScriptRoot 'NativeAtomicWordsSmoke.ps1') ''
    $results += Invoke-Suite 'native-threads' (Join-Path $PSScriptRoot 'NativeThreadsSmoke.ps1') ''
    $results += Invoke-Suite 'native-sync' (Join-Path $PSScriptRoot 'NativeSyncSmoke.ps1') ''
    $results += Invoke-Suite 'native-tcp' (Join-Path $PSScriptRoot 'NativeTcpSmoke.ps1') ''
    $results += Invoke-Suite 'native-tcp-ready' (Join-Path $PSScriptRoot 'NativeTcpReadySmoke.ps1') ''
    $results += Invoke-Suite 'native-udp' (Join-Path $PSScriptRoot 'NativeUdpSmoke.ps1') ''
    $results += Invoke-Suite 'native-ipv6' (Join-Path $PSScriptRoot 'NativeIpv6Smoke.ps1') ''
    $results += Invoke-Suite 'native-https' (Join-Path $PSScriptRoot 'NativeHttpsSmoke.ps1') ''
    $results += Invoke-Suite 'native-multicast' (Join-Path $PSScriptRoot 'NativeMulticastSmoke.ps1') ''
    $results += Invoke-Suite 'native-tls' (Join-Path $PSScriptRoot 'NativeTlsSmoke.ps1') ''
    $results += Invoke-Suite 'native-async' (Join-Path $PSScriptRoot 'NativeAsyncSmoke.ps1') ''
    if ($AggregateFixture) {
        $fixture = (Resolve-Path -LiteralPath $AggregateFixture).Path
        $results += Invoke-Suite 'aggregate-abi' (Join-Path $PSScriptRoot 'NativeAggregateABISmoke.ps1') (' -FixtureDll "' + $fixture + '"')
    } else { Write-Host 'SKIP aggregate ABI (use -AggregateFixture <x64 fixture DLL>)' }
    if ($Bootstrap) {
        $results += Invoke-Suite 'bootstrap' (Join-Path $PSScriptRoot 'BootstrapSmoke.ps1') ''
    } else { Write-Host 'SKIP experimental bootstrap (use -Bootstrap)' }
    if ($Managed) {
        $bridge = (Resolve-Path -LiteralPath $BridgeDirectory).Path
        foreach ($dll in @('stlmanaged.dll','ManagedDemo.dll')) {
            if (-not (Test-Path -LiteralPath (Join-Path $bridge $dll) -PathType Leaf)) { throw "Build the managed bridge first: $dll missing." }
        }
        $results += Invoke-Suite 'managed' (Join-Path $PSScriptRoot 'NativeManagedSmoke.ps1') (' -BridgeDirectory "' + $bridge.TrimEnd('\') + '"')
    } else { Write-Host 'SKIP managed bridge (use -Managed after building it)' }
    if (-not $DesktopGui) { Write-Host 'SKIP interactive desktop checks (use -DesktopGui on an interactive desktop)' }
} finally {
    foreach ($flag in $guiFlags) { [Environment]::SetEnvironmentVariable($flag, $oldFlags[$flag], 'Process') }
    $summary = [PSCustomObject]@{ Assembly=$assembly; DesktopGui=[bool]$DesktopGui; Managed=[bool]$Managed; AggregateFixture=$AggregateFixture; Bootstrap=[bool]$Bootstrap; Suites=$results }
    $summary | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'summary.json') -Encoding UTF8
    Write-Host "Validation logs: $run"
}
if (@($results | Where-Object { $_.Status -ne 'PASS' }).Count -gt 0) { exit 1 }
exit 0
