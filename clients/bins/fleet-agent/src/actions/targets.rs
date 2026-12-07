//! Where the Agent lets each content Target write. The Server names a Target
//! and sends its path; the Agent checks both against this table, so a
//! compromised Server cannot direct a write to any file below home, such as
//! `~/.ssh/authorized_keys` or a service unit that would run its code.

use anyhow::{Result, bail};
use std::path::{Component, Path};

/// Managed-file Targets: name, directory below home and file name. The
/// Server publishes exactly these (`SourceTargetPublishers.AgentClients`).
const MANAGED_FILES: [(&str, &str, &str); 4] = [
    ("agent-file/codex", ".codex", "AGENTS.md"),
    ("agent-file/opencode", ".config/opencode", "AGENTS.md"),
    ("agent-file/claude", ".claude", "CLAUDE.md"),
    ("agent-file/antigravity", ".gemini", "GEMINI.md"),
];

/// Skills Targets and their directory below home. `None` is the shared
/// Target, whose path the Operator sets with `skills.path` in fleet.yml.
const SKILLS: [(&str, Option<&str>); 3] = [
    ("skills", None),
    ("skills/claude", Some(".claude/skills")),
    ("skills/antigravity", Some(".gemini/config/skills")),
];

/// Locations below home a configurable Target may not be at, under or above:
/// credentials, shell start-up files, places a session or service manager runs
/// files from, and the Agent's own state. Compared without regard to case, as
/// the default macOS file system does.
const PROTECTED: [&str; 26] = [
    ".ssh",
    ".gnupg",
    ".config/systemd",
    ".config/autostart",
    ".config/environment.d",
    ".config/fish",
    ".local/bin",
    ".local/share/systemd",
    ".local/state/fleet-agent",
    "Library/LaunchAgents",
    "Library/LaunchDaemons",
    "bin",
    ".bashrc",
    ".bashrc.d",
    ".bash_profile",
    ".bash_login",
    ".bash_logout",
    ".profile",
    ".zshrc",
    ".zshenv",
    ".zprofile",
    ".zlogin",
    ".zlogout",
    ".pam_environment",
    ".xprofile",
    ".xsessionrc",
];

pub fn is_skills(target_name: &str) -> bool {
    SKILLS.iter().any(|(name, _)| *name == target_name)
}

/// Accepts a managed-file Target only at the directory and file name this
/// Agent has for it.
pub fn check_managed_file(target_name: &str, path: &str, file_name: &str) -> Result<()> {
    if !MANAGED_FILES.contains(&(target_name, path, file_name)) {
        bail!("managed file is not one this Agent writes");
    }
    Ok(())
}

/// Accepts a Skills Target at its fixed directory, or, for the configurable
/// one, anywhere that does not overlap a protected location.
pub fn check_skills(target_name: &str, path: &str) -> Result<()> {
    match SKILLS.iter().find(|(name, _)| *name == target_name) {
        Some((_, Some(fixed))) if *fixed == path => Ok(()),
        Some((_, None)) if !protected(path) => Ok(()),
        Some(_) => bail!("Skills Target path is not one this Agent writes"),
        None => bail!("unsupported Target descriptor"),
    }
}

/// Whether `path` is at, under or above a protected location. A path that is
/// not plain relative names is treated as protected.
fn protected(path: &str) -> bool {
    let Some(target) = lowercase_components(Path::new(path)) else {
        return true;
    };
    PROTECTED.iter().any(|location| {
        let location = lowercase_components(Path::new(location)).unwrap();
        target.starts_with(&location) || location.starts_with(&target)
    })
}

fn lowercase_components(path: &Path) -> Option<Vec<String>> {
    let components = path
        .components()
        .map(|component| match component {
            Component::Normal(name) => name.to_str().map(str::to_ascii_lowercase),
            _ => None,
        })
        .collect::<Option<Vec<_>>>()?;
    (!components.is_empty()).then_some(components)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn managed_files_are_accepted_only_where_the_server_publishes_them() {
        for (name, path, file) in MANAGED_FILES {
            check_managed_file(name, path, file).unwrap();
        }
        for (name, path, file) in [
            ("agent-file/codex", ".ssh", "authorized_keys"),
            ("agent-file/codex", ".codex", "config.toml"),
            ("agent-file/codex", ".claude", "CLAUDE.md"),
            ("agent-file/claude", ".config/systemd/user", "CLAUDE.md"),
            ("agent-file/other", ".other", "AGENTS.md"),
        ] {
            assert!(
                check_managed_file(name, path, file).is_err(),
                "{name} {path} {file}"
            );
        }
    }

    #[test]
    fn fixed_skills_targets_accept_only_their_directory() {
        check_skills("skills/claude", ".claude/skills").unwrap();
        check_skills("skills/antigravity", ".gemini/config/skills").unwrap();
        assert!(check_skills("skills/claude", ".agents/skills").is_err());
        assert!(check_skills("skills/antigravity", ".ssh").is_err());
        assert!(check_skills("skills/other", ".agents/skills").is_err());
    }

    #[test]
    fn the_configurable_skills_target_refuses_protected_locations() {
        for path in [
            ".agents/skills",
            ".claude/skills",
            "skills",
            ".config/skills",
        ] {
            check_skills("skills", path).unwrap();
        }
        for path in [
            ".ssh",
            ".SSH/keys",
            ".config/systemd/user",
            // Above a protected location: a Skill named `systemd` would land in it.
            ".config",
            "Library",
            "library/launchagents",
            ".local/bin",
            ".local/state/fleet-agent/bundles",
            ".bashrc",
            "./.ssh",
            "a/../.ssh",
            "/etc",
            "",
        ] {
            assert!(check_skills("skills", path).is_err(), "{path}");
        }
    }
}
