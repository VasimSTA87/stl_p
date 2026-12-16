# Explicit floating-point types

For subsequent string, typed array and structure changes, see `STL-TYPED-COLLECTIONS.md`.

Use a prefix on a value, e.g. `x = float16 1.5`, `x += int8 1`, `x = float64 x`. Arguments are separated by spaces. Plain and compound assignments retain an established explicit type; a prefix on the assignment's root expression permits retyping.

* `float8`: E4M3, exponent bias 7, exponent 15 reserved, finite maximum 240, minimum positive subnormal 2^-9.
* `float16`: IEEE binary16, finite maximum 65504, minimum positive subnormal 2^-24.
* `float32` and `float64`: IEEE binary32 and binary64. `ufloat8`, `ufloat16`, `ufloat32`, `ufloat64` use the same representation, rejecting negative numbers (zero of either sign is allowed). No sign-bit reuse.
* All types reject NaN and infinity, including overflow after rounding. Round to nearest with ties to even; subnormals and signed zero are supported. For binary32, normal SSE rounding environment is assumed. A small nonzero number can round to zero.
* Arithmetic with explicitly typed floating operands uses at least binary32 result precision (binary64 with a binary64 or legacy untyped operand), then rounds again to the established destination type. Intermediate operations use binary64, so this is not a guarantee of single-round IEEE arithmetic for every binary32 operation. Implicit mixing with an integer that cannot be exactly represented as binary64 is rejected; explicit conversion permits rounding.
* Conditions on explicitly typed numbers require 0 or 1. Legacy untyped truthiness is unchanged. Typed comparisons yield uint1.

Interpreter and native compiler store floating values in binary64 slots, not packed 1/2/4 byte slots. Typed array/structure storage, native explicit `string`, LLVM, typed FFI and exact agreement in number-to-text formatting are not implemented by this patch. Native retyping across control-flow joins remains restricted. Native explicit conversion from text to a numeric type is not implemented; use `toNum` when appropriate.

Tests: `tests/NativeExplicitFloats.stl` with its expected output; the other new `NativeExplicitFloat*.stl` and `NativeExplicitUfloatNegative.stl` files are expected failures. Literal errors may be diagnosed during compilation; variable errors at execution.
