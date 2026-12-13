use crate::{protocol, state};
use anyhow::{Context, Result, bail};
use std::path::{Path, PathBuf};

/// The cache entry of a Bundle or managed file. Only a `sha256:` digest of 64
/// lowercase hex digits names one, so a digest cannot name a path elsewhere.
pub fn path(cache: &Path, digest: &str) -> Result<PathBuf> {
    Ok(cache.join(hex(digest)?))
}

/// Refuses a digest that cannot name a cache entry.
pub fn check_digest(digest: &str) -> Result<()> {
    hex(digest).map(drop)
}

fn hex(digest: &str) -> Result<&str> {
    let hex = digest
        .strip_prefix("sha256:")
        .context("unsupported Bundle digest")?;
    if hex.len() != 64
        || !hex
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
    {
        bail!("invalid Bundle digest");
    }
    Ok(hex)
}

pub fn verify_skill(skill: &protocol::AssignmentSkill, bytes: &[u8]) -> bool {
    skill.schema == "fleet.bundle/v1"
        && skill.size >= 0
        && bytes.len() as i64 == skill.size
        && fleet_reconcile::sha256_digest(bytes) == skill.bundle_digest
}

pub fn verify_file(file: &protocol::AssignmentFile, bytes: &[u8]) -> bool {
    file.schema.as_deref() == Some("fleet.file/v1")
        && file
            .size
            .is_some_and(|size| size >= 0 && bytes.len() as i64 == size)
        && file
            .bundle_digest
            .as_ref()
            .is_some_and(|expected| fleet_reconcile::file_digest(bytes) == *expected)
}

pub fn valid_entry(destination: &Path, verify: impl FnOnce(&[u8]) -> bool) -> Result<bool> {
    match std::fs::symlink_metadata(destination) {
        Ok(metadata) => {
            if !metadata.is_file() || metadata.file_type().is_symlink() {
                bail!("unsafe Bundle cache entry");
            }
            // An entry is a Bundle or a managed file's content.
            let limit = protocol::MAX_CONTENT_BYTES as u64;
            if metadata.len() <= limit && verify(&state::read_bytes(destination, limit)?) {
                Ok(true)
            } else {
                std::fs::remove_file(destination)?;
                Ok(false)
            }
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(error) => Err(error.into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bundle_cache_rejects_digest_path_injection() {
        for digest in [
            "../identity.json",
            "sha256:../identity.json",
            "sha256:ABCDEF",
            "sha512:abc",
        ] {
            assert!(path(Path::new("/cache"), digest).is_err());
        }
        assert_eq!(
            path(Path::new("/cache"), &format!("sha256:{}", "a".repeat(64))).unwrap(),
            PathBuf::from("/cache").join("a".repeat(64))
        );
    }
}
