# Text as byte arrays

STL text is a fixed-length rank-one `uint8` array with an encoding ID.
Text has no separate character-size or per-character metadata. A quoted
literal is encoded as UTF-8 unless a prefix says otherwise.

```stl
text = "Hel108o"
writeln text
writeln text[2]      // 108, a uint8
writeln sizeof(text) // 7 bytes of payload
writeln len(text)    // 7 bytes

a = "Україна"
b = cp1251 "Україна"
writeln len(a)       // 14
writeln len(b)       // 7
writeln b            // Україна
writeln encoding(b)  // 5
```

| ID (uint8) | Prefix/name | Interpretation |
| --- | --- | --- |
| 0 | none | Ordinary numeric byte array |
| 1 | ascii | 7-bit ASCII |
| 2 | utf8 | UTF-8 (default) |
| 3 | utf16 / utf16le | UTF-16 little-endian, no BOM |
| 4 | utf32 / utf32le | UTF-32 little-endian, no BOM |
| 5 | cp1251 | Windows-1251 |
| 6 | cp1252 | Windows-1252 |
| 7 | koi8u | KOI8-U |
| 8–255 | reserved | Currently rejected |

A prefix directly before a quoted literal encodes its text at parse time.
A prefix before an existing byte array or uint8 scalar copies its bytes and
sets the encoding ID, without transcoding. Invalid encodings are rejected
when decoded, not when bytes are tagged or modified.

```stl
bytes = { uint8 72 101 108 108 111 }
writeln utf8 bytes
writeln ascii uint8 65

text = cp1251 "Україна"
converted = encode(text "utf8") // transcode, returns a new array
writeln sizeof(converted)       // 14
raw = textBytes(text)           // independent untagged byte array
writeln encoding(raw)           // 0
writeln cp1251 raw
```

`encode(text target)` accepts a case-sensitive encoding name or a numeric
ID 1–7. The source must already be tagged text. Encoding conversion is strict:
invalid sequences, unknown IDs and unrepresentable characters fail rather
than silently replacing data. `encoding(value)` returns the ID as uint8;
`textBytes(value)` returns an untagged copy; both also accept rank-one uint8
arrays and uint8 scalars.

Array indexing and `arrGet` return actual bytes; writes require values
representable as uint8. Assignment between variables sharing the same
text object aliases its bytes. Each evaluated literal is independent, and
the prefix and `encode` produce independent copies. Byte modifications can
invalidate the encoding; decoding will then fail. The explicit operations
`textBytes`, `encode`, and the encoding prefix can rebind a variable's
text interpretation. Encoding prefixes are reserved as expression prefixes.

## Compatibility

- `len(text)` and `sizeof(text)` both count bytes, without a terminator or
  metadata.
- `textLength(text)` counts UTF-16 code units. `textChar(text index)` returns
  one UTF-8-encoded BMP character and rejects isolated surrogate halves.
  `stringToArray` remains the legacy array-of-character-text function;
  use `textBytes` for raw bytes.
- Concatenation decodes both operands and creates UTF-8 text. Text comparison
  works on decoded text. The selected encoding is not automatically changed
  by byte writes.
- The standard libraries stlstring and stlencoding keep their previous
  character-oriented interfaces using textLength/textChar. TextOutW's length
  argument uses UTF-16 units.
- Native console/file/WinAPI paths decode to their existing UTF-8/UTF-16 ABI
  representation. Embedded NUL can be stored and transcoded in byte arrays,
  but native C-string-based operations (including output, textLength and
  textChar) reject embedded NUL. File text APIs continue to use UTF-8;
  use binary byte transfers to preserve file encoding.
- Existing compiler/interpreter semantic string tags and arrGetString are
  retained internally for compatibility; the actual language text payload is
  an array of bytes. The native heap header is unchanged, and the array header
  is 16 bytes: length (8 bytes), element kind (1 byte), encoding ID (1 byte)
  and six reserved bytes. The byte payload starts at offset 16.
- Native text allocation uses the existing 10,000,000-byte array limit.

## Testing and regeneration

Apply on feature/lambda-expressions after stl_sizeof.patch (the editor change
from that patch is not required). Build STL normally in Visual Studio and
run tests/TextArraysSmoke.ps1 with the resulting STL assembly path from
64-bit Windows PowerShell 5.1. It is also registered in RunNativeValidation.ps1.

The codec embedded in generated x64 PE files is freestanding, with no DLL
dependencies for conversion. Its C source, code-page tables, generator and
Linux x86-64 ABI bridge tests are in native/runtime. To regenerate the
checked-in TextCodecBlob.cs, run:

```sh
python native/runtime/generate_text_codec.py
python native/runtime/test_text_codec.py
```

These commands require x86-64 Linux with GCC, ld, objcopy and Python 3,
but building STL from the checked-in C# blob does not require those tools.
