"""Tests for scripts/verify-agent-release.py against fake releases: no network, no openssl.

Run with: python3 -m unittest discover -s scripts/tests
"""
import hashlib
import importlib.util
import shutil
import subprocess
import io
import json
import tarfile
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parent.parent / 'verify-agent-release.py'
spec = importlib.util.spec_from_file_location('verify_agent_release', SCRIPT)
release_check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release_check)

REPO = 'owner/fleet-manager'
PREFIX = f'https://github.com/{REPO}/releases/download/v1.2.3/'


def archive_with(binary):
    sums = f'{hashlib.sha256(binary).hexdigest()}  fleet-agent\n'.encode()
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode='w:gz') as package:
        for name, data in (('fleet-agent', binary), ('SHA256SUMS', sums)):
            info = tarfile.TarInfo(name)
            info.size = len(data)
            package.addfile(info, io.BytesIO(data))
    return buffer.getvalue()


def fake_release(binary=b'agent-v1.2.3', tag='v1.2.3', drop=(), manifest_binary=None):
    """The assets of a release as {name: bytes}, and the API document listing them."""
    archive = archive_with(binary)
    listed = manifest_binary if manifest_binary is not None else binary
    manifest = json.dumps({'name': 'fleet-agent', 'version': tag[1:], 'binaries': [
        {'os': 'linux', 'arch': 'amd64', 'sha256': hashlib.sha256(listed).hexdigest(), 'size': len(listed)}]}).encode()
    assets = {
        release_check.ARCHIVE: archive,
        release_check.ARCHIVE + '.sha256': f'{hashlib.sha256(archive).hexdigest()}  {release_check.ARCHIVE}\n'.encode(),
        release_check.MANIFEST: manifest,
        release_check.MANIFEST + '.sig': b'signature',
    }
    for name in drop:
        assets.pop(name)
    document = {'tag_name': tag, 'assets': [{'name': n, 'browser_download_url': PREFIX + n} for n in assets]}
    return assets, document


class VerifyAgentReleaseTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.out = Path(self.tmp.name) / 'out'
        self.keys = Path(self.tmp.name) / 'keys'
        self.keys.mkdir()
        (self.keys / 'release-test.pem').write_text('committed key')

    def run_check(self, assets, document, wanted='latest', signature_ok=True):
        def fetch(url, headers, limit):
            if url.startswith('https://api.github.com/'):
                return json.dumps(document).encode()
            self.assertNotIn('Authorization', headers, 'the token must not go to the download host')
            return assets[url.removeprefix(PREFIX)]
        return release_check.verify(REPO, wanted, self.out, self.keys, fetch=fetch,
                                    verify_signature=lambda *_: signature_ok, token='token')

    def test_a_signed_release_is_accepted_and_written_executable(self):
        version, how, digest = self.run_check(*fake_release())
        self.assertEqual('1.2.3', version)
        self.assertIn('release-test.pem', how)
        self.assertEqual(hashlib.sha256(b'agent-v1.2.3').hexdigest(), digest)
        self.assertEqual(b'agent-v1.2.3', (self.out / 'fleet-agent').read_bytes())
        self.assertTrue((self.out / 'fleet-agent').stat().st_mode & 0o100)

    def test_a_release_without_its_signed_manifest_is_refused(self):
        # Whoever controls the release assets can drop the manifest and its signature and upload an archive with a matching
        # checksum; the checksum alone must not be enough.
        assets, document = fake_release(binary=b'malicious', drop=(release_check.MANIFEST, release_check.MANIFEST + '.sig'))
        with self.assertRaisesRegex(release_check.Refused, 'publishes no fleet-agent-release.json'):
            self.run_check(assets, document)
        self.assertFalse((self.out / 'fleet-agent').exists())

    def test_a_release_with_only_the_signature_missing_is_refused(self):
        with self.assertRaisesRegex(release_check.Refused, r'publishes no fleet-agent-release\.json\.sig'):
            self.run_check(*fake_release(drop=(release_check.MANIFEST + '.sig',)))

    def test_a_signature_no_committed_key_verifies_is_refused(self):
        with self.assertRaisesRegex(release_check.Refused, 'does not verify'):
            self.run_check(*fake_release(), signature_ok=False)
        self.assertFalse((self.out / 'fleet-agent').exists())

    def test_an_executable_the_signed_manifest_does_not_list_is_refused(self):
        with self.assertRaisesRegex(release_check.Refused, 'is not the executable'):
            self.run_check(*fake_release(binary=b'swapped', manifest_binary=b'agent-v1.2.3'))

    def test_an_archive_that_does_not_match_its_checksum_is_refused(self):
        assets, document = fake_release()
        assets[release_check.ARCHIVE + '.sha256'] = f'{"0" * 64}  {release_check.ARCHIVE}\n'.encode()
        with self.assertRaisesRegex(release_check.Refused, r'does not match .*\.sha256'):
            self.run_check(assets, document)

    def test_only_exact_release_tags_are_asked_for(self):
        for wanted in ('v1.2.3/../../x', 'v1.2.3?x', 'v1', 'foo', 'v1.2.3-rc1'):
            with self.subTest(wanted=wanted), self.assertRaisesRegex(release_check.Refused, 'latest or a tag'):
                self.run_check(*fake_release(), wanted=wanted)

    def test_an_answer_for_another_tag_is_refused(self):
        with self.assertRaisesRegex(release_check.Refused, 'asked for v1.2.4'):
            self.run_check(*fake_release(), wanted='v1.2.4')


@unittest.skipUnless(shutil.which('openssl'), 'openssl is not installed')
class OpensslSignatureTests(unittest.TestCase):
    """openssl_verify itself, with a throwaway Ed25519 key: a fail-open bug there would otherwise show only in CI's real stack."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)

    def key_pair(self, name):
        private, public = self.dir / f'{name}.key', self.dir / f'{name}.pem'
        subprocess.run(['openssl', 'genpkey', '-algorithm', 'ed25519', '-out', str(private)], check=True, capture_output=True)
        subprocess.run(['openssl', 'pkey', '-in', str(private), '-pubout', '-out', str(public)], check=True, capture_output=True)
        return private, public

    def sign(self, private, data):
        document, signature = self.dir / 'manifest.json', self.dir / 'manifest.json.sig'
        document.write_bytes(data)
        subprocess.run(['openssl', 'pkeyutl', '-sign', '-rawin', '-inkey', str(private), '-in', str(document),
                        '-out', str(signature)], check=True, capture_output=True)
        return document, signature

    def test_only_an_untampered_manifest_signed_with_the_key_verifies(self):
        private, public = self.key_pair('release')
        _, other = self.key_pair('other')
        document, signature = self.sign(private, b'{"name": "fleet-agent"}')
        self.assertTrue(release_check.openssl_verify(public, document, signature))
        self.assertFalse(release_check.openssl_verify(other, document, signature), 'another key')
        document.write_bytes(b'{"name": "fleet-agenT"}')
        self.assertFalse(release_check.openssl_verify(public, document, signature), 'a tampered manifest')
        signature.write_bytes(b'')
        self.assertFalse(release_check.openssl_verify(public, document, signature), 'an empty signature')


if __name__ == '__main__':
    unittest.main()
