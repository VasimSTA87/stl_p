# Runtime numeric expressions — combined follow-up

Apply after `stl_native_runtime_arithmetic.patch`. The interpreter is unchanged.

- Both operands of `+`, `-`, `*`, `/` can be runtime numeric cells. Intermediate results carry their actual tag and payload, so nested expressions can be evaluated without casting to `Number`. Each operand is evaluated once, in source order. Existing numeric promotion and range rules are reused; incompatible signed/uint64 combinations fail only on the executed path.
- Comparisons and `&&`, `||`, `!` with runtime numeric inputs produce a stable `uint1` result. Both logical operands are evaluated, as in the previous interpreter/native behavior. Sized operands must be 0 or 1 when used as truth values; legacy Number retains nonzero truth. Unary `-` uses the actual kind and checks its range.
- Runtime numeric results can initialize new variables, replace unprotected values, or be assigned to another tagged or explicitly sized variable. Ordinary assignment preserves the actual protected destination kind. Numeric-to-string concatenation with a known text operand preserves exact integer formatting.
- Packed typed arrays accept runtime numeric initializers, indices and assigned values. Explicitly typed scalar FFI parameters (full names, e.g. `uint64`) accept runtime values and convert to the declared kind after argument evaluation. Old FFI abbreviations retain their prior behavior and require an explicit conversion of a dynamic argument.
- A loop whose entry variable is already runtime-tagged may carry a different numeric kind on the back edge or `continue`; the canonical cell is updated before jumping. Statically typed entry variables still must restore their entry kind before each back edge. Mixed text/numeric tags are not implemented.
- The emitter reuses scratch slots in mutually exclusive dispatch arms, tracking maximum stack use independently; persistent slots cannot be allocated inside these arms. Runtime diagnostic strings are interned. Temporary expression cells narrow possible result tags where known, but dispatching on two unknown tags can still generate up to 324 cases and substantially increase executable size.

## Remaining limits

Dynamic function argument/return ABI (except statically known boolean results), arbitrary retyping of initially static loop variables, dynamic bitwise operations, typed matrix arithmetic, additional FFI buffer and callback kinds, and runtime text/array tags are not implemented. A text operand must be recognizable from the expression/kind information for dynamic concatenation. An explicit numeric conversion is still required at unresolved function/FFI boundaries. The previous frame-size limit remains.

## Regression procedure

Build the C# project in Visual Studio. Compile and run `NativeRuntimeExpressions.stl`, `NativeRuntimeLoopCarry.stl`, `NativeRuntimeBooleanArgument.stl`, `NativeRuntimeTypedFfi.stl`, and the formerly negative `NativeRuntimeArithmeticTwoTags.stl`, and compare each `.expected.txt`. Run `NativeRuntimeTwoTagOverflow.stl`, `NativeRuntimeTwoTagCopyOverflow.stl`, and `NativeRuntimeTypedArrayOverflow.stl` and verify runtime error exit 2. Rerun earlier arithmetic, tags, flow, packed arrays, FFI, and graphics regressions. Existing static loop mismatch tests remain negative. The expected files are test specifications, not a record of Windows execution.

`python3 tests/verify_runtime_numeric_tags_x64.py` exercises the previous raw tagged-cell opcodes on Linux x86-64; `python3 tests/verify_runtime_pair_dispatch_x64.py` exercises a standalone pair-dispatch/snapshot model using the emitter's slot and comparison instructions. Neither runs the STL compiler or verifies the complete emitted PE.
