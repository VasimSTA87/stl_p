# Windows PowerShell can retain ETS PSObject wrappers on strings coming from
# Get-Content, Join-Path, or pipeline/function output. MethodInfo.Invoke
# does not perform PowerShell's per-element coercion on an object[].
# First cross a CLR string[] type boundary, then copy the real CLR strings
# into object[] without emitting individual values through the pipeline.
function Invoke-StlCompile {
    param(
        [Reflection.MethodInfo]$Method,
        [string]$Source,
        [string]$OutputPath,
        [string]$BaseDirectory,
        [string]$SourceFile
    )
    [string[]]$text = @($Source, $OutputPath, $BaseDirectory, $SourceFile)
    [object[]]$parameters = [Array]::CreateInstance([object], 4)
    [Array]::Copy($text, $parameters, 4)
    # Preserve the null optional source filename expected by the compiler.
    if ([string]::IsNullOrEmpty($SourceFile)) {
        [Array]::Clear($parameters, 3, 1)
    }
    [void]$Method.Invoke($null, $parameters)
}

function Invoke-StlExecute {
    param(
        [object]$Service,
        [string]$Source,
        [string]$BaseDirectory,
        [string]$CurrentFile,
        [bool]$StreamOutput = $false
    )
    [string[]]$text = @($Source, $BaseDirectory, $CurrentFile)
    [bool[]]$flag = @($StreamOutput)
    [object[]]$parameters = [Array]::CreateInstance([object], 4)
    [Array]::Copy($text, $parameters, 3)
    [Array]::Copy($flag, 0, $parameters, 3, 1)
    $target = $Service.PSObject.BaseObject
    $target.GetType().GetMethod('Execute').Invoke($target, $parameters)
}
