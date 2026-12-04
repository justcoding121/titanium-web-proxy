#!/usr/bin/env python3
"""Repair a coverage XML that dotnet-coverage merge left truncated.

The merge tool aborts mid-write on some inputs and still exits 0. It stops part-way
through one element, so the file ends inside an attribute with no closing tag, and
every consumer then reports a parse error thousands of lines in:

    Error during reading report 'coverage.xml': There is an unclosed literal string.

Reproduced on linux-x64 with dotnet-coverage 18.12.0: merging a PR's artifacts
produced 7-40 MB of XML, always ending mid-element, while the same inputs merged to
the binary --output-format coverage fine. The loss is confined to the last element,
so everything before it is complete and usable.

This drops the incomplete trailing element and closes whatever the document still has
open, so the report covers every fully written function instead of failing the job.

Usage: repair-coverage-xml.py coverage.xml [--check]
Exit 0 when the file is (or was made) well formed, 1 when it cannot be repaired.
With --check nothing is written; the exit code only reports whether it is valid.
"""

from __future__ import annotations

import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

# Any tag, paired or self-closing, so the stack reflects the real document.
TAG = re.compile(rb"<(/?)([A-Za-z_][\w.:-]*)([^>]*?)(/?)>", re.DOTALL)


def is_well_formed(path: Path) -> bool:
    try:
        ET.parse(path)
        return True
    except ET.ParseError:
        return False


def open_tags(body: bytes) -> list[str]:
    """Element names still open at the end of ``body``, outermost first."""
    stack: list[str] = []
    for match in TAG.finditer(body):
        closing, name, _attrs, self_closing = match.group(1), match.group(2), match.group(3), match.group(4)
        if closing:
            if stack and stack[-1] == name:
                stack.pop()
            continue
        if not self_closing:
            stack.append(name)
    return [n.decode("utf-8", "replace") for n in stack]


def repair(path: Path) -> bool:
    data = path.read_bytes()
    if data.rstrip().endswith(b"</coverage>"):
        return True

    # The document is only trustworthy up to the end of the last fully closed element.
    # Prefer the deepest structural tag; <line/> and <range/> are self-closing, so those
    # never appear here.
    cut = -1
    for tag in (b"</function>", b"</class>", b"</method>", b"</package>", b"</module>"):
        cut = max(cut, data.rfind(tag))
    if cut == -1:
        return False

    end = data.find(b">", cut) + 1
    body = data[:end]
    stack = open_tags(body)
    if not stack:
        return False

    candidate = body + b"".join(b"</" + name.encode() + b">" for name in reversed(stack))

    tmp = path.with_suffix(path.suffix + ".repaired")
    tmp.write_bytes(candidate)
    if not is_well_formed(tmp):
        tmp.unlink(missing_ok=True)
        return False

    tmp.replace(path)
    print(
        f"coverage xml repaired: dropped {len(data) - len(body)} trailing byte(s), "
        f"closed {'/'.join(stack)}"
    )
    return True


def main(argv: list[str]) -> int:
    if len(argv) < 2:
        print("usage: repair-coverage-xml.py <coverage.xml> [--check]", file=sys.stderr)
        return 2

    path = Path(argv[1])
    check_only = "--check" in argv[2:]
    if not path.exists():
        print(f"::error::coverage xml missing: {path}", file=sys.stderr)
        return 1

    if is_well_formed(path):
        print("coverage xml is well formed")
        return 0

    if check_only:
        print(f"::error::coverage xml is not well formed: {path}", file=sys.stderr)
        return 1

    if repair(path):
        return 0

    print(
        "::error::coverage xml is truncated and could not be repaired; "
        "the merge produced no complete element",
        file=sys.stderr,
    )
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
