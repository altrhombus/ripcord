#!/usr/bin/env python3
"""Check that the protocol specs point at the evidence behind their markers.

A spec section whose text carries a `[C]`, `[V]` or `[W]` marker ends with one line naming its evidence:

    *Evidence:* `cap96`, `cap97`, `field_iv_reimpl`.

The line may sit on the section itself or on an enclosing section below the document title. Every name in it must
have a row in docs/protocol-research-log.md, the index that says what each capture, analysis or binary is; a
row that reads "not described" does not count. Code cites the spec section, never a capture.

Two checks run everywhere:
  - a marked section with no Evidence line on it or an enclosing section;
  - an Evidence name with no row in the research log.
A third runs only where the private captures folder exists (never in CI):
  - an Evidence name from the log's captures table that matches no file or folder under
    docs/protocol/captures/ (or $RIPCORD_CAPTURES).

Known gaps live in tools/evidence-lint/baseline.txt, one per line, so CI fails only on new ones. Fix a gap and
delete its line; --write-baseline rewrites the file from the current state.

    python3 tools/evidence-lint/check.py
    python3 tools/evidence-lint/check.py --write-baseline
"""
from __future__ import annotations

import argparse
import os
import re
import sys

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SPECS = os.path.join(REPO, "docs", "protocol")
LOG = os.path.join(REPO, "docs", "protocol-research-log.md")
CAPTURES = os.environ.get("RIPCORD_CAPTURES") or os.path.join(SPECS, "captures")
BASELINE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "baseline.txt")

EVIDENCE_PREFIX = "*Evidence:*"
MARKER = re.compile(r"\[(?:C|V|W)\]")
HEADING = re.compile(r"^(#{1,6})\s+(.*\S)\s*$")
FENCE = re.compile(r"^\s*(```|~~~)")
NAME = re.compile(r"`([^`]+)`")
# The research log is an index: one table row per name, the name backticked in the first cell.
INDEX_ROW = re.compile(r"^\|([^|]*)\|")
# Names under this heading are files in the captures folder; names under any other are labels.
FILES_HEADING = "Captures and analyses"


def sections(text: str) -> list[dict]:
    lines = text.split("\n")
    heads, fence = [], None
    for n, line in enumerate(lines):
        m = FENCE.match(line)
        if m:
            fence = None if fence == m.group(1) else (fence or m.group(1))
            continue
        h = None if fence else HEADING.match(line)
        if h:
            heads.append((n, len(h.group(1)), h.group(2)))
    out = []
    for k, (n, level, title) in enumerate(heads):
        end = heads[k + 1][0] if k + 1 < len(heads) else len(lines)
        body = lines[n:end]
        parent = next((j for j in range(k - 1, -1, -1) if heads[j][1] < level), None)
        evidence = [l for l in body if l.startswith(EVIDENCE_PREFIX)]
        out.append(dict(level=level, title=title, parent=parent,
                        marked=bool(MARKER.search("\n".join(l for l in body if not l.startswith(EVIDENCE_PREFIX)))),
                        names=[x for l in evidence for x in NAME.findall(l)], has_evidence=bool(evidence)))
    return out


def logged_names() -> tuple[set[str], set[str]]:
    """The names the index holds, and the subset that are labels with no file behind them."""
    with open(LOG, encoding="utf-8") as f:
        lines = f.read().split("\n")
    names, labels, heading = set(), set(), ""
    for line in lines:
        h = HEADING.match(line)
        if h:
            heading = h.group(2)
            continue
        row = INDEX_ROW.match(line)
        if row and "| not described |" not in line:
            found = set(NAME.findall(row.group(1)))
            names |= found
            if heading != FILES_HEADING:
                labels |= found
    return names, labels


def capture_names() -> set[str] | None:
    if not os.path.isdir(CAPTURES):
        return None
    names = set()
    for root, dirs, files in os.walk(CAPTURES):
        for entry in dirs + files:
            stem = entry
            for ext in (".gz", ".pcapng", ".pcap", ".saz", ".py", ".js", ".json", ".log", ".bin"):
                if stem.endswith(ext):
                    stem = stem[: -len(ext)]
            names.add(stem)
            rel = os.path.relpath(os.path.join(root, entry), CAPTURES).replace(os.sep, "/")
            names.update({rel, rel + "/", os.path.dirname(rel) + "/" + stem if os.path.dirname(rel) else stem})
    return names


def findings() -> list[str]:
    logged, labels = logged_names()
    on_disk = capture_names()
    out = []
    for doc in sorted(os.listdir(SPECS)):
        if not doc.endswith(".md") or doc == "README.md":
            continue
        with open(os.path.join(SPECS, doc), encoding="utf-8") as f:
            secs = sections(f.read())
        for s in secs:
            where = f"{doc} # {s['title']}"
            if s["marked"]:
                covered, p = s["has_evidence"], s["parent"]
                while not covered and p is not None and secs[p]["level"] > 1:
                    covered, p = secs[p]["has_evidence"], secs[p]["parent"]
                if not covered:
                    out.append(f"uncited: {where}")
            for name in s["names"]:
                if name not in logged:
                    out.append(f"not in research log: {name} ({where})")
                if on_disk is not None and name not in labels and name not in on_disk:
                    out.append(f"not in captures folder: {name} ({where})")
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--write-baseline", action="store_true", help="record every current gap as known")
    args = ap.parse_args()

    found = findings()
    # The captures-folder check is local-only, so its findings never go into the shared baseline.
    shareable = [f for f in found if not f.startswith("not in captures folder:")]
    if args.write_baseline:
        with open(BASELINE, "w", encoding="utf-8", newline="\n") as f:
            f.write("# Known gaps for tools/evidence-lint/check.py. Fix one, delete its line.\n")
            f.writelines(line + "\n" for line in shareable)
        print(f"wrote {len(shareable)} known gap(s) to {os.path.relpath(BASELINE, REPO)}")
        return 0

    known = set()
    if os.path.exists(BASELINE):
        with open(BASELINE, encoding="utf-8") as f:
            known = {l.rstrip("\n") for l in f if l.strip() and not l.startswith("#")}
    new = [f for f in found if f not in known]
    fixed = sorted(known - set(shareable))
    for line in new:
        print(line)
    for line in fixed:
        print(f"fixed, delete from the baseline: {line}")
    print(f"{len(new)} new gap(s), {len(fixed)} baseline line(s) to delete, {len(known)} known")
    return 1 if new or fixed else 0


if __name__ == "__main__":
    sys.exit(main())
