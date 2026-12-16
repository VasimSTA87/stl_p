# Native runtime numeric tags (first implementation)

Apply after `stl_native_flow_types.patch`. Numeric names definitely assigned on every continuing predecessor can keep distinct actual numeric kinds across an if/else or a loop exit (including break). The compiler allocates a shared 8-byte raw payload and one byte tag for such names; the ordinary compact slots remain available for static paths. The payload is never converted to binary64 just to merge paths. Numeric tagged cells are outside traced roots in normal frames. Rootless frames use ordinary slots. The tag is local to each function frame. The dispatcher selects the actual numeric encoding, including the legacy Number kind and all 17 explicit numeric kinds.

Supported for a tagged scalar or named field: direct write/writeln; direct logical condition; explicit numeric conversion (`int64 a`); ordinary assignment from a statically typed numeric expression (evaluate once, convert according to the actual target kind, or retain legacy Number's numeric assignment behavior); direct copying to an existing statically sized numeric target. Independent explicit retyping returns the name to a static kind. Mixed numeric/reference joins and possibly unassigned names retain the earlier conservative restrictions.

This patch does not implement arbitrary tagged expressions, compound assignment on tagged names, implicit copying into a new name or another tagged name, dynamically typed function arguments or returns, or runtime-varying loop back edges. Use an explicit numeric conversion before arithmetic and calls. Existing loop-entry kinds still have to be restored on continue and back edges. `break` may carry a different numeric kind to the exit. Static compact slots are not reclaimed, and the 4088-byte frame limit remains. Runtime dispatch emits a case for each numeric kind, so heavy use can increase machine code and temporary stack size.

## Windows regression procedure

Compile and run `NativeRuntimeNumeric.stl`, `NativeRuntimeBreak.stl`, and `NativeRuntimeLegacy.stl`; compare to their corresponding `.expected.txt` files. `NativeRuntimeAssignOverflow.stl`, `NativeRuntimeCopyOverflow.stl`, and `NativeRuntimeTruthError.stl` must compile and terminate with a runtime error (exit code 2). `NativeRuntimeExpressionUnsupported.stl` must fail compilation with an explicit-conversion diagnostic. Rerun earlier flow/packed/FFI/GC tests. The former negative inputs `NativeFlowAmbiguousRead`, `NativeFlowAmbiguousAssign` (flag=1), and `NativeFlowBreakAmbiguous` should now compile and print 5000000, finish normally, and print 5000000 respectively. The earlier loop back-edge/continue mismatch cases remain negative. These are regression inputs and expected outputs, not a record of a Windows run.

## Arithmetic follow-up

After applying `stl_native_runtime_arithmetic.patch`, the one-tag arithmetic cases described in `STL-NATIVE-RUNTIME-ARITHMETIC.md` are supported. In particular, `NativeRuntimeExpressionUnsupported.stl` is now a positive regression with expected output 5000001. Other limitations above remain unless explicitly superseded.

## Combined runtime expression follow-up

See `STL-NATIVE-RUNTIME-EXPRESSIONS.md` for the expanded runtime expression support and remaining restrictions. The original static loop mismatch restrictions remain, but an already runtime-tagged entry can now carry a new numeric kind between iterations.
