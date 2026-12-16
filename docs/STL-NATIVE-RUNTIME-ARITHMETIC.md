# Native runtime numeric arithmetic (one tagged operand)

Apply after `stl_native_runtime_numeric_tags.patch`. A direct tagged numeric variable or named field can appear on either side of a binary `+`, `-`, `*` or `/` with a statically typed numeric operand. Both operands are evaluated once, left to right; the raw payload and tag are snapshotted together before evaluation of any later operand. All dispatch cases share the same scratch slots. Promotion and checked conversion follow the existing native sized-numeric rules. An incompatible uint64/signed combination is a runtime error only on the path selecting that combination, rather than a compiler error caused by an unexecuted case.

Supported result contexts: direct write/writeln, logical condition, explicit numeric conversion (including an explicit return conversion), assignment back to the tagged source (including compound assignment), and ordinary assignment to an existing statically sized numeric variable or field. Assignment back preserves the actual protected destination kind, with its existing range checks. The legacy Number case retains its existing numeric assignment behavior. Integer arithmetic stays in integer representation; mixed floating arithmetic retains the existing exact-conversion checks and floating promotion rules.

The other operand may be an ordinary statically typed expression, including a function call or an explicit conversion of a tagged expression. Two unconverted tagged operands, nested unconverted tagged arithmetic, tagged comparison/bitwise/unary expressions, dynamic ABI, and type-changing loop back edges remain unsupported. To assign a result to a fresh name, another tagged name, or an unprotected ordinary variable, explicitly convert the whole expression to a chosen numeric type. The interpreter is unchanged. No new machine opcodes are introduced; this patch composes the previous emitter's arithmetic and conversion methods.

## Windows regression procedure

Build the C# project and run `NativeRuntimeArithmetic.stl`; compare with its expected output. The previous `NativeRuntimeExpressionUnsupported.stl` now succeeds and prints 5000001 (historical filename retained). `NativeRuntimeArithmeticOverflow.stl`, `NativeRuntimeArithmeticDivisionZero.stl`, and `NativeRuntimeArithmeticUnsignedMix.stl` must compile and then terminate with runtime error exit 2. `NativeRuntimeArithmeticTwoTags.stl` must fail compilation with the new explicit-conversion diagnostic. Rerun previous runtime tags, flow, packed arrays/locals, and FFI regressions. These are proposed test inputs and expected results, not a record of execution on Windows.

## Combined follow-up

After the runtime expressions patch, two tagged operands, nested numeric expressions, checked copies, comparisons, logical results, unary negation, typed-array assignment and typed scalar FFI are supported as described in `STL-NATIVE-RUNTIME-EXPRESSIONS.md`. The former two-tag negative test now has a positive expected result.
