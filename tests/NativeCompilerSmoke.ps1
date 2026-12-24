param(
    [Parameter(Mandatory = $true)] [string] $AssemblyPath
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Run this test using Windows PowerShell 5.1 (powershell.exe), not pwsh.'
}
if (-not [Environment]::Is64BitProcess) { throw 'Use 64-bit Windows PowerShell 5.1.' }
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $AssemblyPath).Path)
# Native is now the only compiler backend. Keep the shared diagnostic type.
foreach ($removedType in @('LlvmIrCompiler','LlvmCompilationService','MiniSourceParser','IrValue','StlRuntimeAbi','ProgramNode')) {
    if ($null -ne $assembly.GetType(('STL.Compiler.' + $removedType), $false)) {
        throw "Unexpected legacy compiler type: $removedType"
    }
}
[void] $assembly.GetType('STL.Compiler.CompilerException', $true)
$type = $assembly.GetType('STL.Compiler.Native.NativeCompiler', $true)
$compile = $type.GetMethod('CompileToFileInProject')
$temp = Join-Path ([IO.Path]::GetTempPath()) ('stl-native-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($temp) | Out-Null
function Test-Program([string] $name, [string] $source, [string] $expected, [int] $expectedExit = 0, [string] $stdin = $null) {
    $exe = Join-Path $temp ($name + '.exe')
    $compile.Invoke($null, [object[]] @($source, $exe, $temp, $null)) | Out-Null
    $bytes = [IO.File]::ReadAllBytes($exe)
    if ([BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) { throw "$name : invalid MZ" }
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    if ([BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550 -or
        [BitConverter]::ToUInt16($bytes, $pe + 4) -ne 0x8664 -or
        [BitConverter]::ToUInt16($bytes, $pe + 24) -ne 0x20B) { throw "$name : invalid AMD64 PE32+" }
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo.FileName = $exe
    $process.StartInfo.WorkingDirectory = $temp
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.RedirectStandardOutput = $true
    $process.StartInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $process.StartInfo.RedirectStandardError = $true
    $process.StartInfo.RedirectStandardInput = ($null -ne $stdin -and $stdin.Length -gt 0)
    $process.StartInfo.CreateNoWindow = $true
    try {
        [void] $process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($process.StartInfo.RedirectStandardInput) {
            $process.StandardInput.Write($stdin)
            $process.StandardInput.Close()
        }
        if (-not $process.WaitForExit(10000)) {
            $process.Kill()
            $process.WaitForExit()
            throw "$name : execution timed out"
        }
        $actual = $stdout.GetAwaiter().GetResult().Replace("`r`n", "`n").TrimEnd([char]10)
        $details = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne $expectedExit -or $actual -cne $expected) {
            throw "$name : expected '$expected', got '$actual', exit=$($process.ExitCode), stderr=$details"
        }
    }
    finally { $process.Dispose() }
    Write-Host "PASS $name"
}
function Test-Rejected([string] $name, [string] $source) {
    $exe = Join-Path $temp ($name + '.exe')
    $rejected = $false
    try { $compile.Invoke($null, [object[]] @($source, $exe, $temp, $null)) | Out-Null }
    catch {
        $errorObject = $_.Exception
        while ($errorObject.InnerException) { $errorObject = $errorObject.InnerException }
        if ($errorObject.GetType().FullName -ne 'STL.Compiler.CompilerException') { throw }
        $rejected = $true
    }
    if (-not $rejected -or (Test-Path $exe)) { throw "$name : expected a compiler error and no EXE" }
    Write-Host "PASS $name (rejected)"
}
# Compare the same program and expected output in both execution modes.
# StlExecutionService resets named structures on each invocation.
function Test-StructureParity([string] $name, [string] $source, [string] $expected) {
    Test-Program $name $source $expected
    $serviceType = $assembly.GetType('STL.Editor.StlExecutionService', $true)
    $service = [Activator]::CreateInstance($serviceType, $true)
    $result = $serviceType.GetMethod('Execute').Invoke($service, [object[]] @($source, $temp, '<main>', $false))
    $resultType = $result.GetType()
    $errorValue = $resultType.GetProperty('Error').GetValue($result, $null)
    if ($null -ne $errorValue) { throw "$name : interpreter error: $errorValue" }
    $actual = $resultType.GetProperty('Output').GetValue($result, $null).Replace("`r`n", "`n").TrimEnd([char]10)
    if ($actual -cne $expected) { throw "$name : interpreter expected '$expected', got '$actual'" }
    Write-Host "PASS $name (interpreter parity)"
}
try {
    Test-Program 'numeric' "a = 1`nb = a + 2`nwriteln b" '3'
    Test-Program 'opt-constant-tree' 'writeln ((2 + 3) * (8 - 2)) / 5 writeln -(-7)' "6`n7"
    Test-Program 'opt-right-slot' 'a = 20 b = 4 writeln a + b writeln a - b writeln a * b writeln a / b' "24`n16`n80`n5"
    Test-Program 'opt-right-constant' 'a = 20 writeln a + 4 writeln a - 4 writeln a * 4 writeln a / 4' "24`n16`n80`n5"
    Test-Program 'opt-side-effects' 'function f() { writeln 9 return 20 } b = 4 writeln f() - b writeln f() / 4' "9`n16`n9`n5"
    Test-Program 'opt-string-fallback' 'a = "v" writeln a + (2 + 3) writeln (2 + 3) + a' "v5`n5v"
    Test-Program 'opt-exact-limit' 'writeln (9007199254740990 + 1) == 9007199254740991 writeln (9007199254740991 + 2) == 9007199254740992 writeln (1000000000000 * 1000000000000) > 9007199254740991' "1`n1`n1"
    Test-Program 'opt-signed-zero' 'a = -0 writeln (1 / a) < 0 writeln (1 / (-0)) < 0 writeln (1 / (0 - 0)) > 0 writeln (1 / (a * 2)) < 0' "1`n1`n1`n1"
    Test-Program 'opt-fraction-nan' 'writeln 5 / 2 writeln (0 / 0) != (0 / 0) writeln (1 / 0) > 0' "2.5`n1`n1"
    # Before direct right operands, 520 distinct expressions consumed more than
    # the frame's 497 slots, even though each used only one live local variable.
    $longArithmetic = 'a = 0' + "`n" + (('a = a + 1' + "`n") * 520) + 'writeln a'
    Test-Program 'opt-frame-pressure' $longArithmetic '520'
    Test-Rejected 'opt-undefined-right' 'a = 1 writeln a + missingVariable'
    Test-Rejected 'opt-array-arithmetic' 'a = newArray(1, 2) writeln a + 2'
    Test-Program 'precedence' "a = 8`nb = (a - 2) * 3 / 2`nwriteln b" '9'
    Test-Program 'fraction' 'writeln 5 / 2' '2.5'
    Test-Program 'negative' "a = 3`nwriteln -a`na = a + 1`nwriteln a" "-3`n4"
    Test-Program 'nested' 'writeln 10 - (6 / (1 + 2))' '8'
    Test-Program 'write' "write 1`nwriteln 2" '12'
    Test-Program 'constants' 'writeln zero + 2' '2'
    Test-Rejected 'undefined' 'writeln missingVariable'
    Test-Program 'string' 'writeln "hello"' 'hello'
    Test-Program 'format' 'writeln "100% %s %n"' '100% %s %n'
    Test-Program 'string-var' ('a = "hello"' + "`n" + 'b = a' + "`n" + 'a = 5' + "`n" + 'write b' + "`n" + 'writeln a') 'hello5'
    Test-Program 'string-operations' 'writeln "a" + "b"' 'ab'
    Test-Program 'ordinary-ax-variable' 'AX = 1 writeln AX' '1'
    Test-Rejected 'removed-register-api' 'writeln getReg("AX")'
    Test-Program 'if-else' 'a = 2 if a > 1 { writeln 10 } else { writeln 20 } if a < 1 { writeln 30 } else { writeln 40 }' "10`n40"
    Test-Program 'comparison' 'writeln 2 == 2 writeln 2 != 2 writeln 2 < 3 writeln 3 <= 2 writeln 3 > 2 writeln 2 >= 2' "1`n0`n1`n0`n1`n1"
    Test-Program 'logic' 'writeln 1 && 2 writeln 1 && 0 writeln 0 || -2 writeln !0 writeln !3' "1`n0`n1`n1`n0"
    Test-Program 'unordered' 'n = 0 / 0 writeln n == n writeln n != n writeln n < 1 writeln n <= 1 writeln n > 1 writeln n >= 1 if n { writeln 1 } writeln !n' "0`n1`n0`n0`n0`n0`n1`n0"
    Test-Program 'while' 'i = 0 while i < 3 { i++ writeln i }' "1`n2`n3"
    Test-Program 'zero-iterations' 'i = 5 while i < 2 { i++ } writeln i' '5'
    Test-Program 'do-while' 'i = 0 do { i++ } while i < 3 writeln i' '3'
    Test-Program 'do-once' 'i = 0 do { i++ } while 0 writeln i' '1'
    Test-Program 'for' 'sum = 0 for i = 0 i < 4 i++ { sum += i } writeln sum' '6'
    Test-Program 'break-continue' 'i = 0 while i < 6 { i++ if i == 2 { continue } if i == 5 { break } writeln i }' "1`n3`n4"
    Test-Program 'for-continue' 'for i = 0 i < 4 i++ { if i == 1 { continue } writeln i }' "0`n2`n3"
    Test-Program 'do-continue' 'i = 0 do { i++ if i < 3 { continue } writeln i } while i < 3' '3'
    Test-Program 'nested-loops' 'for i = 0 i < 2 i++ { j = 0 while j < 3 { j++ if j == 2 { break } writeln i * 10 + j } }' "1`n11"
    Test-Program 'both-branches' 'if 1 { x = 2 } else { x = 3 } writeln x' '2'
    Test-Program 'string-branches' 'a = "before" if 1 { a = "after" } writeln a' 'after'
    Test-Rejected 'maybe-assigned' 'if 0 { x = 2 } writeln x'
    Test-Rejected 'loop-assigned' 'while 0 { x = 2 } writeln x'
    Test-Rejected 'type-change-in-loop' 'a = 1 while a { a = "text" }'
    Test-Rejected 'break-outside-loop' 'break'
    Test-Rejected 'continue-outside-loop' 'continue'
    Test-Program 'function-add' 'function add(a b) { return a + b } writeln add(10, 20)' '30'
    Test-Program 'function-default' 'function say() { writeln 7 } say() writeln say()' "7`n7`n0"
    Test-Program 'function-recursion' 'function fact(n) { if n <= 1 { return 1 } return n * fact(n - 1) } writeln fact(6)' '720'
    Test-Program 'function-fibonacci' 'function fib(n) { if n <= 1 { return n } return fib(n - 1) + fib(n - 2) } writeln fib(10)' '55'
    Test-Program 'function-arguments' 'function six(a b c d f g) { return a + b + c + d + f + g } writeln six(1, 2, 3, 4, 5, 6)' '21'
    Test-Program 'function-nested-args' 'function twice(x) { return x * 2 } function sum(a b c) { return a + b + c } writeln sum(twice(2), twice(3) + 1, twice(4))' '19'
    Test-Program 'function-local' 'x = 10 function f(x) { x = x + 1 return x } writeln f(2) writeln x' "3`n10"
    Test-Program 'function-forward' 'writeln f(5) function f(x) { return x * 2 }' '10'
    Test-Program 'function-mutual-recursion' 'function even(n) { if n == 0 { return 1 } return odd(n - 1) } function odd(n) { if n == 0 { return 0 } return even(n - 1) } writeln even(10) writeln odd(10)' "1`n0"
    Test-Program 'function-return-loop' 'function f(n) { while n > 0 { if n == 2 { return n } n-- } return 0 } writeln f(5)' '2'
    Test-Program 'function-output' 'function f(a) { writeln "value" writeln a return a + 1 } writeln f(4)' "value`n4`n5"
    Test-Rejected 'function-arity' 'function f(a) { return a } writeln f()'
    Test-Rejected 'function-missing' 'writeln noSuchFunction(1)'
    Test-Program 'function-string-argument' 'function f(a) { return a } writeln f("text")' 'text'
    Test-Program 'function-string-return' 'function f() { return "text" } writeln f()' 'text'
    Test-Rejected 'function-duplicate' 'function f() { return 1 } function f() { return 2 }'
    Test-Rejected 'function-duplicate-param' 'function f(a a) { return a }'
    Test-Rejected 'function-nested-definition' 'if 1 { function f() { return 1 } }'
    Test-Rejected 'function-global-read' 'x = 4 function f() { return x } writeln f()'
    Test-Rejected 'return-outside-function' 'return 1'
    Test-Program 'array-size' 'n = 4 a = newArray(n) writeln len(a)' '4'
    Test-Program 'array-empty' 'a = newArray() writeln len(a) b = newArray(0) writeln len(b)' "0`n0"
    Test-Program 'array-values' 'a = newArray(1, 2.5, -3) writeln len(a) writeln a[1] writeln a[2]' "3`n2.5`n-3"
    Test-Program 'array-index' 'a = newArray(3) a[0] = 4 a[1] = a[0] * 2 a[2] = -1 a[1] += 2 writeln a[1] writeln a[2]' "10`n-1"
    Test-Program 'array-loop' 'a = newArray(5) for i = 0 i < len(a) i++ { a[i] = (i + 1) * 2 } sum = 0 for i = 0 i < len(a) i++ { sum += a[i] } writeln sum' '30'
    Test-Program 'array-alias' 'a = newArray(2, 3) b = a b[0] = 7 writeln a[0] a = newArray(4, 5) writeln b[0] writeln a[0]' "7`n7`n4"
    Test-Program 'array-builtins' 'a = newArray(2) writeln arrSet(a, 1, 9) writeln arrGet(a, 1)' "9`n9"
    Test-Program 'array-temp' 'writeln arrGet(newArray(8, 9), 0) writeln len(newArray(3))' "8`n3"
    Test-Program 'array-local' 'function f(n) { a = newArray(n) a[0] = n * 2 return a[0] } writeln f(4) writeln f(6)' "8`n12"
    Test-Program 'array-index-truncation' 'a = newArray(9, 8) writeln a[1.9] writeln a[-0.5]' "8`n9"
    Test-Program 'array-negative-index' 'a = newArray(1, 2) writeln a[-1]' 'STL runtime error: array index out of range' 2
    Test-Program 'array-upper-index' 'a = newArray(1, 2) a[2] = 3' 'STL runtime error: array index out of range' 2
    Test-Program 'array-nan-index' 'a = newArray(1, 2) writeln a[0 / 0]' 'STL runtime error: array index out of range' 2
    Test-Program 'array-uninitialized' 'a = newArray(2) writeln a[0]' 'STL runtime error: array element is not initialized' 2
    Test-Program 'array-negative-size' 'a = newArray(-1)' 'STL runtime error: array size out of range (0..10000000)' 2
    Test-Program 'array-large-size' 'a = newArray(10000001)' 'STL runtime error: array size out of range (0..10000000)' 2
    Test-Program 'array-string-element' 'a = newArray(2) a[0] = "text" writeln arrGetString(a,0)' 'text'
    Test-Rejected 'array-not-number' 'a = newArray(2) writeln a + 1'
    Test-Rejected 'array-print' 'a = newArray(2) writeln a'
    Test-Rejected 'array-invalid-type' 'a = 2 writeln a[0]'
    Test-Program 'array-function-arg' 'function f(a) { return a } a = newArray(2, 3) b = f(a) writeln b[0] writeln len(b)' "2`n2"
    Test-Rejected 'array-type-change' 'a = newArray(2) if 1 { a = 2 }'
    Test-Program 'concat-vars' 'a = "hello" b = " world" c = a + b writeln c writeln a' "hello world`nhello"
    Test-Program 'concat-empty' 'writeln "" + "x" writeln "x" + "" writeln len("" + "")' "x`nx`n0"
    Test-Program 'concat-number' 'writeln "n=" + 2.5 writeln 4 + " apples" writeln "x" + (1 + 2)' "n=2.5`n4 apples`nx3"
    Test-Program 'concat-loop' 's = "" for i = 0 i < 3 i++ { s += "x" } writeln s' 'xxx'
    Test-Program 'string-len' 'a = "abc" writeln len(a) writeln len(123)' "3`n3"
    Test-Program 'string-index' 'a = "abc" writeln textChar(a 0) writeln textChar(a 2.9) writeln textChar(a, -0.5)' "a`nc`na"
    Test-Program 'string-compare' 'writeln "a" == "a" writeln "a" != "b" writeln "a" < "b" writeln "b" <= "a" writeln "b" > "a" writeln "a" >= "a" writeln "4" == 4' "1`n1`n1`n0`n1`n1`n1"
    Test-Program 'string-compare-branches' 's = "ok" if s == "ok" { writeln "yes" } else { writeln "no" }' 'yes'
    $ua = [string][char]0x0407 + [char]0x0436 + [char]0x0430
    Test-Program 'unicode-bmp' ('s = "' + $ua + '" writeln textLength(s) writeln textChar(s 0) writeln s + s') ("3`n" + $ua[0] + "`n" + $ua + $ua)
    $emoji = [char]::ConvertFromUtf32(0x1F600)
    Test-Program 'unicode-supplementary' ('s = "a' + $emoji + 'z" writeln textLength(s) writeln textChar(s 3)') "4`nz"
    Test-Program 'unicode-surrogate' ('s = "' + $emoji + '" writeln textChar(s 1)') 'STL runtime error: string index selects a UTF-16 surrogate' 2
    Test-Program 'string-negative-index' 's = "x" writeln textChar(s, -1)' 'STL runtime error: string index out of range' 2
    Test-Program 'string-upper-index' 's = "x" writeln textChar(s 1)' 'STL runtime error: string index out of range' 2
    Test-Program 'string-nan-index' 's = "x" writeln textChar(s 0 / 0)' 'STL runtime error: string index out of range' 2
    Test-Rejected 'string-repeat' 'writeln "x" * 3'
    Test-Program 'string-index-assignment' 's = "x" s[0] = uint8 65 writeln s' 'A'
    Test-Rejected 'string-mixed-compare' 'writeln 1 == "1"'
    Test-Program 'typed-polymorphic' 'function twice(x) { return x + x } writeln twice(4) writeln twice("ab")' "8`nabab"
    Test-Program 'typed-mixed-args' 'function greet(name n) { return name + ": " + n } writeln greet("STL", 7)' 'STL: 7'
    Test-Program 'typed-recursive-text' 'function repeat(s n) { if n <= 0 { return "" } return s + repeat(s, n - 1) } writeln repeat("ab", 3)' 'ababab'
    Test-Program 'typed-recursive-identity' 'function f(s n) { if n == 0 { return s } return f(s, n - 1) } writeln f("ok", 4)' 'ok'
    Test-Program 'typed-mutual-text' 'function a(s n) { if n == 0 { return s } return b(s, n - 1) } function b(s n) { return a(s, n) } writeln b("ok", 4)' 'ok'
    Test-Program 'typed-array-return' 'function make(n) { a = newArray(n) a[0] = 12 return a } b = make(3) writeln len(b) writeln b[0]' "3`n12"
    Test-Program 'typed-array-alias' 'function setFirst(a n) { a[0] = n return a } x = newArray(2, 3) y = setFirst(x, 8) writeln x[0] writeln y[0]' "8`n8"
    Test-Program 'typed-array-recursion' 'function f(a n) { if n == 0 { return a } a[0] += 1 return f(a, n - 1) } x = newArray(4, 5) y = f(x, 3) writeln y[0]' '7'
    Test-Program 'typed-nested-call' 'function id(x) { return x } function f(x) { return id(id(x)) } writeln f("hi") writeln f(5) a = f(newArray(7, 8)) writeln a[1]' "hi`n5`n8"
    Test-Program 'typed-branches' 'function f(n) { if n { return "yes" } else { return "no" } } writeln f(1) writeln f(0)' "yes`nno"
    Test-Program 'typed-index' 'function first(s) { return s[0] } writeln first("abc") writeln first(newArray(9, 8))' "a`n9"
    Test-Program 'typed-forward-chain' 'writeln last(first()) function first() { return "x" } function last(s) { return s + "y" }' 'xy'
    Test-Program 'typed-default' 'function f(s) { writeln s } writeln f("ok")' "ok`n0"
    Test-Program 'typed-assigned-branches' 'function f(n) { if n { x = "a" } else { x = "b" } return x } writeln f(0)' 'b'
    Test-Rejected 'typed-mixed-returns' 'function f(n) { if n { return 1 } return "x" } writeln f(0)'
    Test-Rejected 'typed-implicit-zero' 'function f(n) { if n { return "x" } } writeln f(0)'
    Test-Rejected 'typed-array-as-number' 'function f(x) { return x * 2 } a = f(newArray(2))'
    Test-Rejected 'typed-unresolved-cycle' 'function f(x) { return f(x) } writeln f(1)'
    Test-Rejected 'typed-global-read' 's = "global" function f() { return s } writeln f()'
    Test-Program 'gc-empty' 'writeln gcLiveBytes() writeln gcCollect()' "0`n0"
    Test-Program 'gc-static-literal' 's = "static" writeln gcCollect() > 0 writeln s' "1`nstatic"
    Test-Program 'gc-array-release' 'a = newArray(3) writeln gcLiveBytes() a = 0 writeln gcCollect()' "72`n0"
    Test-Program 'gc-array-alias' 'a = newArray(4, 5) b = a a = 0 writeln gcCollect() writeln b[1] b = 0 writeln gcCollect()' "56`n5`n0"
    Test-Program 'gc-string-release' 's = "ab" + "cd" writeln gcCollect() > 0 writeln s s = uint8 0 writeln gcCollect()' "1`nabcd`n0"
    Test-Program 'gc-discarded-result' 'writeln "a" + "b" writeln gcCollect()' "ab`n0"
    Test-Program 'gc-live-array' 'a = newArray(2, 3) gcCollect() a[1] = 8 writeln a[1]' '8'
    Test-Program 'gc-live-string' 's = "abc" + "def" gcCollect() writeln textChar(s 4) writeln s' "e`nabcdef"
    Test-Program 'gc-caller-root' 'function collect() { gcCollect() return 1 } a = newArray(7, 8) writeln collect() writeln a[1]' "1`n8"
    Test-Program 'gc-argument-root' 'function collect() { gcCollect() return 3 } function f(a n) { gcCollect() return a[0] + n } writeln f(newArray(4, 5), collect()) writeln gcCollect()' "7`n0"
    Test-Program 'gc-intermediate-root' 'function f() { gcCollect() return "z" } writeln ("a" + "b") + f() writeln gcCollect()' "abz`n0"
    Test-Program 'gc-return-root' 'function f() { return "x" + "y" } s = f() gcCollect() writeln s s = uint8 0 writeln gcCollect()' "xy`n0"
    Test-Program 'gc-return-array' 'function f() { return newArray(2, 6) } a = f() gcCollect() writeln a[1] a = 0 writeln gcCollect()' "6`n0"
    Test-Program 'gc-recursive-root' 'function f(n) { a = newArray(n, n + 1) if n > 0 { x = f(n - 1) } else { x = 0 } gcCollect() return a[1] + x } writeln f(8) writeln gcCollect()' "45`n0"
    Test-Program 'gc-auto-array-pressure' 'a = newArray(0) for i = 0 i < 100 i++ { a = newArray(100000) a[0] = i } writeln gcLiveBytes() < 10000000 writeln a[0] a = 0 writeln gcCollect()' "1`n99`n0"
    Test-Program 'gc-auto-string-pressure' 's = "" for i = 0 i < 300 i++ { s += "x" } writeln len(s) writeln gcCollect() < 100000 s = uint8 0 writeln gcCollect()' "300`n1`n0"
    Test-Program 'gc-continue-break' 's = "" for i = 0 i < 100 i++ { s += "x" if i < 50 { continue } break } writeln len(s) s = uint8 0 writeln gcCollect()' "51`n0"
    Test-Program 'gc-condition-temporary' 'if ("a" + "b") == "ab" { writeln gcCollect() }' '0'
    Test-Rejected 'gc-invalid-arity' 'writeln gcCollect(1)'
    Test-Rejected 'gc-live-invalid-arity' 'writeln gcLiveBytes(1)'
    Test-Program 'mixed-values' 'a = newArray(7, "STL", newArray(4,5)) writeln a[0] writeln arrGetString(a,1) writeln arrGet(a,2,1)' "7`nSTL`n5"
    Test-Program 'mixed-store-return' 'a = newArray(2) writeln arrSet(a,0,"abc") writeln arrGetString(a,0) a[0] = 12 writeln a[0]' "abc`nabc`n12"
    Test-Program 'mixed-nested-alias' 'a = newArray(2,3) b = newArray(1) b[0] = a c = arrGetArray(b,0) c[1] = 8 writeln arrGet(b,0,1)' '8'
    Test-Program 'mixed-string-index' 'a = newArray(1,"abc") s = arrGetString(a,1) writeln textChar(s 1)' 'b'
    Test-Program 'mixed-typed-function' 'function get(a) { return arrGetString(a,0) } a = newArray("ok",2) writeln get(a)' 'ok'
    Test-Program 'mixed-array-function' 'function get(a) { return arrGetArray(a,0) } a = newArray(newArray(8,9),0) b = get(a) writeln b[1]' '9'
    Test-Program 'matrix-zero' 'm = newMatrix(2,3) writeln matrixRows(m) writeln matrixCols(m) writeln matrixGet(m,1,2)' "2`n3`n0"
    Test-Program 'matrix-fill' 'm = newMatrix(2,3,9) matrixSet(m,1,2,7) writeln matrixGet(m,0,2) writeln arrGet(m,1,2)' "9`n7"
    Test-Program 'matrix-string-fill' 'm = newMatrix(2,2,"x") arrSet(m,1,0,"y") writeln arrGetString(m,0,0) writeln arrGetString(m,1,0)' "x`ny"
    Test-Program 'matrix-empty' 'm = newMatrix(0,3) writeln matrixRows(m) writeln matrixCols(m)' "0`n0"
    Test-Program 'ndarray-three' 'a = newNDArray(2,3,4) arrSet(a,1,2,3,42) writeln arrGet(a,1,2,3) b = arrGetArray(a,1,2) writeln len(b)' "42`n4"
    Test-Program 'ndarray-one' 'a = newNDArray(3) a[2] = 5 writeln a[2]' '5'
    Test-Program 'ndarray-unset' 'a = newNDArray(2,2) writeln arrGet(a,1,1)' 'STL runtime error: array element is not initialized' 2
    Test-Program 'ndarray-invalid-deeper' 'a = newNDArray(0,-1)' 'STL runtime error: array size out of range (0..10000000)' 2
    Test-Program 'mixed-wrong-type' 'a = newArray(1,"x") writeln a[1]' 'STL runtime error: array element type mismatch' 2
    Test-Program 'mixed-wrong-intermediate' 'a = newArray(1,2) writeln arrGet(a,0,0)' 'STL runtime error: array element type mismatch' 2
    Test-Program 'gc-heap-reference' 'a = newArray(1) a[0] = "ab" + "cd" gcCollect() writeln arrGetString(a,0) a = 0 writeln gcCollect()' "abcd`n0"
    Test-Program 'gc-nested-reference' 'a = newArray(1) a[0] = newArray(7,8) gcCollect() writeln arrGet(a,0,1) a = 0 writeln gcCollect()' "8`n0"
    Test-Program 'gc-cycle' 'a = newArray(1) b = newArray(1) a[0] = b b[0] = a b = 0 writeln gcCollect() a = 0 writeln gcCollect()' "80`n0"
    Test-Program 'gc-replace-element' 'a = newArray(1) a[0] = "a" + "b" a[0] = 7 writeln gcCollect() writeln a[0] a = 0 writeln gcCollect()' "40`n7`n0"
    Test-Program 'gc-matrix-pressure' 'm = newMatrix(100,2,"a" + "b") gcCollect() writeln arrGetString(m,99,1) m = 0 writeln gcCollect()' "ab`n0"
    Test-Rejected 'ndarray-no-dimensions' 'a = newNDArray()'
    Test-Rejected 'matrix-arity' 'm = newMatrix(2)'
    Test-StructureParity 'struct-basic' 'struct Person { name = "STL" age = 19 } writeln Person.name writeln Person.age Person.age = Person.age + 1 writeln Person.age' "STL`n19`n20"
    Test-StructureParity 'struct-empty-new-field' 'struct S {} S.x = 8 writeln S.x' '8'
    Test-StructureParity 'struct-separate-namespaces' 'S = 5 struct S { x = 7 } struct T { x = 9 } writeln S writeln S.x writeln T.x' "5`n7`n9"
    Test-StructureParity 'struct-enum' 'enum State { Ready, Busy, Done = 10, Failed } writeln State.Ready writeln State.Busy writeln State.Done writeln State.Failed' "0`n1`n10`n11"
    Test-StructureParity 'struct-fields-loop' 'struct S { n = 0 } for i = 0 i < 5 i++ { S.n = S.n + i } writeln S.n' '10'
    Test-StructureParity 'struct-branch-field' 'struct S {} if 1 { S.x = 7 } else { S.x = 8 } writeln S.x' '7'
    Test-StructureParity 'struct-change-type' 'struct S { x = 2 } S.x = "ok" writeln S.x' 'ok'
    Test-StructureParity 'struct-array-alias' 'struct S { a = newArray(2,3) } b = S.a b[1] = 7 writeln arrGet(S.a,1)' '7'
    Test-StructureParity 'struct-field-argument' 'function twice(x) { return x + x } struct S { x = "a" } writeln twice(S.x)' 'aa'
    Test-StructureParity 'struct-initializer-call' 'function make(n) { return n + 1 } struct S { n = make(8) } writeln S.n' '9'
    Test-Program 'struct-gc-roots' 'struct S { a = newArray(7,8) t = "a" + "b" } gcCollect() writeln arrGet(S.a,1) writeln S.t S.a = 0 S.t = 0 writeln gcCollect()' "8`nab`n0"
    Test-Program 'struct-initializer-gc' 'function collect() { gcCollect() return 1 } struct S { a = "a" + "b" n = collect() } writeln S.a writeln S.n' "ab`n1"
    Test-Rejected 'struct-duplicate' 'struct S {} struct S {}'
    Test-Rejected 'struct-unknown' 'S.x = 1'
    Test-Rejected 'struct-missing-field' 'struct S {} writeln S.x'
    Test-Rejected 'struct-not-yet-visible' 'struct S { x = 1 y = S.x }'
    Test-Rejected 'struct-maybe-field' 'struct S {} if 0 { S.x = 2 } writeln S.x'
    Test-Rejected 'struct-loop-declaration' 'while 0 { struct S {} }'
    Test-Rejected 'struct-function-declaration' 'function f() { struct S {} } f()'
    Test-Rejected 'struct-function-global' 'struct S { x = 1 } function f() { return S.x } writeln f()'
    Test-Rejected 'struct-control-type-change' 'struct S { x = 1 } if 1 { S.x = "a" }'
    Test-StructureParity 'stdlib-trig' 'writeln sin(0) writeln cos(0) writeln tan(0) writeln sin(pi / 2) > 0.999999' "0`n1`n0`n1"
    Test-StructureParity 'stdlib-convert' 'writeln toNum("  -12.5e1  ") writeln toNum(5) writeln toNum(".5") == 0.5' "-125`n5`n1"
    Test-StructureParity 'stdlib-trig-string' 'writeln cos("0") writeln sin("0")' "1`n0"
    Test-StructureParity 'stdlib-function' 'function f(s) { return toNum(s) + cos(0) } writeln f("41")' '42'
    Test-Program 'stdlib-input' 'write "Name: " s = input() writeln s writeln len(s)' "Name: STL`n3" 0 "STL`n"
    Test-Program 'stdlib-input-number' 'a = toNum(input()) b = toNum(input()) writeln a + b' '42' 0 "17`n25`n"
    Test-Program 'stdlib-input-empty' 's = input() writeln len(s)' '0' 0 "`n"
    Test-Program 'stdlib-input-no-newline' 'writeln input()' 'last' 0 'last'
    Test-Program 'stdlib-input-eof' 'input() input()' 'STL runtime error: end of console input' 2 "first`n"
    Test-Program 'stdlib-input-gc' 's = input() gcCollect() writeln s' 'alive' 0 "alive`n"
    Test-Program 'stdlib-convert-invalid' 'writeln toNum("12abc")' 'STL runtime error: invalid numeric string' 2
    Test-Program 'stdlib-convert-tail' 'writeln toNum("12 34")' 'STL runtime error: invalid numeric string' 2
    Test-Program 'stdlib-convert-empty' 'writeln toNum("  ")' 'STL runtime error: invalid numeric string' 2
    Test-Program 'stdlib-convert-hex' 'writeln toNum("0x10")' 'STL runtime error: invalid numeric string' 2
    Test-Program 'stdlib-convert-overflow' 'writeln toNum("1e999")' 'STL runtime error: numeric string overflow' 2
    Test-Rejected 'stdlib-math-arity' 'writeln sin()'
    Test-Rejected 'stdlib-convert-array' 'writeln toNum(newArray(1))'
    Test-Rejected 'stdlib-input-arity' 'writeln input(1)'
    Test-StructureParity 'bitwise-operators' 'writeln 6 & 3 writeln 6 | 3 writeln 6 ^ 3 writeln ~0 writeln 1 << 31 writeln -8 >> 2' "2`n7`n5`n-1`n-2147483648`n-2"
    Test-StructureParity 'bitwise-functions' 'writeln band(6,3) writeln bor(6,3) writeln bxor(6,3) writeln bnot(0) writeln bshl(1,33) writeln bshr(-8,2)' "2`n7`n5`n-1`n2`n-2"
    Test-StructureParity 'bitwise-compound' 'x = 6 x &= 3 x |= 8 x ^= 1 x <<= 2 x >>= 1 writeln x' '22'
    Test-StructureParity 'bitwise-truncate' 'writeln band(7.9,3.8) writeln bshr(-7.9,1)' "3`n-4"
    Test-Rejected 'bitwise-arity' 'writeln band(1)'
    Test-Program 'file-lifecycle' 'p = "sample.txt" writeln existsFile(p) writef(p) appendText(p,"Hello") appendText(p,42) writeln readf(p) copy(p,"copy.txt") move("copy.txt","moved.txt") writeln readf("moved.txt") del(p) del("moved.txt") writeln existsFile(p)' "0`nHello42`nHello42`n0"
    $parityPath = (Join-Path $temp 'parity.txt').Replace('\','/')
    $paritySource = 'p = "' + $parityPath + '" writef(p) appendText(p,"hello") writeln readf(p) del(p) writeln existsFile(p)'
    Test-StructureParity 'file-interpreter-parity' $paritySource "hello`n0"
    Test-Program 'file-empty-truncate' 'p = "empty.txt" appendText(p,"old") writef(p) writeln len(readf(p)) del(p)' '0'
    Test-Program 'file-missing-delete' 'del("missing.txt") writeln existsFile("missing.txt")' '0'
    Test-Program 'file-directory' 'writeln existsFile(".")' '0'
    Test-Program 'file-missing-read' 'writeln readf("missing.txt")' 'STL runtime error: cannot open file' 2
    Test-Program 'file-no-overwrite' 'writef("a.txt") writef("b.txt") copy("a.txt","b.txt")' 'STL runtime error: file copy failed' 2
    Test-Program 'file-gc' 'appendText("gc.txt","a" + "b") s = readf("gc.txt") gcCollect() writeln s del("gc.txt")' 'ab'
    $ukr = [string][char]0x0421 + [char]0x0422 + [char]0x041B
    $source = 'p = "' + $ukr + '.txt" appendText(p,"' + $ukr + '") writeln readf(p) del(p)'
    Test-Program 'file-unicode-path-and-content' $source $ukr
    [IO.File]::WriteAllBytes((Join-Path $temp 'bom.txt'), [byte[]](0xEF,0xBB,0xBF,65,66))
    Test-Program 'file-bom' 'writeln readf("bom.txt")' 'AB'
    [IO.File]::WriteAllBytes((Join-Path $temp 'nul.txt'), [byte[]](65,0,66))
    Test-Program 'file-nul' 'writeln readf("nul.txt")' 'STL runtime error: NUL in text file' 2
    [IO.File]::WriteAllBytes((Join-Path $temp 'badutf8.txt'), [byte[]](0xFF,0xFE))
    Test-Program 'file-invalid-utf8' 'writeln readf("badutf8.txt")' 'STL runtime error: text file is not valid UTF-8' 2
    Test-Rejected 'file-arity' 'readf()'
    Test-Rejected 'file-void-result' 'x = writef("unexpected.txt")'
    Test-Rejected 'file-path-type' 'writeln existsFile(5)'
    # The same project root is used for nested imports in both modes.
    [IO.File]::WriteAllText((Join-Path $temp 'arith.stl'), 'public function modTwice(x) { return x + x }')
    [IO.File]::WriteAllText((Join-Path $temp 'labels.stl'), 'import stl arith public function modLabel(x) { return "value=" + modTwice(x) }')
    Test-StructureParity 'module-basic' 'import arith stl writeln modTwice(21)' '42'
    Test-StructureParity 'module-type-first' 'import stl arith writeln modTwice(2)' '4'
    Test-StructureParity 'module-nested' 'import labels stl writeln modLabel(5)' 'value=10'
    Test-Program 'module-repeat' 'import arith stl import labels stl import stl arith writeln modLabel(3)' 'value=6'
    Test-Program 'module-specialized' 'import arith stl writeln modTwice(4) writeln modTwice("a")' "8`naa"
    [IO.File]::WriteAllText((Join-Path $temp 'circleA.stl'), 'import circleB stl')
    [IO.File]::WriteAllText((Join-Path $temp 'circleB.stl'), 'import circleA stl')
    Test-Rejected 'module-cycle' 'import circleA stl'
    Test-Rejected 'module-missing' 'import noSuchModule stl'
    [IO.File]::WriteAllText((Join-Path $temp 'privateModule.stl'), 'function privateHelper() { return 1 }')
    Test-Rejected 'module-private' 'import privateModule stl'
    [IO.File]::WriteAllText((Join-Path $temp 'stateModule.stl'), 'writeln 7')
    Test-Rejected 'module-state' 'import stateModule stl'
    Test-Rejected 'module-late-import' 'writeln 1 import arith stl'
    Test-Rejected 'module-dynamic-import' 'if 1 { import arith stl }'
    Test-Rejected 'module-duplicate-name' 'import arith stl function modTwice(x) { return x }'
    Test-Rejected 'module-managed-dll' 'import Game2D dll'
    Test-Rejected 'kernel32-without-import' 'writeln GetCurrentProcessId()'
    Test-StructureParity 'kernel32-basic' 'import kernel32 dll writeln GetTickCount64() >= 0 writeln GetCurrentProcessId() > 0 writeln GetCurrentThreadId() > 0 writeln Sleep(0)' "1`n1`n1`n0"
    Test-StructureParity 'kernel32-type-first' 'import dll kernel32 Sleep(1) writeln GetTickCount64() >= 0' '1'
    Test-Rejected 'kernel32-arity' 'import kernel32 dll writeln GetCurrentProcessId(1)'
    Test-Rejected 'kernel32-type' 'import kernel32 dll Sleep("1")'
    Test-Rejected 'kernel32-conflict' 'import kernel32 dll function Sleep(x) { return x }'
    Test-Program 'kernel32-negative-sleep' 'import kernel32 dll Sleep(-1)' 'STL runtime error: Sleep duration out of range (0..60000 ms)' 2
    Test-Program 'kernel32-long-sleep' 'import kernel32 dll Sleep(60001)' 'STL runtime error: Sleep duration out of range (0..60000 ms)' 2
    Test-Program 'kernel32-nan-sleep' 'import kernel32 dll Sleep(0 / 0)' 'STL runtime error: Sleep duration out of range (0..60000 ms)' 2
    # Explicit native FFI declarations; validate the same signatures in both modes.
    Test-StructureParity 'ffi-math' 'extern("cAbs","msvcrt.dll","abs","i32","i32") extern("cPow","msvcrt.dll","pow","f64","f64","f64") extern("cLdexp","msvcrt.dll","ldexp","f64","f64","i32") writeln cAbs(-7) writeln cPow(2,5) writeln cLdexp(1.5,3)' "7`n32`n12"
    Test-StructureParity 'ffi-three-integers' 'extern("mulDiv","kernel32.dll","MulDiv","i32","i32","i32","i32") writeln mulDiv(6,7,2)' '21'
    Test-StructureParity 'ffi-multiple-libraries' 'extern("cAbs2","msvcrt.dll","abs","i32","i32") extern("pidRaw","kernel32.dll","GetCurrentProcessId","u32") extern("isWindow","user32.dll","IsWindow","i32","nullptr") writeln cAbs2(-4) writeln pidRaw() > 0 writeln isWindow(0)' "4`n1`n0"
    Test-StructureParity 'ffi-utf8' 'extern("byteLength","kernel32.dll","lstrlenA","i32","utf8") writeln byteLength("hello")' '5'
    $ffiText = [string][char]0x0421 + [char]0x0422 + [char]0x041B
    $ffiSource = 'extern("wideLen","kernel32.dll","lstrlenW","i32","utf16") extern("utfLen","kernel32.dll","lstrlenA","i32","utf8") writeln wideLen("' + $ffiText + '") writeln utfLen("' + $ffiText + '")'
    Test-StructureParity 'ffi-utf16-and-utf8' $ffiSource "3`n6"
    $ffiMissing = (Join-Path $temp 'ffi-missing.ini').Replace('\','/')
    $ffiProfile = 'extern("profileInt","kernel32.dll","GetPrivateProfileIntW","u32","utf16","utf16","i32","utf16") writeln profileInt("section","key",123,"' + $ffiMissing + '")'
    Test-StructureParity 'ffi-four-arguments' $ffiProfile '123'
    $ffiAttrib = 'extern("fileAttr","kernel32.dll","GetFileAttributesW","u32","utf16") writeln fileAttr("' + $ffiMissing + '")'
    Test-StructureParity 'ffi-u32-return' $ffiAttrib '4294967295'
    Test-StructureParity 'ffi-void' 'extern("pauseRaw","kernel32.dll","Sleep","void","u32") writeln pauseRaw(0)' '0'
    Test-StructureParity 'ffi-truncation' 'extern("absInt","msvcrt.dll","abs","i32","i32") writeln absInt(-7.9)' '7'
    Test-StructureParity 'ffi-in-function' 'extern("cPow2","msvcrt.dll","pow","f64","f64","f64") function squareF(x) { return cPow2(x,2) } writeln squareF(7)' '49'
    Test-StructureParity 'ffi-duplicate-declaration' 'extern("sameAbs","msvcrt.dll","abs","i32","i32") extern("sameAbs","MSVCRT.DLL","abs","i32","i32") writeln sameAbs(-3)' '3'
    Test-Program 'ffi-gc-strings' 'extern("wideLen2","kernel32.dll","lstrlenW","i32","utf16") a = "hello" + "world" gcCollect() writeln wideLen2(a)' '10'
    Test-Program 'ffi-signed-range' 'extern("badSigned","msvcrt.dll","abs","i32","i32") writeln badSigned(2147483648)' 'STL runtime error: extern i32 argument out of range' 2
    Test-Program 'ffi-unsigned-range' 'extern("badUnsigned","kernel32.dll","Sleep","void","u32") badUnsigned(-1)' 'STL runtime error: extern u32 argument out of range' 2
    Test-Program 'ffi-nan' 'extern("badNan","msvcrt.dll","abs","i32","i32") writeln badNan(0/0)' 'STL runtime error: extern i32 argument out of range' 2
    Test-Program 'ffi-nullptr-range' 'extern("checkWindow","user32.dll","IsWindow","i32","nullptr") writeln checkWindow(1)' 'STL runtime error: extern nullptr requires numeric zero' 2
    Test-Rejected 'ffi-bad-type' 'extern("badType","msvcrt.dll","abs","i32","i128")'
    Test-Rejected 'ffi-bad-return' 'extern("badReturn","kernel32.dll","GetModuleHandleW","utf16","nullptr")'
    Test-Rejected 'ffi-bad-path' 'extern("badPath","../x.dll","f","i32")'
    Test-Rejected 'ffi-arity' 'extern("wrongArity","msvcrt.dll","abs","i32","i32") writeln wrongArity()'
    Test-Rejected 'ffi-type-mismatch' 'extern("wrongArg","msvcrt.dll","abs","i32","i32") writeln wrongArg("1")'
    Test-Rejected 'ffi-too-many-args' 'extern("tooMany","x.dll","f","i32","i32","i32","i32","i32","i32","i32","i32","i32","i32","i32","i32","i32","i32")'
    Test-Rejected 'ffi-nonliteral' 'extern("notLiteral","x.dll","f",42)'
    Test-Rejected 'ffi-reserved-alias' 'extern("sin","msvcrt.dll","sin","f64","f64")'
    Test-Rejected 'ffi-conflict' 'extern("aliasOne","msvcrt.dll","abs","i32","i32") extern("aliasOne","msvcrt.dll","pow","f64","f64","f64")'
    Test-Rejected 'ffi-function-conflict' 'extern("aliasTwo","msvcrt.dll","abs","i32","i32") function aliasTwo(x) { return x }'
    Test-Rejected 'ffi-late-declaration' 'writeln 1 extern("late","msvcrt.dll","abs","i32","i32")'
    Test-Rejected 'ffi-nested-declaration' 'if 1 { extern("nestedExtern","msvcrt.dll","abs","i32","i32") }'
    # Extended FFI: stack arguments, opaque numeric handles, exact integers.
    Test-StructureParity 'ffi-five-arguments' 'extern("ordinal","kernel32.dll","CompareStringOrdinal","i32","utf16","i32","utf16","i32","i32") writeln ordinal("STL",3,"stl",3,1) writeln ordinal("STL",3,"stl",3,0) == 2' "2`n0"
    Test-StructureParity 'ffi-six-arguments' 'extern("dateSize","kernel32.dll","GetDateFormatW","i32","u32","u32","nullptr","utf16","nullptr","i32") writeln dateSize(1033,0,0,"yyyy",0,0)' '5'
    Test-StructureParity 'ffi-handle' 'extern("desktop","user32.dll","GetDesktopWindow","handle") extern("windowExists","user32.dll","IsWindow","i32","handle") h = desktop() writeln h > 0 writeln windowExists(h) writeln windowExists(0)' "1`n1`n0"
    Test-StructureParity 'ffi-u64-result' 'extern("ticks64","kernel32.dll","GetTickCount64","u64") writeln ticks64() >= 0' '1'
    Test-Program 'ffi-handle-fraction' 'extern("fractionHandle","user32.dll","IsWindow","i32","handle") writeln fractionHandle(1.5)' 'STL runtime error: extern 64-bit argument must be an exact integer' 2
    Test-Program 'ffi-u64-range' 'extern("tickRange","kernel32.dll","SetThreadAffinityMask","u64","handle","u64") tickRange(0,9007199254740992)' 'STL runtime error: extern 64-bit argument out of exact range' 2
    # UCRT is installed by default on Windows 10 and later.
    if (Test-Path (Join-Path $env:SystemRoot "System32\ucrtbase.dll")) {
        Test-StructureParity 'ffi-f32' 'extern("floatSine","ucrtbase.dll","sinf","f32","f32") extern("floatCosine","ucrtbase.dll","cosf","f32","f32") writeln floatSine(0) writeln floatCosine(0)' "0`n1"
    }
    Test-Program 'ffi-handle-negative' 'extern("badHandle","user32.dll","IsWindow","i32","handle") writeln badHandle(-1)' 'STL runtime error: extern 64-bit argument out of exact range' 2
    # Mutable byte buffers: test real Windows DLLs and both execution modes.
    Test-StructureParity 'ffi-buffer-inout' 'extern("upperBytes","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") buf = newArray(97,98,99) writeln upperBytes(buf,len(buf)) writeln buf[0] writeln buf[1] writeln buf[2]' "3`n65`n66`n67"
    Test-StructureParity 'ffi-buffer-out' 'extern("copyBytes","kernel32.dll","lstrcpynA","handle","outbytes","utf8","i32") buf = newArray(4) copyBytes(buf,"STL",len(buf)) writeln buf[0] writeln buf[1] writeln buf[2] writeln buf[3]' "83`n84`n76`n0"
    Test-StructureParity 'ffi-buffer-alias' 'extern("lowerBytes","user32.dll","CharLowerBuffA","u32","inoutbytes","u32") buf = newArray(65,66) other = buf lowerBytes(buf,2) writeln other[0] writeln other[1]' "97`n98"
    Test-StructureParity 'ffi-buffer-stack' 'extern("dateBytes","kernel32.dll","GetDateFormatA","i32","u32","u32","nullptr","utf8","outbytes","i32") buf = newArray(5) writeln dateBytes(1033,0,0,"yyyy",buf,len(buf)) writeln buf[0] >= 48 && buf[0] <= 57 writeln buf[4]' "5`n1`n0"
    Test-Program 'ffi-buffer-gc' 'extern("upperGc","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") buf = newArray(97,98) for i = 0 i < 100 i++ { upperGc(buf,len(buf)) gcCollect() } writeln buf[0] writeln buf[1]' "65`n66"
    Test-Program 'ffi-buffer-unset' 'extern("badBytes","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") buf = newArray(2) badBytes(buf,2)' 'STL runtime error: extern byte buffer requires initialized numeric cells' 2
    Test-Program 'ffi-buffer-fraction' 'extern("fractionBytes","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") buf = newArray(65,1.5) fractionBytes(buf,2)' 'STL runtime error: extern byte buffer requires integers in 0..255' 2
    Test-Program 'ffi-buffer-range' 'extern("rangeBytes","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") buf = newArray(65,256) rangeBytes(buf,2)' 'STL runtime error: extern byte buffer requires integers in 0..255' 2
    Test-Program 'ffi-buffer-empty' 'extern("emptyBytes","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") buf = newArray(0) emptyBytes(buf,0)' 'STL runtime error: extern byte buffer size out of range (1..1048576)' 2
    Test-Rejected 'ffi-buffer-type' 'extern("wrongBytes","user32.dll","CharUpperBuffA","u32","inoutbytes","u32") wrongBytes("abc",3)'
    Test-Rejected 'ffi-buffer-two' 'extern("twoBytes","msvcrt.dll","memcpy","handle","outbytes","inoutbytes","u64")'
    Test-Rejected 'ffi-buffer-return' 'extern("returnBytes","msvcrt.dll","malloc","outbytes","u64")'
    # Callbacks run synchronously on the same thread. On an interactive desktop
    # EnumWindows invokes the function at least once; stop after the first window.
    # Keep the desktop-dependent smoke test separate from headless CI.
    Test-Rejected 'ffi-callback-return-type' 'extern("enumRet","user32.dll","EnumWindows","i32","enumcallback","handle") function enumBad(wnd ctx) { return "bad" } enumRet("enumBad",0)'
    Test-Rejected 'ffi-callback-arity' 'extern("enumArity","user32.dll","EnumWindows","i32","enumcallback","handle") function enumOne(wnd) { return 0 } enumArity("enumOne",0)'
    Test-Rejected 'ffi-callback-missing' 'extern("enumMissing","user32.dll","EnumWindows","i32","enumcallback","handle") enumMissing("missingCallback",0)'
    Test-Rejected 'ffi-callback-notliteral' 'extern("enumLiteral","user32.dll","EnumWindows","i32","enumcallback","handle") function enumOk(wnd ctx) { return 0 } cbName = "enumOk" enumLiteral(cbName,0)'
    Test-Rejected 'ffi-callback-unsupported-export' 'extern("badCallback","user32.dll","SetTimer","i32","enumcallback","handle")'
    Test-Rejected 'ffi-callback-wrong-signature' 'extern("badCallback2","user32.dll","EnumWindows","i32","handle","enumcallback")'
    Test-Rejected 'ffi-callback-return-pointer' 'extern("badCallback3","user32.dll","EnumWindows","enumcallback")'
    if ($env:STL_TEST_DESKTOP_CALLBACKS -eq '1') {
        Test-StructureParity 'ffi-callback-enum' 'extern("enumTop","user32.dll","EnumWindows","i32","enumcallback","handle") function onNativeWindow(wnd ctx) { writeln wnd > 0 writeln ctx return 0 } writeln enumTop("onNativeWindow",42)' "1`n42`n0"
        Test-Program 'ffi-callback-gc' 'extern("enumGc","user32.dll","EnumWindows","i32","enumcallback","handle") function onGcWindow(wnd ctx) { tempArr = newArray(10,20) gcCollect() writeln tempArr[1] return 0 } outerArr = newArray(1,2) enumGc("onGcWindow",0) gcCollect() writeln outerArr[1]' "20`n2"
    }
    # Modal dialogs: compile on any Windows x64 runner; execute only on an opted-in desktop.
    $dialogManual = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeFfiDialog.stl') -Encoding UTF8 -Raw
    $dialogAuto = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeFfiDialogAuto.stl') -Encoding UTF8 -Raw
    $dialogExe = Join-Path $temp 'dialog-manual.exe'
    $compile.Invoke($null, [object[]] @($dialogManual, $dialogExe, $temp, $null)) | Out-Null
    if (-not (Test-Path $dialogExe)) { throw 'dialog-manual : missing compiled EXE' }
    Write-Host 'PASS dialog-manual (compile only)'
    $dialogAutoExe = Join-Path $temp 'dialog-auto-compile.exe'
    $compile.Invoke($null, [object[]] @($dialogAuto, $dialogAutoExe, $temp, $null)) | Out-Null
    if (-not (Test-Path $dialogAutoExe)) { throw 'dialog-auto : missing compiled EXE' }
    Write-Host 'PASS dialog-auto (compile only)'
    Test-Rejected 'ffi-dialog-wrong-api' 'extern("badDlg","user32.dll","EnumWindows","i32","dialogcallback","handle")'
    Test-Rejected 'ffi-dialog-wrong-signature' 'extern("badDlg","user32.dll","DialogBoxIndirectParamW","i32","handle","inoutbytes","nullptr","dialogcallback","handle")'
    $dialogDecl = 'extern("testDlg","user32.dll","DialogBoxIndirectParamW","i64","handle","inoutbytes","nullptr","dialogcallback","handle") '
    Test-Rejected 'ffi-dialog-missing-callback' ($dialogDecl + 'testDlg(0,newArray(40),0,"notDefined",0)')
    Test-Rejected 'ffi-dialog-wrong-arity' ($dialogDecl + 'function badDlg(a b) { return 0 } testDlg(0,newArray(40),0,"badDlg",0)')
    Test-Rejected 'ffi-dialog-wrong-result' ($dialogDecl + 'function badDlg(a b c d) { return "text" } testDlg(0,newArray(40),0,"badDlg",0)')
    Test-Rejected 'ffi-dialog-nonliteral' ($dialogDecl + 'function dlgCb(a b c d) { return 0 } cbName = "dlgCb" testDlg(0,newArray(40),0,cbName,0)')
    if ($env:STL_TEST_DESKTOP_DIALOGS -eq '1') {
        Test-StructureParity 'ffi-dialog-auto' $dialogAuto "1`n272`n42`n77"
    }
    # MSG uses 48 bytes on Windows x64; reject bad signatures and undersized arrays.
    Test-Rejected 'ffi-msg-wrong-type' 'extern("badMsg","user32.dll","PeekMessageW","i32","handle","handle","u32","u32","u32")'
    Test-Rejected 'ffi-msg-wrong-result' 'extern("badDispatch","user32.dll","DispatchMessageW","i32","inoutbytes")'
    Test-Rejected 'ffi-msg-wrong-direction' 'extern("badTranslate","user32.dll","TranslateMessage","i32","outbytes")'
    Test-Program 'ffi-msg-short-peek' 'extern("shortPeek","user32.dll","PeekMessageW","i32","outbytes","handle","u32","u32","u32") buf = newArray(47) shortPeek(buf,0,0,0,1)' 'STL runtime error: extern MSG buffer requires at least 48 bytes on Windows x64' 2
    Test-Program 'ffi-msg-short-dispatch' 'extern("shortDispatch","user32.dll","DispatchMessageW","i64","inoutbytes") buf = newArray(1) shortDispatch(buf)' 'STL runtime error: extern MSG buffer requires at least 48 bytes on Windows x64' 2
    $msgServiceType = $assembly.GetType('STL.Editor.StlExecutionService', $true)
    $msgService = [Activator]::CreateInstance($msgServiceType, $true)
    $msgShortSource = 'extern("interpreterShortMsg","user32.dll","PeekMessageW","i32","outbytes","handle","u32","u32","u32") msgShortBuf = newArray(47) interpreterShortMsg(msgShortBuf,0,0,0,1)'
    $msgShortResult = $msgServiceType.GetMethod('Execute').Invoke($msgService, [object[]] @($msgShortSource, $temp, '<main>', $false))
    if ($null -eq $msgShortResult.GetType().GetProperty('Error').GetValue($msgShortResult, $null) -or
        $msgShortResult.GetType().GetProperty('Output').GetValue($msgShortResult, $null) -notlike '*MSG buffer requires at least 48 bytes*') {
        throw 'ffi-msg-short-interpreter : expected the MSG size diagnostic'
    }
    Write-Host 'PASS ffi-msg-short-interpreter (rejected)'
    $loopManual = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeFfiMessageLoop.stl') -Encoding UTF8 -Raw
    $loopAuto = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeFfiMessageLoopAuto.stl') -Encoding UTF8 -Raw
    foreach ($sample in @(@{Name='loop-manual';Source=$loopManual},@{Name='loop-auto';Source=$loopAuto})) {
        $loopExe = Join-Path $temp ($sample.Name + '.exe')
        $compile.Invoke($null, [object[]] @($sample.Source, $loopExe, $temp, $null)) | Out-Null
        if (-not (Test-Path $loopExe)) { throw "Missing $($sample.Name) EXE" }
        Write-Host "PASS $($sample.Name) (compile only)"
    }
    if ($env:STL_TEST_DESKTOP_MESSAGE_LOOP -eq '1') {
        Test-StructureParity 'ffi-loop-auto' $loopAuto "1`n1`n32769`n42`n1`n1"
    }
    # Custom WndProc: native-only until the editor can own persistent callbacks safely.
    $wndManual = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeFfiWndProc.stl') -Encoding UTF8 -Raw
    $wndAuto = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeFfiWndProcAuto.stl') -Encoding UTF8 -Raw
    foreach ($sample in @(@{Name='wndproc-manual';Source=$wndManual},@{Name='wndproc-auto';Source=$wndAuto})) {
        $wndExe = Join-Path $temp ($sample.Name + '.exe')
        $compile.Invoke($null, [object[]] @($sample.Source, $wndExe, $temp, $null)) | Out-Null
        if (-not (Test-Path $wndExe)) { throw "Missing $($sample.Name) EXE" }
        Write-Host "PASS $($sample.Name) (compile only)"
    }
    $wndDecl = 'extern("regWnd","user32.dll","RegisterClassW","u32","windowclass") '
    Test-Rejected 'ffi-wndproc-wrong-export' 'extern("regWnd","user32.dll","EnumWindows","u32","windowclass")'
    Test-Rejected 'ffi-wndproc-wrong-result' 'extern("regWnd","user32.dll","RegisterClassW","i32","windowclass")'
    Test-Rejected 'ffi-wndproc-missing' ($wndDecl + 'regWnd("missingWindow")')
    Test-Rejected 'ffi-wndproc-arity' ($wndDecl + 'function badWindow(a b) { return 0 } regWnd("badWindow")')
    Test-Rejected 'ffi-wndproc-nonliteral' ($wndDecl + 'function goodWindow(a b c d) { return 0 } cb = "goodWindow" regWnd(cb)')
    Test-Rejected 'ffi-wndproc-return' ($wndDecl + 'function badWindow(a b c d) { return "text" } regWnd("badWindow")')
    $wndServiceType = $assembly.GetType('STL.Editor.StlExecutionService', $true)
    $wndService = [Activator]::CreateInstance($wndServiceType, $true)
    $wndResult = $wndServiceType.GetMethod('Execute').Invoke($wndService, [object[]] @($wndDecl, $temp, '<main>', $false))
    if ($null -eq $wndResult.GetType().GetProperty('Error').GetValue($wndResult, $null) -or
        $wndResult.GetType().GetProperty('Output').GetValue($wndResult, $null) -notlike '*windowclass is currently native EXE only*') {
        throw 'ffi-wndproc-interpreter : expected native-only diagnostic'
    }
    Write-Host 'PASS ffi-wndproc-interpreter (rejected)'
    if ($env:STL_TEST_DESKTOP_WNDPROC -eq '1') {
        Test-Program 'ffi-wndproc-auto' $wndAuto "1`n1`n0`n1`n42`n7`n20`n0`n2`n1`n1"
    }
    # Native GUI module and typed WinAPI paint buffers.
    Test-Rejected 'ffi-paint-bad-begin' 'extern("badBegin","user32.dll","BeginPaint","handle","handle","inoutbytes")'
    Test-Rejected 'ffi-paint-bad-end' 'extern("badEnd","user32.dll","EndPaint","i32","handle","outbytes")'
    Test-Rejected 'ffi-rect-bad-signature' 'extern("badRect","user32.dll","GetClientRect","i32","handle","inoutbytes")'
    Test-Program 'ffi-paint-short' 'extern("shortPaint","user32.dll","BeginPaint","handle","handle","outbytes") buf = newArray(71) shortPaint(0,buf)' 'STL runtime error: extern PAINTSTRUCT buffer requires at least 72 bytes on Windows x64' 2
    Test-Program 'ffi-endpaint-short' 'extern("shortEnd","user32.dll","EndPaint","i32","handle","inoutbytes") buf = newArray(71) shortEnd(0,buf)' 'STL runtime error: extern PAINTSTRUCT buffer requires at least 72 bytes on Windows x64' 2
    Test-Program 'ffi-rect-short' 'extern("shortRect","user32.dll","GetClientRect","i32","handle","outbytes") buf = newArray(15) shortRect(0,buf)' 'STL runtime error: extern RECT buffer requires at least 16 bytes on Windows x64' 2
    $guiRoot = Join-Path (Split-Path $PSScriptRoot -Parent) 'examples\gui'
    Copy-Item -LiteralPath (Join-Path $guiRoot 'stlgui.stl') -Destination (Join-Path $temp 'stlgui.stl')
    $guiManual = Get-Content -LiteralPath (Join-Path $guiRoot 'main.stl') -Encoding UTF8 -Raw
    $guiAuto = Get-Content -LiteralPath (Join-Path $guiRoot 'auto.stl') -Encoding UTF8 -Raw
    foreach ($sample in @(@{Name='gui-manual';Source=$guiManual},@{Name='gui-auto';Source=$guiAuto})) {
        $guiExe = Join-Path $temp ($sample.Name + '.exe')
        $compile.Invoke($null, [object[]] @($sample.Source, $guiExe, $temp, $null)) | Out-Null
        if (-not (Test-Path $guiExe)) { throw "Missing $($sample.Name) EXE" }
        Write-Host "PASS $($sample.Name) (compile only)"
    }
    Test-Program 'gui-rgb' 'import stlgui stl writeln guiRgb(1,2,3)' '197121'
    if ($env:STL_TEST_DESKTOP_GUI -eq '1') {
        Test-Program 'gui-hidden-controls' $guiAuto "1`n1`n1`n5`n1`n3`n1`n1`n1`n1"
    }
    # UTF-16 decoding is shared by native and interpreter execution.
    Test-StructureParity 'utf16-ascii' 'writeln utf16Decode(newArray(65,0,66,0),2)' 'AB'
    Test-StructureParity 'utf16-empty' 'writeln len(utf16Decode(newArray(0),0))' '0'
    $ukText = [string][char]0x0410 + [string][char]0x0457
    Test-StructureParity 'utf16-cyrillic' 'writeln utf16Decode(newArray(16,4,87,4),2)' $ukText
    $supplementary = [char]::ConvertFromUtf32(0x1F600)
    Test-StructureParity 'utf16-surrogate-pair' 'writeln utf16Decode(newArray(61,216,0,222),2)' $supplementary
    Test-Program 'utf16-short' 'writeln utf16Decode(newArray(65,0),2)' 'STL runtime error: utf16Decode count exceeds array length' 2
    Test-Program 'utf16-invalid' 'writeln utf16Decode(newArray(0,216),1)' 'STL runtime error: utf16Decode invalid UTF-16' 2
    Test-Program 'utf16-nul' 'writeln utf16Decode(newArray(0,0),1)' 'STL runtime error: utf16Decode embedded NUL' 2
    Test-Rejected 'ffi-text-wrong-signature' 'extern("readText","user32.dll","GetWindowTextW","i32","handle","inoutbytes","i32")'
    $textDecl = 'extern("readText","user32.dll","GetWindowTextW","i32","handle","outbytes","i32") '
    Test-Program 'ffi-text-short' ($textDecl + 'buf = newArray(1) readText(0,buf,1)') 'STL runtime error: extern UTF-16 buffer requires at least 2 bytes' 2
    Test-Program 'ffi-text-capacity' ($textDecl + 'buf = newArray(4) readText(0,buf,3)') 'STL runtime error: extern UTF-16 buffer capacity out of range' 2
    Test-Program 'ffi-text-negative-capacity' ($textDecl + 'buf = newArray(4) readText(0,buf,-1)') 'STL runtime error: extern UTF-16 buffer capacity out of range' 2
    $controlsManual = Get-Content -LiteralPath (Join-Path $guiRoot 'controls.stl') -Encoding UTF8 -Raw
    $controlsAuto = Get-Content -LiteralPath (Join-Path $guiRoot 'controls_auto.stl') -Encoding UTF8 -Raw
    foreach ($sample in @(@{Name='controls-manual';Source=$controlsManual},@{Name='controls-auto';Source=$controlsAuto})) {
        $controlsExe = Join-Path $temp ($sample.Name + '.exe')
        $compile.Invoke($null, [object[]] @($sample.Source, $controlsExe, $temp, $null)) | Out-Null
        if (-not (Test-Path $controlsExe)) { throw "Missing $($sample.Name) EXE" }
        Write-Host "PASS $($sample.Name) (compile only)"
    }
    if ($env:STL_TEST_DESKTOP_GUI -eq '1') {
        Test-Program 'gui-extended-controls' $controlsAuto "1`n1`n1`nSTL`n1`n0`n1`n0`n1`n0`n1`n2`n1`n0`n1`n2`n1`n1`n1`n1`n1`n1"
    }
    # Subsystem directive is main-file only; console is the unchanged default.
    foreach ($sample in @(@{Name='subsystem-console';Source='writeln 1';Subsystem=3},
        @{Name='subsystem-windows';Source="// @stl subsystem=windows`nwriteln 1";Subsystem=2},
        @{Name='subsystem-late';Source="writeln 1`n// @stl subsystem=windows";Subsystem=3})) {
        $modeExe = Join-Path $temp ($sample.Name + '.exe')
        $compile.Invoke($null, [object[]] @($sample.Source, $modeExe, $temp, $null)) | Out-Null
        $modeBytes = [IO.File]::ReadAllBytes($modeExe)
        $modePe = [BitConverter]::ToInt32($modeBytes, 0x3C)
        if ([BitConverter]::ToUInt16($modeBytes, $modePe + 24 + 68) -ne $sample.Subsystem) {
            throw "$($sample.Name): invalid PE subsystem"
        }
        Write-Host "PASS $($sample.Name)"
    }
    Test-Rejected 'ffi-filedialog-wrong-signature' 'extern("badDialog","comdlg32.dll","GetOpenFileNameW","i32","outbytes")'
    Test-Rejected 'ffi-filedialog-wrong-export' 'extern("badDialog","user32.dll","GetWindowTextW","i32","filedialog")'
    Test-Rejected 'ffi-logfont-wrong-signature' 'extern("badFont","gdi32.dll","CreateFontIndirectW","handle","outbytes")'
    Test-Program 'ffi-logfont-short' 'extern("font","gdi32.dll","CreateFontIndirectW","handle","inoutbytes") buf = newArray(91) font(buf)' 'STL runtime error: extern LOGFONTW buffer requires at least 92 bytes' 2
    $dialogDecl = 'extern("openFile","comdlg32.dll","GetOpenFileNameW","i32","filedialog") '
    Test-Program 'ffi-filedialog-short' ($dialogDecl + 'buf = newArray(511) openFile(buf)') 'STL runtime error: extern file dialog buffer requires at least 512 bytes' 2
    Test-Program 'ffi-filedialog-odd' ($dialogDecl + 'buf = newArray(513) openFile(buf)') 'STL runtime error: extern file dialog buffer must be even and at most 65536 bytes' 2
    Test-Program 'ffi-filedialog-long' ($dialogDecl + 'buf = newArray(65538) openFile(buf)') 'STL runtime error: extern file dialog buffer must be even and at most 65536 bytes' 2
    Test-Program 'gui-path-decode' 'import stlgui stl writeln guiDecodePath(newArray(65,0,66,0,0,0))' 'AB'
    Test-Program 'gui-path-empty' 'import stlgui stl writeln len(guiDecodePath(newArray(0,0)))' '0'
    Test-Program 'gui-font-invalid' 'import stlgui stl writeln guiCreateFont(0,400,0)' '0'
    $resourcesManual = Get-Content -LiteralPath (Join-Path $guiRoot 'resources.stl') -Encoding UTF8 -Raw
    $resourcesAuto = Get-Content -LiteralPath (Join-Path $guiRoot 'resources_auto.stl') -Encoding UTF8 -Raw
    foreach ($sample in @(@{Name='resources-manual';Source=$resourcesManual;Subsystem=2},@{Name='resources-auto';Source=$resourcesAuto;Subsystem=3})) {
        $resourceExe = Join-Path $temp ($sample.Name + '.exe')
        $compile.Invoke($null, [object[]] @($sample.Source, $resourceExe, $temp, $null)) | Out-Null
        $resourceBytes = [IO.File]::ReadAllBytes($resourceExe)
        $resourcePe = [BitConverter]::ToInt32($resourceBytes, 0x3C)
        if ([BitConverter]::ToUInt16($resourceBytes, $resourcePe + 92) -ne $sample.Subsystem) { throw "Invalid resource EXE subsystem" }
        Write-Host "PASS $($sample.Name) (compile only)"
    }
    if ($env:STL_TEST_DESKTOP_GUI -eq '1') {
        [IO.File]::WriteAllBytes((Join-Path $temp 'resource_test.bmp'), [Convert]::FromBase64String('Qk1GAAAAAAAAADYAAAAoAAAAAgAAAAIAAAABABgAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAD/AP8AAAD/AAD///8AAA=='))
        Test-Program 'gui-resources' $resourcesAuto "1`n1`n1`n1`n1`n1`n1`n1`n1`n1"
    }
    # Native fork/join: only numeric, local, side-effect-free workers.
    $pairSample = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeParallelPair.stl') -Encoding UTF8 -Raw
    Test-Program 'parallel-pair' $pairSample "55`n5050`n42`n25`n49"
    Test-Program 'parallel-order' 'function worker(x) { return x * x } a = parallelPair("worker",-2,3) writeln a[0] writeln a[1] writeln worker(4)' "4`n9`n16"
    Test-Program 'parallel-nested-main-call' 'function work(x) { return x + 1 } function run(x) { return parallelPair("work",x,x+1) } a = run(10) writeln a[0] writeln a[1]' "11`n12"
    Test-Program 'parallel-repeat' 'function work(x) { return x + 1 } total = 0 for i = 0 i < 8 i++ { a = parallelPair("work",i,i+1) total += a[0] + a[1] } writeln total' '80'
    Test-Rejected 'parallel-arity' 'function worker(x y) { return x } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-missing' 'parallelPair("missing",1,2)'
    Test-Rejected 'parallel-dynamic' 'function worker(x) { return x } cb = "worker" parallelPair(cb,1,2)'
    Test-Rejected 'parallel-string-input' 'function worker(x) { return x } parallelPair("worker","text",2)'
    Test-Rejected 'parallel-string-result' 'function worker(x) { return "text" } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-io' 'function worker(x) { writeln x return x } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-heap' 'function worker(x) { a = newArray(x) return x } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-gc' 'function worker(x) { gcCollect() return x } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-other-call' 'function helper(x) { return x } function worker(x) { return helper(x) } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-global' 'g = 7 function worker(x) { return g + x } parallelPair("worker",1,2)'
    Test-Rejected 'parallel-reserved-alias' 'extern("parallelPair","msvcrt.dll","abs","i32","i32")'
    Test-Rejected 'parallel-reserved-function' 'function parallelPair(x) { return x }'
    $mapSample = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NativeParallelMap.stl') -Encoding UTF8 -Raw
    Test-Program 'parallel-map' $mapSample "7`n1`n4`n49`n-2`n42"
    Test-Program 'parallel-map-empty' 'function work(x) { return x } a = newArray(0) b = parallelMap("work",a,4) writeln len(b)' '0'
    Test-Program 'parallel-map-single' 'function work(x) { return x+1 } a = newArray(1) a[0]=9 b = parallelMap("work",a,8) writeln b[0]' '10'
    Test-Program 'parallel-map-serial' 'function work(x) { return x+2 } a = newArray(3,4,5) b = parallelMap("work",a,1) writeln b[2]' '7'
    Test-Program 'parallel-map-repeat' 'function work(x) { return x+1 } a = newArray(1,2,3) for i = 0 i < 5 i++ { a = parallelMap("work",a,3) gcCollect() } writeln a[0] writeln a[2]' "6`n8"
    Test-Program 'parallel-map-pair' 'function work(x) { return x*2 } a = parallelPair("work",2,3) b = parallelMap("work",a,2) writeln b[0] writeln b[1]' "8`n12"
    Test-Program 'parallel-map-mixed' 'function work(x) { return x } a = newArray(1,"text") b = parallelMap("work",a,2)' 'STL runtime error: parallelMap: input must contain only initialized numbers' 2
    Test-Program 'parallel-map-unset' 'function work(x) { return x } a = newArray(2) b = parallelMap("work",a,2)' 'STL runtime error: parallelMap: input must contain only initialized numbers' 2
    Test-Program 'parallel-map-nested' 'function work(x) { return x } a = newArray(1,newArray(2,3)) b = parallelMap("work",a,2)' 'STL runtime error: parallelMap: input must contain only initialized numbers' 2
    Test-Rejected 'parallel-map-too-many' 'function work(x) { return x } a = newArray(1,2) parallelMap("work",a,9)'
    Test-Rejected 'parallel-map-fractional' 'function work(x) { return x } a = newArray(1,2) parallelMap("work",a,2.5)'
    Test-Rejected 'parallel-map-zero' 'function work(x) { return x } a = newArray(1,2) parallelMap("work",a,0)'
    Test-Program 'parallel-map-dynamic' 'function work(x) { return x*x } a = newArray(1,2,3) n = 2 b = parallelMap("work",a,n) writeln b[0] writeln b[1] writeln b[2]' "1`n4`n9"
    Test-Program 'parallel-map-dynamic-repeat' 'function work(x) { return x+1 } a = newArray(1,2,3) for n = 1 n <= 8 n++ { a = parallelMap("work",a,n) gcCollect() } writeln a[0] writeln a[2]' "9`n11"
    Test-Program 'parallel-map-dynamic-expression' 'function work(x) { return x*2 } a = newArray(3,5) b = parallelMap("work",a,len(a)+1) writeln b[0] writeln b[1]' "6`n10"
    Test-Program 'parallel-map-dynamic-empty' 'function work(x) { return x } a = newArray(0) n = 8 b = parallelMap("work",a,n) writeln len(b)' '0'
    Test-Program 'parallel-map-dynamic-one' 'function work(x) { return x+2 } a = newArray(1) a[0]=5 n=8 b=parallelMap("work",a,n) writeln b[0]' '7'
    Test-Program 'parallel-map-dynamic-too-many' 'function work(x) { return x } a = newArray(1,2) n=9 b=parallelMap("work",a,n)' 'STL runtime error: parallelMap: worker count must be an integer from 1 to 8' 2
    Test-Program 'parallel-map-dynamic-fraction' 'function work(x) { return x } a = newArray(1,2) n=2.5 b=parallelMap("work",a,n)' 'STL runtime error: parallelMap: worker count must be an integer from 1 to 8' 2
    Test-Program 'parallel-map-dynamic-zero-empty' 'function work(x) { return x } a = newArray(0) n=0 b=parallelMap("work",a,n)' 'STL runtime error: parallelMap: worker count must be an integer from 1 to 8' 2
    Test-Program 'parallel-map-dynamic-negative' 'function work(x) { return x } a = newArray(1,2) n=0-1 b=parallelMap("work",a,n)' 'STL runtime error: parallelMap: worker count must be an integer from 1 to 8' 2
    Test-Rejected 'parallel-map-dynamic-text' 'function work(x) { return x } a = newArray(1,2) n="2" parallelMap("work",a,n)'
    Test-Rejected 'parallel-map-scalar' 'function work(x) { return x } parallelMap("work",5,2)'
    Test-Rejected 'parallel-map-unsafe' 'function work(x) { writeln x return x } a = newArray(1,2) parallelMap("work",a,2)'
    Test-Rejected 'parallel-map-reserved-function' 'function parallelMap(x) { return x }'
    Test-Rejected 'parallel-map-reserved-alias' 'extern("parallelMap","msvcrt.dll","abs","i32","i32")'
    Test-Program 'parallel-pool-repeated-pair' 'function work(x) { return x*x } total = 0 for i = 1 i <= 20 i++ { b = parallelPair("work",i,i+1) total += b[0]+b[1] gcCollect() } writeln total' '6180'
    Test-Program 'parallel-pool-interleaved' 'function work(x) { return x+1 } a = newArray(1,2,3) for i = 0 i < 10 i++ { a = parallelMap("work",a,8) b = parallelPair("work",a[0],a[2]) gcCollect() } writeln b[0] writeln b[1] writeln a[1]' "12`n14`n12"
    Test-Program 'parallel-pool-count-one' 'function work(x) { return x*3 } a = newArray(2,4) b = parallelMap("work",a,1) writeln b[0] writeln b[1]' "6`n12"
    Test-Program 'parallel-pool-two-functions' 'function plus(x) { return x+1 } function twice(x) { return x*2 } a = newArray(2,3) b = parallelMap("plus",a,2) c = parallelMap("twice",b,4) writeln c[0] writeln c[1]' "6`n8"
    # Stage 17: compare editor serial fallback and native thread-pool output.
    Test-StructureParity 'parity-worker-pair' 'function parityPairWorker(x) { return x*x } parityPairResult=parallelPair("parityPairWorker",-3,5) writeln parityPairResult[0] writeln parityPairResult[1]' "9`n25"
    Test-StructureParity 'parity-worker-map' 'function parityMapWorker(x) { return x*x } parityMapInput=newArray(1,2,3) parityMapCount=2 parityMapResult=parallelMap("parityMapWorker",parityMapInput,parityMapCount) writeln parityMapResult[0] writeln parityMapResult[2] writeln parityMapInput[2]' "1`n9`n3"
    Test-StructureParity 'parity-worker-empty' 'function parityEmptyWorker(x) { return x } parityEmptyResult=parallelMap("parityEmptyWorker",newArray(0),8) writeln len(parityEmptyResult)' '0'
    Test-StructureParity 'parity-worker-loop' 'function parityLoopWorker(n) { total=0 for i=1 i<=n i++ { total+=i } return total } parityLoopResult=parallelPair("parityLoopWorker",5,10) writeln parityLoopResult[0] writeln parityLoopResult[1]' "15`n55"
    Test-StructureParity 'parity-worker-isolation' 'parityLocal=100 function parityIsolationWorker(x) { parityLocal=x+1 return parityLocal } parityIsolationResult=parallelPair("parityIsolationWorker",3,8) writeln parityIsolationResult[0] writeln parityIsolationResult[1] writeln parityLocal' "4`n9`n100"
    Test-StructureParity 'parity-worker-constant' 'function parityConstantWorker(x) { pi=x return pi+zero } parityConstantResult=parallelPair("parityConstantWorker",2,5) writeln parityConstantResult[0] writeln parityConstantResult[1] writeln pi>3' "2`n5`n1"
    Test-StructureParity 'parity-worker-fallthrough' 'function parityZeroWorker(x) { x=x+1 } parityZeroResult=parallelPair("parityZeroWorker",1,2) writeln parityZeroResult[0] writeln parityZeroResult[1]' "0`n0"
    Test-StructureParity 'parity-worker-nested-call' 'function parityInnerWorker(x) { return x+1 } function parityOuter(x) { return parallelPair("parityInnerWorker",x,x+1) } parityNestedResult=parityOuter(10) writeln parityNestedResult[0] writeln parityNestedResult[1]' "11`n12"
    Test-StructureParity 'parity-parameter-shadowing' 'parityArg=99 function parityShadow(parityArg) { parityArg=parityArg+1 return parityArg } writeln parityShadow(2) writeln parityArg' "3`n99"
    Test-StructureParity 'parity-parameter-recursion' 'function parityFact(n) { if n<=1 { return 1 } return n*parityFact(n-1) } writeln parityFact(6)' '720'
    Test-StructureParity 'parity-parameter-nested' 'function parityChild(x) { return x+1 } function parityParent(x) { y=parityChild(x+1) return x+y } writeln parityParent(3)' '8'
    # Negative interpreter tests must report errors, not run an unsafe worker.
    $parityService = [Activator]::CreateInstance($assembly.GetType('STL.Editor.StlExecutionService', $true), $true)
    $parityBad = @(
        'function parityBadIO(x) { writeln x return x } parallelPair("parityBadIO",1,2)',
        'parityGlobal=7 function parityBadGlobal(x) { return parityGlobal+x } parallelPair("parityBadGlobal",1,2)',
        'function parityBadArray(x) { return newArray(x) } parallelPair("parityBadArray",1,2)',
        'function parityBadMixed(x) { return x } parallelMap("parityBadMixed",newArray(1,"text"),2)',
        'function parityBadUnset(x) { return x } parallelMap("parityBadUnset",newArray(2),2)',
        'function parityBadCount(x) { return x } parallelMap("parityBadCount",newArray(0),2.5)',
        'function parityBadArity(x y) { return x } parallelPair("parityBadArity",1,2)',
        'function parityBadName(x) { return x } parityWorkerName="parityBadName" parallelPair(parityWorkerName,1,2)'
    )
    for ($k=0; $k -lt $parityBad.Count; $k++) {
        $badResult = $parityService.GetType().GetMethod('Execute').Invoke($parityService, [object[]] @($parityBad[$k], $temp, '<main>', $false))
        if ($null -eq $badResult.GetType().GetProperty('Error').GetValue($badResult, $null)) { throw "parity-reject-$k : expected interpreter error" }
        Write-Host "PASS parity-reject-$k (interpreter)"
    }
    Test-StructureParity 'parity-worker-after-error' 'function parityRecovery(x) { return x+1 } parityRecoveryResult=parallelPair("parityRecovery",1,2) writeln parityRecoveryResult[0] writeln parityRecoveryResult[1]' "2`n3"
    # Stage 18: each editor run must start with a fresh STL runtime.
    $sessionType = $assembly.GetType('STL.Editor.StlExecutionService', $true)
    $session = [Activator]::CreateInstance($sessionType, $true)
    function Test-EditorSession([string]$name, [string]$source, [string]$expected, [bool]$expectError = $false) {
        $r = $sessionType.GetMethod('Execute').Invoke($session, [object[]]@($source, $temp, '<main>', $false))
        $err = $r.GetType().GetProperty('Error').GetValue($r, $null)
        if ($expectError) {
            if ($null -eq $err) { throw "$name : expected interpreter failure" }
        } else {
            if ($null -ne $err) { throw "$name : $err" }
            $actual = $r.GetType().GetProperty('Output').GetValue($r, $null).Replace("`r`n", "`n").TrimEnd([char]10)
            if ($actual -cne $expected) { throw "$name : expected '$expected', got '$actual'" }
        }
        Write-Host "PASS $name (editor session)"
    }
    Test-EditorSession 'session-seed-variable' 'sessionValue=42 writeln sessionValue' '42'
    Test-EditorSession 'session-no-variable' 'writeln sessionValue' '' $true
    Test-EditorSession 'session-seed-function' 'function sessionFunction() { return 42 } writeln sessionFunction()' '42'
    Test-EditorSession 'session-no-function' 'writeln sessionFunction()' '' $true
    Test-EditorSession 'session-seed-constant' 'pi=7 writeln pi' '7'
    Test-EditorSession 'session-reset-constant' 'writeln pi>3 && pi<4' '1'
    Test-EditorSession 'session-override-builtin' 'function sin(x) { return 17 } writeln sin(0)' '17'
    Test-EditorSession 'session-restore-builtin' 'writeln sin(0)' '0'
    Test-EditorSession 'session-ordinary-ax' 'AX=17 writeln AX' '17'
    Test-EditorSession 'session-reset-ax' 'writeln AX' '' $true
    Test-EditorSession 'session-removed-register-api' 'writeln getReg("AX")' '' $true
    Test-EditorSession 'session-removed-memory-api' 'writeln load(123)' '' $true
    Test-EditorSession 'session-partial-failure' 'sessionError=99 writeln missingAfterAssignment' '' $true
    Test-EditorSession 'session-no-failed-state' 'writeln sessionError' '' $true
    Test-EditorSession 'session-recovery' 'writeln 42' '42'
    Write-Host 'Native compiler smoke tests passed.'
}
finally { Remove-Item $temp -Recurse -Force }
