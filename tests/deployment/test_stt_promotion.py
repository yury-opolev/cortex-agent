import json
import os
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
NEW_DIGEST = "ghcr.io/yury-opolev/whisper-stt@sha256:" + "a" * 64
IMAGE_ID = "sha256:" + "b" * 64
DOCKER_STUB = (
    "function global:docker { $global:LASTEXITCODE = 0; $line = $args -join ' '; "
    f"if ($line -like 'image inspect*RepoDigests*') {{ '{NEW_DIGEST}' }} "
    f"elseif ($line -like 'image inspect*.Id*') {{ '{IMAGE_ID}' }} "
    "elseif ($line -like 'run *printenv*') { 'ctranslate2' } }; "
)


def _pre_promotion_compose():
    """The repository compose with the Transformers local-build default that promotion flips."""
    text = (ROOT / "docker-compose.yml").read_text(encoding="utf-8")
    return text.replace("WHISPER_STT_BACKEND:-ctranslate2", "WHISPER_STT_BACKEND:-transformers")


class SttPromotionTests(unittest.TestCase):
    def _promote(self, folder, report=None, image_id=IMAGE_ID, shell="pwsh"):
        folder = Path(folder)
        compose = folder / "docker-compose.yml"
        compose.write_text(_pre_promotion_compose(), encoding="utf-8")
        evaluation = folder / "eval"
        evaluation.mkdir()
        passed = {"promotionEvidence": True, "gate": {"passed": True, "reasons": []},
                  "candidate": {"backend": "ctranslate2"}}
        (evaluation / "report.json").write_text(json.dumps(report or passed), encoding="utf-8")
        meta = {"candidateImage": "ghcr.io/yury-opolev/whisper-stt:0.1.9-ct2", "candidateImageId": image_id}
        (evaluation / "evaluation-meta.json").write_text(json.dumps(meta), encoding="utf-8")
        script = ROOT / "scripts" / "Promote-SttBackend.ps1"
        command = (DOCKER_STUB + f"& '{script}' -EvaluationDir '{evaluation}' -ComposePath '{compose}'; "
                   "exit $LASTEXITCODE")
        completed = subprocess.run([shell, "-NoProfile", "-Command", command],
                                   capture_output=True, text=True, timeout=60)
        return completed, compose.read_text(encoding="utf-8")

    def _dry_run_evaluation(self, *arguments):
        script = ROOT / "scripts" / "Invoke-SttBackendEvaluation.ps1"
        with TemporaryDirectory() as folder:
            command = f"& '{script}' -DryRun -OutDir '{Path(folder) / 'out'}' " + " ".join(arguments)
            completed = subprocess.run(["pwsh", "-NoProfile", "-Command", command], capture_output=True,
                                       text=True, timeout=60,
                                       env={**os.environ, "LOCALAPPDATA": folder})
        self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)
        return completed.stdout.replace("\\", "/")

    def test_evaluation_defaults_to_the_synthetic_corpus(self):
        output = self._dry_run_evaluation()
        self.assertIn("build_synthetic_corpus.py --out", output)
        self.assertIn("Cortex/stt-eval-corpus:/corpus:ro", output)
        self.assertNotIn("--opus", output)

    def test_evaluation_can_build_and_mount_the_open_corpus(self):
        output = self._dry_run_evaluation("-Corpus open")
        self.assertRegex(output, r"build_open_corpus\.py --out \S+ --opus")
        self.assertIn("Cortex/stt-open-corpus/corpus:/corpus:ro", output)
        self.assertNotIn("--opus", self._dry_run_evaluation("-Corpus open -NoOpus"))

    def test_stt_local_build_backend_is_a_compose_variable(self):
        compose = (ROOT / "docker-compose.yml").read_text(encoding="utf-8")
        self.assertRegex(compose, r'(?m)^        WHISPER_BACKEND: "\$\{WHISPER_STT_BACKEND:-(transformers|ctranslate2)\}"$')

    def test_promotion_pins_the_evaluated_ct2_digest_and_backend_only(self):
        original = _pre_promotion_compose()
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder)
        self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)
        self.assertIn(f'image: "${{WHISPER_STT_IMAGE:-{NEW_DIGEST}}}"', compose)
        self.assertIn('WHISPER_BACKEND: "${WHISPER_STT_BACKEND:-ctranslate2}"', compose)
        changed = [(a, b) for a, b in zip(original.splitlines(), compose.splitlines()) if a != b]
        self.assertEqual(2, len(changed))
        self.assertEqual(len(original.splitlines()), len(compose.splitlines()))

    @unittest.skipUnless(shutil.which("powershell"), "Windows PowerShell 5.1 is not available")
    def test_promotion_keeps_non_ascii_compose_text_under_windows_powershell(self):
        original = _pre_promotion_compose()
        self.assertNotEqual(original, original.encode("ascii", "ignore").decode("ascii"))
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder, shell="powershell")
        self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)
        self.assertIn(NEW_DIGEST, compose)
        changed = [(a, b) for a, b in zip(original.splitlines(), compose.splitlines()) if a != b]
        self.assertEqual(2, len(changed))

    def test_promotion_refuses_a_failed_gate(self):
        failed = {"promotionEvidence": False, "gate": {"passed": False, "reasons": ["latency_regression:ru"]},
                  "candidate": {"backend": "ctranslate2"}}
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder, report=failed)
        self.assertNotEqual(0, completed.returncode)
        self.assertNotIn(NEW_DIGEST, compose)

    def test_promotion_refuses_an_image_that_was_not_the_evaluated_one(self):
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder, image_id="sha256:" + "c" * 64)
        self.assertNotEqual(0, completed.returncode)
        self.assertNotIn(NEW_DIGEST, compose)


if __name__ == "__main__":
    unittest.main()
