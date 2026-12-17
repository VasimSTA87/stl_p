# Typed multidimensional arrays (experimental)

Apply after `stl_native_packed_locals.patch`.

- `newMatrix(2 3 int16 0)` creates two rows of three signed 16-bit values, all initialized to zero.
- `newNDArray(2 3 4 uint64 0)` creates a rank-three array. An explicit type expression in the final argument denotes the numeric fill, not another dimension (when there are at least two arguments). Existing calls with untyped dimensions/fill retain their meaning. When a dimension is explicitly typed, use an untyped dimension in final position or append an explicitly typed fill to avoid ambiguity.
- Typed dimensioned arrays support ranks 1..8, each dimension an exact integer in 1..10000000. Allocation remains limited by memory. Indices are zero-based.
- `arrGet(a 0 1 2)` reads a scalar; `arrGet(a 0)` and `a[0]` return a child array with the correct rank and numeric kind. Children are aliases, not copies. `arrSet` requires all remaining indices and preserves the leaf kind with the existing conversion/range checks.
- `matrixGet`, `matrixSet`, `matrixRows`, `matrixCols` support typed rank-two matrices. `matrixSet` returns the converted stored value. `shape` / `dims` return an ordinary numeric array of lengths for typed arrays in native mode.
- A typed dimensioned array has a fixed rectangular shape. Replacing a child or resizing it is not supported. Updating scalar entries through a child alias is supported.
- Native parent nodes use the legacy reference layout (GC-traced tag 3); leaf nodes use the compact numeric layout (GC-untraced flag 4) introduced by the packed-array patch. The entire multidimensional object is not one contiguous buffer. Interpreter arrays retain CLR object storage.
- Matrix arithmetic (add/sub/mul/transpose) is not extended by this patch. Native `dims`/`shape` for legacy arrays and exact FFI buffers are still out of scope.

Tests: `TypedNDArray.stl` (both modes), `NativeTypedNDArrayGC.stl` (native only), corresponding expected output files, and six expected-error cases (`Overflow`, `Bounds`, `FractionalDimension`, `ZeroDimension`, `ReplaceRow`, `WrongRank`). They are regression inputs; executing them requires a rebuilt STL runtime/compiler.
