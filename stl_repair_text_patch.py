#!/usr/bin/env python3
"""Rebuild the three conflicting hunks of stl_text_arrays.patch.

Run from the STL repository root:
    py -3 stl_repair_text_patch.py
The script reads the working tree and checks the regenerated patch.
It never modifies source files, the index, or commits.
"""
import collections
import difflib
import hashlib
from pathlib import Path
import re
import subprocess
import sys
import tempfile

ORIGINAL = "stl_text_arrays.patch"
OUTPUT = "stl_text_arrays_fixed.patch"
EXPECTED_SHA256 = "403cf74d73b9a634793c702a74d11a23d25cf11016e9c1596d947ea12d3e8358"
PARSER = "STL/Parser/Parser.cs"
LIBRARIES = ("stdlib/stlencoding.stl", "stdlib/stlstring.stl")
TARGETS = (PARSER, *LIBRARIES)


def fail(message):
    raise RuntimeError(message)


def git(*args):
    return subprocess.run(["git", *args], capture_output=True, text=True,
                          encoding="utf-8", errors="replace")


def regenerate_parser(source, section):
    # Extract only added lines, not the surrounding (possibly changed) context.
    block = "\n".join(line[1:] for line in section.splitlines()
                      if line.startswith("+") and not line.startswith("+++")) + "\n"
    if not block or 'TextEncoding.Id' not in block or '$textView' not in block:
        fail("Unexpected parser hunk in the original patch.")
    if block in source:
        return source
    if "TextEncoding.Id(" in source or '"$textView"' in source:
        fail(f"{PARSER}: encoding prefix appears partially installed; send the current file.")
    anchor = "            if (LookMatch(0, TokenType.Word) && SizedTypes.IsTypeName(Get(0).GetText()))"
    if source.count(anchor) != 1:
        fail(f"{PARSER}: numeric prefix anchor changed; send the current file.")
    position = source.index(anchor)
    unary = source.rfind("private Expression Unary()", 0, position)
    if unary < 0 or re.search(r"(?m)^        (?:private|public|internal|protected) ", source[unary + len("private Expression Unary()"):position]):
        fail(f"{PARSER}: numerical prefix is no longer in Unary(); send the current file.")
    return source[:position] + block + source[position:]


def library_pairs(section, filename):
    pairs = []
    hunks = re.split(r"(?m)^@@[^\n]*\n", section)[1:]
    for hunk in hunks:
        groups = re.findall(r"(?m)((?:^-[^\n]*\n)+)((?:^\+[^\n]*\n)+)", hunk)
        for old_group, new_group in groups:
            olds = [line[1:].strip() for line in old_group.splitlines()]
            news = [line[1:].strip() for line in new_group.splitlines()]
            if len(olds) != len(news):
                fail(f"{filename}: unexpected non-paired original hunk.")
            pairs.extend(zip(olds, news))
    expected = 12 if filename.endswith("stlencoding.stl") else 34
    if len(pairs) != expected:
        fail(f"{filename}: unexpected number of original replacements ({len(pairs)}).")
    return pairs


def regenerate_library(source, section, filename):
    # Change only lines that were actually modified by the original patch,
    # ignoring surrounding lines altered by the array-literal/comptime patches.
    pairs = library_pairs(section, filename)
    counts = collections.Counter(pairs)
    lines = source.splitlines(keepends=True)
    substitutions = {}
    for (old, new), occurrences in counts.items():
        # The prefix parser can interpret a bare word immediately followed by
        # '(' as a function call. Make the two Base64 indexes explicit numeric
        # expressions without introducing comma-separated STL arguments.
        revised = new
        if filename.endswith("stlencoding.stl") and "textChar(stlEncAlphabet ((" in new:
            revised = re.sub(r"textChar\(stlEncAlphabet (.*)\)$",
                             r"textChar(stlEncAlphabet uint8 (\1))", new)
        old_n = sum(line.strip() == old for line in lines)
        new_n = sum(line.strip() == new for line in lines)
        revised_n = sum(line.strip() == revised for line in lines) if revised != new else 0
        if old_n + new_n + revised_n != occurrences:
            fail(f"{filename}: edited or missing target line:\n    {old}\n"
                 "No project files were modified. Send the current file.")
        if old_n:
            substitutions[old] = revised
        if revised != new and new_n:
            substitutions[new] = revised
    result = []
    for line in lines:
        text = line.strip()
        if text in substitutions:
            leading = line[:len(line) - len(line.lstrip())]
            trailing = line[len(line.rstrip()):]
            result.append(leading + substitutions[text] + trailing)
        else:
            result.append(line)
    return "".join(result)


def make_diff(path, before, after):
    if before == after:
        return ""
    records = difflib.unified_diff(before.splitlines(keepends=True),
                                   after.splitlines(keepends=True),
                                   "a/" + path, "b/" + path, n=3)
    body = "".join(line if line.endswith("\n") else line + "\n\\ No newline at end of file\n"
                   for line in records)
    return f"diff --git a/{path} b/{path}\n" + body


def main():
    root = git("rev-parse", "--show-toplevel")
    if root.returncode or Path(root.stdout.strip()).resolve() != Path.cwd().resolve():
        fail("Run this script from the STL repository root.")
    patch = Path(ORIGINAL)
    if not patch.is_file():
        fail(f"Place {ORIGINAL} next to this script in the repository root.")
    original = patch.read_bytes().replace(b"\r\n", b"\n")
    if hashlib.sha256(original).hexdigest() != EXPECTED_SHA256:
        fail("Unexpected original patch version; use the original stl_text_arrays.patch.")
    sections = re.split(r"(?m)(?=^diff --git )", original.decode("utf-8"))
    prepared = {}
    seen = set()
    for section in sections:
        if not section:
            continue
        header = re.match(r"diff --git a/(\S+) b/(\S+)\n", section)
        if not header:
            fail("Unexpected diff header.")
        path = header.group(1)
        if path not in TARGETS:
            continue
        if path in seen or header.group(2) != path:
            fail(f"Unexpected repeated or renamed target: {path}")
        seen.add(path)
        data = Path(path).read_bytes()
        source = data.decode("utf-8")
        normalized = source.replace("\r\n", "\n")
        if "\r" in normalized:
            fail(f"{path}: unsupported line endings.")
        updated = (regenerate_parser(normalized, section) if path == PARSER
                   else regenerate_library(normalized, section, path))
        prepared[path] = (source, normalized, updated)
    if seen != set(TARGETS):
        fail("Original patch is missing one of the three expected conflict files.")

    def assemble(preserve_crlf):
        result = []
        for section in sections:
            if not section:
                continue
            path = re.match(r"diff --git a/(\S+) b/(\S+)\n", section).group(1)
            if path not in prepared:
                result.append(section)
                continue
            raw, before, after = prepared[path]
            if preserve_crlf and "\r\n" in raw:
                if raw != before.replace("\n", "\r\n"):
                    fail(f"{path}: mixed line endings; send the current file.")
                before, after = raw, after.replace("\n", "\r\n")
            result.append(make_diff(path, before, after))
        return "".join(result).encode("utf-8")

    output = Path(OUTPUT)
    if output.exists():
        fail(f"{OUTPUT} already exists; move it aside first.")
    last_error = ""
    with tempfile.TemporaryDirectory(prefix="stl-text-repair-") as tmp:
        trial = Path(tmp) / OUTPUT
        # Git usually normalizes CRLF to LF. Try the exact original local
        # line endings as well if necessary; do not ignore arbitrary context.
        for preserve_crlf in (False, True):
            candidate = assemble(preserve_crlf)
            trial.write_bytes(candidate)
            check = git("apply", "--check", str(trial))
            if check.returncode == 0:
                # Exclusive creation: do not overwrite an existing patch.
                with output.open("xb") as handle:
                    handle.write(candidate)
                print(f"OK: {OUTPUT}")
                print(f"Verified with git apply --check; no source files modified.")
                print(f"Next: git apply {OUTPUT}")
                return
            last_error = check.stderr or check.stdout
    fail("The repaired patch still does not match your working tree:\n" +
         last_error + "\nNo source files were modified. Send the conflicting files or git diff.")


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, UnicodeError) as exc:
        print("ERROR:", exc, file=sys.stderr)
        sys.exit(1)
