#!/usr/bin/env python3
"""Check release formulas, the signed manifest and the release workflow's gates."""

import hashlib
import io
import json
import re
import os
import runpy
import subprocess
import sys
import tarfile
import tempfile
import textwrap
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
HOMEBREW = runpy.run_path(str(ROOT / "scripts/update-homebrew.py"))
SIGNING = runpy.run_path(str(ROOT / "scripts/sign-agent-release.py"))
PLATFORMS = ("linux-amd64", "linux-arm64", "macos-amd64", "macos-arm64")
VERSION = "1.2.3"
COMMIT = "a" * 40
WORKFLOW = ROOT / ".github/workflows/client-artifacts.yml"
ON_MASTER_CHECK = 'git merge-base --is-ancestor "$RELEASE_COMMIT" origin/master'


def workflow_jobs(path):
    """Map each job to its `needs` and its text; the workflow is plain enough to skip a YAML parser."""
    body = path.read_text().split("\njobs:\n", 1)[1]
    jobs = {}
    for block in re.split(r"^(?=  [\w-]+:$)", body, flags=re.M):
        name = re.match(r"  ([\w-]+):\n", block)
        if name:
            needs = re.search(r"^    needs: (.+)$", block, re.M)
            jobs[name.group(1)] = (re.findall(r"[\w-]+", needs.group(1)) if needs else [], block)
    return jobs


def version_check_script():
    """The Python program of the version job's tag check."""
    _, text = workflow_jobs(WORKFLOW)["version"]
    return textwrap.dedent(text.split("python3 - <<'PY'\n", 1)[1].split("\n          PY\n", 1)[0])


def write_versioned_tree(root, version, server_version):
    files = {
        "clients/Cargo.toml": f'[workspace]\nmembers = ["bins/fleet"]\n\n[workspace.package]\nversion = "{version}"\n',
        "clients/bins/fleet/Cargo.toml": '[package]\nname = "fleet"\nversion.workspace = true\n',
        "dashboard/package.json": json.dumps({"name": "fleet-dashboard", "version": version}),
        "Dockerfile": f'LABEL org.opencontainers.image.version="{version}"\n',
        "dashboard/Dockerfile": f'LABEL org.opencontainers.image.version="{version}"\n',
        "Directory.Build.props": f"<Project>\n  <PropertyGroup>\n    <Version>{server_version}</Version>\n  </PropertyGroup>\n</Project>\n",
    }
    for name, text in files.items():
        (root / name).parent.mkdir(parents=True, exist_ok=True)
        (root / name).write_text(text)


class ClientReleaseTests(unittest.TestCase):
    def test_tag_must_match_every_version_including_the_servers(self):
        # Directory.Build.props sets the version the Server reports and offers its Agents for self-update.
        script = version_check_script()
        for server_version, passes in ((VERSION, True), ("1.2.2", False)):
            with self.subTest(server_version=server_version), tempfile.TemporaryDirectory() as scratch:
                write_versioned_tree(Path(scratch), VERSION, server_version)
                result = subprocess.run(
                    [sys.executable, "-I", "-c", script],
                    cwd=scratch, env={**os.environ, "RELEASE_TAG": f"v{VERSION}"},
                    capture_output=True, text=True,
                )
                if passes:
                    self.assertEqual(result.returncode, 0, result.stderr)
                else:
                    self.assertNotEqual(result.returncode, 0, result.stdout)
                    self.assertIn("Directory.Build.props", result.stderr)

    def test_archives_feed_formulas_and_manifest(self):
        with tempfile.TemporaryDirectory() as scratch:
            artifacts = Path(scratch)
            for binary in ("fleet", "fleet-agent"):
                sums = {}
                for platform in PLATFORMS:
                    executable = f"{binary} {platform}".encode()
                    payloads = {
                        binary: executable,
                        "BUILD.json": json.dumps({
                            "version": f"{binary} {VERSION}",
                            "gitCommit": COMMIT,
                            "dirty": False,
                            "platform": platform,
                        }).encode(),
                        "SHA256SUMS": f"{hashlib.sha256(executable).hexdigest()}  {binary}\n".encode(),
                    }
                    archive = artifacts / f"{binary}-{platform}.tar.gz"
                    with tarfile.open(archive, "w:gz") as package:
                        for name, data in payloads.items():
                            member = tarfile.TarInfo(name)
                            member.size = len(data)
                            package.addfile(member, io.BytesIO(data))
                    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
                    archive.with_name(archive.name + ".sha256").write_text(f"{digest}  {archive.name}\n")
                    sums[platform] = digest

                checked = {
                    platform: HOMEBREW["archive_sha256"](artifacts, binary, platform)
                    for platform in HOMEBREW["PLATFORMS"]
                }
                self.assertEqual(checked, sums)
                formula = HOMEBREW["formula"](binary, VERSION, "test/fleet", checked)
                linux = formula.split("  on_linux do\n", 1)[1].split("  def install", 1)[0]
                self.assertIn("if Hardware::CPU.arm?", linux)
                self.assertNotIn("depends_on arch: :x86_64", linux)
                for arch in ("arm64", "amd64"):
                    self.assertIn(f"/{binary}-linux-{arch}.tar.gz", linux)
                    self.assertIn(f'sha256 "{sums[f"linux-{arch}"]}"', linux)

            manifest = json.loads(SIGNING["manifest_bytes"](artifacts, VERSION, COMMIT))
            self.assertEqual(
                {f'{entry["os"]}-{entry["arch"]}' for entry in manifest["binaries"]},
                set(PLATFORMS),
            )
            arm = next(entry for entry in manifest["binaries"] if entry["os"] == "linux" and entry["arch"] == "arm64")
            self.assertEqual(arm["sha256"], hashlib.sha256(b"fleet-agent linux-arm64").hexdigest())
            self.assertEqual(arm["size"], len(b"fleet-agent linux-arm64"))

            checksum = artifacts / "fleet-agent-linux-arm64.tar.gz.sha256"
            checksum.write_text(f'{"0" * 64}  fleet-agent-linux-arm64.tar.gz\n')
            with self.assertRaisesRegex(ValueError, "checksum mismatch"):
                HOMEBREW["archive_sha256"](artifacts, "fleet-agent", "linux-arm64")
            with self.assertRaisesRegex(SystemExit, "checksum mismatch"):
                SIGNING["manifest_bytes"](artifacts, VERSION, COMMIT)
            checksum.unlink()
            with self.assertRaises(FileNotFoundError):
                HOMEBREW["archive_sha256"](artifacts, "fleet-agent", "linux-arm64")
            with self.assertRaisesRegex(SystemExit, "archive and checksum are required"):
                SIGNING["manifest_bytes"](artifacts, VERSION, COMMIT)

    def test_tag_commit_is_on_master_before_signing_or_publishing(self):
        jobs = workflow_jobs(WORKFLOW)

        def upstream(name):
            found = set()
            for need in jobs[name][0]:
                found |= {need} | upstream(need)
            return found

        guards = {name for name, (_, text) in jobs.items() if ON_MASTER_CHECK in text}
        privileged = {
            name for name, (_, text) in jobs.items()
            if "secrets." in text or "environment:" in text
            or re.search(r"^\s+[\w-]+: write$", text, re.MULTILINE)
        }
        self.assertLessEqual({"sign", "release", "homebrew", "images"}, privileged)
        for name in privileged:
            self.assertTrue(upstream(name) & guards, f"{name} can run before the tag commit is checked against master")
        self.assertIn("homebrew", guards)
        # Servers mirror the GitHub release, so it must not appear before both images are pushed and signed.
        self.assertIn("images", upstream("release"))

    def test_images_job_receives_the_docker_hub_token(self):
        # images.yml reads it from the docker-hub environment, but only for secrets its caller passes; an unpassed one is
        # an empty string and the first v0.16.0 tag run stopped at the secret check for that reason.
        _, text = workflow_jobs(WORKFLOW)["images"]
        images = (ROOT / ".github/workflows/images.yml").read_text()
        self.assertIn("DOCKERHUB_TOKEN: ${{ secrets.DOCKERHUB_TOKEN }}", text)
        self.assertIn("      DOCKERHUB_TOKEN:\n", images.split("\njobs:\n", 1)[0])
        # A secret username is masked inside the image references, and GitHub drops job outputs that hold a secret:
        # the v0.16.0 release notes and fleet-images.txt came out empty. The account name stays a literal.
        self.assertNotIn("DOCKERHUB_USERNAME", images + text)
        self.assertIn("username: skorcius\n", images)

    def test_both_signing_steps_verify_through_the_retry_script(self):
        images = (ROOT / ".github/workflows/images.yml").read_text()
        steps = images.split("      - name: Sign keyless\n", 1)[1].split("      - name: Summary\n", 1)[0]
        keyless, throwaway = steps.split("      - name: Sign with a throwaway key (dry run)\n", 1)
        for step in (keyless, throwaway):
            self.assertIn('"$GITHUB_WORKSPACE/scripts/cosign-verify.sh" "$ref"', step)
            self.assertNotIn("verify()", step)
        self.assertTrue(os.access(ROOT / "scripts/cosign-verify.sh", os.X_OK))
        # A dry run must start when the script changes.
        self.assertIn("      - scripts/cosign-verify.sh\n", images.split("\njobs:\n", 1)[0])


if __name__ == "__main__":
    unittest.main()
