# Native sized integers (experimental)

Requires `stl_explicit_types_interpreter.patch`.
The native backend accepts uint1, int8/uint8, int16/uint16, int32/uint32 and int64/uint64.
A literal after the type prefix is parsed exactly by the shared AST. Native integer values use raw 64-bit slots, not binary64. A narrow type checks its range but does not yet reduce the slot width.

Assignment retains a previously established integer type unless the root of the right-hand expression is an explicit type prefix. Compound assignment retains the destination type. Arithmetic (+ - * /) checks the promoted type and the destination; division of integers truncates toward zero. Explicit conversion of a binary64 expression truncates, whereas ordinary assignment requires an integral value. Typed logical operands must be 0 or 1. Native errors terminate with status 2.

Limits: no typed floating point or explicit string prefix in the native backend yet. Mixing a signed integer and uint64 needs an explicit conversion; arithmetic/comparison with an untyped number requires it to be an integral int64 value. Typed arrays, typed structure fields, typed FFI, and typed bitwise operations are not implemented. Type-changing assignments inside control flow retain the existing native restriction. Boolean literals and comparisons of legacy numbers still use the old binary64 ABI; sized comparisons produce uint1. Existing dynamically typed, unprefixed code keeps the legacy numeric representation. User functions specialize on parameter kinds; the existing consistent-return-type rule remains.

Compile `tests/NativeExplicitIntegers.stl` in both modes and compare with `tests/NativeExplicitIntegers.expected.txt`. The `NativeExplicitInteger*Overflow.stl`, `NativeExplicitIntegerInvalidTruth.stl`, `NativeExplicitIntegerFractionalAssignment.stl` and `NativeExplicitIntegerDivideZero.stl` tests must fail rather than print `unexpected` or terminate with a CPU divide exception. Test on Windows with a rebuilt compiler before relying on this feature.
