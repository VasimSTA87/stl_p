# Empty typed arrays

An explicit numeric type followed by empty brackets creates an independent
rank-one array of that element type, with zero elements.

```stl
a = int32[]
writeln len(a)    // 0
writeln sizeof(a) // 0
a = addToArr(a 100)
a = addToArr(a 200)
writeln a[0]      // 100
writeln len(a)    // 2
writeln sizeof(a) // 8
```

All 17 numeric types (including bit-packed uint1 and small floating-point
types) can be used. The brackets must be empty; nonempty brackets retain their existing
address-read syntax (for example `int32[address]`). Array indexing is zero-based.
Writing an index that does not exist is an error.

`addToArr(array value)` supports rank-one numeric typed arrays and checks
each appended value against the established element type, just like indexed
writes. Append returns a new array with the same element kind. Assign the
result back to the variable to grow it; aliases of the old array keep their
original length and values. Text and multidimensional arrays themselves
cannot be appended. The existing ordinary-array behavior is unchanged.
For repeated large appends, prefer a typed array comprehension where possible
(the append operation copies the existing payload).

The empty typed literal is an explicit type change; a new instance is
created whenever it is evaluated. A uint8[] is untagged numerical bytes,
not text, unless an encoding prefix is applied.

Native storage retains the existing packed type tag and layout; sizeof
counts payload only. The native capacity limit is 10,000,000 elements.

Apply after the sizeof and text byte array patches. Run
tests/EmptyTypedArraysSmoke.ps1 -AssemblyPath <path-to-STL.exe> in 64-bit
Windows PowerShell 5.1 after building STL. The test suite is also registered
in RunNativeValidation.ps1.
