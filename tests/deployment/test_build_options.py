from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest


ROOT = Path(__file__).resolve().parents[2]


class DeploymentBuildOptionsTests(unittest.TestCase):
    def test_speech_update_preserves_reranker_and_disables_image_pruning(self):
        with TemporaryDirectory() as folder:
            scripts = Path(folder)
            shutil.copyfile(ROOT / "scripts" / "Build-All.ps1", scripts / "Build-All.ps1")
            (scripts / "Bump-Version.ps1").write_text("'0.2.999'\n", encoding="utf-8")
            stub = "param([switch]$NoPrune)\nif (-not $NoPrune) { throw 'image pruning was not disabled' }\n"
            for name in ("Build-AgentImage.ps1", "Build-VoiceIdImage.ps1"):
                (scripts / name).write_text(stub, encoding="utf-8")
            (scripts / "Build-Launcher.ps1").write_text("'built msix'\n", encoding="utf-8")
            (scripts / "Build-RerankerImage.ps1").write_text(
                "throw 'existing reranker must not be rebuilt'\n", encoding="utf-8")
            command = (
                "$global:LASTEXITCODE=0; function global:docker { $global:LASTEXITCODE=0 }; "
                f"& '{scripts / 'Build-All.ps1'}' -NoPrune -SkipReranker; "
                "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }"
            )
            completed = subprocess.run(["pwsh", "-NoProfile", "-Command", command],
                                       capture_output=True, text=True, timeout=30)
            self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)


if __name__ == "__main__":
    unittest.main()
