from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

from scripts import source_quality as quality


class SourceQualityTests(unittest.TestCase):
    def test_inclusive_limits_and_test_multiplier(self):
        for test, lines, parameters in ((False, 80, 6), (True, 160, 12)):
            item = dict(symbol="f", file="x.py", line=1, kind="function",
                        test=test, complexity=15, lines=lines, parameters=parameters)
            self.assertEqual([], quality.findings([item]))
            item.update(complexity=16, lines=lines + 1, parameters=parameters + 1)
            self.assertEqual(3, len(quality.findings([item])))

    def test_partial_baseline_growth_and_reduction_are_detected(self):
        original = {"complexity:x.py:f": 20}
        self.assertEqual([], quality.check_allowances({"complexity:x.py:f": 18}, original))
        self.assertTrue(quality.check_allowances({"complexity:x.py:f": 21}, original))
        self.assertTrue(quality.check_allowances({"complexity:x.py:new": 18}, original))

    def test_comments_docstrings_and_nested_functions(self):
        source = ('def outer(a):\n    """Documentation."""\n    # comment\n'
                  '    def inner():\n        if a: pass\n    return inner\n')
        items = quality.measure(source, "app.py")
        self.assertEqual([1, 2], [x["complexity"] for x in items])
        self.assertEqual(4, items[0]["lines"])

    def test_removed_legacy_violation_requires_ratchet(self):
        with TemporaryDirectory() as folder, redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            path = Path(folder) / "app.py"
            options = SimpleNamespace(root=folder, command="create-baseline", base=None, report=None)
            path.write_text("def f(a, b, c, d, e, f, g): pass\n", encoding="utf-8")
            self.assertEqual(0, quality.run(options))
            path.write_text("def f(): pass\n", encoding="utf-8")
            options.command = "check"
            self.assertEqual(1, quality.run(options))
            options.command = "ratchet"
            self.assertEqual(0, quality.run(options))

    def test_nested_git_repositories_are_not_first_party_sources(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "app.py").write_text("def f(): pass\n", encoding="utf-8")
            dependency = root / "lib" / "external"
            dependency.mkdir(parents=True)
            (dependency / ".git").write_text("gitdir: elsewhere", encoding="utf-8")
            (dependency / "external.py").write_text("ignored", encoding="utf-8")
            self.assertEqual([root / "app.py"], list(quality.source_files(root)))


if __name__ == "__main__":
    unittest.main()
