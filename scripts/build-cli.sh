#!/bin/sh
set -eu

case "$(uname -m)" in
    x86_64|amd64) architecture=amd64 ;;
    aarch64|arm64) architecture=arm64 ;;
    *) printf 'Unsupported Linux architecture\n' >&2; exit 1 ;;
esac

repo_dir=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
output_dir="$repo_dir/artifacts"
release_commit=$(git -C "$repo_dir" rev-parse HEAD)
release_dirty=false
if [ -n "$(git -C "$repo_dir" status --porcelain)" ]; then
    release_dirty=true
fi
work_dir=$(mktemp -d)

cleanup() {
    rm -rf -- "$work_dir"
}
trap cleanup EXIT HUP INT TERM

mkdir -p "$output_dir" "$work_dir/export" "$work_dir/package"

# The Agent's build script compiles in the release public keys; without them it would refuse every self-update.
set -- "$repo_dir"/clients/bins/fleet-agent/release-keys/*.pem
if [ ! -f "$1" ] && [ -n "${FLEET_RELEASE_VERSION:-}" ]; then
    printf 'No Agent release public key in clients/bins/fleet-agent/release-keys/\n' >&2
    exit 1
fi

# The context is the repository root; clients/Dockerfile.release.dockerignore lets in only the
# Rust workspace and the contract fixtures its tests read.
docker build \
    --platform "linux/$architecture" \
    --file "$repo_dir/clients/Dockerfile.release" \
    --output "type=local,dest=$work_dir/export" \
    "$repo_dir"

for binary in fleet fleet-agent; do
    archive_name="$binary-linux-$architecture.tar.gz"
    package_dir="$work_dir/package/$binary"
    mkdir -p "$package_dir"
    install -m 0755 "$work_dir/export/$binary" "$package_dir/$binary"
    binary_version=$("$work_dir/export/$binary" --version)
    if [ -n "${FLEET_RELEASE_VERSION:-}" ] && [ "$binary_version" != "$binary ${FLEET_RELEASE_VERSION#v}" ]; then
        printf 'Expected %s %s, got %s\n' "$binary" "${FLEET_RELEASE_VERSION#v}" "$binary_version" >&2
        exit 1
    fi
    install -m 0644 "$repo_dir/LICENSE" "$package_dir/LICENSE"
    printf '{"version":"%s","gitCommit":"%s","dirty":%s,"platform":"linux-%s"}\n' \
        "$binary_version" "$release_commit" "$release_dirty" "$architecture" > "$package_dir/BUILD.json"
    (
        cd "$package_dir"
        sha256sum "$binary" LICENSE BUILD.json > SHA256SUMS
        TZ=UTC tar --sort=name --owner=0 --group=0 --numeric-owner \
            --mtime='1970-01-01 00:00:00Z' -cf - BUILD.json LICENSE SHA256SUMS "$binary" | gzip -n > "$output_dir/$archive_name"
    )
    (
        cd "$output_dir"
        sha256sum "$archive_name" > "$archive_name.sha256"
    )
    printf 'Built %s\n' "$output_dir/$archive_name"
done
