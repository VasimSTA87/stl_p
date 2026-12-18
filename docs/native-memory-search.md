# Native memory search (Windows x64)

- `memCompare(a b count)` returns int64 -1, 0 or 1 (unsigned byte order).
- `memEqual(a b count)` returns uint1 0 or 1.
- `memFind(address byte count)` returns uint64 first matching offset, or 18446744073709551615 if absent.
- Zero count compares equal and finds nothing. Null addresses are rejected even with zero count.
- Maximum count is 64 MiB. These are raw pointer operations: callers must ensure valid allocated ranges and lifetime. No bounds tracking is provided.
- Native only; no new DLL imports.
