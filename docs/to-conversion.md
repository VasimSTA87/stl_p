# In-place conversion with `to`

```stl
a = uint8 255
b = int16 a       // numeric conversion to a new value; a is unchanged
to int16 a        // convert and replace the existing variable a

s = "Привіт"
to cp1251 s      // transcode using the existing encoding of s
to utf8 s
```

The statement `to <numeric-type> <variable>` is equivalent to
`variable = <numeric-type> variable`. Both use the existing checked
explicit numeric conversion, not a bitwise reinterpretation. Standalone
`to <encoding> <variable>` converts text from its current encoding
to the requested encoding and rebinds only that variable. It does not
change the bytes of other variables referring to the previous array.
A text encoding prefix without `to` still interprets the source bytes
rather than transcoding them.

All existing numeric types and text encodings are supported. The old
type prefixes, literals, arithmetic expressions, assignments and
`encode` function retain their behavior. In particular:

- `a = uint32 #3F800000` followed by `b = float32 a` converts the
  integer 1065353216 to the floating-point number 1065353216, not 1.
- `b = int32 (10.5 + 20.3)` converts the computed value to 30 without
  changing any source operand.
- A numeric conversion can be rounded/truncated according to the
  existing type rules. An out-of-range result is an error, not wrapping;
  `to uint8 a` is an error when `a` holds -1.
- A text conversion fails if the source is not tagged text or cannot be
  decoded/represented in the destination encoding.
- The source is read before the destination variable is replaced.
  No new variable is declared by a conversion of a missing name.
- `to` is a contextual statement keyword: existing variables or
  functions named `to` retain their usual syntax.
- For this version, `to` targets a named variable only. To convert the
  result of an expression, use the existing type prefix. It is not a
  new expression operator, register operation, array-element retyping
  operation or bitcast. Use a semicolon before a following statement
  starting with `[` if necessary to separate it from the target name.

The parser lowers the statement to the existing explicit assignment
path in both backends. The internal text-conversion builtin is separate
from the public `encode` function name to avoid shadowing.

Build the updated STL assembly, then run `tests/ToConversionSmoke.ps1`
with its path as `-AssemblyPath` in 64-bit Windows PowerShell 5.1.
