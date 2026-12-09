//! The Agent protocol fixtures in `contracts/agent/`, which the Server's
//! `AgentWireContractTests` check too. Every response fixture must parse into
//! the Agent's own types (which reject unknown fields), and every request type
//! must serialize to exactly its fixture. A renamed, removed or added field on
//! either side fails one of the two test suites.

use super::*;
use crate::test_support::MockServer;
use serde_json::Value;

macro_rules! fixture {
    ($name:literal) => {
        (
            $name,
            include_str!(concat!("../../../../../contracts/agent/", $name)),
        )
    };
}

const ENROLL_REQUEST: (&str, &str) = fixture!("enroll-request.json");
const ENROLL_RESPONSE: (&str, &str) = fixture!("enroll-response.json");
const RENEW_REQUEST: (&str, &str) = fixture!("renew-request.json");
const RENEW_RESPONSE: (&str, &str) = fixture!("renew-response.json");
const ALIAS_REQUEST: (&str, &str) = fixture!("alias-request.json");
const ALIAS_RESPONSE: (&str, &str) = fixture!("alias-response.json");
const POLL_IDLE: (&str, &str) = fixture!("poll-response-idle.json");
const POLL_REQUESTS: (&str, &str) = fixture!("poll-response-requests.json");
const POLL_SKILLS: (&str, &str) = fixture!("poll-response-skills.json");
const POLL_AGENT_FILE: (&str, &str) = fixture!("poll-response-agent-file.json");
const POLL_AGENT_FILE_REMOVAL: (&str, &str) = fixture!("poll-response-agent-file-removal.json");
const POLL_AI_CLIENT_CLIPROXY: (&str, &str) = fixture!("poll-response-ai-client-cliproxy.json");
const POLL_AI_CLIENT_NATIVE: (&str, &str) = fixture!("poll-response-ai-client-native.json");
const REPORT_REQUEST: (&str, &str) = fixture!("report-request.json");
const REPORT_RESPONSE: (&str, &str) = fixture!("report-response.json");
const ATTEMPT_DETAIL_REQUEST: (&str, &str) = fixture!("attempt-detail-request.json");
const DISK_USAGE_REQUEST: (&str, &str) = fixture!("disk-usage-request.json");
const TELEMETRY_REQUEST: (&str, &str) = fixture!("telemetry-request.json");
const DRIFT_REQUEST: (&str, &str) = fixture!("drift-request.json");
const REPAIR_FAILURES_REQUEST: (&str, &str) = fixture!("repair-failures-request.json");
const AGENT_UPDATE_REPORT_REQUEST: (&str, &str) = fixture!("agent-update-report-request.json");
/// Parsed by `ai_client::catalog`, whose tests read it.
const CLIPROXY_MODELS_RESPONSE: (&str, &str) = fixture!("cliproxy-models-response.json");
const ERROR_PROTOCOL_UNSUPPORTED: (&str, &str) = fixture!("error-agent-protocol-unsupported.json");
const ERROR_ATTEMPT_NOT_FOUND: (&str, &str) = fixture!("error-attempt-not-found.json");
const ERROR_CLIPROXY_NOT_ALLOWED: (&str, &str) =
    fixture!("error-cliproxy-base-url-not-allowed.json");
const ERROR_UPDATE_NOT_REQUESTED: (&str, &str) = fixture!("error-agent-update-not-requested.json");

const ALL: [(&str, &str); 26] = [
    ENROLL_REQUEST,
    ENROLL_RESPONSE,
    RENEW_REQUEST,
    RENEW_RESPONSE,
    ALIAS_REQUEST,
    ALIAS_RESPONSE,
    POLL_IDLE,
    POLL_REQUESTS,
    POLL_SKILLS,
    POLL_AGENT_FILE,
    POLL_AGENT_FILE_REMOVAL,
    POLL_AI_CLIENT_CLIPROXY,
    POLL_AI_CLIENT_NATIVE,
    REPORT_REQUEST,
    REPORT_RESPONSE,
    ATTEMPT_DETAIL_REQUEST,
    DISK_USAGE_REQUEST,
    TELEMETRY_REQUEST,
    DRIFT_REQUEST,
    REPAIR_FAILURES_REQUEST,
    AGENT_UPDATE_REPORT_REQUEST,
    CLIPROXY_MODELS_RESPONSE,
    ERROR_PROTOCOL_UNSUPPORTED,
    ERROR_ATTEMPT_NOT_FOUND,
    ERROR_CLIPROXY_NOT_ALLOWED,
    ERROR_UPDATE_NOT_REQUESTED,
];

fn value((_, text): (&str, &str)) -> Value {
    serde_json::from_str(text).unwrap()
}

fn parse<T: serde::de::DeserializeOwned>((name, text): (&str, &str)) -> T {
    serde_json::from_str(text).unwrap_or_else(|error| panic!("{name}: {error}"))
}

fn assert_request(fixture: (&str, &str), request: &impl serde::Serialize) {
    assert_eq!(
        serde_json::to_value(request).unwrap(),
        value(fixture),
        "{} differs from the Agent's request",
        fixture.0
    );
}

fn text<'a>(fixture: &'a Value, key: &str) -> &'a str {
    fixture[key].as_str().unwrap()
}

fn id(n: u8) -> Uuid {
    Uuid::from_u128(n.into())
}

#[test]
fn every_fixture_is_checked_here() {
    let directory = concat!(env!("CARGO_MANIFEST_DIR"), "/../../../contracts/agent");
    let mut files: Vec<String> = std::fs::read_dir(directory)
        .unwrap()
        .map(|entry| entry.unwrap().file_name().into_string().unwrap())
        .filter(|name| name.ends_with(".json"))
        .collect();
    files.sort();
    let mut checked: Vec<&str> = ALL.iter().map(|(name, _)| *name).collect();
    checked.sort();
    assert_eq!(files, checked);
}

#[test]
fn enrollment_renewal_and_alias_match_the_fixtures() {
    let enroll = value(ENROLL_REQUEST);
    assert_request(
        ENROLL_REQUEST,
        &EnrollmentRequest {
            token: text(&enroll, "token"),
            certificate_request_pem: text(&enroll, "certificateRequestPem"),
            node_name: "studio-mini",
            platform: "linux",
        },
    );
    let enrolled: EnrollmentResponse = parse(ENROLL_RESPONSE);
    assert_eq!(enrolled.workspace_id, id(0xa));
    assert_eq!(enrolled.node_id, id(0xb));
    assert_eq!(enrolled.credential_id, id(0xc));
    assert!(
        enrolled
            .certificate_pem
            .starts_with("-----BEGIN CERTIFICATE-----")
    );
    assert_eq!(enrolled.expires_at, "2026-12-16T09:00:00+00:00");
    assert_eq!(enrolled.poll_interval_seconds, 60);

    let renew = value(RENEW_REQUEST);
    assert_request(
        RENEW_REQUEST,
        &RenewalRequest {
            certificate_request_pem: text(&renew, "certificateRequestPem"),
        },
    );
    let renewed: RenewalResponse = parse(RENEW_RESPONSE);
    assert_eq!(renewed.credential_id, id(0xd));
    assert_eq!(renewed.expires_at, "2026-12-23T09:00:00Z");

    assert_request(
        ALIAS_REQUEST,
        &AliasRequest {
            alias: "studio-mini",
        },
    );
    let renamed: RenameResponse = parse(ALIAS_RESPONSE);
    assert_eq!(
        (renamed.node_id, renamed.alias.as_str()),
        (id(0xb), "studio-mini")
    );
}

#[test]
fn poll_responses_without_an_assignment_parse() {
    let idle: PollResponse = parse(POLL_IDLE);
    assert_eq!((idle.workspace_id, idle.node_id), (id(0xa), id(0xb)));
    assert!(idle.assignment.is_none());
    assert_eq!(idle.next_poll_seconds, 60);
    assert!(!idle.disk_usage_requested);
    assert!(idle.agent_update.is_none());

    let requests: PollResponse = parse(POLL_REQUESTS);
    assert!(requests.disk_usage_requested);
    assert_eq!(
        requests.agent_update,
        Some(AgentUpdate {
            version: "0.13.0".into(),
            update_id: id(0xe),
        })
    );
}

#[test]
fn poll_responses_of_each_assignment_kind_parse() {
    let assignment = |fixture| parse::<PollResponse>(fixture).assignment.unwrap();

    let skills = assignment(POLL_SKILLS);
    assert_eq!(
        (
            skills.assignment_id,
            skills.attempt_id,
            skills.rollout_id,
            skills.desired_revision_id
        ),
        (id(1), id(2), id(3), id(4))
    );
    assert_eq!(skills.target_name, "skills");
    assert_eq!(
        (skills.target.base.as_str(), skills.target.path.as_str()),
        ("home", ".agents/skills")
    );
    assert_eq!(skills.skills.len(), 2);
    assert_eq!(skills.skills[0].name, "code-review");
    assert_eq!(skills.skills[0].bundle_digest, "1".repeat(64));
    assert_eq!(
        (skills.skills[0].size, skills.skills[0].schema.as_str()),
        (2048, "fleet.bundle/v1")
    );
    assert!(skills.file.is_none() && skills.ai_client.is_none());

    let file = assignment(POLL_AGENT_FILE).file.unwrap();
    assert_eq!(file.name, "CLAUDE.md");
    assert_eq!(file.bundle_digest.as_deref(), Some("3".repeat(64).as_str()));
    assert_eq!(
        (file.size, file.schema.as_deref()),
        (Some(512), Some("fleet.file/v1"))
    );

    let removal = assignment(POLL_AGENT_FILE_REMOVAL).file.unwrap();
    assert_eq!(removal.name, "AGENTS.md");
    assert!(removal.bundle_digest.is_none() && removal.size.is_none() && removal.schema.is_none());

    let proxy = assignment(POLL_AI_CLIENT_CLIPROXY).ai_client.unwrap();
    assert_eq!(
        (
            proxy.schema.as_str(),
            proxy.client.as_str(),
            proxy.mode.as_str()
        ),
        ("fleet.ai-client/v1", "codex", "cliproxy")
    );
    assert_eq!(proxy.base_url.as_deref(), Some("https://proxy.example/v1"));
    assert_eq!(proxy.model.as_deref(), Some("gpt-6-astra"));

    let native = assignment(POLL_AI_CLIENT_NATIVE).ai_client.unwrap();
    assert_eq!(
        (native.client.as_str(), native.mode.as_str()),
        ("claude", "native")
    );
    assert!(native.base_url.is_none() && native.model.is_none());
}

#[test]
fn attempt_reports_match_the_fixtures() {
    assert_request(
        REPORT_REQUEST,
        &ReportRequest {
            attempt_id: id(2),
            state: ConvergenceState::Failed,
            error_code: Some("lock_failed"),
        },
    );
    let report: ReportResponse = parse(REPORT_RESPONSE);
    assert!(matches!(report.outcome, ReportOutcome::Recorded));
    assert_eq!(report.state, ConvergenceState::Failed);

    let detail = AttemptDetail {
        diagnostic: "Another process holds the Target lock.".into(),
        path: Some("code-review/SKILL.md".into()),
        step: Some(fleet_reconcile::Step::Lock),
    };
    assert_request(ATTEMPT_DETAIL_REQUEST, &detail);
    assert_eq!(parse::<AttemptDetail>(ATTEMPT_DETAIL_REQUEST), detail);
}

#[test]
fn side_reports_match_the_fixtures() {
    let volume = |label| DiskVolume {
        label,
        total_bytes: 994_662_584_320,
        used_bytes: 871_203_905_536,
        available_bytes: 72_818_462_720,
    };
    assert_request(
        DISK_USAGE_REQUEST,
        &DiskUsageReport {
            volumes: vec![volume("home"), volume("state")],
        },
    );
    assert_request(
        TELEMETRY_REQUEST,
        &TelemetryReport {
            agent_version: "0.12.0".into(),
            os: TelemetryOs {
                name: Some("Fedora Linux".into()),
                version: Some("44".into()),
                kernel: Some("7.2.11-200.fc44.x86_64".into()),
            },
            arch: Some("x86_64".into()),
            hostname: Some("studio-mini.example".into()),
            user: Some("fleet-user".into()),
            install_method: Some("homebrew"),
            service_manager: "systemd",
            state_directory: Some("~/.local/state/fleet-agent".into()),
        },
    );
    assert_request(
        DRIFT_REQUEST,
        &DriftReport {
            target: "skills".into(),
            files: vec![
                "code-review/SKILL.md".into(),
                "git-workflow/SKILL.md".into(),
            ],
        },
    );
    assert_request(
        REPAIR_FAILURES_REQUEST,
        &RepairFailuresReport {
            failures: vec![RepairFailure {
                target: "skills".into(),
                assignment_id: id(1),
                error_code: "lock_failed".into(),
                diagnostic: "Another process holds the Target lock.".into(),
                path: Some("code-review/SKILL.md".into()),
                step: Some(fleet_reconcile::Step::Lock),
            }],
        },
    );
    assert_request(
        AGENT_UPDATE_REPORT_REQUEST,
        &AgentUpdateReport {
            update_id: id(0xe),
            version: "0.13.0",
            state: AgentUpdateState::Failed,
            error_code: Some("agent_update_download"),
        },
    );
}

#[tokio::test]
async fn the_server_error_fixtures_are_the_refusals_the_agent_acts_on() {
    let server = MockServer::start(vec![
        (400, ERROR_PROTOCOL_UNSUPPORTED.1),
        (403, ERROR_CLIPROXY_NOT_ALLOWED.1),
        (404, ERROR_ATTEMPT_NOT_FOUND.1),
        (409, ERROR_UPDATE_NOT_REQUESTED.1),
    ]);
    let client = Api::for_loopback_test(&server.url());
    let poll = client.poll().await.unwrap_err();
    assert!(poll.is_refusal(AGENT_PROTOCOL_UNSUPPORTED), "{poll}");
    assert!(poll.to_string().contains(AGENT_PROTOCOL_UNSUPPORTED));
    assert!(
        client
            .cliproxy_credential()
            .await
            .unwrap_err()
            .is_refusal(CLIPROXY_BASE_URL_NOT_ALLOWED)
    );
    assert!(
        client
            .report(Uuid::nil(), ConvergenceState::Failed, None)
            .await
            .unwrap_err()
            .is_refusal(ATTEMPT_NOT_FOUND)
    );
    let update = AgentUpdate {
        version: "0.13.0".into(),
        update_id: id(0xe),
    };
    assert!(
        !client
            .agent_update_report(&update, AgentUpdateState::Downloading, None)
            .await
            .unwrap()
    );
}

#[tokio::test]
async fn every_request_names_the_protocol_version() {
    let server = MockServer::start(vec![
        (200, POLL_IDLE.1),
        (200, ENROLL_RESPONSE.1),
        (204, ""),
    ]);
    let client = Api::for_loopback_test(&server.url());
    client.poll().await.unwrap();
    client
        .enroll("token", "csr", "studio-mini", "linux")
        .await
        .unwrap();
    client
        .drift(&DriftReport {
            target: "skills".into(),
            files: vec![],
        })
        .await
        .unwrap();
    let requests = server.requests();
    assert_eq!(requests.len(), 3);
    for request in requests {
        assert_eq!(
            request.header(PROTOCOL_HEADER),
            Some("1"),
            "{}",
            request.path
        );
    }
    assert_eq!(PROTOCOL_VERSION, 1);
}
