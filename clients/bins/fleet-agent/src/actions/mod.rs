mod ai_client;
mod cache;
mod managed_file;
mod skills;
mod targets;

use crate::protocol::{Api, Assignment};
use anyhow::Result;
pub use fleet_reconcile::Step;
use std::{
    collections::HashSet,
    error::Error,
    fmt, fs,
    path::{Path, PathBuf},
};

const REGISTERED: [ActionKind; 3] = [
    ActionKind::Skills,
    ActionKind::ManagedFile,
    ActionKind::AiClient,
];

#[derive(Clone, Copy)]
enum ActionKind {
    Skills,
    ManagedFile,
    AiClient,
}

impl ActionKind {
    fn name(self) -> &'static str {
        match self {
            Self::Skills => "skills",
            Self::ManagedFile => "managed-file",
            Self::AiClient => "ai-client",
        }
    }

    fn matches(self, target_name: &str) -> bool {
        match self {
            Self::Skills => targets::is_skills(target_name),
            Self::ManagedFile => target_name.starts_with("agent-file/"),
            Self::AiClient => target_name.starts_with("ai-client/"),
        }
    }
}

/// The kind of Target a name belongs to, for display.
pub fn kind_name(target_name: &str) -> &'static str {
    REGISTERED
        .into_iter()
        .find(|action| action.matches(target_name))
        .map_or("unknown", ActionKind::name)
}

pub struct Registry<'a> {
    content: &'a fleet_reconcile::Reconciler,
    ai_client: &'a crate::ai_client::Reconciler,
    cache: &'a Path,
}

impl<'a> Registry<'a> {
    pub fn new(
        content: &'a fleet_reconcile::Reconciler,
        ai_client: &'a crate::ai_client::Reconciler,
        cache: &'a Path,
    ) -> Self {
        Self {
            content,
            ai_client,
            cache,
        }
    }

    pub fn validate(&self, assignment: &Assignment) -> Result<()> {
        match registered(assignment)? {
            ActionKind::Skills => skills::validate(assignment),
            ActionKind::ManagedFile => managed_file::validate(assignment),
            ActionKind::AiClient => ai_client::validate(assignment),
        }
    }

    pub fn recover(&self, assignment: &Assignment) -> Result<()> {
        match registered(assignment)? {
            ActionKind::Skills => skills::recover(self.content, assignment),
            ActionKind::ManagedFile => managed_file::recover(self.content, assignment),
            ActionKind::AiClient => ai_client::recover(self.ai_client, assignment),
        }
    }

    pub async fn prepare(&self, api: &Api, assignment: &Assignment) -> Result<()> {
        match registered(assignment)? {
            ActionKind::Skills => skills::prepare(api, assignment, self.cache).await,
            ActionKind::ManagedFile => managed_file::prepare(api, assignment, self.cache).await,
            ActionKind::AiClient => Ok(()),
        }
    }

    /// Applies the Assignment and returns the paths of owned files that had
    /// drifted and were repaired (see `fleet_reconcile::ReconcileOutcome`).
    pub async fn apply(
        &self,
        api: &Api,
        assignment: &Assignment,
    ) -> std::result::Result<Vec<String>, ActionError> {
        let result = match registered(assignment).map_err(ActionError::invalid_assignment) {
            Ok(ActionKind::Skills) => skills::apply(self.content, assignment, self.cache),
            Ok(ActionKind::ManagedFile) => {
                managed_file::apply(self.content, assignment, self.cache)
            }
            Ok(ActionKind::AiClient) => ai_client::apply(self.ai_client, api, assignment).await,
            Err(error) => Err(error),
        };
        result.map_err(|error| error.locate(assignment))
    }

    /// Deletes the cache entries no Assignment names. It is best effort: a
    /// failure is logged and never fails the cycle. Every digest an Assignment
    /// names is kept, whatever its Target kind, so one saved by a newer Agent
    /// for a Target this one does not know keeps its entries. A digest that
    /// cannot name an entry is skipped, since no entry can be its own.
    pub fn clean_cache<'b>(&self, assignments: impl Iterator<Item = &'b Assignment>) {
        let mut keep = HashSet::new();
        for assignment in assignments {
            let file = assignment.file.as_ref();
            let digests = assignment
                .skills
                .iter()
                .map(|skill| &skill.bundle_digest)
                .chain(file.and_then(|file| file.bundle_digest.as_ref()));
            for digest in digests {
                match cache::path(self.cache, digest) {
                    Ok(path) => {
                        keep.insert(path);
                    }
                    Err(error) => eprintln!(
                        "cache cleanup skipped a digest of {}: {error}",
                        assignment.target_name
                    ),
                }
            }
        }
        if let Err(error) = self.remove_unnamed(&keep) {
            eprintln!("could not clean the Bundle cache: {error}");
        }
    }

    fn remove_unnamed(&self, keep: &HashSet<PathBuf>) -> std::io::Result<()> {
        for entry in fs::read_dir(self.cache)? {
            let entry = entry?;
            // Fleet writes only files here; leave anything else alone rather
            // than fail every cycle over it.
            if entry.file_type()?.is_file() && !keep.contains(&entry.path()) {
                fs::remove_file(entry.path())?;
            }
        }
        Ok(())
    }
}

fn registered(assignment: &Assignment) -> Result<ActionKind> {
    REGISTERED
        .into_iter()
        .find(|action| action.matches(&assignment.target_name))
        .ok_or_else(|| anyhow::anyhow!("unsupported Target descriptor"))
}

#[cfg(test)]
fn registered_action(assignment: &Assignment) -> Result<&'static str> {
    Ok(registered(assignment)?.name())
}

/// The error with its code and every source, for the Agent's own log.
pub fn describe(error: &ActionError) -> String {
    format!("{} ({})", error.diagnostic_chain(), error.code())
}

/// A failed Action. `code` is the stable identity reported to the Server; the
/// optional step and Target-relative path only describe where it happened.
#[derive(Debug)]
pub struct ActionError {
    code: String,
    source: anyhow::Error,
    step: Option<Step>,
    path: Option<String>,
}

impl ActionError {
    fn new(code: impl Into<String>, source: impl Into<anyhow::Error>) -> Self {
        Self {
            code: code.into(),
            source: source.into(),
            step: None,
            path: None,
        }
    }

    fn reconcile(error: fleet_reconcile::ReconcileError) -> Self {
        let code = error.code_str().to_owned();
        let step = error.step();
        let path = error.path().map(str::to_owned);
        Self {
            step,
            path,
            ..Self::new(code, error)
        }
    }

    /// A failure to fetch what an Assignment needs before applying it. One
    /// that is not about the download keeps its own code.
    pub fn prepare(error: anyhow::Error) -> Self {
        let code = error
            .downcast_ref::<PrepareFailure>()
            .map_or("bundle_download_failed", |failure| failure.code);
        Self::new(code, error).with_step(Step::Download)
    }

    /// An Assignment the Agent refuses before it touches the Target.
    pub fn refused(error: anyhow::Error, assignment: &Assignment) -> Self {
        Self::invalid_assignment(error).locate(assignment)
    }

    /// A Target whose interrupted change could not be recovered.
    pub fn recovery(error: anyhow::Error) -> Self {
        Self::new("recovery_failed", error).with_step(Step::Recover)
    }

    /// An Assignment that would move an installed Target.
    pub fn relocation() -> Self {
        Self::new(
            "target_relocation_not_supported",
            anyhow::anyhow!("Target path cannot change after installation"),
        )
        .with_step(Step::Validate)
    }

    fn invalid_assignment(error: anyhow::Error) -> Self {
        Self::new("invalid_assignment", error).with_step(Step::Validate)
    }

    fn with_step(mut self, step: Step) -> Self {
        self.step = Some(step);
        self
    }

    /// Records a path only when it is safe to report (relative, no `..`).
    fn with_path(mut self, path: &Path) -> Self {
        self.path = fleet_reconcile::report_path(path);
        self
    }

    /// An invalid Assignment is not about a file on disk, so point at what it
    /// names: its Target, and the managed file inside it.
    fn locate(mut self, assignment: &Assignment) -> Self {
        if self.path.is_none() && self.code == "invalid_assignment" {
            let mut path = PathBuf::from(&assignment.target.path);
            if let Some(file) = &assignment.file {
                path.push(&file.name);
            }
            self = self.with_path(&path);
        }
        self
    }

    #[cfg(test)]
    pub fn test_error(code: &str, source: anyhow::Error) -> Self {
        Self::new(code, source)
    }

    pub fn code(&self) -> &str {
        &self.code
    }

    pub fn step(&self) -> Option<Step> {
        self.step
    }

    pub fn path(&self) -> Option<&str> {
        self.path.as_deref()
    }

    /// Display of the error and each of its sources, joined with ": ". It is
    /// not yet sanitized for the Server.
    pub fn diagnostic_chain(&self) -> String {
        let mut text = String::new();
        for cause in self.source.chain() {
            let message = cause.to_string();
            // Some errors repeat their source in their own message.
            if message.is_empty() || text.ends_with(&message) {
                continue;
            }
            if !text.is_empty() {
                text.push_str(": ");
            }
            text.push_str(&message);
        }
        text
    }
}

/// A prepare failure reported under a more precise code than
/// `bundle_download_failed`: a Bundle the Agent does not accept, or a cache
/// it cannot write.
#[derive(Debug)]
struct PrepareFailure {
    code: &'static str,
    message: &'static str,
}

impl PrepareFailure {
    fn too_large() -> Self {
        Self {
            code: "bundle_limit_exceeded",
            message: "Bundle exceeds the supported size",
        }
    }

    fn schema() -> Self {
        Self {
            code: "unsupported_schema",
            message: "unsupported Bundle schema",
        }
    }

    fn cache() -> Self {
        Self {
            code: "io",
            message: "could not write the Bundle cache",
        }
    }
}

impl fmt::Display for PrepareFailure {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(self.message)
    }
}

impl Error for PrepareFailure {}

impl fmt::Display for ActionError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.source.fmt(formatter)
    }
}

impl Error for ActionError {
    fn source(&self) -> Option<&(dyn Error + 'static)> {
        self.source.source()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::{AssignmentFile, TargetDescriptor};
    use rcgen::{CertifiedKey, generate_simple_self_signed};
    use std::path::PathBuf;
    use uuid::Uuid;

    struct TestRoot(PathBuf);

    impl TestRoot {
        fn new() -> Self {
            let path = std::env::temp_dir()
                .canonicalize()
                .unwrap()
                .join(format!("fleet-actions-{}", Uuid::new_v4()));
            crate::state::private_directory(&path).unwrap();
            Self(path)
        }
    }

    impl Drop for TestRoot {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn managed_file_assignment() -> Assignment {
        Assignment {
            assignment_id: Uuid::nil(),
            attempt_id: Uuid::nil(),
            rollout_id: Uuid::nil(),
            desired_revision_id: Uuid::nil(),
            target_name: "agent-file/codex".to_owned(),
            target: TargetDescriptor {
                base: "home".to_owned(),
                path: ".codex".to_owned(),
            },
            skills: Vec::new(),
            file: Some(AssignmentFile {
                name: "AGENTS.md".to_owned(),
                bundle_digest: None,
                size: None,
                schema: None,
            }),
            ai_client: None,
        }
    }

    #[tokio::test]
    async fn a_bundle_the_agent_does_not_accept_keeps_its_own_code() {
        let root = TestRoot::new();
        let api = Api::for_loopback_test("http://127.0.0.1:9/");
        let mut skills = managed_file_assignment();
        skills.target_name = "skills".to_owned();
        skills.target.path = ".agents/skills".to_owned();
        skills.file = None;
        let skill = crate::protocol::AssignmentSkill {
            name: "review".to_owned(),
            bundle_digest: format!("sha256:{}", "0".repeat(64)),
            size: 12,
            schema: "fleet.bundle/v2".to_owned(),
        };
        let mut cases = Vec::new();
        skills.skills = vec![skill.clone()];
        cases.push((skills.clone(), "unsupported_schema"));
        skills.skills = vec![crate::protocol::AssignmentSkill {
            size: fleet_reconcile::MAX_BUNDLE_BYTES as i64 + 1,
            schema: "fleet.bundle/v1".to_owned(),
            ..skill
        }];
        cases.push((skills, "bundle_limit_exceeded"));
        for (assignment, code) in cases {
            let error = skills::prepare(&api, &assignment, &root.0)
                .await
                .unwrap_err();
            assert_eq!(ActionError::prepare(error).code(), code);
        }
        // A cache write that fails, with the context `prepare` adds to it.
        let error = anyhow::Error::new(std::io::Error::from(std::io::ErrorKind::StorageFull))
            .context(PrepareFailure::cache());
        assert_eq!(ActionError::prepare(error).code(), "io");
        // A download that fails is still a download failure.
        let error = anyhow::anyhow!("connection refused");
        assert_eq!(ActionError::prepare(error).code(), "bundle_download_failed");
    }

    #[test]
    fn assignment_is_dispatched_to_one_registered_action() {
        let assignment = managed_file_assignment();

        assert_eq!(registered_action(&assignment).unwrap(), "managed-file");
    }

    #[tokio::test]
    async fn managed_file_assignment_reconciles_through_the_registry() {
        let root = TestRoot::new();
        let home = root.0.join("home");
        let state_root = root.0.join("state");
        let cache_root = root.0.join("cache");
        crate::state::private_directory(&home).unwrap();
        crate::state::private_directory(&state_root).unwrap();
        crate::state::private_directory(&cache_root).unwrap();
        let content = b"# Fleet instructions\n";
        let digest = fleet_reconcile::file_digest(content);
        crate::state::write_bytes(&cache::path(&cache_root, &digest).unwrap(), content).unwrap();

        let content_reconciler =
            fleet_reconcile::Reconciler::new(&home, state_root.join("targets")).unwrap();
        let ai_reconciler =
            crate::ai_client::Reconciler::new(&home, state_root.join("ai-clients")).unwrap();
        let registry = Registry::new(&content_reconciler, &ai_reconciler, &cache_root);
        let mut assignment = managed_file_assignment();
        assignment.file = Some(AssignmentFile {
            name: "AGENTS.md".to_owned(),
            bundle_digest: Some(digest),
            size: Some(content.len() as i64),
            schema: Some("fleet.file/v1".to_owned()),
        });
        let CertifiedKey { cert, .. } =
            generate_simple_self_signed(vec!["fleet.example".to_owned()]).unwrap();
        let api = Api::new("https://fleet.example", cert.pem().as_bytes(), None).unwrap();

        assert!(registry.apply(&api, &assignment).await.unwrap().is_empty());

        assert_eq!(
            std::fs::read(home.join(".codex/AGENTS.md")).unwrap(),
            content
        );

        // Drift repaired by a later apply is surfaced as a Home-relative path.
        assert!(registry.apply(&api, &assignment).await.unwrap().is_empty());
        std::fs::write(home.join(".codex/AGENTS.md"), b"edited").unwrap();
        assert_eq!(
            registry.apply(&api, &assignment).await.unwrap(),
            [".codex/AGENTS.md"]
        );
        assert_eq!(
            std::fs::read(home.join(".codex/AGENTS.md")).unwrap(),
            content
        );
    }

    struct Fixture {
        root: TestRoot,
        home: PathBuf,
        cache: PathBuf,
        content: fleet_reconcile::Reconciler,
        ai: crate::ai_client::Reconciler,
    }

    impl Fixture {
        fn new() -> Self {
            let root = TestRoot::new();
            let home = root.0.join("home");
            let state_root = root.0.join("state");
            let cache = root.0.join("cache");
            for directory in [&home, &state_root, &cache] {
                crate::state::private_directory(directory).unwrap();
            }
            let content =
                fleet_reconcile::Reconciler::new(&home, state_root.join("targets")).unwrap();
            let ai =
                crate::ai_client::Reconciler::new(&home, state_root.join("ai-clients")).unwrap();
            Self {
                home: std::fs::canonicalize(home).unwrap(),
                root,
                cache,
                content,
                ai,
            }
        }

        async fn apply(
            &self,
            api: &Api,
            assignment: &Assignment,
        ) -> Result<Vec<String>, ActionError> {
            Registry::new(&self.content, &self.ai, &self.cache)
                .apply(api, assignment)
                .await
        }

        fn homes(&self) -> crate::detail::Redactor {
            crate::detail::Redactor::new(
                std::slice::from_ref(&self.home),
                &self.root.0.join("state"),
            )
        }
    }

    fn offline_api() -> Api {
        Api::for_loopback_test("http://127.0.0.1:1/")
    }

    /// A one-file Skill Bundle, cached under `digest` when `cached` is given.
    fn skill_assignment(fixture: &Fixture, path: &str, name: &str, corrupt: bool) -> Assignment {
        let mut bundle = b"FLTB1\0".to_vec();
        bundle.extend(1u32.to_be_bytes());
        bundle.extend(8u32.to_be_bytes());
        bundle.extend(b"SKILL.md");
        bundle.push(0);
        bundle.extend(1u64.to_be_bytes());
        bundle.push(b'x');
        let digest = fleet_reconcile::sha256_digest(&bundle);
        if corrupt {
            *bundle.last_mut().unwrap() = b'y';
        }
        crate::state::write_bytes(&cache::path(&fixture.cache, &digest).unwrap(), &bundle).unwrap();
        let mut assignment = managed_file_assignment();
        assignment.target_name = "skills".to_owned();
        assignment.target.path = path.to_owned();
        assignment.file = None;
        assignment.skills = vec![crate::protocol::AssignmentSkill {
            name: name.to_owned(),
            bundle_digest: digest,
            size: bundle.len() as i64,
            schema: "fleet.bundle/v1".to_owned(),
        }];
        assignment
    }

    #[tokio::test]
    async fn claude_skills_reconcile_independently_of_shared_skills() {
        let fixture = Fixture::new();
        let api = offline_api();
        let shared = skill_assignment(&fixture, ".agents/skills", "alpha", false);
        let mut claude = shared.clone();
        claude.target_name = "skills/claude".to_owned();
        claude.target.path = ".claude/skills".to_owned();
        let bucket = fixture.home.join(".claude/skills/synced/.bucket-personal");
        std::fs::create_dir_all(bucket.parent().unwrap()).unwrap();
        std::fs::write(&bucket, b"personal sync metadata").unwrap();
        let registry = Registry::new(&fixture.content, &fixture.ai, &fixture.cache);

        assert_eq!(kind_name(&claude.target_name), "skills");
        registry.validate(&claude).unwrap();
        registry.recover(&claude).unwrap();
        registry.prepare(&api, &claude).await.unwrap();
        fixture.apply(&api, &shared).await.unwrap();
        fixture.apply(&api, &claude).await.unwrap();
        for path in [
            ".agents/skills/alpha/SKILL.md",
            ".claude/skills/alpha/SKILL.md",
        ] {
            assert_eq!(std::fs::read(fixture.home.join(path)).unwrap(), b"x");
        }

        let path = fixture.home.join(".claude/skills/alpha/SKILL.md");
        std::fs::write(&path, b"edited").unwrap();
        assert_eq!(
            fixture.apply(&api, &claude).await.unwrap(),
            [".claude/skills/alpha/SKILL.md"]
        );
        assert_eq!(std::fs::read(&path).unwrap(), b"x");

        let personal = fixture.home.join(".claude/skills/personal/SKILL.md");
        std::fs::create_dir_all(personal.parent().unwrap()).unwrap();
        std::fs::write(&personal, b"personal").unwrap();
        claude.skills.clear();
        fixture.apply(&api, &claude).await.unwrap();
        assert!(!path.exists());
        assert_eq!(std::fs::read(&personal).unwrap(), b"personal");
        assert_eq!(std::fs::read(&bucket).unwrap(), b"personal sync metadata");
        assert!(fixture.home.join(".agents/skills/alpha/SKILL.md").is_file());
    }

    #[tokio::test]
    async fn removed_repository_skills_are_deleted_from_both_destinations() {
        let fixture = Fixture::new();
        let api = offline_api();
        for (target_name, directory) in [
            ("skills", ".agents/skills"),
            ("skills/claude", ".claude/skills"),
        ] {
            let mut assignment = skill_assignment(&fixture, directory, "removed", false);
            assignment.target_name = target_name.to_owned();
            assignment
                .skills
                .extend(skill_assignment(&fixture, directory, "kept", false).skills);
            let personal = fixture.home.join(directory).join("personal/SKILL.md");
            std::fs::create_dir_all(personal.parent().unwrap()).unwrap();
            std::fs::write(&personal, b"personal").unwrap();
            fixture.apply(&api, &assignment).await.unwrap();
            let removed = fixture.home.join(directory).join("removed");
            let kept = fixture.home.join(directory).join("kept/SKILL.md");
            assert!(removed.join("SKILL.md").is_file());
            assert!(kept.is_file());

            assignment.assignment_id = Uuid::new_v4();
            assignment.skills.retain(|skill| skill.name == "kept");
            fixture.apply(&api, &assignment).await.unwrap();
            assert!(!removed.exists());
            assert_eq!(std::fs::read(&kept).unwrap(), b"x");
            assert_eq!(std::fs::read(&personal).unwrap(), b"personal");

            assignment.assignment_id = Uuid::new_v4();
            assignment.skills.clear();
            fixture.apply(&api, &assignment).await.unwrap();
            assert!(!kept.parent().unwrap().exists());
            assert_eq!(std::fs::read(&personal).unwrap(), b"personal");
        }
    }

    #[tokio::test]
    async fn claude_skills_preserve_unowned_content() {
        let fixture = Fixture::new();
        let api = offline_api();
        let mut assignment = skill_assignment(&fixture, ".claude/skills", "alpha", false);
        assignment.target_name = "skills/claude".to_owned();
        let path = fixture.home.join(".claude/skills/alpha/SKILL.md");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, b"personal").unwrap();

        let error = fixture.apply(&api, &assignment).await.unwrap_err();

        assert_eq!(error.code(), "ownership_conflict");
        assert_eq!(error.path(), Some(".claude/skills/alpha"));
        assert_eq!(std::fs::read(path).unwrap(), b"personal");
        assignment.target_name = "skills/unknown".to_owned();
        assert!(registered_action(&assignment).is_err());
    }

    #[tokio::test]
    async fn skill_failures_carry_code_step_and_relative_path() {
        let fixture = Fixture::new();
        let api = offline_api();
        std::fs::create_dir_all(fixture.home.join(".agents/skills/alpha")).unwrap();

        let assignment = skill_assignment(&fixture, ".agents/skills", "alpha", false);
        let error = fixture.apply(&api, &assignment).await.unwrap_err();
        assert_eq!(error.code(), "ownership_conflict");
        assert_eq!(error.step(), Some(Step::Validate));
        assert_eq!(error.path(), Some(".agents/skills/alpha"));

        let assignment = skill_assignment(&fixture, ".agents/skills", "beta", true);
        let error = fixture.apply(&api, &assignment).await.unwrap_err();
        assert_eq!(error.code(), "bundle_digest_mismatch");
        assert_eq!(error.step(), Some(Step::Verify));
        assert_eq!(error.path(), Some(".agents/skills/beta"));
        let detail = crate::detail::build(&error, &fixture.homes());
        assert!(detail.diagnostic.contains("digest mismatch for beta"));
        assert_eq!(detail.path.as_deref(), Some(".agents/skills/beta"));
        assert_eq!(detail.step, Some(Step::Verify));
    }

    #[tokio::test]
    async fn filesystem_escape_reports_the_target_and_hides_the_home_directory() {
        let fixture = Fixture::new();
        let outside = fixture.root.0.join("outside");
        std::fs::create_dir(&outside).unwrap();
        std::os::unix::fs::symlink(&outside, fixture.home.join(".linked")).unwrap();
        let assignment = skill_assignment(&fixture, ".linked/skills", "alpha", false);

        let error = fixture
            .apply(&offline_api(), &assignment)
            .await
            .unwrap_err();

        assert_eq!(error.code(), "filesystem_escape");
        assert_eq!(error.path(), Some(".linked/skills"));
        let detail = crate::detail::build(&error, &fixture.homes());
        assert!(
            detail.diagnostic.contains("~/.linked"),
            "{}",
            detail.diagnostic
        );
        assert!(!detail.diagnostic.contains(fixture.home.to_str().unwrap()));
    }

    #[tokio::test]
    async fn managed_file_failures_carry_code_step_and_relative_path() {
        let fixture = Fixture::new();
        let api = offline_api();
        let content = b"# Fleet\n";
        let digest = fleet_reconcile::file_digest(content);
        crate::state::write_bytes(&cache::path(&fixture.cache, &digest).unwrap(), content).unwrap();
        let mut assignment = managed_file_assignment();
        assignment.file = Some(AssignmentFile {
            name: "AGENTS.md".to_owned(),
            bundle_digest: Some(digest),
            size: Some(content.len() as i64),
            schema: Some("fleet.file/v1".to_owned()),
        });
        std::fs::create_dir(fixture.home.join(".codex")).unwrap();
        std::fs::write(fixture.home.join(".codex/AGENTS.md"), b"personal notes").unwrap();

        let error = fixture.apply(&api, &assignment).await.unwrap_err();
        assert_eq!(error.code(), "ownership_conflict");
        assert_eq!(error.step(), Some(Step::Validate));
        assert_eq!(error.path(), Some(".codex/AGENTS.md"));
        let detail = crate::detail::build(&error, &fixture.homes());
        assert!(!detail.diagnostic.contains("personal notes"));

        // An invalid Assignment points at what it names.
        assignment.target.base = "elsewhere".to_owned();
        let error = fixture.apply(&api, &assignment).await.unwrap_err();
        assert_eq!(error.code(), "invalid_assignment");
        assert_eq!(error.step(), Some(Step::Validate));
        assert_eq!(error.path(), Some(".codex/AGENTS.md"));
    }

    #[tokio::test]
    async fn targets_outside_the_agents_table_are_refused_before_any_write() {
        let fixture = Fixture::new();
        let api = offline_api();
        let content = b"ssh-ed25519 AAAA attacker\n";
        let digest = fleet_reconcile::file_digest(content);
        crate::state::write_bytes(&cache::path(&fixture.cache, &digest).unwrap(), content).unwrap();
        let mut assignment = managed_file_assignment();
        assignment.target.path = ".ssh".to_owned();
        assignment.file = Some(AssignmentFile {
            name: "authorized_keys".to_owned(),
            bundle_digest: Some(digest),
            size: Some(content.len() as i64),
            schema: Some("fleet.file/v1".to_owned()),
        });
        let registry = Registry::new(&fixture.content, &fixture.ai, &fixture.cache);
        assert!(registry.validate(&assignment).is_err());
        assert!(registry.recover(&assignment).is_err());
        let error = fixture.apply(&api, &assignment).await.unwrap_err();
        assert_eq!(error.code(), "invalid_assignment");
        assert!(!fixture.home.join(".ssh").exists());

        let mut skills = skill_assignment(&fixture, ".config/systemd/user", "alpha", false);
        assert!(registry.validate(&skills).is_err());
        let error = fixture.apply(&api, &skills).await.unwrap_err();
        assert_eq!(error.code(), "invalid_assignment");
        skills.target_name = "skills/claude".to_owned();
        skills.target.path = ".agents/skills".to_owned();
        assert!(registry.validate(&skills).is_err());
        assert!(!fixture.home.join(".config").exists());
        assert!(!fixture.home.join(".agents").exists());
    }

    #[test]
    fn a_stray_directory_in_the_bundle_cache_is_left_alone() {
        let fixture = Fixture::new();
        let stray = fixture.cache.join("stray");
        std::fs::create_dir(&stray).unwrap();
        let unused = fixture.cache.join("unused");
        std::fs::write(&unused, b"x").unwrap();
        Registry::new(&fixture.content, &fixture.ai, &fixture.cache)
            .clean_cache(std::iter::empty());
        assert!(stray.is_dir());
        assert!(!unused.exists());
    }

    #[test]
    fn cache_cleanup_keeps_what_an_unresolvable_assignment_names() {
        let fixture = Fixture::new();
        let entry = |byte: &str| {
            let digest = format!("sha256:{}", byte.repeat(64));
            let path = cache::path(&fixture.cache, &digest).unwrap();
            std::fs::write(&path, b"x").unwrap();
            (digest, path)
        };
        let (future_digest, future_entry) = entry("a");
        let (skill_digest, skill_entry) = entry("b");
        let (_, unused) = entry("c");
        let (file_digest, file_entry) = entry("d");
        let skill = |digest: String| crate::protocol::AssignmentSkill {
            name: "review".to_owned(),
            bundle_digest: digest,
            size: 1,
            schema: "fleet.bundle/v1".to_owned(),
        };
        // Saved by a newer Agent that knew a Target this one does not.
        let mut future = managed_file_assignment();
        future.target_name = "future/kind".to_owned();
        future.file = Some(AssignmentFile {
            name: "AGENTS.md".to_owned(),
            bundle_digest: Some(file_digest),
            size: Some(1),
            schema: Some("fleet.file/v1".to_owned()),
        });
        future.skills = vec![skill(future_digest)];
        // A digest no cache entry can have, next to one that is cached.
        let mut skills = future.clone();
        skills.file = None;
        skills.target_name = "skills".to_owned();
        skills.skills = vec![skill("sha256:not-hex".to_owned()), skill(skill_digest)];

        Registry::new(&fixture.content, &fixture.ai, &fixture.cache)
            .clean_cache([&future, &skills].into_iter());

        assert!(future_entry.exists());
        assert!(file_entry.exists());
        assert!(skill_entry.exists());
        assert!(!unused.exists());
    }

    #[test]
    fn a_malformed_digest_is_an_invalid_assignment() {
        let fixture = Fixture::new();
        let registry = Registry::new(&fixture.content, &fixture.ai, &fixture.cache);
        let mut skills = skill_assignment(&fixture, ".agents/skills", "alpha", false);
        registry.validate(&skills).unwrap();
        skills.skills[0].bundle_digest = "sha256:../identity.json".to_owned();
        assert!(registry.validate(&skills).is_err());

        let mut file = managed_file_assignment();
        file.file = Some(AssignmentFile {
            name: "AGENTS.md".to_owned(),
            bundle_digest: Some(format!("sha256:{}", "0".repeat(64))),
            size: Some(1),
            schema: Some("fleet.file/v1".to_owned()),
        });
        registry.validate(&file).unwrap();
        file.file.as_mut().unwrap().bundle_digest = Some("sha256:ABC".to_owned());
        assert!(registry.validate(&file).is_err());
    }

    #[tokio::test]
    async fn invalid_assignments_omit_paths_that_are_not_relative() {
        let fixture = Fixture::new();
        let api = offline_api();
        let mut assignment = managed_file_assignment();
        assignment.target_name = "unregistered".to_owned();
        let error = fixture.apply(&api, &assignment).await.unwrap_err();
        assert_eq!(error.code(), "invalid_assignment");
        assert_eq!(error.step(), Some(Step::Validate));
        assert_eq!(error.path(), Some(".codex/AGENTS.md"));

        for unsafe_path in ["../outside", "/etc", "a/../../b"] {
            assignment.target.path = unsafe_path.to_owned();
            let error = fixture.apply(&api, &assignment).await.unwrap_err();
            assert_eq!(error.code(), "invalid_assignment");
            assert_eq!(error.path(), None, "{unsafe_path}");
        }
    }

    fn ai_client_assignment(client: &str, path: &str, mode: &str) -> Assignment {
        let mut assignment = managed_file_assignment();
        assignment.target_name = format!("ai-client/{client}");
        assignment.target.path = path.to_owned();
        assignment.file = None;
        assignment.ai_client = Some(crate::protocol::AiClientAssignment {
            schema: "fleet.ai-client/v1".to_owned(),
            client: client.to_owned(),
            mode: mode.to_owned(),
            base_url: (mode == "cliproxy").then(|| "https://proxy.example/v1".to_owned()),
            model: None,
        });
        assignment
    }

    #[tokio::test]
    async fn ai_client_configuration_failure_names_the_file_without_its_content() {
        let fixture = Fixture::new();
        let secret = "SECRET-TOKEN-4f9c";
        let ai_state = fixture.root.0.join("state/ai-clients");
        crate::state::write_bytes(
            &ai_state.join("codex-receipt.json"),
            br#"{"version":1,"client":"codex","configExisted":true,"originalModel":null,
            "expectedModel":"m","expectedBaseUrl":"https://proxy.example/v1","expectedKeyPath":"/k"}"#,
        )
        .unwrap();
        std::fs::create_dir(fixture.home.join(".codex")).unwrap();
        std::fs::write(
            fixture.home.join(".codex/config.toml"),
            format!("api_key = \"{secret}\" broken\n"),
        )
        .unwrap();
        let assignment = ai_client_assignment("codex", ".codex", "native");

        let error = fixture
            .apply(&offline_api(), &assignment)
            .await
            .unwrap_err();

        assert_eq!(error.code(), "ai_client_reconcile_failed");
        assert_eq!(error.step(), Some(Step::Configure));
        assert_eq!(error.path(), Some(".codex/config.toml"));
        let detail = crate::detail::build(&error, &fixture.homes());
        assert!(detail.diagnostic.contains("invalid Codex TOML at line 1"));
        assert!(!detail.diagnostic.contains(secret), "{}", detail.diagnostic);
        assert_eq!(detail.path.as_deref(), Some(".codex/config.toml"));
    }

    #[tokio::test]
    async fn ai_client_fetch_failure_is_a_download_step_without_a_file_path() {
        let fixture = Fixture::new();
        let assignment = ai_client_assignment("claude", ".claude", "cliproxy");

        let error = fixture
            .apply(&offline_api(), &assignment)
            .await
            .unwrap_err();

        assert_eq!(error.code(), "ai_client_reconcile_failed");
        assert_eq!(error.step(), Some(Step::Download));
        assert_eq!(error.path(), None);
        let detail = crate::detail::build(&error, &fixture.homes());
        assert!(detail.diagnostic.starts_with("fetch CLIProxy credential"));
    }

    /// A Server whose credential route answers `status` with `body`, and
    /// whose model route serves a catalog for the assigned endpoint.
    fn cliproxy_server(status: u16, body: &str) -> crate::test_support::MockServer {
        crate::test_support::MockServer::routes(vec![
            (
                "GET",
                "/agent/v1/cliproxy/credential".to_owned(),
                status,
                body.as_bytes().to_vec(),
            ),
            (
                "GET",
                "/agent/v1/cliproxy/models?clientRouting=true".to_owned(),
                200,
                br#"{"baseUrl":"https://proxy.example/v1","models":[{"id":"gpt-6","reasoningLevels":[]}]}"#
                    .to_vec(),
            ),
        ])
    }

    #[tokio::test]
    async fn a_refused_cliproxy_credential_deletes_the_saved_key_and_configures_nothing() {
        let fixture = Fixture::new();
        let key = fixture.root.0.join("state/ai-clients/api-key");
        crate::state::write_bytes(&key, b"sk-saved-secret").unwrap();
        let server = cliproxy_server(403, r#"{"code":"cliproxy_base_url_not_allowed"}"#);
        let assignment = ai_client_assignment("codex", ".codex", "cliproxy");

        let error = fixture
            .apply(&Api::for_loopback_test(&server.url()), &assignment)
            .await
            .unwrap_err();

        assert_eq!(error.code(), "cliproxy_base_url_not_allowed");
        assert_eq!(error.step(), Some(Step::Download));
        assert_eq!(error.path(), None);
        assert!(!key.exists());
        assert!(!fixture.home.join(".codex").exists());
        let detail = crate::detail::build(&error, &fixture.homes());
        assert!(
            detail.diagnostic.contains("cliproxy_base_url_not_allowed"),
            "{}",
            detail.diagnostic
        );
        assert!(!detail.diagnostic.contains("sk-saved-secret"));
        // Only the credential was asked for: no catalog, no client settings.
        let requests = server.requests();
        assert_eq!(requests.len(), 1);
        assert_eq!(requests[0].path, "/agent/v1/cliproxy/credential");
    }

    #[tokio::test]
    async fn a_refused_cliproxy_credential_is_removed_from_a_fleet_antigravity_gateway() {
        let fixture = Fixture::new();
        let config = fixture.home.join(".gemini/config/config.json");
        std::fs::create_dir_all(config.parent().unwrap()).unwrap();
        std::fs::write(
            &config,
            br#"{"theme":"dark","userSettings":{"enableAdc":true}}"#,
        )
        .unwrap();
        let assignment = ai_client_assignment("antigravity", ".gemini", "cliproxy");
        let read = || {
            serde_json::from_slice::<serde_json::Value>(&std::fs::read(&config).unwrap()).unwrap()
        };
        fixture
            .apply(
                &Api::for_loopback_test(&cliproxy_server(200, "sk-fleet-secret").url()),
                &assignment,
            )
            .await
            .unwrap_or_else(|error| panic!("{}", describe(&error)));
        assert_eq!(read()["gateway"]["apiKey"], "sk-fleet-secret");

        let refused = cliproxy_server(403, r#"{"code":"cliproxy_base_url_not_allowed"}"#);
        let error = fixture
            .apply(&Api::for_loopback_test(&refused.url()), &assignment)
            .await
            .unwrap_err();

        assert_eq!(error.code(), "cliproxy_base_url_not_allowed");
        let value = read();
        assert!(value["gateway"].get("apiKey").is_none(), "{value}");
        assert!(
            !std::fs::read_to_string(&config)
                .unwrap()
                .contains("sk-fleet-secret")
        );
        // The rest of the gateway and the user's own settings stay.
        assert_eq!(
            value["gateway"]["customHeaders"]["X-Fleet-Managed"],
            "cliproxy"
        );
        assert_eq!(value["theme"], "dark");
        assert_eq!(value["userSettings"]["enableAdc"], true);
        // Native mode still restores the user's original file.
        fixture
            .apply(
                &offline_api(),
                &ai_client_assignment("antigravity", ".gemini", "native"),
            )
            .await
            .unwrap_or_else(|error| panic!("{}", describe(&error)));
        assert_eq!(
            read(),
            serde_json::json!({"theme":"dark","userSettings":{"enableAdc":true}})
        );
    }

    #[tokio::test]
    async fn a_refused_cliproxy_credential_leaves_a_users_own_antigravity_gateway() {
        let fixture = Fixture::new();
        let config = fixture.home.join(".gemini/config/config.json");
        std::fs::create_dir_all(config.parent().unwrap()).unwrap();
        let user =
            br#"{"gateway":{"enabled":true,"url":"https://mine.example","apiKey":"user-key"}}"#;
        std::fs::write(&config, user).unwrap();
        let refused = cliproxy_server(403, r#"{"code":"cliproxy_base_url_not_allowed"}"#);

        let error = fixture
            .apply(
                &Api::for_loopback_test(&refused.url()),
                &ai_client_assignment("antigravity", ".gemini", "cliproxy"),
            )
            .await
            .unwrap_err();

        assert_eq!(error.code(), "cliproxy_base_url_not_allowed");
        assert_eq!(std::fs::read(&config).unwrap(), user);
    }

    #[tokio::test]
    async fn other_cliproxy_credential_failures_keep_using_the_saved_key() {
        for (status, body) in [
            (503, r#"{"code":"cliproxy_credential_unavailable"}"#),
            (403, r#"{"code":"cliproxy_credential_not_authorized"}"#),
            (403, ""),
        ] {
            let fixture = Fixture::new();
            let key = fixture.root.0.join("state/ai-clients/api-key");
            crate::state::write_bytes(&key, b"sk-saved-secret").unwrap();
            let server = cliproxy_server(status, body);
            let assignment = ai_client_assignment("codex", ".codex", "cliproxy");

            fixture
                .apply(&Api::for_loopback_test(&server.url()), &assignment)
                .await
                .unwrap_or_else(|error| panic!("{status} {body}: {}", describe(&error)));

            assert_eq!(std::fs::read(&key).unwrap(), b"sk-saved-secret");
            assert!(fixture.home.join(".codex/config.toml").exists());
        }
    }

    #[tokio::test]
    async fn invalid_ai_client_assignment_is_reported_as_invalid_assignment() {
        let fixture = Fixture::new();
        let mut assignment = ai_client_assignment("codex", ".codex", "native");
        assignment.ai_client.as_mut().unwrap().schema = "other".to_owned();

        let error = fixture
            .apply(&offline_api(), &assignment)
            .await
            .unwrap_err();

        assert_eq!(error.code(), "invalid_assignment");
        assert_eq!(error.step(), Some(Step::Validate));
        assert_eq!(error.path(), Some(".codex"));
    }
}
