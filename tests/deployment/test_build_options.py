from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest


ROOT = Path(__file__).resolve().parents[2]


class DeploymentBuildOptionsTests(unittest.TestCase):
    def test_build_checker_is_not_part_of_self_contained_product_publish(self):
        for project in ("Cortex.Contained.Launcher", "Cortex.Contained.Bridge"):
            with self.subTest(project=project), TemporaryDirectory() as output:
                completed = subprocess.run(
                    ["dotnet", "publish", str(ROOT / "src" / project / f"{project}.csproj"),
                     "--configuration", "Release", "--runtime", "win-x64",
                     "--self-contained", "true", "--output", output, "--verbosity", "quiet"],
                    capture_output=True, text=True, timeout=300)
                self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)
                self.assertEqual([], list(Path(output).rglob("Cortex.CodeQuality*")))

    def test_released_speech_images_are_pinned_by_digest(self):
        compose = (ROOT / "docker-compose.yml").read_text(encoding="utf-8")
        images = (("stt", "whisper-stt", "WHISPER_STT_IMAGE"),
                  ("uni-voices", "uni-voices", "UNIVOICES_IMAGE"))
        for service, image, variable in images:
            with self.subTest(service=service):
                block = re.search(
                    rf"(?ms)^  {service}:\n(.*?)(?=^  [a-z][\w-]*:|\Z)", compose)
                self.assertIsNotNone(block)
                self.assertRegex(
                    block.group(1),
                    rf'(?m)^    image: "\$\{{{variable}:-ghcr\.io/yury-opolev/'
                    rf'{image}@sha256:[0-9a-f]{{64}}\}}"$')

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
