# Native packed numeric arrays

Apply after `stl_typed_collections_strings.patch`.

The syntax and range checks are unchanged. `newArray(int8 10 20 30)` creates an int8 array. All 17 numeric kinds use physical packed storage in native mode. `uint1` stores eight elements per byte, least significant bit first. Integer kinds store little-endian two's-complement or unsigned words; float8 uses E4M3 with reserved exponent 15, float16 uses binary16, float32 uses binary32, and float64 uses binary64. Unsigned float kinds use the same layout with the existing sign constraint. Values are checked and rounded before storage. Small floats are decoded back to the existing binary64 expression ABI. No optional F16C instructions or DLL are needed.

The allocator header is 16 bytes. The packed payload header is 16 bytes (length and element tag), followed by ceil(length/8) bytes for uint1 or length times element width otherwise. The collector identifies packed numeric arrays by flag 4 and does not traverse their contents. Legacy arrays keep their original layout and flag 2. Indexing verifies both the layout flag and shared tag. GC accounting includes both headers, not any internal overhead of the CRT allocator.

This does not shrink scalar stack slots, function arguments, temporaries, or structure fields. They still occupy 8 bytes; retyping and conservative root scanning require a separate layout design. The managed interpreter's array representation is unchanged. Typed arrays are still one-dimensional; FFI buffers retain their legacy representation. There is no new syntax for allocating a packed array by length.

Run the following in native mode: `NativePackedArrayStorage.stl`, `NativePackedSmallFloats.stl`, `NativePackedArrayLegacyGC.stl` (compare the corresponding expected files). `NativePackedArrayBounds.stl` must terminate with an out-of-range error. Also rerun the previous `TypedCollections.stl`, `TypedArrayNativeGC.stl`, and typed-array error programs.
