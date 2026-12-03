import importlib.util
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).parents[2]
spec = importlib.util.spec_from_file_location('shell_pairs', ROOT / 'scripts/check_markdown_shell_pairs.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class MarkdownShellPairTests(unittest.TestCase):
    def check(self, text):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'guide.md'
            path.write_text(text)
            return module.check_markdown(path)

    def test_plain_label_with_indented_fences(self):
        failures, count = self.check('  ```sh\n  echo ok\n  ```\n\n  Fish:\n\n  ```fish\n  echo ok\n  ```\n')
        self.assertEqual([], failures)
        self.assertEqual(1, count)

    def test_bold_label_is_supported(self):
        failures, count = self.check('```bash\necho ok\n```\n\n**Fish:**\n\n```fish\necho ok\n```\n')
        self.assertEqual([], failures)
        self.assertEqual(1, count)

    def test_missing_counterpart_remains_failure(self):
        failures, _ = self.check('```bash\necho ok\n```\n')
        self.assertEqual(1, len(failures))

    def test_wrong_language_remains_failure(self):
        failures, _ = self.check('```bash\necho ok\n```\nFish:\n```sh\necho ok\n```\n')
        self.assertTrue(any("must be followed by a fish fence" in failure for failure in failures))
