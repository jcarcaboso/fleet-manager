//! Validation of Assignments and parsing of `fleet.bundle/v1` Bundles, before
//! anything on disk is touched.

use crate::{
    Assignment, DesiredSkill, ErrorCode, MAX_ASSIGNMENT_BYTES, MAX_BUNDLE_BYTES, MAX_FILE_BYTES,
    ReconcileError, Result, hex_sha256,
};
use std::collections::{BTreeSet, HashSet};
use unicode_normalization::UnicodeNormalization;

pub(crate) const MAGIC: &[u8; 6] = b"FLTB1\0";
pub(crate) const SCHEMA: &str = "fleet.bundle/v1";
pub(crate) const MAX_FILES: usize = 10_000;
const MAX_PATH: usize = 1_024;
pub(crate) const MAX_DEPTH: usize = 16;

#[derive(Clone)]
pub(crate) struct ParsedSkill {
    pub(crate) name: String,
    pub(crate) digest: String,
    pub(crate) files: Vec<BundleFile>,
}
#[derive(Clone)]
pub(crate) struct BundleFile {
    pub(crate) path: String,
    pub(crate) executable: bool,
    pub(crate) bytes: Vec<u8>,
}

pub(crate) fn validate_assignment(a: &Assignment) -> Result<Vec<ParsedSkill>> {
    let mut names = BTreeSet::new();
    let mut aliases = BTreeSet::new();
    let mut out = Vec::new();
    let mut total = 0u64;
    for skill in &a.skills {
        let parsed = validate_skill(skill, &mut names, &mut aliases, &mut total)
            .map_err(|error| error.nested_in(&skill.name))?;
        out.push(parsed);
    }
    Ok(out)
}

fn validate_skill(
    skill: &DesiredSkill,
    names: &mut BTreeSet<String>,
    aliases: &mut BTreeSet<String>,
    total: &mut u64,
) -> Result<ParsedSkill> {
    validate_skill_name(&skill.name)?;
    if !names.insert(skill.name.clone()) {
        return Err(ReconcileError::new(
            ErrorCode::DuplicateSkill,
            "duplicate Skill name",
        ));
    }
    let alias = skill
        .name
        .nfc()
        .flat_map(char::to_lowercase)
        .collect::<String>();
    if !aliases.insert(alias) {
        return Err(ReconcileError::new(
            ErrorCode::DuplicateSkill,
            "Skill names collide by case or Unicode normalization",
        ));
    }
    if skill.schema != SCHEMA {
        return Err(ReconcileError::new(
            ErrorCode::UnsupportedSchema,
            format!("unsupported schema for {}", skill.name),
        ));
    }
    if skill.size != skill.bundle.len() as u64 {
        return Err(ReconcileError::new(
            ErrorCode::BundleSizeMismatch,
            format!("size mismatch for {}", skill.name),
        ));
    }
    *total = total.checked_add(skill.size).ok_or_else(|| {
        ReconcileError::new(
            ErrorCode::BundleLimitExceeded,
            "assignment Bundle size overflow",
        )
    })?;
    if *total > MAX_ASSIGNMENT_BYTES {
        return Err(ReconcileError::new(
            ErrorCode::BundleLimitExceeded,
            "assignment Bundles exceed 256 MiB",
        ));
    }
    if skill.bundle.len() > MAX_BUNDLE_BYTES {
        return Err(ReconcileError::new(
            ErrorCode::BundleLimitExceeded,
            "encoded Bundle exceeds 16 MiB",
        ));
    }
    parse_digest(&skill.digest)?;
    let actual = format!("sha256:{}", hex_sha256(&skill.bundle));
    if actual != skill.digest {
        return Err(ReconcileError::new(
            ErrorCode::BundleDigestMismatch,
            format!("digest mismatch for {}", skill.name),
        ));
    }
    let files = parse_bundle(&skill.bundle)?;
    Ok(ParsedSkill {
        name: skill.name.clone(),
        digest: skill.digest.clone(),
        files,
    })
}

fn parse_bundle(bytes: &[u8]) -> Result<Vec<BundleFile>> {
    let mut p = Parser { bytes, at: 0 };
    if p.take(6)? != MAGIC {
        return Err(ReconcileError::new(
            ErrorCode::MalformedBundle,
            "invalid Bundle magic",
        ));
    }
    let count = p.u32()? as usize;
    if count > MAX_FILES {
        return Err(ReconcileError::new(
            ErrorCode::BundleLimitExceeded,
            "too many files",
        ));
    }
    let mut files = Vec::with_capacity(count);
    let mut prior: Option<Vec<u8>> = None;
    let mut aliases = PathAliases::default();
    let mut total = 0u64;
    for _ in 0..count {
        let len = p.u32()? as usize;
        if len == 0 || len > MAX_PATH {
            return Err(ReconcileError::new(
                ErrorCode::InvalidBundlePath,
                "invalid path length",
            ));
        }
        let raw = p.take(len)?.to_vec();
        if prior.as_ref().is_some_and(|x| x >= &raw) {
            return Err(ReconcileError::new(
                ErrorCode::MalformedBundle,
                "Bundle paths are not strictly sorted",
            ));
        }
        prior = Some(raw.clone());
        let path = String::from_utf8(raw)
            .map_err(|_| ReconcileError::new(ErrorCode::InvalidBundlePath, "path is not UTF-8"))?;
        validate_bundle_path(&path)?;
        let alias = path.nfc().flat_map(char::to_lowercase).collect::<String>();
        if !aliases.insert(alias) {
            return Err(ReconcileError::new(
                ErrorCode::BundlePathCollision,
                "Bundle paths collide or use a file as a directory",
            )
            .at_entry(&path));
        }
        let executable = match p.u8()? {
            0 => false,
            1 => true,
            _ => {
                return Err(ReconcileError::new(
                    ErrorCode::MalformedBundle,
                    "invalid executable flag",
                )
                .at_entry(&path));
            }
        };
        let size = p.u64()?;
        if size > MAX_FILE_BYTES as u64 {
            return Err(
                ReconcileError::new(ErrorCode::BundleLimitExceeded, "file exceeds 16 MiB")
                    .at_entry(&path),
            );
        }
        total = total.checked_add(size).ok_or_else(|| {
            ReconcileError::new(ErrorCode::BundleLimitExceeded, "content size overflow")
        })?;
        if total > MAX_ASSIGNMENT_BYTES {
            return Err(ReconcileError::new(
                ErrorCode::BundleLimitExceeded,
                "uncompressed content exceeds limit",
            ));
        }
        let size = usize::try_from(size).map_err(|_| {
            ReconcileError::new(
                ErrorCode::BundleLimitExceeded,
                "file does not fit this platform",
            )
        })?;
        files.push(BundleFile {
            path,
            executable,
            bytes: p.take(size)?.to_vec(),
        });
    }
    if p.at != bytes.len() {
        return Err(ReconcileError::new(
            ErrorCode::MalformedBundle,
            "trailing Bundle bytes",
        ));
    }
    if !files.iter().any(|entry| entry.path == "SKILL.md") {
        return Err(ReconcileError::new(
            ErrorCode::MalformedBundle,
            "Bundle does not contain root SKILL.md",
        ));
    }
    Ok(files)
}

/// The case-folded, normalized paths of a Bundle seen so far. Two paths
/// collide when their aliases are equal or one is a directory of the other
/// (`a` and `A/b`): on a case-insensitive file system they would be one
/// entry, or a file would have to be a directory.
#[derive(Default)]
struct PathAliases {
    files: HashSet<String>,
    /// Every directory of every file in `files`: `a` and `a/b` for `a/b/c`.
    directories: HashSet<String>,
}

impl PathAliases {
    /// Adds `alias` unless it collides with one added before. Linear in the
    /// alias length; a path has at most [`MAX_DEPTH`] components.
    fn insert(&mut self, alias: String) -> bool {
        let directories = alias.match_indices('/').map(|(at, _)| &alias[..at]);
        if self.files.contains(&alias)
            || self.directories.contains(&alias)
            || directories
                .clone()
                .any(|directory| self.files.contains(directory))
        {
            return false;
        }
        for directory in directories {
            if !self.directories.contains(directory) {
                self.directories.insert(directory.to_owned());
            }
        }
        self.files.insert(alias);
        true
    }
}

struct Parser<'a> {
    bytes: &'a [u8],
    at: usize,
}
impl<'a> Parser<'a> {
    fn take(&mut self, n: usize) -> Result<&'a [u8]> {
        let end = self
            .at
            .checked_add(n)
            .ok_or_else(|| ReconcileError::new(ErrorCode::MalformedBundle, "length overflow"))?;
        let value = self
            .bytes
            .get(self.at..end)
            .ok_or_else(|| ReconcileError::new(ErrorCode::MalformedBundle, "truncated Bundle"))?;
        self.at = end;
        Ok(value)
    }
    fn u8(&mut self) -> Result<u8> {
        Ok(self.take(1)?[0])
    }
    fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_be_bytes(self.take(4)?.try_into().unwrap()))
    }
    fn u64(&mut self) -> Result<u64> {
        Ok(u64::from_be_bytes(self.take(8)?.try_into().unwrap()))
    }
}

pub(crate) fn validate_skill_name(name: &str) -> Result<()> {
    if name.is_empty()
        || name.len() > 255
        || !name
            .bytes()
            .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
        || name.starts_with('-')
        || name.ends_with('-')
    {
        return Err(ReconcileError::new(
            ErrorCode::InvalidSkillName,
            format!("invalid Skill name {name:?}"),
        ));
    }
    Ok(())
}

pub(crate) fn parse_digest(d: &str) -> Result<()> {
    if d.len() != 71
        || !d.starts_with("sha256:")
        || !d[7..]
            .bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
    {
        Err(ReconcileError::new(
            ErrorCode::InvalidDigest,
            "digest must be lowercase sha256 hex",
        ))
    } else {
        Ok(())
    }
}
/// Checks one Bundle path, both in a Bundle and in an observed owned Skill
/// tree. Like the Server's source scan it refuses control characters: C0
/// (including NUL, tab, CR and LF), DEL, C1, and U+2028/U+2029.
pub(crate) fn validate_bundle_path(path: &str) -> Result<()> {
    if path.as_bytes().contains(&b'\\')
        || path.starts_with('/')
        || path
            .chars()
            .any(|c| c.is_control() || c == '\u{2028}' || c == '\u{2029}')
        || path != path.nfc().collect::<String>()
        || path.split('/').count() > MAX_DEPTH
        || path
            .split('/')
            .any(|s| s.is_empty() || s == "." || s == "..")
    {
        Err(ReconcileError::new(
            ErrorCode::InvalidBundlePath,
            format!("invalid Bundle path {path:?}"),
        ))
    } else {
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::tests::bundle;

    fn collides(paths: &[&str]) -> bool {
        let mut entries = vec![("SKILL.md", false, &b"x"[..])];
        entries.extend(paths.iter().map(|path| (*path, false, &b"y"[..])));
        entries.sort_by_key(|(path, _, _)| *path);
        match parse_bundle(&bundle(&entries)) {
            Ok(_) => false,
            Err(error) if error.code() == ErrorCode::BundlePathCollision => true,
            Err(error) => panic!("{paths:?}: {error}"),
        }
    }

    #[test]
    fn rejects_each_kind_of_path_collision() {
        // Equal by case.
        assert!(collides(&["A", "a"]));
        assert!(collides(&["Docs/Read.md", "docs/read.md"]));
        assert!(collides(&["\u{c5}.md", "\u{e5}.md"]));
        // A file used as a directory, by case or exactly.
        assert!(collides(&["A", "a/b"]));
        assert!(collides(&["a", "a/b"]));
        assert!(collides(&["a", "a/b/c"]));
        assert!(collides(&["d/A", "d/a/b"]));
        // A directory used as a file.
        assert!(collides(&["B/x", "b"]));
        assert!(collides(&["B/x/y", "b/x"]));
        // Names that only share a prefix are not directories of each other.
        assert!(!collides(&["a", "a-b/c", "a.md", "ab"]));
        assert!(!collides(&["a/b", "a/bc", "a/c/d", "ab/b"]));
    }

    /// The quadratic check `PathAliases` replaced, kept as the reference.
    fn collides_quadratic(earlier: &[String], alias: &str) -> bool {
        earlier.iter().any(|other| {
            other == alias
                || alias.starts_with(&format!("{other}/"))
                || other.starts_with(&format!("{alias}/"))
        })
    }

    #[test]
    fn path_aliases_reject_exactly_what_the_quadratic_check_rejected() {
        let mut universe = vec![String::new()];
        for _ in 0..3 {
            let longer = universe
                .iter()
                .flat_map(|prefix| {
                    ["a", "b", "ab"].map(|name| match prefix.as_str() {
                        "" => name.to_owned(),
                        _ => format!("{prefix}/{name}"),
                    })
                })
                .collect::<Vec<_>>();
            universe.extend(longer);
        }
        universe.retain(|alias| !alias.is_empty());
        universe.dedup();
        for first in &universe {
            for second in &universe {
                for third in &universe {
                    let mut aliases = PathAliases::default();
                    let mut earlier = Vec::new();
                    for alias in [first, second, third] {
                        let expected = !collides_quadratic(&earlier, alias);
                        assert_eq!(
                            aliases.insert(alias.clone()),
                            expected,
                            "{alias} after {earlier:?}"
                        );
                        if expected {
                            earlier.push(alias.clone());
                        }
                    }
                }
            }
        }
    }

    #[test]
    fn checks_a_bundle_at_the_file_limit() {
        let names = (1..MAX_FILES)
            .map(|index| format!("d{index:05}/s/f.md"))
            .collect::<Vec<_>>();
        let mut entries = vec![("SKILL.md", false, &b"x"[..])];
        entries.extend(names.iter().map(|name| (name.as_str(), false, &b""[..])));
        assert_eq!(parse_bundle(&bundle(&entries)).unwrap().len(), MAX_FILES);
        // The last path collides with the directory of the second.
        entries.truncate(MAX_FILES - 2);
        entries.extend([("Z/x", false, &b""[..]), ("z", false, &b""[..])]);
        entries.sort_by_key(|(path, _, _)| *path);
        assert_eq!(entries.len(), MAX_FILES);
        assert_eq!(entries[1].0, "Z/x");
        assert_eq!(entries[MAX_FILES - 1].0, "z");
        let error = parse_bundle(&bundle(&entries)).err().unwrap();
        assert_eq!(error.code(), ErrorCode::BundlePathCollision);
    }
}
