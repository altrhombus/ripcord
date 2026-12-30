#!/usr/bin/env python3
"""Tests for gh.py, runnable anywhere. Each builds a throwaway repository with a synthetic captures folder and
runs the real gh.py in it with --dry-run, so no test reaches GitHub. The denied values are generated here, as in
test_check.py, so this file carries nothing that looks real.

  python3 tools/leak-guard/test_gh.py
"""

import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))

HEX = "".join(f"{i:02x}" for i in range(16)) + "c0ffee"
ADDRESS = "203.0.113.77"
NAME = "canary" + "box"


class GuardedGhTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp()
        subprocess.run(["git", "init", "-q"], cwd=self.root, check=True)
        tools = os.path.join(self.root, "tools", "leak-guard")
        os.makedirs(tools)
        for name in ("check.py", "gh.py"):
            shutil.copy(os.path.join(HERE, name), os.path.join(tools, name))
        self.captures = os.path.join(self.root, "docs", "protocol", "captures")
        os.makedirs(self.captures)
        self.denylist = os.path.join(self.captures, "leak-denylist.tsv")
        with open(self.denylist, "w") as f:
            f.write(f"# synthetic\nipv4\t{ADDRESS}\nhex\t{HEX}\nname\t{NAME}\n")

    def tearDown(self):
        shutil.rmtree(self.root, ignore_errors=True)

    def gh(self, *args, stdin="", dry_run=True, cwd=None):
        run = subprocess.run([sys.executable, os.path.join(self.root, "tools", "leak-guard", "gh.py"),
                              *(["--dry-run"] if dry_run else []), *args],
                             cwd=cwd or self.root, capture_output=True, text=True, input=stdin)
        return run.returncode, run.stdout + run.stderr

    def body(self, text):
        path = os.path.join(self.root, "body.md")
        with open(path, "w") as f:
            f.write(text)
        return path

    # --- what must be refused ---

    def test_a_value_is_refused_wherever_it_sits(self):
        cases = {
            "title": ("issue", "create", "--title", f"{NAME} drops the stream", "--body", "fine"),
            "body": ("issue", "create", "--title", "fine", "--body", f"seen at {ADDRESS}:9295"),
            "body=": ("pr", "comment", "7", f"--body=key {HEX.upper()}"),
            "label": ("issue", "create", "--title", "fine", "--body", "fine", "--label", NAME),
            "close": ("issue", "close", "7", "--comment", f"fixed on {NAME}"),
            "file": ("issue", "create", "--title", "fine", "--body-file", self.body(f"ok\n\n# {NAME}\n")),
            "-F": ("pr", "create", "--title", "fine", "-F", self.body(f"ok\n{HEX}\n")),
            "-Fpath": ("pr", "create", "--title", "fine", "-F" + self.body(f"{ADDRESS}\n")),
        }
        for label, args in cases.items():
            with self.subTest(case=label):
                code, out = self.gh(*args)
                self.assertEqual(code, 1, out)
                self.assertIn("nothing was posted", out)

    def test_a_body_on_standard_input_is_checked(self):
        code, out = self.gh("issue", "comment", "7", "--body-file", "-", stdin=f"first\nthen {NAME}\n")
        self.assertEqual(code, 1, out)
        self.assertIn("body line 2", out)

    def test_a_markdown_heading_is_text_and_not_a_comment(self):
        code, out = self.gh("issue", "create", "--title", "fine", "--body", f"# About {NAME}")
        self.assertEqual(code, 1, out)

    def test_a_refusal_never_prints_the_value(self):
        code, out = self.gh("issue", "create", "--title", "fine", "--body", f"key {HEX}")
        self.assertEqual(code, 1)
        self.assertNotIn(HEX, out.lower())

    def test_text_written_elsewhere_is_refused(self):
        for flag in ("--web", "--editor", "-e", "--recover", "--template"):
            with self.subTest(flag=flag):
                code, out = self.gh("issue", "create", "--title", "fine", flag)
                self.assertEqual(code, 1, out)
                self.assertIn("never sees", out)

    def test_it_fails_closed_without_a_denylist(self):
        os.remove(self.denylist)
        code, out = self.gh("issue", "create", "--title", "fine", "--body", "fine")
        self.assertEqual(code, 1, out)
        self.assertIn("no denylist", out)
        with open(self.denylist, "w") as f:
            f.write("# nothing\n")
        code, out = self.gh("issue", "create", "--title", "fine", "--body", "fine")
        self.assertEqual(code, 1, out)

    def test_it_fails_closed_without_a_captures_folder(self):
        shutil.rmtree(self.captures)
        code, out = self.gh("pr", "comment", "7", "--body", "fine")
        self.assertEqual(code, 1, out)
        self.assertIn("no captures folder", out)

    def test_anything_but_issue_and_pr_is_not_run(self):
        code, _ = self.gh("api", "repos/x/y/issues", "-f", "title=fine")
        self.assertEqual(code, 2)

    # --- what must pass ---

    def test_clean_text_passes(self):
        code, out = self.gh("issue", "create", "--title", "The stream stalls on <hostname>",
                            "--body-file", self.body("# Steps\n\nConnect to 192.0.2.1 and wait.\n"))
        self.assertEqual(code, 0, out)
        self.assertIn("clean", out)

    def test_it_finds_the_denylist_from_a_subfolder(self):
        code, out = self.gh("pr", "comment", "7", "--body", f"{NAME}", cwd=os.path.join(self.root, "tools"))
        self.assertEqual(code, 1, out)
        self.assertIn("nothing was posted", out)

    def test_a_linked_worktree_uses_the_main_checkouts_denylist(self):
        git = ["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "core.hooksPath=/dev/null"]
        subprocess.run([*git, "commit", "-q", "--allow-empty", "-m", "base"], cwd=self.root, check=True)
        tree = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, tree, True)
        wt = os.path.join(tree, "wt")
        subprocess.run([*git, "worktree", "add", "-q", wt], cwd=self.root, check=True)
        code, out = self.gh("pr", "comment", "7", "--body", NAME, cwd=wt)
        self.assertEqual(code, 1, out)
        self.assertIn("nothing was posted", out)
        code, out = self.gh("pr", "comment", "7", "--body", "fine", cwd=wt)
        self.assertEqual(code, 0, out)

    def test_reading_needs_no_denylist(self):
        shutil.rmtree(self.captures)
        code, out = self.gh("issue", "list")
        self.assertEqual(code, 0, out)


if __name__ == "__main__":
    unittest.main()
