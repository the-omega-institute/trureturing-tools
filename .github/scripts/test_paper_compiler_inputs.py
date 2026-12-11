"""Exercise the stable paper reader with mocked Git and Lean command boundaries."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools/scripts/worktree"))
import lean_module_cache as cache


class PaperCompilerInputs(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name)
        self.revision = "a" * 40
        self.environment = ["leanprover/lean4:v4.35.0", [self.revision + "/linux-arm64"], ""]
        self.headers = {"D5/A.lean": ["D5.Shared"], "Reg/B.lean": ["D5.Shared"],
                        "D5/Shared.lean": ["Mathlib"], "D5/Native.lean": ["Inspector.Plugin"],
                        "D5/Consumer.lean": ["D5.Native"], "D5/Other.lean": ["Std"]}
        for source in self.headers:
            path = self.root / source
            path.parent.mkdir(exist_ok=True)
            path.write_text("-- " + source)
        (self.root / "lean-toolchain").write_text(self.environment[0])
        (self.root / "lakefile.toml").write_text('name = "trureturing"\n')
        (self.root / "Reg/lakefile.toml").write_text('name = "reg"\nbuildDir = "../.lake/build/reg"\n')
        (self.root / "lake-manifest.json").write_text(json.dumps(
            {"packages": [{"name": "mathlib", "rev": self.revision}]}))
        self.read = set()

    def command(self, argv, **kwargs):
        self.assertEqual(kwargs["cwd"], self.root)
        self.assertTrue(kwargs["check"])
        self.assertEqual(kwargs["stdout"], subprocess.PIPE)
        if argv[0] == "git":
            self.assertEqual(argv[1:], ["ls-files", "-z", "--cached", "--others", "--exclude-standard",
                                        "--", "D5", "Reg", "src", "Trureturing.lean"])
            result = ("\0".join(self.headers) + "\0").encode()
        else:
            self.assertEqual(argv, ["lean", "--deps-json", "--stdin"])
            paths = kwargs["input"].splitlines()
            self.read.update(paths)
            result = json.dumps({"imports": [{"errors": [], "result": {"imports": [
                {"module": name} for name in self.headers[path]]}} for path in paths]})
        return subprocess.CompletedProcess(argv, 0, stdout=result)

    def lookup(self, *roots, environment=None):
        with patch("subprocess.run", side_effect=self.command), patch.dict("os.environ", {}, clear=True):
            return cache.paper_compiler_inputs(self.root, roots, environment or self.environment)

    def test_multiple_roots_share_transitive_keys_and_exclude_native_branch(self):
        roots = ("D5.A", "Reg.B", "D5.Consumer")
        keys = self.lookup(*roots)
        self.assertEqual(set(keys), {"D5.A", "Reg.B", "D5.Shared"})
        self.assertEqual(keys["Reg.B"]["deps"], ["D5.Shared"])
        self.assertEqual(keys["D5.A"]["deps"], ["D5.Shared"])
        self.assertNotIn("D5/Other.lean", self.read)
        (self.root / "D5/Shared.lean").write_text("-- changed")
        updated = self.lookup(*roots)
        for name, row in keys.items():
            self.assertNotEqual(updated[name]["key"], row["key"])

    def test_mismatched_locks_skip_header_reads(self):
        for environment in (["other", *self.environment[1:]],
                            [self.environment[0], ["b"*40 + "/linux-arm64"], ""]):
            with self.subTest(environment=environment):
                self.assertEqual(self.lookup("D5.A", environment=environment), {})
        self.assertFalse(self.read)


if __name__ == "__main__":
    unittest.main()
