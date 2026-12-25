#!/usr/bin/env python3
"""Adapt the original empty-typed-arrays patch to locally modified Parser.cs.
Run from the STL repository root with the original patch beside this script.
Only creates the repaired patch after git apply --check succeeds.
"""
import difflib
import hashlib
from pathlib import Path
import re
import subprocess
import sys
import tempfile

ORIGINAL = "stl_empty_typed_arrays.patch"
OUTPUT = "stl_empty_typed_arrays_fixed.patch"
TARGET = "STL/Parser/Parser.cs"
SHA256 = "bcaff47d84e39c83c548e7245ba1ef3aa0e232936e23f4063f4f8593b5c1ba0d"


def git(*args):
    return subprocess.run(["git", *args], capture_output=True, text=True,
                          encoding="utf-8", errors="replace")


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def repair(source, section):
    block = "\n".join(line[1:] for line in section.splitlines()
                      if line.startswith("+") and not line.startswith("+++")) + "\n"
    require("LiteralElementType = type," in block and "LiteralRank = 1" in block,
            "Unexpected parser patch.")
    if block in source:
        return source

    # Locate the numeric-prefix branch of Unary independently of its comments
    # or surrounding comptime/text-prefix branches.
    method = re.search(r"(?m)^([ \t]*)private\s+Expression\s+Unary\(\s*\)", source)
    require(method is not None, "Unary() changed; send STL/Parser/Parser.cs.")
    rest = source[method.end():]
    next_method = re.search(r"(?m)^" + re.escape(method.group(1)) +
                            r"(?:private|public|internal|protected)\s+", rest)
    unary = rest[:next_method.start()] if next_method else rest
    type_branch = re.search(r"SizedTypes\.IsTypeName\s*\(", unary)
    require(type_branch is not None, "Numeric prefix changed; send STL/Parser/Parser.cs.")
    tail = unary[type_branch.end():]
    matches = list(re.finditer(
        r"(?m)^([ \t]*)(?:string|var)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*"
        r"Consume\(\s*TokenType\.Word\s*\)\.GetText\(\s*\)\s*;[ \t]*\n",
        tail))
    require(len(matches) == 1, "Cannot identify the numeric type declaration; send STL/Parser/Parser.cs.")
    anchor = matches[0]
    # Avoid installing a second empty-array branch over a previous implementation.
    if "TokenType.LBracket" in tail:
        require("LiteralRank = 1" in tail and "LiteralElementType" in tail and
                "A numeric type followed by empty brackets" in tail,
                "A different bracket implementation already exists; send STL/Parser/Parser.cs.")
        return source
    indentation, type_variable = anchor.group(1), anchor.group(2)
    # Preserve the local indent and local type variable name.
    insertion = "\n".join(indentation + line[16:] for line in block.splitlines()) + "\n"
    insertion = insertion.replace("LiteralElementType = type,", "LiteralElementType = " + type_variable + ",")
    pos = method.end() + type_branch.end() + anchor.end()
    return source[:pos] + insertion + source[pos:]


def diff(path, before, after):
    if before == after:
        return ""
    lines = difflib.unified_diff(before.splitlines(keepends=True),
                                after.splitlines(keepends=True),
                                "a/" + path, "b/" + path, n=3)
    return "diff --git a/" + path + " b/" + path + "\n" + "".join(
        line if line.endswith("\n") else line + "\n\\ No newline at end of file\n"
        for line in lines)


def main():
    root = git("rev-parse", "--show-toplevel")
    require(root.returncode == 0 and Path(root.stdout.strip()).resolve() == Path.cwd().resolve(),
            "Run this script from the STL repository root.")
    original = Path(ORIGINAL)
    require(original.is_file(), f"Place {ORIGINAL} in the repository root.")
    raw = original.read_bytes().replace(b"\r\n", b"\n")
    require(hashlib.sha256(raw).hexdigest() == SHA256, "Unexpected original patch version.")
    sections = re.split(r"(?m)(?=^diff --git )", raw.decode("utf-8"))
    parser_sections = [s for s in sections if s.startswith("diff --git a/" + TARGET + " b/" + TARGET + "\n")]
    require(len(parser_sections) == 1, "Parser hunk missing or repeated.")
    parser = parser_sections[0]
    path = Path(TARGET)
    before_raw = path.read_bytes().decode("utf-8")
    before = before_raw.replace("\r\n", "\n")
    require("\r" not in before, "Unsupported parser line endings.")
    after = repair(before, parser)

    output = Path(OUTPUT)
    require(not output.exists(), f"{OUTPUT} already exists; move it aside first.")
    error = ""
    with tempfile.TemporaryDirectory(prefix="stl-empty-arrays-") as td:
        trial = Path(td) / OUTPUT
        for preserve_crlf in (False, True):
            a, b = before, after
            if preserve_crlf and "\r\n" in before_raw:
                require(before_raw == before.replace("\n", "\r\n"), "Mixed parser line endings.")
                a, b = before_raw, after.replace("\n", "\r\n")
            repaired = diff(TARGET, a, b)
            candidate = "".join(repaired if s == parser else s for s in sections).encode("utf-8")
            trial.write_bytes(candidate)
            check = git("apply", "--check", str(trial))
            if check.returncode == 0:
                with output.open("xb") as file:
                    file.write(candidate)
                print(f"OK: {OUTPUT}")
                print("Verified with git apply --check; no source files modified.")
                print(f"Next: git apply {OUTPUT}")
                return
            error = check.stderr or check.stdout
    raise RuntimeError("Repaired patch cannot be applied:\n" + error +
                       "\nNo source files modified. Send conflicting files.")


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, UnicodeError) as error:
        print("ERROR:", error, file=sys.stderr)
        sys.exit(1)
