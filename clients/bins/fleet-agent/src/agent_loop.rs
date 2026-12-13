//! The `run` command: the Agent loop.
//!
//! Each iteration runs one cycle (recover, renew the credential when it is
//! close to expiry, send a saved terminal report, poll, then apply a pending
//! Assignment or repair the active ones; a Target that cannot go on fails
//! alone, see [`reconcile`]), then the best-effort side reports in
//! [`SideReports`], then the self-update, which may end the process. Under
//! `--once` it stops after the first cycle that makes no progress and waits
//! for the side reports in flight, or returns the error of a failed cycle.

use std::{
    collections::BTreeMap,
    io::{self, Write},
    path::Path,
    time::{Duration, Instant},
};

use anyhow::{Context as _, Result, bail};
use time::{OffsetDateTime, format_description::well_known::Rfc3339};

use crate::{
    actions,
    credentials::{CredentialStore, StoredIdentity},
    detail, disk, drift,
    protocol::{
        self, Api, Assignment, ConvergenceState, DiskUsageReport, PollResponse, TelemetryReport,
    },
    repair,
    run_state::{self, PendingReport, RunState},
    service, state, telemetry, updater,
    worker::Worker,
};

/// Runs the Agent loop until interrupted, or once with `once`. The caller
/// holds the state lock.
pub async fn run(
    directory: &Path,
    store: &CredentialStore,
    config_path: &Path,
    once: bool,
) -> Result<()> {
    let config =
        state::read_json::<state::Config>(config_path)?.context("Agent is not configured")?;
    let mut identity = store.load_identity()?.context("Agent is not enrolled")?;
    let cache = directory.join("bundles");
    state::private_directory(&cache)?;
    let reconciler = fleet_reconcile::Reconciler::new(&config.home, directory.join("targets"))?;
    let ai_reconciler =
        crate::ai_client::Reconciler::new(&config.home, directory.join("ai-clients"))?;
    let actions = actions::Registry::new(&reconciler, &ai_reconciler, &cache);
    let path = directory.join("run.json");
    let mut run = run_state::load(&path)?;
    let mut side = SideReports::new(&config, directory);
    // Before anything else: a new version in trial counts its starts and may roll back.
    let mut update = if once {
        updater::Session::inactive(directory)
    } else {
        match updater::Session::start(directory)? {
            updater::Startup::Continue(session) => *session,
            updater::Startup::Restart => restart(),
        }
    };
    let self_updater = updater::Updater::new(directory);
    let context = Context {
        config: &config,
        store,
        directory,
        path: &path,
        actions: &actions,
    };
    let mut retries = Retries::default();
    loop {
        service::trim_log(directory);
        // One client per iteration, built from the identity as it is now. A
        // renewal inside the cycle replaces it, so everything after the cycle
        // uses the certificate the cycle ended with.
        let mut client = api(&config, &identity);
        let result = cycle(
            &context,
            &mut identity,
            &mut client,
            &mut run,
            &mut side,
            &mut update,
            &mut retries,
        )
        .await;
        // After the cycle, so the report and reconciliation never wait for it.
        side.after_cycle(&client, directory, &run).await;
        // Last, after the cycle and its reports: the update may end this process.
        if !once {
            if update.trial_expired()? {
                restart();
            }
            if let Ok(client) = &client {
                update.deliver(client).await;
                if let Some(request) = update.take_request() {
                    let outcome = self_updater.apply(client, &request).await;
                    if update.applied(request, outcome) {
                        restart();
                    }
                }
            }
        }
        let outcome = match result {
            Ok(CycleOutcome {
                failed: Some(error),
                ..
            }) if once => return Err(error),
            Ok(outcome) => {
                retries.failed_cycles = 0;
                if let Some(error) = &outcome.failed {
                    eprintln!("{error:#}");
                }
                outcome
            }
            Err(error) if once => return Err(error),
            Err(error) => {
                let rejected = error
                    .downcast_ref::<protocol::ProtocolError>()
                    .is_some_and(|e| e.is_auth_failure());
                eprintln!("Agent cycle failed: {error}");
                retries.failed_cycles = retries.failed_cycles.saturating_add(1);
                CycleOutcome {
                    next_poll_seconds: if rejected {
                        300
                    } else {
                        retry_seconds(retries.failed_cycles)
                    },
                    progressed: false,
                    failed: None,
                }
            }
        };
        if outcome.progressed {
            continue;
        }
        if once {
            break;
        }
        tokio::select! {
            _ = tokio::time::sleep(jittered(outcome.next_poll_seconds.clamp(5, 3600))) => {},
            result = tokio::signal::ctrl_c() => { result?; break; }
        }
    }
    if once {
        side.finish().await?;
    }
    Ok(())
}

/// Ends the process so the service manager starts the version `current`
/// names. The state lock is released with the process.
fn restart() -> ! {
    eprintln!(
        "exiting with code {} so the service manager starts the active Agent version",
        updater::RESTART_EXIT_CODE
    );
    let _ = io::stdout().flush();
    std::process::exit(updater::RESTART_EXIT_CODE)
}

/// A Server client that presents this Node's certificate. It is built from
/// the identity in memory, never from the files.
pub fn api(config: &state::Config, identity: &StoredIdentity) -> Result<Api> {
    Ok(Api::new(
        &config.server_url,
        config.ca_pem.as_bytes(),
        Some(&identity.identity_pem()),
    )?)
}

/// What a cycle reads and never changes.
struct Context<'a, A> {
    config: &'a state::Config,
    store: &'a CredentialStore,
    directory: &'a Path,
    /// The run state file, `run.json`.
    path: &'a Path,
    actions: &'a A,
}

struct CycleOutcome {
    next_poll_seconds: u64,
    progressed: bool,
    /// A Target whose Attempt failed in this cycle and was reported. The
    /// Agent goes on; only `--once` returns it.
    failed: Option<anyhow::Error>,
}

/// Failed prepares of one pending Assignment before the Agent reports its
/// Attempt failed. The Server serves one pending Target at a time, so a Target
/// that keeps failing would otherwise hold up every later one.
const PREPARE_ATTEMPTS: u32 = 5;

/// What the loop remembers about failures between cycles, in memory only.
#[derive(Default)]
struct Retries {
    /// The Attempt whose prepare failed and how many times in a row.
    prepare: Option<(uuid::Uuid, u32)>,
    /// Failed cycles in a row, for the retry delay.
    failed_cycles: u32,
}

/// The delay after `failures` failed cycles in a row: 30 seconds, doubling up
/// to 10 minutes.
fn retry_seconds(failures: u32) -> u64 {
    (30u64 << failures.saturating_sub(1).min(5)).min(600)
}

/// `seconds` moved randomly by up to a fifth either way, so Agents that
/// failed or started together do not keep calling the Server together.
fn jittered(seconds: u64) -> Duration {
    let millis = seconds.saturating_mul(1000);
    let spread = millis / 5;
    let offset = uuid::Uuid::new_v4().as_u64_pair().1 % (2 * spread + 1);
    Duration::from_millis(millis - spread + offset)
}

/// The best-effort reports sent after each cycle and what they keep between
/// cycles. None of them can fail or noticeably delay a cycle. Their rules
/// differ on purpose: disk usage and drift drop a report while the previous
/// one is still being sent, machine information remembers what the Server
/// accepted, and repair failures are sent again after a 429 or 5xx.
struct SideReports {
    disk_schedule: disk::Schedule,
    disk_worker: Worker<DiskUsageReport>,
    disk_report: Option<tokio::task::JoinHandle<()>>,
    telemetry_schedule: telemetry::Schedule,
    telemetry_worker: Worker<TelemetryReport>,
    telemetry_report: Option<telemetry::Task>,
    /// The drift repaired by the current cycle, sent after it.
    drifted: Vec<drift::Report>,
    drift_report: Option<drift::Task>,
    repairs: repair::Tracker,
}

impl SideReports {
    fn new(config: &state::Config, directory: &Path) -> Self {
        Self {
            disk_schedule: disk::Schedule::default(),
            disk_worker: disk::worker(config.home.clone(), directory.to_path_buf()),
            disk_report: None,
            telemetry_schedule: telemetry::Schedule::default(),
            telemetry_worker: telemetry::worker(directory.to_path_buf(), config.home.clone()),
            telemetry_report: None,
            drifted: Vec::new(),
            drift_report: None,
            repairs: repair::Tracker::default(),
        }
    }

    /// A poll succeeded: the disk usage and machine information schedules
    /// start with the first one, and the Server may ask for disk usage.
    fn poll_succeeded(&mut self, poll: &PollResponse) {
        self.disk_schedule.poll_succeeded(poll.disk_usage_requested);
        self.telemetry_schedule.poll_succeeded();
    }

    /// Runs after every cycle, whether it succeeded or not, in this order:
    /// attempt detail, disk usage, machine information, drift, repair
    /// failures. `client` is built once for all of them; if it could not be
    /// built, each report that has something to send logs why.
    async fn after_cycle(&mut self, client: &Result<Api>, directory: &Path, run: &RunState) {
        let unacknowledged = run.pending_report.as_ref().map(|report| report.attempt_id);
        detail::after_cycle(client, directory, unacknowledged).await;
        self.send_disk_usage(client).await;
        self.send_telemetry(client).await;
        self.send_drift(client);
        self.send_repair_failures(client).await;
    }

    /// Sends the disk usage when the schedule says so. Like attempt detail it is
    /// best effort and runs after reconciliation: nothing here can fail a cycle.
    /// The attempt is recorded first, so a failure waits for the next slot or the
    /// next Server request instead of being retried.
    async fn send_disk_usage(&mut self, client: &Result<Api>) {
        disk::step(
            &mut self.disk_schedule,
            &mut self.disk_worker,
            &mut self.disk_report,
            |report| {
                let client = owned(client);
                async move {
                    match client {
                        Ok(client) => disk::deliver(&client, &report).await,
                        Err(error) => eprintln!("could not send disk usage: {error}"),
                    }
                }
            },
        )
        .await;
    }

    /// Sends the machine information when the schedule says so. Like disk usage it
    /// is best effort, runs after reconciliation and cannot fail a cycle.
    async fn send_telemetry(&mut self, client: &Result<Api>) {
        telemetry::step(
            Instant::now(),
            &mut self.telemetry_schedule,
            &mut self.telemetry_worker,
            &mut self.telemetry_report,
            |report| {
                let client = owned(client);
                async move {
                    match client {
                        Ok(client) => telemetry::deliver(&client, &report).await,
                        Err(error) => {
                            eprintln!("could not send machine information: {error}");
                            false
                        }
                    }
                }
            },
        )
        .await;
    }

    /// Sends the drift repaired in this cycle as a best-effort side task. It runs
    /// after reconciliation and can neither fail nor delay a cycle.
    fn send_drift(&mut self, client: &Result<Api>) {
        let reports = std::mem::take(&mut self.drifted);
        if reports.is_empty() {
            return;
        }
        let client = match client {
            Ok(client) => client.clone(),
            Err(error) => {
                eprintln!("dropped a drift report: {error}");
                return;
            }
        };
        drift::step(reports, &mut self.drift_report, move |report| {
            let client = client.clone();
            async move { drift::deliver(&client, &report).await }
        });
    }

    /// Sends the current idle repair failures when they changed. Best effort
    /// like drift: nothing here can fail or delay a cycle.
    async fn send_repair_failures(&mut self, client: &Result<Api>) {
        self.repairs
            .step(|report| {
                let client = owned(client);
                async move {
                    match client {
                        Ok(client) => repair::deliver(&client, &report).await,
                        Err(error) => {
                            eprintln!("could not send repair failures: {error}");
                            repair::Delivery::Retry
                        }
                    }
                }
            })
            .await;
    }

    /// `--once` is a one-shot: let a report in flight finish (its own
    /// 10 s timeout bounds this). Otherwise it ends with the process. Fails
    /// when a Target could not be repaired.
    async fn finish(mut self) -> Result<()> {
        if let Some(report) = self.disk_report {
            let _ = report.await;
        }
        if let Some(report) = self.telemetry_report {
            let _ = report.await;
        }
        if let Some(report) = self.drift_report {
            let _ = report.await;
        }
        self.repairs.finish().await;
        if let Some(report) = self.repairs.report()
            && !report.failures.is_empty()
        {
            let targets = report
                .failures
                .iter()
                .map(|failure| failure.target.as_str())
                .collect::<Vec<_>>();
            bail!("could not repair {}", targets.join(", "));
        }
        Ok(())
    }
}

/// The iteration's client, or why it could not be built. That is only ever a
/// configuration error, so the message is all a caller needs of it.
fn usable(client: &Result<Api>) -> Result<&Api> {
    client
        .as_ref()
        .map_err(|error| anyhow::anyhow!("{error:#}"))
}

/// A copy of the shared client for a side task that outlives the borrow. The
/// error keeps its message, which is all a report logs of it.
fn owned(client: &Result<Api>) -> std::result::Result<Api, String> {
    match client {
        Ok(client) => Ok(client.clone()),
        Err(error) => Err(error.to_string()),
    }
}

async fn cycle<A: Actions>(
    context: &Context<'_, A>,
    identity: &mut StoredIdentity,
    client: &mut Result<Api>,
    run: &mut RunState,
    side: &mut SideReports,
    update: &mut updater::Session,
    retries: &mut Retries,
) -> Result<CycleOutcome> {
    let Context {
        config,
        store,
        path,
        actions,
        ..
    } = *context;
    let blocked = recover_targets(actions, run);
    let expires = OffsetDateTime::parse(&identity.expires_at, &Rfc3339)
        .context("invalid credential expiration")?;
    if expires - OffsetDateTime::now_utc() < time::Duration::days(1) {
        let pending = store.load_or_generate_pending()?;
        let renewed = usable(client)?.renew(&pending.csr_pem).await?;
        store.complete_renewal(&pending, &renewed)?;
        store.clear_pending()?;
        *identity = store
            .load_identity()?
            .context("renewed identity was not saved")?;
        *client = api(config, identity);
    }
    let client = usable(client)?;
    deliver_report(client, run, path).await?;
    let poll = client.poll().await?;
    if poll.node_id != identity.node_id || poll.workspace_id != identity.workspace_id {
        bail!("Server returned another Node or Workspace identity");
    }
    side.poll_succeeded(&poll);
    update.poll_succeeded(poll.agent_update.as_ref());
    reconcile(
        context,
        client,
        run,
        side,
        retries,
        blocked,
        poll.assignment,
        poll.next_poll_seconds,
    )
    .await
}

/// Recovers every Target. One that cannot be recovered is left alone and
/// returned with its error, so it cannot stop the others, the credential
/// renewal or the poll. One this Agent now refuses, such as a Target saved by
/// an older Agent at a path this one does not write, is not touched and is
/// reported as an invalid Assignment.
fn recover_targets<A: Actions>(
    actions: &A,
    run: &RunState,
) -> BTreeMap<String, actions::ActionError> {
    let mut blocked = BTreeMap::new();
    for assignment in run.assignments() {
        if blocked.contains_key(&assignment.target_name) {
            continue;
        }
        let error = match actions.validate(assignment) {
            Err(error) => actions::ActionError::refused(error, assignment),
            Ok(()) => match actions.recover(assignment) {
                Err(error) => actions::ActionError::recovery(error),
                Ok(()) => continue,
            },
        };
        eprintln!(
            "could not recover {}: {}",
            assignment.target_name,
            actions::describe(&error)
        );
        blocked.insert(assignment.target_name.clone(), error);
    }
    blocked
}

/// The rest of a cycle once the poll succeeded: record the polled Assignment,
/// then apply one pending Assignment or repair the active ones. A Target that
/// cannot go on fails alone: its Attempt is reported failed so the Server
/// serves the next Target, or, while idle, it is a repair failure.
#[allow(clippy::too_many_arguments)]
async fn reconcile<A: Actions>(
    context: &Context<'_, A>,
    client: &Api,
    run: &mut RunState,
    side: &mut SideReports,
    retries: &mut Retries,
    mut blocked: BTreeMap<String, actions::ActionError>,
    polled: Option<Assignment>,
    delay: u64,
) -> Result<CycleOutcome> {
    let Context {
        config,
        directory,
        path,
        actions,
        ..
    } = *context;
    if let Some(assignment) = polled {
        if let Err(error) = actions.validate(&assignment) {
            let error = actions::ActionError::refused(error, &assignment);
            return fail_attempt(context, client, run, &assignment, error).await;
        }
        let target_state = run
            .targets
            .entry(assignment.target_name.clone())
            .or_default();
        // The Server refuses to publish this (target_relocation_not_supported).
        if target_state
            .active
            .as_ref()
            .is_some_and(|active| active.target.path != assignment.target.path)
        {
            let error = actions::ActionError::relocation();
            return fail_attempt(context, client, run, &assignment, error).await;
        }
        target_state.pending_assignment = Some(assignment);
        state::write_json(path, run)?;
    }
    actions.clean_cache(run.assignments());
    let blocked_pending = run
        .targets
        .values()
        .filter_map(|target| target.pending_assignment.as_ref())
        .find(|assignment| blocked.contains_key(&assignment.target_name))
        .cloned();
    if let Some(assignment) = blocked_pending {
        let error = blocked.remove(&assignment.target_name).unwrap();
        return fail_attempt(context, client, run, &assignment, error).await;
    }
    let pending = run
        .targets
        .values()
        .find_map(|target| target.pending_assignment.clone());
    let progressed = pending.is_some();
    if let Some(assignment) = pending {
        if let Err(error) = actions.prepare(client, &assignment).await {
            let failures = match retries.prepare {
                Some((attempt_id, failures)) if attempt_id == assignment.attempt_id => failures + 1,
                _ => 1,
            };
            if failures < PREPARE_ATTEMPTS {
                retries.prepare = Some((assignment.attempt_id, failures));
                return Err(error.context(format!("could not prepare {}", assignment.target_name)));
            }
            retries.prepare = None;
            let error = actions::ActionError::prepare(error);
            return fail_attempt(context, client, run, &assignment, error).await;
        }
        retries.prepare = None;
        let applying = client
            .report(assignment.attempt_id, ConvergenceState::Applying, None)
            .await?;
        if matches!(applying.outcome, protocol::ReportOutcome::Stale) {
            run.targets
                .entry(assignment.target_name.clone())
                .or_default()
                .pending_assignment = None;
            run.pending_report = Some(PendingReport {
                attempt_id: assignment.attempt_id,
                succeeded: false,
                error_code: Some("assignment_superseded".to_owned()),
            });
            state::write_json(path, run)?;
            deliver_report(client, run, path).await?;
            return Ok(CycleOutcome {
                next_poll_seconds: 5,
                progressed: true,
                failed: None,
            });
        }
        if applying.state != ConvergenceState::Applying {
            bail!("Server did not acknowledge applying state");
        }
        let outcome = actions.apply(client, &assignment).await;
        side.repairs.applied(&assignment.target_name);
        let error = match outcome {
            Ok(repaired) => {
                side.drifted
                    .extend(drift::Report::new(&assignment.target_name, repaired));
                let target_state = run
                    .targets
                    .entry(assignment.target_name.clone())
                    .or_default();
                target_state.pending_assignment = None;
                target_state.active = Some(assignment.clone());
                run.pending_report = Some(PendingReport {
                    attempt_id: assignment.attempt_id,
                    succeeded: true,
                    error_code: None,
                });
                state::write_json(path, run)?;
                deliver_report(client, run, path).await?;
                actions.clean_cache(run.assignments());
                println!("{{\"outcome\":\"succeeded\"}}");
                return Ok(CycleOutcome {
                    next_poll_seconds: delay,
                    progressed,
                    failed: None,
                });
            }
            Err(error) => error,
        };
        let outcome = fail_attempt(context, client, run, &assignment, error).await;
        actions.clean_cache(run.assignments());
        return outcome;
    }
    let active = run
        .targets
        .iter()
        .filter(|(name, _)| !blocked.contains_key(*name))
        .filter_map(|(_, target)| target.active.clone())
        .collect::<Vec<_>>();
    let redactor = detail::Redactor::new(&state::home_prefixes(&config.home), directory);
    let mut failures = repair_active(actions, client, &active, &redactor, &mut side.drifted).await;
    for (target_name, error) in blocked {
        let Some(assignment) = run
            .targets
            .get(&target_name)
            .and_then(|target| target.active.as_ref())
        else {
            continue;
        };
        failures.insert(
            target_name.clone(),
            repair::Failure::new(&target_name, assignment.assignment_id, &error, &redactor),
        );
    }
    side.repairs.idle_cycle(failures);
    Ok(CycleOutcome {
        next_poll_seconds: delay,
        progressed,
        failed: None,
    })
}

/// Ends an Attempt that failed or that the Agent will not apply: the failure
/// is saved, its detail kept for the Server, and the report sent, so the
/// Server serves the next Target. The cycle itself succeeds.
async fn fail_attempt<A: Actions>(
    context: &Context<'_, A>,
    client: &Api,
    run: &mut RunState,
    assignment: &Assignment,
    error: actions::ActionError,
) -> Result<CycleOutcome> {
    let Context {
        config,
        directory,
        path,
        ..
    } = *context;
    if let Some(target) = run.targets.get_mut(&assignment.target_name) {
        target.pending_assignment = None;
    }
    run.pending_report = Some(PendingReport {
        attempt_id: assignment.attempt_id,
        succeeded: false,
        error_code: Some(error.code().to_owned()),
    });
    state::write_json(path, run)?;
    let failure_detail = detail::build(
        &error,
        &detail::Redactor::new(&state::home_prefixes(&config.home), directory),
    );
    if let Err(error) = detail::save(
        directory,
        assignment.attempt_id,
        &failure_detail,
        detail::now(),
    ) {
        eprintln!("could not save attempt detail: {error}");
    }
    deliver_report(client, run, path).await?;
    Ok(CycleOutcome {
        next_poll_seconds: 5,
        progressed: false,
        failed: Some(
            anyhow::Error::new(error).context(format!("{} failed", assignment.target_name)),
        ),
    })
}

/// Sends the saved terminal report and forgets it once the Server has it. A
/// report of an Attempt the Server no longer has (`attempt_not_found`, for
/// example after history retention) is forgotten too, so it cannot fail every
/// later cycle before the poll. Any other failure keeps it for the next cycle.
async fn deliver_report(client: &Api, run: &mut RunState, path: &Path) -> Result<()> {
    if let Some(report) = &run.pending_report {
        let expected = if report.succeeded {
            ConvergenceState::Succeeded
        } else {
            ConvergenceState::Failed
        };
        match client
            .report(report.attempt_id, expected, report.error_code.as_deref())
            .await
        {
            Ok(acknowledged) => {
                if !matches!(acknowledged.outcome, protocol::ReportOutcome::Stale)
                    && acknowledged.state != expected
                {
                    bail!("Server did not acknowledge the saved terminal state");
                }
            }
            Err(error) if error.is_refusal(protocol::ATTEMPT_NOT_FOUND) => {
                eprintln!(
                    "dropped the saved report of Attempt {}: the Server no longer has it",
                    report.attempt_id
                );
            }
            Err(error) => return Err(error.into()),
        }
        run.pending_report = None;
        state::write_json(path, run)?;
    }
    Ok(())
}

/// Applies every active Assignment again to repair changes made outside
/// Fleet. A failing Target never stops the others: each failure is logged and
/// returned for the Server (see [`repair`]).
async fn repair_active<A: Actions>(
    actions: &A,
    client: &Api,
    active: &[Assignment],
    redactor: &detail::Redactor,
    drifted: &mut Vec<drift::Report>,
) -> BTreeMap<String, repair::Failure> {
    let mut failures = BTreeMap::new();
    for assignment in active {
        let outcome = match actions.prepare(client, assignment).await {
            Ok(()) => actions.apply(client, assignment).await,
            Err(error) => Err(actions::ActionError::prepare(error)),
        };
        match outcome {
            Ok(repaired) => drifted.extend(drift::Report::new(&assignment.target_name, repaired)),
            Err(error) => {
                eprintln!(
                    "could not repair {}: {}",
                    assignment.target_name,
                    actions::describe(&error)
                );
                failures.insert(
                    assignment.target_name.clone(),
                    repair::Failure::new(
                        &assignment.target_name,
                        assignment.assignment_id,
                        &error,
                        redactor,
                    ),
                );
            }
        }
    }
    failures
}

/// What a cycle needs from [`actions::Registry`], so tests can fail one
/// Target on purpose.
trait Actions {
    fn validate(&self, assignment: &Assignment) -> Result<()>;
    fn recover(&self, assignment: &Assignment) -> Result<()>;
    /// Best effort: logs a failure, never fails the cycle.
    fn clean_cache<'b>(&self, assignments: impl Iterator<Item = &'b Assignment>);
    async fn prepare(&self, api: &Api, assignment: &Assignment) -> Result<()>;
    async fn apply(
        &self,
        api: &Api,
        assignment: &Assignment,
    ) -> std::result::Result<Vec<String>, actions::ActionError>;
}

impl Actions for actions::Registry<'_> {
    fn validate(&self, assignment: &Assignment) -> Result<()> {
        actions::Registry::validate(self, assignment)
    }

    fn recover(&self, assignment: &Assignment) -> Result<()> {
        actions::Registry::recover(self, assignment)
    }

    fn clean_cache<'b>(&self, assignments: impl Iterator<Item = &'b Assignment>) {
        actions::Registry::clean_cache(self, assignments)
    }

    async fn prepare(&self, api: &Api, assignment: &Assignment) -> Result<()> {
        actions::Registry::prepare(self, api, assignment).await
    }

    async fn apply(
        &self,
        api: &Api,
        assignment: &Assignment,
    ) -> std::result::Result<Vec<String>, actions::ActionError> {
        actions::Registry::apply(self, api, assignment).await
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        fs,
        path::{Path, PathBuf},
    };
    use uuid::Uuid;

    fn test_directory() -> PathBuf {
        let path = std::env::temp_dir()
            .canonicalize()
            .unwrap()
            .join(format!("fleet-main-{}", Uuid::new_v4()));
        state::private_directory(&path).unwrap();
        path
    }

    #[tokio::test]
    async fn detail_is_sent_only_after_the_failed_report_is_accepted() {
        let directory = test_directory();
        let path = directory.join("run.json");
        let attempt_id = Uuid::new_v4();
        let mut run = RunState {
            pending_report: Some(PendingReport {
                attempt_id,
                succeeded: false,
                error_code: Some("ownership_conflict".to_owned()),
            }),
            ..RunState::default()
        };
        state::write_json(&path, &run).unwrap();
        let detail = protocol::AttemptDetail {
            diagnostic: "Skill alpha exists without Fleet ownership".to_owned(),
            path: Some(".agents/skills/alpha".to_owned()),
            step: Some(fleet_reconcile::Step::Validate),
        };
        detail::save(&directory, attempt_id, &detail, detail::now()).unwrap();
        let server = crate::test_support::MockServer::start(vec![
            (500, ""),
            (200, r#"{"outcome":"recorded","state":"failed"}"#),
            (204, ""),
        ]);
        let client = Api::for_loopback_test(&server.url());
        let pending = || detail::load(&directory).unwrap();
        let unacknowledged = |run: &RunState| run.pending_report.as_ref().map(|r| r.attempt_id);

        // The Server rejects the report: the detail must not be sent.
        assert!(deliver_report(&client, &mut run, &path).await.is_err());
        let outcome = detail::deliver(
            &client,
            &directory,
            &pending(),
            unacknowledged(&run),
            detail::now(),
        )
        .await;
        assert_eq!(outcome, detail::Delivery::Waiting);
        assert_eq!(server.requests().len(), 1);

        // The report is accepted, then the detail follows.
        deliver_report(&client, &mut run, &path).await.unwrap();
        assert!(run.pending_report.is_none());
        let outcome = detail::deliver(
            &client,
            &directory,
            &pending(),
            unacknowledged(&run),
            detail::now(),
        )
        .await;
        assert_eq!(outcome, detail::Delivery::Sent);

        let requests = server.requests();
        let routes: Vec<_> = requests
            .iter()
            .map(|r| (r.method.as_str(), r.path.as_str()))
            .collect();
        let detail_route = format!("/agent/v1/attempts/{attempt_id}/detail");
        assert_eq!(
            routes,
            [
                ("POST", "/agent/v1/reports"),
                ("POST", "/agent/v1/reports"),
                ("POST", detail_route.as_str())
            ]
        );
        assert!(!directory.join("pending-detail.json").exists());
        fs::remove_dir_all(directory).unwrap();
    }

    #[tokio::test]
    async fn a_report_of_an_attempt_the_server_no_longer_has_is_dropped() {
        let directory = test_directory();
        let path = directory.join("run.json");
        let saved = |attempt_id| RunState {
            pending_report: Some(PendingReport {
                attempt_id,
                succeeded: true,
                error_code: None,
            }),
            ..RunState::default()
        };
        let server = crate::test_support::MockServer::start(vec![
            (404, r#"{"code":"attempt_not_found"}"#),
            (404, ""),
            (404, r#"{"code":"not_found"}"#),
            (500, ""),
        ]);
        let client = Api::for_loopback_test(&server.url());

        // The Server no longer has the Attempt: the report is forgotten, on disk too.
        let mut run = saved(Uuid::new_v4());
        state::write_json(&path, &run).unwrap();
        deliver_report(&client, &mut run, &path).await.unwrap();
        assert!(run.pending_report.is_none());
        assert!(run_state::load(&path).unwrap().pending_report.is_none());

        // Any other failure keeps it for the next cycle.
        for _ in 0..3 {
            let mut run = saved(Uuid::new_v4());
            state::write_json(&path, &run).unwrap();
            assert!(deliver_report(&client, &mut run, &path).await.is_err());
            assert!(run.pending_report.is_some());
            assert!(run_state::load(&path).unwrap().pending_report.is_some());
        }
        assert_eq!(server.requests().len(), 4);
        fs::remove_dir_all(directory).unwrap();
    }

    struct FailingActions {
        calls: std::sync::Mutex<Vec<String>>,
    }

    impl Actions for FailingActions {
        fn validate(&self, assignment: &Assignment) -> Result<()> {
            if assignment.target.path == ".ssh" {
                bail!("managed file is not one this Agent writes");
            }
            Ok(())
        }

        /// Validates first, as every real recovery does.
        fn recover(&self, assignment: &Assignment) -> Result<()> {
            self.validate(assignment)?;
            if assignment.target_name == "agent-file/claude" {
                bail!("managed file changed during recovery");
            }
            Ok(())
        }

        fn clean_cache<'b>(&self, _: impl Iterator<Item = &'b Assignment>) {}

        async fn prepare(&self, _api: &Api, assignment: &Assignment) -> Result<()> {
            if assignment.target_name == "agent-file/codex" {
                bail!("download failed");
            }
            Ok(())
        }

        async fn apply(
            &self,
            _api: &Api,
            assignment: &Assignment,
        ) -> std::result::Result<Vec<String>, actions::ActionError> {
            self.calls
                .lock()
                .unwrap()
                .push(assignment.target_name.clone());
            match assignment.target_name.as_str() {
                "ai-client/codex" => Err(actions::ActionError::test_error(
                    "ai_client_reconcile_failed",
                    anyhow::anyhow!("Codex config is not UTF-8"),
                )),
                "skills" => Ok(vec![".agents/skills/a/SKILL.md".to_owned()]),
                _ => Ok(Vec::new()),
            }
        }
    }

    fn idle_assignment(target_name: &str) -> Assignment {
        serde_json::from_value(serde_json::json!({
            "assignmentId": Uuid::new_v4(), "attemptId": Uuid::new_v4(),
            "rolloutId": Uuid::new_v4(), "desiredRevisionId": Uuid::new_v4(),
            "targetName": target_name, "target": {"base": "home", "path": ".x"}, "skills": []
        }))
        .unwrap()
    }

    #[tokio::test]
    async fn idle_repair_continues_past_failing_targets_and_reports_them() {
        // BTreeMap order: the failing ai-client Target comes first, as on the Node.
        let active = [
            "agent-file/codex",
            "ai-client/codex",
            "ai-client/opencode",
            "skills",
        ]
        .map(idle_assignment);
        let actions = FailingActions {
            calls: Default::default(),
        };
        let mut drifted = Vec::new();
        let redactor = detail::Redactor::new(&[PathBuf::from("/home/me")], Path::new("/state"));
        let failures = repair_active(
            &actions,
            &Api::for_loopback_test("http://127.0.0.1:9/"),
            &active,
            &redactor,
            &mut drifted,
        )
        .await;
        assert_eq!(
            *actions.calls.lock().unwrap(),
            ["ai-client/codex", "ai-client/opencode", "skills"]
        );
        assert_eq!(
            failures.keys().collect::<Vec<_>>(),
            ["agent-file/codex", "ai-client/codex"]
        );
        let codex = &failures["ai-client/codex"];
        assert_eq!(codex.assignment_id, active[1].assignment_id);
        assert_eq!(codex.error_code, "ai_client_reconcile_failed");
        assert_eq!(codex.diagnostic, "Codex config is not UTF-8");
        assert_eq!(
            failures["agent-file/codex"].error_code,
            "bundle_download_failed"
        );
        assert_eq!(
            failures["agent-file/codex"].step,
            Some(fleet_reconcile::Step::Download)
        );
        assert_eq!(drifted.len(), 1);
        assert_eq!(drifted[0].target, "skills");

        let mut tracker = repair::Tracker::default();
        tracker.idle_cycle(failures);
        let report = tracker.report().unwrap();
        assert_eq!(report.failures.len(), 2);
    }

    /// A cycle after its poll, with `polled` as the poll's Assignment.
    async fn cycle_after_poll<A: Actions>(
        context: &Context<'_, A>,
        client: &Api,
        run: &mut RunState,
        side: &mut SideReports,
        retries: &mut Retries,
        polled: Option<Assignment>,
    ) -> Result<CycleOutcome> {
        let blocked = recover_targets(context.actions, run);
        reconcile(context, client, run, side, retries, blocked, polled, 60).await
    }

    struct LoopFixture {
        directory: PathBuf,
        path: PathBuf,
        config: state::Config,
        store: CredentialStore,
        actions: FailingActions,
    }

    impl LoopFixture {
        fn new(server: &crate::test_support::MockServer) -> Self {
            let directory = test_directory();
            let home = directory.join("home");
            state::private_directory(&home).unwrap();
            Self {
                config: state::Config {
                    server_url: server.url(),
                    ca_pem: String::new(),
                    node_alias: "node".to_owned(),
                    home,
                },
                store: CredentialStore::open(directory.join("credentials")).unwrap(),
                actions: FailingActions {
                    calls: Default::default(),
                },
                path: directory.join("run.json"),
                directory,
            }
        }

        fn context(&self) -> Context<'_, FailingActions> {
            Context {
                config: &self.config,
                store: &self.store,
                directory: &self.directory,
                path: &self.path,
                actions: &self.actions,
            }
        }
    }

    impl Drop for LoopFixture {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.directory);
        }
    }

    fn reported(server: &crate::test_support::MockServer) -> Vec<(Uuid, String)> {
        server
            .requests()
            .iter()
            .map(|request| {
                assert_eq!(request.path, "/agent/v1/reports");
                let body: serde_json::Value = serde_json::from_str(&request.body).unwrap();
                let code = body["errorCode"]
                    .as_str()
                    .unwrap_or(body["state"].as_str().unwrap());
                (
                    body["attemptId"].as_str().unwrap().parse().unwrap(),
                    code.to_owned(),
                )
            })
            .collect()
    }

    #[tokio::test]
    async fn a_target_that_cannot_recover_or_prepare_fails_alone() {
        let server = crate::test_support::MockServer::start(vec![
            (200, r#"{"outcome":"recorded","state":"failed"}"#),
            (200, r#"{"outcome":"recorded","state":"failed"}"#),
            (200, r#"{"outcome":"recorded","state":"applying"}"#),
            (200, r#"{"outcome":"recorded","state":"succeeded"}"#),
        ]);
        let fixture = LoopFixture::new(&server);
        let context = fixture.context();
        let client = Api::for_loopback_test(&server.url());
        // In BTreeMap order: one Target cannot recover, the next cannot download.
        let unrecoverable = idle_assignment("agent-file/claude");
        let undownloadable = idle_assignment("agent-file/codex");
        let healthy = idle_assignment("skills");
        let mut run = RunState::default();
        for (assignment, active) in [
            (&unrecoverable, true),
            (&unrecoverable, false),
            (&undownloadable, false),
            (&healthy, false),
        ] {
            let target = run
                .targets
                .entry(assignment.target_name.clone())
                .or_default();
            if active {
                target.active = Some(assignment.clone());
            } else {
                target.pending_assignment = Some(assignment.clone());
            }
        }
        let mut side = SideReports::new(&fixture.config, &fixture.directory);
        let mut retries = Retries::default();
        let mut next = async |run: &mut RunState, side: &mut SideReports| {
            cycle_after_poll(&context, &client, run, side, &mut retries, None).await
        };

        // The Target that cannot recover fails its Attempt; the cycle goes on.
        let outcome = next(&mut run, &mut side).await.unwrap();
        assert!(outcome.failed.is_some());
        let claude = &run.targets["agent-file/claude"];
        assert!(claude.pending_assignment.is_none());
        assert!(claude.active.is_some());
        // The next one fails to download a bounded number of times, then fails its Attempt.
        for _ in 1..PREPARE_ATTEMPTS {
            assert!(next(&mut run, &mut side).await.is_err());
        }
        assert!(next(&mut run, &mut side).await.unwrap().failed.is_some());
        // The Target after them is applied.
        let outcome = next(&mut run, &mut side).await.unwrap();
        assert!(outcome.progressed && outcome.failed.is_none());
        assert!(run.targets["skills"].active.is_some());
        // Idle repair skips the Target that cannot recover and reports it.
        let outcome = next(&mut run, &mut side).await.unwrap();
        assert!(!outcome.progressed && outcome.failed.is_none());

        assert_eq!(*fixture.actions.calls.lock().unwrap(), ["skills", "skills"]);
        assert_eq!(
            reported(&server),
            [
                (unrecoverable.attempt_id, "recovery_failed".to_owned()),
                (
                    undownloadable.attempt_id,
                    "bundle_download_failed".to_owned()
                ),
                (healthy.attempt_id, "applying".to_owned()),
                (healthy.attempt_id, "succeeded".to_owned()),
            ]
        );
        let failures = side.repairs.report().unwrap().failures;
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].target, "agent-file/claude");
        assert_eq!(failures[0].error_code, "recovery_failed");
    }

    #[tokio::test]
    async fn refused_and_relocated_assignments_are_reported_failed() {
        let server = crate::test_support::MockServer::start(vec![(
            200,
            r#"{"outcome":"recorded","state":"failed"}"#,
        )]);
        let fixture = LoopFixture::new(&server);
        let context = fixture.context();
        let client = Api::for_loopback_test(&server.url());
        let installed = idle_assignment("skills");
        let mut run = RunState::default();
        run.targets.entry("skills".to_owned()).or_default().active = Some(installed.clone());
        let mut side = SideReports::new(&fixture.config, &fixture.directory);
        let mut retries = Retries::default();

        let mut refused = idle_assignment("agent-file/codex");
        refused.target.path = ".ssh".to_owned();
        let mut relocated = idle_assignment("skills");
        relocated.target.path = ".elsewhere".to_owned();
        for polled in [&refused, &relocated] {
            let outcome = cycle_after_poll(
                &context,
                &client,
                &mut run,
                &mut side,
                &mut retries,
                Some(polled.clone()),
            )
            .await
            .unwrap();
            assert!(outcome.failed.is_some());
        }

        assert_eq!(
            reported(&server),
            [
                (refused.attempt_id, "invalid_assignment".to_owned()),
                (
                    relocated.attempt_id,
                    "target_relocation_not_supported".to_owned()
                ),
            ]
        );
        assert!(!run.targets.contains_key("agent-file/codex"));
        let skills = &run.targets["skills"];
        assert!(skills.pending_assignment.is_none());
        assert_eq!(skills.active.as_ref().unwrap().target.path, ".x");
        assert!(fixture.actions.calls.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn an_installed_target_this_agent_now_refuses_is_an_invalid_assignment() {
        let server = crate::test_support::MockServer::start(vec![(
            200,
            r#"{"outcome":"recorded","state":"failed"}"#,
        )]);
        let fixture = LoopFixture::new(&server);
        let context = fixture.context();
        let client = Api::for_loopback_test(&server.url());
        // Installed by an older Agent at a path this one refuses.
        let mut installed = idle_assignment("agent-file/codex");
        installed.target.path = ".ssh".to_owned();
        let mut pending = idle_assignment("agent-file/opencode");
        pending.target.path = ".ssh".to_owned();
        let mut run = RunState::default();
        run.targets
            .entry(installed.target_name.clone())
            .or_default()
            .active = Some(installed.clone());
        run.targets
            .entry(pending.target_name.clone())
            .or_default()
            .pending_assignment = Some(pending.clone());
        let mut side = SideReports::new(&fixture.config, &fixture.directory);
        let mut retries = Retries::default();

        for _ in 0..2 {
            cycle_after_poll(&context, &client, &mut run, &mut side, &mut retries, None)
                .await
                .unwrap();
        }

        assert_eq!(
            reported(&server),
            [(pending.attempt_id, "invalid_assignment".to_owned())]
        );
        let failures = side.repairs.report().unwrap().failures;
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].target, "agent-file/codex");
        assert_eq!(failures[0].error_code, "invalid_assignment");
        assert!(fixture.actions.calls.lock().unwrap().is_empty());
    }

    /// With the real Actions: an Assignment saved by a newer Agent, for a
    /// Target this one does not know, cannot stop the cache cleanup, the
    /// cycle or the repair of the other Targets.
    #[tokio::test]
    async fn an_unknown_target_in_run_state_does_not_end_the_cycle() {
        let server = crate::test_support::MockServer::start(Vec::new());
        let fixture = LoopFixture::new(&server);
        let cache = fixture.directory.join("bundles");
        state::private_directory(&cache).unwrap();
        let unused = cache.join("unused");
        fs::write(&unused, b"x").unwrap();
        let reconciler = fleet_reconcile::Reconciler::new(
            &fixture.config.home,
            fixture.directory.join("targets"),
        )
        .unwrap();
        let ai = crate::ai_client::Reconciler::new(
            &fixture.config.home,
            fixture.directory.join("ai-clients"),
        )
        .unwrap();
        let registry = actions::Registry::new(&reconciler, &ai, &cache);
        let context = Context {
            config: &fixture.config,
            store: &fixture.store,
            directory: &fixture.directory,
            path: &fixture.path,
            actions: &registry,
        };
        let client = Api::for_loopback_test(&server.url());
        let future = idle_assignment("future/kind");
        let mut skills = idle_assignment("skills");
        skills.target.path = ".agents/skills".to_owned();
        let mut run = RunState::default();
        for assignment in [&future, &skills] {
            run.targets
                .entry(assignment.target_name.clone())
                .or_default()
                .active = Some(assignment.clone());
        }
        let mut side = SideReports::new(&fixture.config, &fixture.directory);
        let mut retries = Retries::default();

        let outcome = cycle_after_poll(&context, &client, &mut run, &mut side, &mut retries, None)
            .await
            .unwrap();

        assert!(outcome.failed.is_none());
        assert!(!unused.exists());
        let failures = side.repairs.report().unwrap().failures;
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].target, "future/kind");
        assert_eq!(failures[0].error_code, "invalid_assignment");
        assert!(server.requests().is_empty());
    }

    #[test]
    fn retries_back_off_exponentially_up_to_ten_minutes() {
        let delays = (1..=8).map(retry_seconds).collect::<Vec<_>>();
        assert_eq!(delays, [30, 60, 120, 240, 480, 600, 600, 600]);
    }

    #[test]
    fn jitter_stays_within_a_fifth_of_the_delay() {
        let delays = (0..200).map(|_| jittered(60)).collect::<Vec<_>>();
        assert!(
            delays.iter().all(|delay| {
                (Duration::from_secs(48)..=Duration::from_secs(72)).contains(delay)
            })
        );
        assert!(delays.iter().any(|delay| *delay != delays[0]));
    }
}
