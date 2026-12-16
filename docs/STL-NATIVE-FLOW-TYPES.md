# Native flow-sensitive type changes

Apply after `stl_typed_ffi.patch`. This is a compiler-only change; the interpreter already evaluates assignments on the executed path. No syntax changes.

* An explicit numeric prefix or quoted literal may change a variable/field type in an if/else branch. Ordinary assignment still preserves a protected type. Branches start with independent copies of the entry facts.
* At a join, a name is readable only if all continuing paths have assigned it with the same type. Each encoding has a canonical persistent stack location, so equal kinds never depend on which branch was emitted first. A name whose protected kind may differ must be reset with an explicit assignment independent of the ambiguous old value. Reading an ambiguous value, including `int64 a` when `a` is ambiguous, is not implemented.
* A path ending in return, break or continue does not participate in a following if/else join. Function specializations still have a single return kind. Local changes on returning paths need not be restored.
* A loop may temporarily retype existing names. All paths reaching the increment/test/back edge (including continue) must restore the loop-entry kinds. Break paths are merged separately with normal loop exit. A name with different protected kinds on these exits needs an independent explicit reset before use. The analysis conservatively allows zero iterations even for do-while; names newly introduced inside a loop are not definitely assigned after it. New names must not have an implicit first assignment that could silently discard a protected type left by a previous iteration.
* Packed numeric slots are allocated once per name and encoding in each frame. The ordinary root slot is cleared when moving to a packed slot if it has already been allocated; in a loop a root allocated later in emission may conservatively retain an old reference until the next overwrite or return. Packed bytes are not traced by GC. This patch does not introduce runtime tags, heterogeneous function returns or a dynamic call ABI. The 4088-byte native frame limit is unchanged.

## Regression cases

Build STL in Visual Studio, then compile and run `NativeFlowRetype.stl` and `NativeFlowLoopRetype.stl` in native mode; compare with their `.expected.txt` files. `NativeFlowAmbiguousRead`, `NativeFlowAmbiguousAssign`, `NativeFlowContinueMismatch`, `NativeFlowBackEdgeMismatch`, `NativeFlowImplicitLoopRetype` and `NativeFlowBreakAmbiguous` must be rejected at compilation. `NativeFlowBranchOverflow.stl` must compile but terminate at runtime with an overflow error. Rerun the existing native smoke, typed scalar/array/FFI, GC and control flow cases. These files are regression inputs, not evidence that the Windows compiler has already passed them.

**Superseded in part by the runtime numeric tag patch:** see `STL-NATIVE-RUNTIME-TYPES.md` for the changed numeric join behavior and updated regression expectations.
