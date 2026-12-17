# Exact typed foreign calls (Windows x64)

Full type names in `extern` opt into the corresponding scalar ABI: `int8`, `uint8`, `int16`, `uint16`, `int32`, `uint32`, `int64`, `uint64`, `float32`, `float64`. Old names `i32`, `u32`, `i64`, `u64`, `f32`, `f64` retain legacy result semantics and exact-range checks. Typed numeric arguments are also accepted by the old names if they can be converted to the legacy numeric representation without losing integer precision.

```stl
extern("echo" "stltypedffi.dll" "echo_u64" "uint64" "uint64")
a = echo(uint64 18446744073709551615)
writeln a
```

Integer arguments to full type names must be integral and in range. Integer results are normalized to the declared width, not converted to double. Floating arguments and results are checked for finite representability. The actual exported DLL signature must match; declarations cannot verify it. No automatic ABI mapping is supplied for uint1, float8, float16, or unsigned floats; explicitly convert to a supported ABI type. Existing opaque `handle` semantics and restricted Windows API signatures are unchanged. Pointer-sized addresses are not general scalar handles.

`outbytes`/`inoutbytes` (and existing special byte-buffer declarations) accept rank-one compact `uint8` arrays as well as old arrays. Calls copy through a temporary contiguous buffer. DLLs must not retain the pointer or write outside the supplied size. Higher-rank and non-byte typed buffers remain unsupported. `utf16Decode` still uses the legacy byte-array representation. Callback ABI is unchanged.

## Windows verification

From an x64 Visual Studio Developer Command Prompt, build the fixture:

```cmd
cl /nologo /LD /O2 tests\fixtures\typed_ffi.c /link /OUT:stltypedffi.dll
```

Put the DLL next to the generated test EXE and in the DLL search location of the STL interpreter. Run `tests/TypedFFI.stl` in both modes and compare with `tests/TypedFFI.expected.txt`. The five other TypedFFI tests should fail cleanly. This fixture is a test of FFI, not a required runtime dependency.

Optional Linux x86-64 component check: `python3 tests/fixtures/verify_typed_ffi_x64.py` (requires GCC). It tests standalone ABI instruction sequences, not the C# compiler or Windows executable loader.
