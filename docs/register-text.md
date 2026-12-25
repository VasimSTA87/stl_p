# Raw bytes and register text views

This extension builds on the compact text-array and empty typed-array
implementations. It does not add a register tag, a string pointer or a
new machine type.

```stl
a = uint8[] "Hi"
writeln a[0]          // 72
writeln utf8 a       // Hi
:rax = uint8[] "Hi"
writeln :rax         // 26952 (0x6948)
writeln utf8 :ax     // Hi
raw = uint8[] :ax
writeln raw[1]       // 105
```

- A plain quoted string is a UTF-8 byte array with one encoding tag.
- `uint8[] "text"` is a raw rank-one uint8 array with no encoding tag.
  An optional encoding prefix before the quoted literal selects its
  bytes: `uint8[] cp1251 "text"`. UTF-8 is the default.
- A direct register assignment from this quoted byte literal encodes
  and packs the bytes at parse/compile time. The first encoded byte
  occupies bits 0–7 and subsequent bytes occupy successively higher
  positions. No terminator or length is stored. Unused bits in the
  selected register width are zero. Existing x86-64 subregister rules
  apply: AL/AX writes preserve higher bits; EAX writes zero the high
  half of RAX. Literal overflow is rejected, never truncated.
- `utf8 :ax` interprets a copy of both bytes of AX as UTF-8 text.
  `uint8[] :ax` copies both bytes into a raw array, without
  interpretation. The source register is unchanged.
- The selected register width determines the byte count automatically:
  AL = 1, AX = 2, EAX = 4, RAX = 8, likewise for supported general-purpose
  register aliases. There is no trailing count argument. All bytes of
  that width are copied in little-endian order, even zero bytes.
  For example, after packing "Hi" into RAX, `uint8[] :rax` contains
  72, 105, 0, 0, 0, 0, 0, 0. Use AX for just the two text bytes.
  Arbitrary non-register-sized sequences still belong in arrays/memory.
- Supported encodings: ascii, utf8, utf16/utf16le, utf32/utf32le,
  cp1251, cp1252 and koi8u. Explicit encoding applies to every byte
  of the view. Zero bytes are never stripped from the stored view.
  Console/file output still follows the existing text-output APIs.
- In space-separated argument lists, a number following a register
  view is a separate argument, e.g. `f(utf8 :ax 7)`. Use grouping
  `f((uint8[]) :rax)` to pass an empty array and the numeric register
  as two arguments. A bare `uint8[]` followed by an instruction
  that modifies a register is still an empty-array declaration.
- Direct registers require the native compiler. Ordinary byte literals
  work in both the interpreter and native compiler. This change
  reuses the existing packed native arrays and text-view implementation;
  it does not replace all interpreter value objects with packed storage.
- A raw register write supports a quoted literal, not a runtime array
  expression; variable-sized operations still use normal arrays,
  memory and bitwise instructions. No automatic text inference occurs
  when reading arbitrary register bits.
- Explicit typed array literals authorize a type change, consistently
  with numeric type prefixes and empty typed arrays.

Build the updated STL assembly, then run `tests/RegisterTextSmoke.ps1`
with its path as `-AssemblyPath` in 64-bit Windows PowerShell 5.1.
