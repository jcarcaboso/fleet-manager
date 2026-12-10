//! Where the Agent lets each content Target write. The Server names a Target
//! and sends its path; the Agent checks both against its own tables (the AI
//! client table in `ai_client` for the clients' Targets), so a
//! compromised Server cannot direct a write to any file below home, such as
//! `~/.ssh/authorized_keys` or a service unit that would run its code.

use anyhow::{Result, bail};
use std::path::{Component, Path};

/// Locations below home a configurable Target may not be at, under or above:
/// credentials, shell start-up files, places a session or service manager runs
/// files from, and the Agent's own state. Compared without regard to case, as
/// the default macOS file system does. The Target's last component must also be
/// `skills`, so a Skill name never completes some other directory a program
/// runs files from, such as `~/.cargo/bin`. Vim and Neovim load every package
/// below `pack/*/start`, so a Skill named `start` in `~/.vim/pack/skills`
/// would run at editor start; their trees, including Vim's XDG directory
/// `~/.config/vim`, are protected whole.
///
/// The Server mirrors this list to warn about a `skills.path` Agents refuse
/// (`GitSourceScanner`); keep the two in step.
const PROTECTED: [&str; 34] = [
    ".ssh",
    ".gnupg",
    ".config/containers",
    ".config/systemd",
    ".config/autostart",
    ".config/environment.d",
    ".config/fish",
    ".config/nvim",
    ".config/vim",
    ".local/bin",
    ".local/share/nvim",
    ".local/share/systemd",
    ".local/state/fleet-agent",
    "Library/LaunchAgents",
    "Library/LaunchDaemons",
    "bin",
    ".vim",
    ".bashrc",
    ".bashrc.d",
    ".bash_profile",
    ".bash_login",
    ".bash_logout",
    ".cshrc",
    ".tcshrc",
    ".kshrc",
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
    skills_path(target_name).is_some()
}

/// The directory below home of a Skills Target, `Some(None)` for the shared
/// Target, whose path the Operator sets with `skills.path` in fleet.yml, and
/// `None` for a Target that is not a Skills Target. The AI clients' own Skills
/// Targets are at the directories `ai_client` has for them.
fn skills_path(target_name: &str) -> Option<Option<&'static str>> {
    if target_name == "skills" {
        return Some(None);
    }
    target_name
        .strip_prefix("skills/")
        .and_then(crate::ai_client::skills_path)
        .map(Some)
}

/// Accepts a managed-file Target only at the directory and file name this
/// Agent has for it: the agent file of an AI client (`agent-file/<client>`).
pub fn check_managed_file(target_name: &str, path: &str, file_name: &str) -> Result<()> {
    let expected = target_name
        .strip_prefix("agent-file/")
        .and_then(crate::ai_client::agent_file);
    if expected != Some((path, file_name)) {
        bail!("managed file is not one this Agent writes");
    }
    Ok(())
}

/// Accepts a Skills Target at its fixed directory, or, for the configurable
/// one, at a directory named `skills` that does not overlap a protected
/// location.
pub fn check_skills(target_name: &str, path: &str) -> Result<()> {
    match skills_path(target_name) {
        Some(Some(fixed)) if fixed == path => Ok(()),
        Some(None)
            if Path::new(path).file_name() == Some("skills".as_ref()) && !protected(path) =>
        {
            Ok(())
        }
        Some(_) => bail!("Skills Target path is not one this Agent writes"),
        None => bail!("unsupported Target descriptor"),
    }
}

/// Whether `path` is at, under or above a protected location. A path that is
/// not plain relative ASCII names is treated as protected: a case-insensitive
/// file system may fold a non-ASCII name onto a protected one, and a name with
/// a control character, such as a newline from a YAML block scalar, is never
/// the directory its author meant.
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
            Component::Normal(name) => name
                .to_str()
                .filter(|name| name.is_ascii() && !name.bytes().any(|b| b.is_ascii_control()))
                .map(str::to_ascii_lowercase),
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
        for (name, path, file) in [
            ("agent-file/codex", ".codex", "AGENTS.md"),
            ("agent-file/opencode", ".config/opencode", "AGENTS.md"),
            ("agent-file/claude", ".claude", "CLAUDE.md"),
            ("agent-file/antigravity", ".gemini", "GEMINI.md"),
        ] {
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
            ".codex/skills",
        ] {
            check_skills("skills", path).unwrap();
        }
        for path in [
            ".ssh",
            ".SSH/keys",
            ".ssh/skills",
            ".config/systemd/user",
            ".config/systemd/user/skills",
            // Podman Quadlet scans its directory recursively.
            ".config/containers/systemd/skills",
            ".Config/Containers/skills",
            // Above a protected location: a Skill named `systemd` would land in it.
            ".config",
            "Library",
            "library/launchagents",
            ".local/bin",
            ".local/state/fleet-agent/bundles",
            ".bashrc",
            ".kshrc/skills",
            ".cshrc/skills",
            ".tcshrc/skills",
            // A Skill name would complete a directory a program runs files from.
            ".cargo",
            ".config/plasma-workspace",
            ".config/nvim",
            ".vim",
            ".local/share/dbus-1",
            // Vim and Neovim run every package below `pack/*/start`.
            ".vim/pack/skills",
            ".config/nvim/pack/skills",
            ".config/vim/pack/skills",
            ".local/share/nvim/site/pack/skills",
            ".VIM/pack/skills",
            ".agents/skills/x",
            ".agents/Skills",
            // A case-insensitive file system may fold non-ASCII names.
            ".\u{17f}sh/skills",
            // Control characters, as an older Server may send from a YAML
            // block scalar (`path: |`) or a quoted escape.
            ".agents/skills\n",
            ".agents\n/skills",
            ".age\tnts/skills",
            ".agents\r/skills",
            ".agents\u{1}/skills",
            ".agents\u{7f}/skills",
            ".agents\u{85}/skills",
            ".agents\u{2028}/skills",
            "./.ssh",
            "a/../.ssh",
            "/etc",
            "",
        ] {
            assert!(check_skills("skills", path).is_err(), "{path:?}");
        }
    }
}
