#!/usr/bin/env python3
"""gh, with the leak guard on what it posts: an issue, a pull request, or a comment on either.

    python3 tools/leak-guard/gh.py issue create --title "..." --body-file notes.md
    python3 tools/leak-guard/gh.py pr comment 12 --body "..."
    python3 tools/leak-guard/gh.py --dry-run issue create --title "..." --body "..."

It takes `gh issue ...` and `gh pr ...` exactly as gh does, checks every argument and the body against the
captures folder's denylist as check.py does a commit message, and runs gh only when nothing matches. Text on a
tracker is public the moment it is posted and cannot be rewritten the way an unpushed commit can, so:

  - It fails closed. With no captures folder or no denylist it refuses, where the hooks do nothing: a machine
    without the list cannot vouch for the text. A linked worktree uses the main checkout's, as the hooks do.
  - gh never gets to ask. Its standard input is not a terminal, so text comes from the arguments, a file or
    this script's own standard input (`--body-file -`), all of which were checked. `--web`, `--editor`,
    `--recover` and `--template` are refused, because what they post is written or read elsewhere.

Subcommands that only read (list, view, status, checks, diff) go straight to gh. Nothing makes anyone use this
script: the web form and a bare `gh` post unchecked.
"""

import os
import shutil
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check  # noqa: E402
from check import Denylist, read_allowed, shown, warn_if_stale  # noqa: E402

READ_ONLY = {"list", "view", "status", "checks", "diff"}
UNCHECKABLE = {"--web", "-w", "--editor", "-e", "--recover", "--template", "-T"}
BODY_FILE = ("--body-file", "-F")


def body_file(args):
    """The path given to --body-file or -F, in any of gh's spellings, or None."""
    for i, arg in enumerate(args):
        if arg in BODY_FILE:
            return args[i + 1] if i + 1 < len(args) else None
        if arg.startswith("--body-file="):
            return arg.split("=", 1)[1]
        if arg.startswith("-F") and len(arg) > 2:
            return arg[2:].lstrip("=")
    return None


def load_denylist():
    """The denylist, or None after saying why there is none to check against."""
    captures = check.find_captures()
    if not os.path.isdir(captures):
        print("leak-guard: refused. This checkout has no captures folder, so there is no denylist to check the "
              "text against; post from a machine that has one", file=sys.stderr)
        return None
    if not os.path.exists(check.DENYLIST):
        print("leak-guard: refused. The captures folder has no denylist; run tools/leak-guard/build-denylist.py",
              file=sys.stderr)
        return None
    deny = Denylist(check.DENYLIST, read_allowed())
    if not (deny.ipv4 or deny.numbers or deny.words or deny.hex):
        print("leak-guard: refused. The denylist holds no values; run tools/leak-guard/build-denylist.py",
              file=sys.stderr)
        return None
    warn_if_stale(captures)
    return deny


def scan(deny, text, label):
    problems = []
    for number, line in enumerate(text.split("\n"), 1):
        for category, value in sorted(deny.scan(line)):
            problems.append(f"{label} line {number}: a {category} value from the captures folder{shown(value)}")
    return problems


def main():
    args = sys.argv[1:]
    dry_run = bool(args) and args[0] == "--dry-run"
    if dry_run:
        args = args[1:]
    if len(args) < 2 or args[0] not in ("issue", "pr"):
        print(__doc__, file=sys.stderr)
        return 2
    gh = shutil.which("gh")
    if gh is None and not dry_run:
        print("leak-guard: gh is not on the PATH", file=sys.stderr)
        return 1
    if args[1] in READ_ONLY:
        return 0 if dry_run else subprocess.run([gh, *args]).returncode

    refused = sorted(UNCHECKABLE.intersection(args))
    if refused:
        print(f"leak-guard: refused. {', '.join(refused)} posts text this script never sees; give the text with "
              "--title and --body or --body-file", file=sys.stderr)
        return 1

    deny = load_denylist()
    if deny is None:
        return 1

    problems, piped = [], None
    for position, arg in enumerate(args, 1):
        problems += scan(deny, arg, f"argument {position},")
    path = body_file(args)
    if path == "-":
        piped = sys.stdin.buffer.read()
        problems += scan(deny, piped.decode("utf-8", "replace"), "body")
    elif path is not None:
        with open(path, encoding="utf-8", errors="replace") as f:
            problems += scan(deny, f.read(), "body")

    if problems:
        print("leak-guard: refused, and nothing was posted. These carry values recorded in the captures folder; "
              "replace each with a placeholder (docs/README.md, \"Redaction placeholders\"):", file=sys.stderr)
        for p in problems[:50]:
            print("  " + p, file=sys.stderr)
        if len(problems) > 50:
            print(f"  ... and {len(problems) - 50} more", file=sys.stderr)
        return 1
    if dry_run:
        print(f"leak-guard: clean; would run gh {args[0]} {args[1]}")
        return 0
    if piped is not None:
        return subprocess.run([gh, *args], input=piped).returncode
    return subprocess.run([gh, *args], stdin=subprocess.DEVNULL).returncode


if __name__ == "__main__":
    sys.exit(main())
