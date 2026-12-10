#!/usr/bin/env python3
"""Download and verify a released linux/amd64 fleet-agent for scripts/e2e-stack.sh --previous-agent.

    verify-agent-release.py OWNER/REPO latest|vMAJOR.MINOR.PATCH OUT_DIR RELEASE_KEYS_DIR

Writes OUT_DIR/fleet-agent (mode 0755) only after every check passes, prints the release's version on stdout and a one-line
summary, including the executable's SHA-256, on stderr. The release must publish fleet-agent-linux-amd64.tar.gz with its .sha256,
and fleet-agent-release.json with its .sig: the signature is checked with the keys committed in RELEASE_KEYS_DIR, never with
anything the release provides, and the executable must be the one the signed manifest lists. A release without a signed manifest
is refused, so whoever can change release assets cannot substitute an archive with a matching checksum. GITHUB_TOKEN or GH_TOKEN,
when set, is sent to api.github.com only.
"""
import hashlib
import http.client
import io
import json
import os
import re
import subprocess
import sys
import tarfile
import time
import urllib.error
import urllib.request
from pathlib import Path

ARCHIVE = 'fleet-agent-linux-amd64.tar.gz'
MANIFEST = 'fleet-agent-release.json'
TAG = re.compile(r'v(\d+\.\d+\.\d+)')


class Refused(Exception):
    """The release cannot be used; the message says why."""


def http_fetch(url, headers, limit, attempts=4):
    """GET url, at most limit bytes. Retries server errors and broken connections, with backoff."""
    for attempt in range(attempts):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=60) as response:
                data = response.read(limit + 1)
            if len(data) > limit:
                raise Refused(f'{url} is larger than {limit} bytes')
            return data
        except urllib.error.HTTPError as error:
            if error.code < 500 or attempt == attempts - 1:
                raise Refused(f'{url}: HTTP {error.code} {error.reason}') from None
        except (OSError, http.client.HTTPException) as error:  # URLError, timeouts and resets are OSErrors
            if attempt == attempts - 1:
                raise Refused(f'{url}: {getattr(error, "reason", error)} (this option needs network access to GitHub)') from None
        time.sleep(2 ** attempt)
    raise AssertionError('unreachable')


def openssl_verify(key, data_path, signature_path):
    return subprocess.run(['openssl', 'pkeyutl', '-verify', '-rawin', '-pubin', '-inkey', str(key), '-in', str(data_path),
                           '-sigfile', str(signature_path)], capture_output=True).returncode == 0


def verify(repo, wanted, out, keys, fetch=http_fetch, verify_signature=openssl_verify, token=None):
    """Returns (version, how, sha256 of the executable) after writing out/fleet-agent; raises Refused otherwise."""
    if not re.fullmatch(r'[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+', repo):
        raise Refused(f'the release repository must be OWNER/REPO, got {repo!r}')
    if wanted != 'latest' and not TAG.fullmatch(wanted):
        raise Refused(f'the release must be latest or a tag such as v0.15.2, not {wanted!r}')
    headers = {'User-Agent': 'fleet-e2e-stack', 'Accept': 'application/vnd.github+json', 'X-GitHub-Api-Version': '2022-11-28'}
    api_headers = dict(headers, Authorization=f'Bearer {token}') if token else headers
    which = 'latest' if wanted == 'latest' else f'tags/{wanted}'
    release = json.loads(fetch(f'https://api.github.com/repos/{repo}/releases/{which}', api_headers, 1 << 20))
    tag = release.get('tag_name', '')
    match = TAG.fullmatch(tag)
    if not match:
        raise Refused(f'the release tag {tag!r} is not vMAJOR.MINOR.PATCH')
    if wanted != 'latest' and tag != wanted:
        raise Refused(f'asked for {wanted} but GitHub answered with {tag}')
    version = match.group(1)
    assets = {asset['name']: asset['browser_download_url'] for asset in release.get('assets', [])}
    prefix = f'https://github.com/{repo}/releases/download/'

    def download(name, limit):
        url = assets.get(name)
        if not url:
            raise Refused(f'{tag} publishes no {name}; only a release with a signed manifest is accepted')
        if not url.startswith(prefix):
            raise Refused(f'{name} is not served from {prefix}')
        return fetch(url, headers, limit)  # no token: the download redirects to another host

    archive = download(ARCHIVE, 64 << 20)
    sidecar = download(ARCHIVE + '.sha256', 4096)
    manifest = download(MANIFEST, 64 << 10)
    signature = download(MANIFEST + '.sig', 4096)

    fields = sidecar.decode(errors='replace').split()
    if len(fields) != 2 or fields[1].lstrip('*') != ARCHIVE or fields[0].lower() != hashlib.sha256(archive).hexdigest():
        raise Refused(f'{ARCHIVE} does not match {ARCHIVE}.sha256')

    out.mkdir(parents=True, exist_ok=True)
    (out / MANIFEST).write_bytes(manifest)
    (out / (MANIFEST + '.sig')).write_bytes(signature)
    verified = [key.name for key in sorted(keys.glob('*.pem'))
                if verify_signature(key, out / MANIFEST, out / (MANIFEST + '.sig'))]
    if not verified:
        raise Refused(f"the signature of {tag}'s {MANIFEST} does not verify with any key in {keys.name}/")

    with tarfile.open(fileobj=io.BytesIO(archive), mode='r:gz') as package:
        def member(name, limit):
            for candidate in (name, f'./{name}'):
                try:
                    info = package.getmember(candidate)
                except KeyError:
                    continue
                if not info.isfile() or info.size > limit:
                    raise Refused(f'{name} in {ARCHIVE} is not a regular file of at most {limit} bytes')
                return package.extractfile(info).read()
            raise Refused(f'{ARCHIVE} has no {name}')
        binary = member('fleet-agent', 64 << 20)
        sums = member('SHA256SUMS', 64 << 10).decode(errors='replace')
    digest = hashlib.sha256(binary).hexdigest()
    if f'{digest}  fleet-agent' not in sums.splitlines():
        raise Refused('fleet-agent does not match the SHA256SUMS in its archive')

    document = json.loads(manifest)
    entry = [b for b in document.get('binaries', []) if b.get('os') == 'linux' and b.get('arch') == 'amd64']
    if document.get('name') != 'fleet-agent' or document.get('version') != version or len(entry) != 1:
        raise Refused(f"{tag}'s signed manifest does not describe fleet-agent {version} for linux/amd64")
    if entry[0].get('sha256') != digest or entry[0].get('size') != len(binary):
        raise Refused(f"fleet-agent in {ARCHIVE} is not the executable {tag}'s signed manifest lists")

    executable = out / 'fleet-agent'
    executable.write_bytes(binary)
    executable.chmod(0o755)
    return version, f'the archive checksum and the manifest signed with {verified[0]}', digest


def main(argv):
    if len(argv) != 5:
        sys.exit(__doc__.split('\n\n')[1].strip())
    repo, wanted, out, keys = argv[1], argv[2], Path(argv[3]), Path(argv[4])
    try:
        version, how, digest = verify(repo, wanted, out, keys,
                                      token=os.environ.get('GITHUB_TOKEN') or os.environ.get('GH_TOKEN'))
    except Refused as refused:
        sys.exit(f'e2e-stack: previous Agent: {refused}')
    print(f'e2e-stack: verified fleet-agent {version} with {how}; sha256 {digest}', file=sys.stderr)
    print(version)


if __name__ == '__main__':
    main(sys.argv)
