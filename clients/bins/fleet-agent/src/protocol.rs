use std::{
    error::Error,
    fmt,
    sync::{Arc, Mutex, PoisonError},
    time::Duration,
};

use reqwest::{
    Certificate, Client, ClientBuilder, Identity, Method, Response, StatusCode, Url,
    header::{CONTENT_TYPE, HeaderMap, HeaderValue},
    redirect::Policy,
};
use serde::{Serialize, de::DeserializeOwned};
use uuid::Uuid;

#[cfg(test)]
mod contract_tests;
mod wire;
pub use wire::*;

/// The version of the `agent/v1` wire format this Agent speaks, sent on every
/// request in [`PROTOCOL_HEADER`]. The Server treats a request without the
/// header as version 1. Bump it only together with the Server and the
/// fixtures in `contracts/agent/`; see docs/technical-design/agent-protocol.md.
pub const PROTOCOL_VERSION: u32 = 1;
const PROTOCOL_HEADER: &str = "x-fleet-agent-protocol";

const MAX_JSON_BYTES: usize = 1024 * 1024;
/// Largest content of the bundles route: an encoded Bundle or the content of
/// a managed file, whichever limit is larger.
pub const MAX_CONTENT_BYTES: usize =
    if fleet_reconcile::MAX_BUNDLE_BYTES > fleet_reconcile::MAX_FILE_BYTES {
        fleet_reconcile::MAX_BUNDLE_BYTES
    } else {
        fleet_reconcile::MAX_FILE_BYTES
    };
const MAX_CLIPROXY_CREDENTIAL_BYTES: usize = 4096;
const MAX_DETAIL_REQUEST_BYTES: usize = 16 * 1024;
const MAX_DISK_USAGE_REQUEST_BYTES: usize = 4 * 1024;
const MAX_TELEMETRY_REQUEST_BYTES: usize = 8 * 1024;
const MAX_DRIFT_REQUEST_BYTES: usize = 64 * 1024;
const MAX_REPAIR_REQUEST_BYTES: usize = 512 * 1024;
/// Timeout of the best-effort reports (disk usage, machine information, drift
/// and repair failures).
const SIDE_REPORT_TIMEOUT: Duration = Duration::from_secs(10);
/// Tells the Server which optional features this Agent understands. Only then
/// may the poll response carry the matching fields or Target kinds.
const CAPABILITIES_HEADER: &str = "x-fleet-agent-capabilities";
pub(crate) const CAPABILITIES: &str = "disk-usage,agent-update,claude-skills,antigravity";
/// Largest signed release manifest the Agent reads.
pub const MAX_RELEASE_MANIFEST_BYTES: usize = 64 * 1024;
/// Size of an Ed25519 signature, the whole content of the signature file.
const RELEASE_SIGNATURE_BYTES: usize = 64;
/// Time limit of one release binary download.
const RELEASE_BINARY_TIMEOUT: Duration = Duration::from_secs(600);
const MAX_AGENT_UPDATE_REQUEST_BYTES: usize = 1024;
/// Largest error body the Agent reads to find a refusal code.
const MAX_ERROR_BYTES: usize = 1024;
/// The Server refuses the CLIProxy credential because the Node's assigned
/// endpoint is not in `Fleet:CliProxyAllowedBaseUrls` (403).
pub const CLIPROXY_BASE_URL_NOT_ALLOWED: &str = "cliproxy_base_url_not_allowed";
/// The Server has no Attempt with this ID for this Node, for example because
/// history retention removed it (404).
pub const ATTEMPT_NOT_FOUND: &str = "attempt_not_found";
/// The Server does not speak this Agent's [`PROTOCOL_VERSION`] (400).
pub const AGENT_PROTOCOL_UNSUPPORTED: &str = "agent_protocol_unsupported";

/// Clone, so that an answer [`Api`] keeps can be handed out again, failures
/// included.
#[derive(Clone, Debug)]
pub enum ProtocolError {
    Configuration(&'static str),
    Transport(Arc<reqwest::Error>),
    Http(StatusCode),
    /// An HTTP error whose `{ "code" }` body names a refusal the Agent acts
    /// on. Only codes the caller expects become one; any other code stays
    /// [`ProtocolError::Http`], so Server text never reaches the log.
    Refused {
        status: StatusCode,
        code: &'static str,
    },
    ResponseTooLarge {
        limit: usize,
    },
    RequestTooLarge {
        limit: usize,
    },
    InvalidResponse(&'static str),
    Json,
}

impl ProtocolError {
    fn transport(error: reqwest::Error) -> Self {
        Self::Transport(Arc::new(error))
    }

    pub fn is_auth_failure(&self) -> bool {
        matches!(
            self,
            Self::Http(StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN)
        )
    }

    /// Whether the Server refused the request with `code`.
    pub fn is_refusal(&self, code: &str) -> bool {
        matches!(self, Self::Refused { code: refused, .. } if *refused == code)
    }
}

impl fmt::Display for ProtocolError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Configuration(message) => {
                write!(f, "invalid Fleet server configuration: {message}")
            }
            Self::Transport(error) => write!(f, "Fleet server request failed: {error}"),
            Self::Http(status) => write!(f, "Fleet server returned HTTP {status}"),
            Self::Refused { status, code } => {
                write!(f, "Fleet server returned HTTP {status} ({code})")
            }
            Self::ResponseTooLarge { limit } => {
                write!(f, "Fleet server response exceeded {limit} bytes")
            }
            Self::RequestTooLarge { limit } => {
                write!(f, "Fleet server request exceeded {limit} bytes")
            }
            Self::InvalidResponse(message) => write!(f, "invalid Fleet server response: {message}"),
            Self::Json => write!(f, "invalid Fleet server JSON"),
        }
    }
}

impl Error for ProtocolError {
    fn source(&self) -> Option<&(dyn Error + 'static)> {
        match self {
            Self::Transport(e) => Some(e.as_ref()),
            _ => None,
        }
    }
}

/// A client of the Server's `agent/v1` routes.
///
/// It asks for the CLIProxy credential and the model list at most once and
/// answers later calls, failures included, from that first answer. The Agent
/// builds one `Api` per loop iteration, so each is fetched once per cycle
/// however many AI client Targets use it. Clones share the answers.
#[derive(Clone)]
pub struct Api {
    base: Url,
    anonymous: Client,
    authenticated: Option<Client>,
    cliproxy: Arc<Mutex<CliproxyAnswers>>,
}

/// A kept answer: none yet, or the bytes or failure of the first request.
type Kept = Option<Result<Vec<u8>, ProtocolError>>;

#[derive(Default)]
struct CliproxyAnswers {
    credential: Kept,
    models: Kept,
}

impl Api {
    pub fn new(
        server_url: &str,
        ca_pem: &[u8],
        identity_pem: Option<&[u8]>,
    ) -> Result<Self, ProtocolError> {
        let mut base = Url::parse(server_url)
            .map_err(|_| ProtocolError::Configuration("server URL is invalid"))?;
        if base.scheme() != "https" {
            return Err(ProtocolError::Configuration("server URL must use HTTPS"));
        }
        if !base.username().is_empty() || base.password().is_some() {
            return Err(ProtocolError::Configuration(
                "server URL must not contain credentials",
            ));
        }
        if base.query().is_some() || base.fragment().is_some() {
            return Err(ProtocolError::Configuration(
                "server URL must not contain a query or fragment",
            ));
        }
        if base.path() != "/" && !base.path().is_empty() {
            return Err(ProtocolError::Configuration(
                "server URL must not contain a path",
            ));
        }
        base.set_path("/");
        let ca = Certificate::from_pem(ca_pem)
            .map_err(|_| ProtocolError::Configuration("CA certificate is invalid"))?;
        let build = |identity: Option<Identity>| {
            let mut builder = versioned()
                .https_only(true)
                .redirect(Policy::none())
                .timeout(Duration::from_secs(30))
                // Only the Fleet CA: a public CA's certificate for the Server's
                // name must not be enough to impersonate the Server.
                .tls_built_in_root_certs(false)
                .add_root_certificate(ca.clone());
            if let Some(identity) = identity {
                builder = builder.identity(identity);
            }
            builder.build().map_err(ProtocolError::transport)
        };
        let anonymous = build(None)?;
        let authenticated = identity_pem
            .map(|pem| {
                Identity::from_pem(pem)
                    .map_err(|_| ProtocolError::Configuration("client identity PEM is invalid"))
                    .and_then(|identity| build(Some(identity)))
            })
            .transpose()?;
        Ok(Self {
            base,
            anonymous,
            authenticated,
            cliproxy: Arc::default(),
        })
    }

    pub async fn enroll(
        &self,
        token: &str,
        csr: &str,
        node_name: &str,
        platform: &str,
    ) -> Result<EnrollmentResponse, ProtocolError> {
        self.json(
            &self.anonymous,
            Method::POST,
            "agent/v1/enroll",
            Some(&EnrollmentRequest {
                token,
                certificate_request_pem: csr,
                node_name,
                platform,
            }),
        )
        .await
    }

    /// Polls for work. A 400 [`AGENT_PROTOCOL_UNSUPPORTED`] is a
    /// [`ProtocolError::Refused`], so the log names the cause.
    pub async fn poll(&self) -> Result<PollResponse, ProtocolError> {
        let response = self
            .authenticated()?
            .post(self.endpoint("agent/v1/poll")?)
            .header(CAPABILITIES_HEADER, CAPABILITIES)
            .send()
            .await
            .map_err(ProtocolError::transport)?;
        decode(
            refusal(
                response,
                StatusCode::BAD_REQUEST,
                AGENT_PROTOCOL_UNSUPPORTED,
            )
            .await?,
        )
        .await
    }

    /// The CLIProxy key. A 403 [`CLIPROXY_BASE_URL_NOT_ALLOWED`] is a
    /// [`ProtocolError::Refused`]. Asked for once (see [`Api`]).
    pub async fn cliproxy_credential(&self) -> Result<Vec<u8>, ProtocolError> {
        self.cliproxy_once(
            |answers| &mut answers.credential,
            self.fetch_cliproxy_credential(),
        )
        .await
    }

    /// The CLIProxy model list for every client. Asked for once (see [`Api`]).
    pub async fn cliproxy_models(&self) -> Result<Vec<u8>, ProtocolError> {
        self.cliproxy_once(|answers| &mut answers.models, self.fetch_cliproxy_models())
            .await
    }

    /// The kept answer, or else the answer of `fetch`, which is then kept. The
    /// lock is not held while `fetch` runs.
    async fn cliproxy_once(
        &self,
        answer: fn(&mut CliproxyAnswers) -> &mut Kept,
        fetch: impl Future<Output = Result<Vec<u8>, ProtocolError>>,
    ) -> Result<Vec<u8>, ProtocolError> {
        let answers = || self.cliproxy.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(kept) = answer(&mut answers()).clone() {
            return kept;
        }
        let fetched = fetch.await;
        *answer(&mut answers()) = Some(fetched.clone());
        fetched
    }

    async fn fetch_cliproxy_credential(&self) -> Result<Vec<u8>, ProtocolError> {
        let response = self
            .authenticated()?
            .get(self.endpoint("agent/v1/cliproxy/credential")?)
            .header(CAPABILITIES_HEADER, CAPABILITIES)
            .send()
            .await
            .map_err(ProtocolError::transport)?;
        let response = refusal(
            response,
            StatusCode::FORBIDDEN,
            CLIPROXY_BASE_URL_NOT_ALLOWED,
        )
        .await?;
        let bytes = read_bounded(success(response)?, MAX_CLIPROXY_CREDENTIAL_BYTES).await?;
        if bytes.is_empty() || !bytes.iter().all(u8::is_ascii_graphic) {
            return Err(ProtocolError::InvalidResponse(
                "CLIProxy credential is invalid",
            ));
        }
        Ok(bytes)
    }

    async fn fetch_cliproxy_models(&self) -> Result<Vec<u8>, ProtocolError> {
        let endpoint = self.endpoint("agent/v1/cliproxy/models").map(|mut url| {
            url.query_pairs_mut().append_pair("clientRouting", "true");
            url
        });
        self.get_bytes(endpoint, 4 * 1024 * 1024).await
    }

    pub async fn bundle(&self, skill: &AssignmentSkill) -> Result<Bundle, ProtocolError> {
        self.bundle_content(&skill.bundle_digest, skill.size, &skill.schema)
            .await
    }

    pub async fn file(&self, file: &AssignmentFile) -> Result<Bundle, ProtocolError> {
        let digest = file
            .bundle_digest
            .as_deref()
            .ok_or(ProtocolError::InvalidResponse(
                "managed file digest is missing",
            ))?;
        let size = file.size.ok_or(ProtocolError::InvalidResponse(
            "managed file size is missing",
        ))?;
        let schema = file
            .schema
            .as_deref()
            .ok_or(ProtocolError::InvalidResponse(
                "managed file schema is missing",
            ))?;
        self.bundle_content(digest, size, schema).await
    }

    async fn bundle_content(
        &self,
        digest: &str,
        size: i64,
        expected_schema: &str,
    ) -> Result<Bundle, ProtocolError> {
        if size < 0 || size as usize > MAX_CONTENT_BYTES {
            return Err(ProtocolError::ResponseTooLarge {
                limit: MAX_CONTENT_BYTES,
            });
        }
        let mut url = self.endpoint("agent/v1/bundles")?;
        url.path_segments_mut()
            .map_err(|_| ProtocolError::Configuration("server URL cannot be a base"))?
            .push(digest);
        let response = self
            .authenticated()?
            .get(url)
            .send()
            .await
            .map_err(ProtocolError::transport)?;
        let response = success(response)?;
        let schema = response
            .headers()
            .get("x-fleet-bundle-schema")
            .and_then(|x| x.to_str().ok())
            .ok_or(ProtocolError::InvalidResponse(
                "bundle schema header is missing",
            ))?
            .to_owned();
        if schema != expected_schema {
            return Err(ProtocolError::InvalidResponse(
                "bundle schema does not match assignment",
            ));
        }
        let bytes = read_bounded(response, MAX_CONTENT_BYTES).await?;
        if bytes.len() as i64 != size {
            return Err(ProtocolError::InvalidResponse(
                "bundle size does not match assignment",
            ));
        }
        Ok(Bundle {
            digest: digest.to_owned(),
            schema,
            bytes,
        })
    }

    /// Reports the state of an Attempt. A 404 [`ATTEMPT_NOT_FOUND`] is a
    /// [`ProtocolError::Refused`].
    pub async fn report(
        &self,
        attempt_id: Uuid,
        state: ConvergenceState,
        error_code: Option<&str>,
    ) -> Result<ReportResponse, ProtocolError> {
        let response = self
            .authenticated()?
            .post(self.endpoint("agent/v1/reports")?)
            .json(&ReportRequest {
                attempt_id,
                state,
                error_code,
            })
            .send()
            .await
            .map_err(ProtocolError::transport)?;
        decode(refusal(response, StatusCode::NOT_FOUND, ATTEMPT_NOT_FOUND).await?).await
    }

    /// Sends the failure detail of an Attempt whose failed report the Server has
    /// accepted. The response body is never read.
    pub async fn attempt_detail(
        &self,
        attempt_id: Uuid,
        detail: &AttemptDetail,
    ) -> Result<(), ProtocolError> {
        // Keeps the client's 30 s timeout; `detail::deliver` wraps the call in
        // its own shorter limit.
        let response = self
            .send_json(
                Method::POST,
                &format!("agent/v1/attempts/{attempt_id}/detail"),
                detail,
                MAX_DETAIL_REQUEST_BYTES,
                None,
            )
            .await?;
        success(response)?;
        Ok(())
    }

    /// Sends the latest disk usage. Best effort: the response body is never
    /// read, and the caller decides when to try again.
    pub async fn disk_usage(&self, report: &DiskUsageReport) -> Result<(), ProtocolError> {
        self.send_report(
            Method::PUT,
            "agent/v1/disk-usage",
            report,
            MAX_DISK_USAGE_REQUEST_BYTES,
        )
        .await
    }

    /// Sends the machine and Agent information. Best effort like
    /// [`Api::disk_usage`]: the response body is never read.
    pub async fn telemetry(&self, report: &TelemetryReport) -> Result<(), ProtocolError> {
        self.send_report(
            Method::PUT,
            "agent/v1/telemetry",
            report,
            MAX_TELEMETRY_REQUEST_BYTES,
        )
        .await
    }

    /// Sends the files repaired in one Target. Best effort like
    /// [`Api::disk_usage`]: the response body is never read.
    pub async fn drift(&self, report: &DriftReport) -> Result<(), ProtocolError> {
        self.send_report(
            Method::POST,
            "agent/v1/drift",
            report,
            MAX_DRIFT_REQUEST_BYTES,
        )
        .await
    }

    /// Replaces the Targets this Node currently fails to repair. Best effort
    /// like [`Api::disk_usage`]: the response body is never read.
    pub async fn repair_failures(
        &self,
        report: &RepairFailuresReport,
    ) -> Result<(), ProtocolError> {
        self.send_report(
            Method::PUT,
            "agent/v1/repair-failures",
            report,
            MAX_REPAIR_REQUEST_BYTES,
        )
        .await
    }

    async fn send_report(
        &self,
        method: Method,
        path: &str,
        report: &impl Serialize,
        limit: usize,
    ) -> Result<(), ProtocolError> {
        let response = self
            .send_json(method, path, report, limit, Some(SIDE_REPORT_TIMEOUT))
            .await?;
        success(response)?;
        Ok(())
    }

    /// Sends `body` as JSON with the client identity and returns the response
    /// unchecked. A body over `limit` bytes is not sent. `timeout` replaces the
    /// client's 30 s default.
    async fn send_json(
        &self,
        method: Method,
        path: &str,
        body: &impl Serialize,
        limit: usize,
        timeout: Option<Duration>,
    ) -> Result<Response, ProtocolError> {
        let body = serde_json::to_vec(body).map_err(|_| ProtocolError::Json)?;
        if body.len() > limit {
            return Err(ProtocolError::RequestTooLarge { limit });
        }
        let mut request = self
            .authenticated()?
            .request(method, self.endpoint(path)?)
            .header(CONTENT_TYPE, "application/json");
        if let Some(timeout) = timeout {
            request = request.timeout(timeout);
        }
        request
            .body(body)
            .send()
            .await
            .map_err(ProtocolError::transport)
    }

    /// `GET` with the client identity; the body of a success response, at most
    /// `limit` bytes. `url` is checked only after the identity, as every caller
    /// did before this helper existed.
    async fn get_bytes(
        &self,
        url: Result<Url, ProtocolError>,
        limit: usize,
    ) -> Result<Vec<u8>, ProtocolError> {
        let response = self
            .authenticated()?
            .get(url?)
            .header(CAPABILITIES_HEADER, CAPABILITIES)
            .send()
            .await
            .map_err(ProtocolError::transport)?;
        read_bounded(success(response)?, limit).await
    }

    /// A client for loopback tests that speaks plain HTTP to a mock Server.
    #[cfg(test)]
    pub fn for_loopback_test(base: &str) -> Self {
        let client = versioned()
            .no_proxy()
            .redirect(Policy::none())
            .timeout(Duration::from_secs(5))
            .build()
            .unwrap();
        Self {
            base: Url::parse(base).unwrap(),
            anonymous: client.clone(),
            authenticated: Some(client),
            cliproxy: Arc::default(),
        }
    }

    /// The signed release manifest of `version`, as the Server mirrors it.
    pub async fn release_manifest(&self, version: &str) -> Result<Vec<u8>, ProtocolError> {
        self.get_bytes(
            self.release_url(version, &["manifest"]),
            MAX_RELEASE_MANIFEST_BYTES,
        )
        .await
    }

    /// The Ed25519 signature of the release manifest of `version`.
    pub async fn release_signature(&self, version: &str) -> Result<Vec<u8>, ProtocolError> {
        let bytes = self
            .get_bytes(
                self.release_url(version, &["signature"]),
                RELEASE_SIGNATURE_BYTES,
            )
            .await?;
        if bytes.len() != RELEASE_SIGNATURE_BYTES {
            return Err(ProtocolError::InvalidResponse(
                "release signature has the wrong size",
            ));
        }
        Ok(bytes)
    }

    /// Streams the release binary of `version` for `platform` (`{os}-{arch}`)
    /// to `sink`, failing as soon as more than `limit` bytes arrive. Returns
    /// the number of bytes received.
    pub async fn release_binary(
        &self,
        version: &str,
        platform: &str,
        limit: u64,
        mut sink: impl FnMut(&[u8]) -> std::io::Result<()>,
    ) -> Result<u64, ProtocolError> {
        let mut response = success(
            self.authenticated()?
                .get(self.release_url(version, &["binaries", platform])?)
                .timeout(RELEASE_BINARY_TIMEOUT)
                .send()
                .await
                .map_err(ProtocolError::transport)?,
        )?;
        let too_large = ProtocolError::ResponseTooLarge {
            limit: usize::try_from(limit).unwrap_or(usize::MAX),
        };
        if response
            .content_length()
            .is_some_and(|length| length > limit)
        {
            return Err(too_large);
        }
        let mut total = 0u64;
        while let Some(chunk) = response.chunk().await.map_err(ProtocolError::transport)? {
            total += chunk.len() as u64;
            if total > limit {
                return Err(too_large);
            }
            sink(&chunk).map_err(|_| {
                ProtocolError::InvalidResponse("could not store the release binary")
            })?;
        }
        Ok(total)
    }

    /// Reports the progress of a requested update. Returns false when the
    /// Server has no matching update (409), for example because it was
    /// cancelled.
    pub async fn agent_update_report(
        &self,
        update: &AgentUpdate,
        state: AgentUpdateState,
        error_code: Option<&str>,
    ) -> Result<bool, ProtocolError> {
        let response = self
            .send_json(
                Method::POST,
                "agent/v1/agent-update/report",
                &AgentUpdateReport {
                    update_id: update.update_id,
                    version: &update.version,
                    state,
                    error_code,
                },
                MAX_AGENT_UPDATE_REQUEST_BYTES,
                Some(SIDE_REPORT_TIMEOUT),
            )
            .await?;
        if response.status() == StatusCode::CONFLICT {
            return Ok(false);
        }
        success(response)?;
        Ok(true)
    }

    fn release_url(&self, version: &str, rest: &[&str]) -> Result<Url, ProtocolError> {
        let mut url = self.endpoint("agent/v1/agent-releases")?;
        url.path_segments_mut()
            .map_err(|_| ProtocolError::Configuration("server URL cannot be a base"))?
            .push(version)
            .extend(rest);
        Ok(url)
    }

    pub async fn renew(&self, csr: &str) -> Result<RenewalResponse, ProtocolError> {
        self.json(
            self.authenticated()?,
            Method::POST,
            "agent/v1/credentials/renew",
            Some(&RenewalRequest {
                certificate_request_pem: csr,
            }),
        )
        .await
    }

    pub async fn rename(&self, alias: &str) -> Result<RenameResponse, ProtocolError> {
        self.json(
            self.authenticated()?,
            Method::PUT,
            "agent/v1/alias",
            Some(&AliasRequest { alias }),
        )
        .await
    }

    fn authenticated(&self) -> Result<&Client, ProtocolError> {
        self.authenticated
            .as_ref()
            .ok_or(ProtocolError::Configuration("client identity is required"))
    }

    fn endpoint(&self, path: &str) -> Result<Url, ProtocolError> {
        self.base
            .join(path)
            .map_err(|_| ProtocolError::Configuration("could not construct API URL"))
    }

    async fn json<B: Serialize + ?Sized, T: DeserializeOwned>(
        &self,
        client: &Client,
        method: Method,
        path: &str,
        body: Option<&B>,
    ) -> Result<T, ProtocolError> {
        let mut request = client.request(method, self.endpoint(path)?);
        if let Some(body) = body {
            request = request.json(body);
        }
        let response = request.send().await.map_err(ProtocolError::transport)?;
        decode(response).await
    }
}

/// A client builder whose every request names [`PROTOCOL_VERSION`].
fn versioned() -> ClientBuilder {
    // reqwest 0.12 falls back only to rustls's deprecated ring provider, so the
    // process default must be set first. An `Err` means it already is.
    let _ = rustls::crypto::aws_lc_rs::default_provider().install_default();
    let mut headers = HeaderMap::new();
    headers.insert(PROTOCOL_HEADER, HeaderValue::from(PROTOCOL_VERSION));
    Client::builder().default_headers(headers)
}

async fn decode<T: DeserializeOwned>(response: Response) -> Result<T, ProtocolError> {
    let bytes = read_bounded(success(response)?, MAX_JSON_BYTES).await?;
    serde_json::from_slice(&bytes).map_err(|_| ProtocolError::Json)
}

/// The response unchanged, unless it has `status` and a `{ "code" }` body
/// naming `code`: then [`ProtocolError::Refused`]. Another body with `status`
/// is [`ProtocolError::Http`].
async fn refusal(
    response: Response,
    status: StatusCode,
    code: &'static str,
) -> Result<Response, ProtocolError> {
    if response.status() != status {
        return Ok(response);
    }
    #[derive(serde::Deserialize)]
    struct ErrorBody {
        code: String,
    }
    let named = read_bounded(response, MAX_ERROR_BYTES)
        .await
        .ok()
        .and_then(|bytes| serde_json::from_slice::<ErrorBody>(&bytes).ok())
        .is_some_and(|body| body.code == code);
    Err(if named {
        ProtocolError::Refused { status, code }
    } else {
        ProtocolError::Http(status)
    })
}

fn success(response: Response) -> Result<Response, ProtocolError> {
    if response.status().is_success() {
        Ok(response)
    } else {
        Err(ProtocolError::Http(response.status()))
    }
}

async fn read_bounded(mut response: Response, limit: usize) -> Result<Vec<u8>, ProtocolError> {
    if response
        .content_length()
        .is_some_and(|length| length > limit as u64)
    {
        return Err(ProtocolError::ResponseTooLarge { limit });
    }
    let mut output = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(ProtocolError::transport)? {
        if output
            .len()
            .checked_add(chunk.len())
            .is_none_or(|length| length > limit)
        {
            return Err(ProtocolError::ResponseTooLarge { limit });
        }
        output.extend_from_slice(&chunk);
    }
    Ok(output)
}

#[derive(Debug, Clone)]
pub struct Bundle {
    pub digest: String,
    pub schema: String,
    pub bytes: Vec<u8>,
}

#[cfg(test)]
mod tests {
    use super::*;
    use rustls::pki_types::{CertificateDer, PrivateKeyDer};

    #[test]
    fn poll_fixture_matches_server_wire_contract() {
        let poll: PollResponse = serde_json::from_str(r#"{"workspaceId":"00000000-0000-0000-0000-000000000001","nodeId":"00000000-0000-0000-0000-000000000002","assignment":{"assignmentId":"00000000-0000-0000-0000-000000000003","attemptId":"00000000-0000-0000-0000-000000000004","rolloutId":"00000000-0000-0000-0000-000000000005","desiredRevisionId":"00000000-0000-0000-0000-000000000006","targetName":"skills","target":{"base":"home","path":".agents/skills"},"skills":[{"name":"review","bundleDigest":"sha256:abc","size":12,"schema":"fleet.bundle/v1"}]},"nextPollSeconds":30}"#).unwrap();
        assert_eq!(poll.assignment.unwrap().skills[0].name, "review");
    }

    #[test]
    fn managed_file_fixture_accepts_content_and_removal_assignments() {
        let content: PollResponse = serde_json::from_str(r#"{"workspaceId":"00000000-0000-0000-0000-000000000001","nodeId":"00000000-0000-0000-0000-000000000002","assignment":{"assignmentId":"00000000-0000-0000-0000-000000000003","attemptId":"00000000-0000-0000-0000-000000000004","rolloutId":"00000000-0000-0000-0000-000000000005","desiredRevisionId":"00000000-0000-0000-0000-000000000006","targetName":"agent-file/claude","target":{"base":"home","path":".claude"},"skills":[],"file":{"name":"CLAUDE.md","bundleDigest":"sha256:abc","size":12,"schema":"fleet.file/v1"}},"nextPollSeconds":30}"#).unwrap();
        assert_eq!(content.assignment.unwrap().file.unwrap().name, "CLAUDE.md");

        let removal: AssignmentFile = serde_json::from_str(
            r#"{"name":"AGENTS.md","bundleDigest":null,"size":null,"schema":null}"#,
        )
        .unwrap();
        assert!(removal.bundle_digest.is_none());
    }

    #[test]
    fn ai_client_fixture_matches_server_wire_contract() {
        let poll: PollResponse = serde_json::from_str(r#"{"workspaceId":"00000000-0000-0000-0000-000000000001","nodeId":"00000000-0000-0000-0000-000000000002","assignment":{"assignmentId":"00000000-0000-0000-0000-000000000003","attemptId":"00000000-0000-0000-0000-000000000004","rolloutId":"00000000-0000-0000-0000-000000000005","desiredRevisionId":"00000000-0000-0000-0000-000000000006","targetName":"ai-client/codex","target":{"base":"home","path":".codex"},"skills":[],"aiClient":{"schema":"fleet.ai-client/v1","client":"codex","mode":"cliproxy","baseUrl":"https://proxy.example/v1","model":"gpt-6-astra"}},"nextPollSeconds":30}"#).unwrap();
        let ai = poll.assignment.unwrap().ai_client.unwrap();
        assert_eq!(ai.client, "codex");
        assert_eq!(ai.base_url.as_deref(), Some("https://proxy.example/v1"));
        assert_eq!(ai.model.as_deref(), Some("gpt-6-astra"));
    }

    #[test]
    fn report_uses_server_enum_and_omits_absent_error() {
        let value = serde_json::to_value(ReportRequest {
            attempt_id: Uuid::nil(),
            state: ConvergenceState::Succeeded,
            error_code: None,
        })
        .unwrap();
        assert_eq!(value["state"], "succeeded");
        assert!(value.get("errorCode").is_none());
    }

    #[test]
    fn rejects_unsafe_server_urls_before_reading_ca() {
        for url in [
            "http://fleet.example",
            "https://user:secret@fleet.example",
            "https://fleet.example/prefix",
            "https://fleet.example/?token=secret",
            "https://fleet.example/#fragment",
        ] {
            assert!(
                matches!(
                    Api::new(url, b"invalid CA", None),
                    Err(ProtocolError::Configuration(_))
                ),
                "accepted {url}"
            );
        }
    }

    #[test]
    fn json_errors_do_not_display_response_content() {
        let secret = "server-controlled-secret";
        let result: Result<ReportResponse, _> =
            serde_json::from_str(&format!(r#"{{"outcome":"{secret}","state":"failed"}}"#));
        let error = result.unwrap_err();
        let protocol_error = ProtocolError::Json;
        assert!(!protocol_error.to_string().contains(secret));
        assert!(format!("{protocol_error:?}").contains("Json"));
        assert!(error.to_string().contains(secret));
    }

    const POLL: &str = r#"{"workspaceId":"00000000-0000-0000-0000-000000000001","nodeId":"00000000-0000-0000-0000-000000000002","assignment":null,"nextPollSeconds":30}"#;
    const POLL_REQUESTED: &str = r#"{"workspaceId":"00000000-0000-0000-0000-000000000001","nodeId":"00000000-0000-0000-0000-000000000002","assignment":null,"nextPollSeconds":30,"diskUsageRequested":true}"#;

    #[test]
    fn poll_response_parses_with_and_without_disk_usage_requested() {
        let without: PollResponse = serde_json::from_str(POLL).unwrap();
        assert!(!without.disk_usage_requested);
        let with: PollResponse = serde_json::from_str(POLL_REQUESTED).unwrap();
        assert!(with.disk_usage_requested);
        let explicit_false = POLL_REQUESTED.replace("true", "false");
        let off: PollResponse = serde_json::from_str(&explicit_false).unwrap();
        assert!(!off.disk_usage_requested);
        // Other unknown fields are still rejected.
        let unknown = POLL.replace("}", r#","somethingElse":1}"#);
        assert!(serde_json::from_str::<PollResponse>(&unknown).is_err());
    }

    #[tokio::test]
    async fn every_poll_request_advertises_the_supported_capabilities() {
        let server =
            crate::test_support::MockServer::start(vec![(200, POLL), (200, POLL_REQUESTED)]);
        let client = Api::for_loopback_test(&server.url());
        assert!(!client.poll().await.unwrap().disk_usage_requested);
        assert!(client.poll().await.unwrap().disk_usage_requested);
        let requests = server.requests();
        assert_eq!(requests.len(), 2);
        for request in requests {
            assert_eq!(
                (request.method.as_str(), request.path.as_str()),
                ("POST", "/agent/v1/poll")
            );
            assert_eq!(
                request.header("x-fleet-agent-capabilities"),
                Some("disk-usage,agent-update,claude-skills,antigravity")
            );
        }
    }

    #[test]
    fn poll_response_parses_an_agent_update_request_and_nothing_else_new() {
        let without: PollResponse = serde_json::from_str(POLL).unwrap();
        assert_eq!(without.agent_update, None);
        const ID: &str = "7d3c2a91-5b8e-4f60-9a1d-2e4b6c8f0a13";
        let with: PollResponse = serde_json::from_str(&POLL.replace(
            '}',
            &format!(r#","agentUpdate":{{"version":"0.12.0","updateId":"{ID}"}}}}"#),
        ))
        .unwrap();
        assert_eq!(
            with.agent_update,
            Some(AgentUpdate {
                version: "0.12.0".to_owned(),
                update_id: ID.parse().unwrap(),
            })
        );
        // The request object itself is closed, so a future field needs a new capability.
        let extended = POLL.replace(
            '}',
            &format!(r#","agentUpdate":{{"version":"0.12.0","updateId":"{ID}","url":"x"}}}}"#),
        );
        assert!(serde_json::from_str::<PollResponse>(&extended).is_err());
        let without_id = POLL.replace('}', r#","agentUpdate":{"version":"0.12.0"}}"#);
        assert!(serde_json::from_str::<PollResponse>(&without_id).is_err());
    }

    #[tokio::test]
    async fn update_reports_have_the_wire_shape_and_a_409_means_not_requested() {
        let server = crate::test_support::MockServer::start(vec![(204, ""), (409, ""), (500, "")]);
        let client = Api::for_loopback_test(&server.url());
        let update = AgentUpdate {
            version: "0.12.0".to_owned(),
            update_id: Uuid::nil(),
        };
        assert!(
            client
                .agent_update_report(&update, AgentUpdateState::Downloading, None)
                .await
                .unwrap()
        );
        assert!(
            !client
                .agent_update_report(
                    &update,
                    AgentUpdateState::Failed,
                    Some("agent_update_digest")
                )
                .await
                .unwrap()
        );
        assert!(matches!(
            client
                .agent_update_report(&update, AgentUpdateState::Succeeded, None)
                .await,
            Err(ProtocolError::Http(StatusCode::INTERNAL_SERVER_ERROR))
        ));
        let requests = server.requests();
        assert_eq!(
            (requests[0].method.as_str(), requests[0].path.as_str()),
            ("POST", "/agent/v1/agent-update/report")
        );
        let bodies = requests
            .iter()
            .map(|request| serde_json::from_str::<serde_json::Value>(&request.body).unwrap())
            .collect::<Vec<_>>();
        assert_eq!(
            bodies[0],
            serde_json::json!({"updateId":Uuid::nil(),"version":"0.12.0","state":"downloading","errorCode":null})
        );
        assert_eq!(
            bodies[1],
            serde_json::json!({"updateId":Uuid::nil(),"version":"0.12.0","state":"failed","errorCode":"agent_update_digest"})
        );
    }

    #[tokio::test]
    async fn release_files_are_fetched_by_version_with_their_limits() {
        let manifest = "x".repeat(MAX_RELEASE_MANIFEST_BYTES + 1);
        let server = crate::test_support::MockServer::routes(vec![
            (
                "GET",
                "/agent/v1/agent-releases/0.12.0/manifest".to_owned(),
                200,
                manifest.into_bytes(),
            ),
            (
                "GET",
                "/agent/v1/agent-releases/0.12.0/signature".to_owned(),
                200,
                vec![1; 63],
            ),
            (
                "GET",
                "/agent/v1/agent-releases/0.12.0/binaries/linux-amd64".to_owned(),
                200,
                vec![7; 100],
            ),
        ]);
        let client = Api::for_loopback_test(&server.url());
        assert!(matches!(
            client.release_manifest("0.12.0").await,
            Err(ProtocolError::ResponseTooLarge { .. })
        ));
        assert!(matches!(
            client.release_signature("0.12.0").await,
            Err(ProtocolError::InvalidResponse(_))
        ));
        let mut received = Vec::new();
        let size = client
            .release_binary("0.12.0", "linux-amd64", 100, |chunk| {
                received.extend_from_slice(chunk);
                Ok(())
            })
            .await
            .unwrap();
        assert_eq!((size, received), (100, vec![7; 100]));
        assert!(matches!(
            client
                .release_binary("0.12.0", "linux-amd64", 99, |_| Ok(()))
                .await,
            Err(ProtocolError::ResponseTooLarge { .. })
        ));
        assert!(matches!(
            client.release_manifest("0.13.0").await,
            Err(ProtocolError::Http(StatusCode::NOT_FOUND))
        ));
    }

    #[tokio::test]
    async fn cliproxy_answers_are_fetched_once_per_client_failures_included() {
        let server = crate::test_support::MockServer::routes(vec![
            (
                "GET",
                "/agent/v1/cliproxy/credential".to_owned(),
                200,
                b"sk-one".to_vec(),
            ),
            (
                "GET",
                "/agent/v1/cliproxy/models?clientRouting=true".to_owned(),
                503,
                Vec::new(),
            ),
        ]);
        let client = Api::for_loopback_test(&server.url());
        let shared = client.clone();
        for api in [&client, &shared, &client] {
            assert_eq!(api.cliproxy_credential().await.unwrap(), b"sk-one");
            assert!(matches!(
                api.cliproxy_models().await,
                Err(ProtocolError::Http(StatusCode::SERVICE_UNAVAILABLE))
            ));
        }
        assert_eq!(server.requests().len(), 2);
        // A new client, as the next loop iteration builds, asks again.
        let next = Api::for_loopback_test(&server.url());
        next.cliproxy_credential().await.unwrap();
        next.cliproxy_models().await.unwrap_err();
        assert_eq!(server.requests().len(), 4);
    }

    #[tokio::test]
    async fn only_the_expected_code_with_its_status_is_a_refusal() {
        let refused = r#"{"code":"cliproxy_base_url_not_allowed"}"#;
        let server = crate::test_support::MockServer::start(vec![
            (403, refused),
            (403, r#"{"code":"cliproxy_credential_not_authorized"}"#),
            (403, "not json"),
            (404, refused),
            (404, r#"{"code":"attempt_not_found"}"#),
            (
                404,
                r#"{"code":"attempt_not_found","message":"Attempt was not found."}"#,
            ),
            (404, r#"{"code":"not_found"}"#),
            (403, r#"{"code":"attempt_not_found"}"#),
        ]);
        let client = Api::for_loopback_test(&server.url());
        // A fresh client per credential request: each keeps its first answer.
        let credential = || async {
            Api::for_loopback_test(&server.url())
                .cliproxy_credential()
                .await
        };
        let refusal = |code| ProtocolError::Refused {
            status: StatusCode::FORBIDDEN,
            code,
        };
        let error = credential().await.unwrap_err();
        assert!(error.is_refusal(CLIPROXY_BASE_URL_NOT_ALLOWED));
        assert!(!error.is_auth_failure());
        assert_eq!(
            error.to_string(),
            refusal(CLIPROXY_BASE_URL_NOT_ALLOWED).to_string()
        );
        for _ in 0..3 {
            assert!(matches!(credential().await, Err(ProtocolError::Http(_))));
        }
        let report = || client.report(Uuid::nil(), ConvergenceState::Failed, None);
        for _ in 0..2 {
            assert!(report().await.unwrap_err().is_refusal(ATTEMPT_NOT_FOUND));
        }
        for _ in 0..2 {
            assert!(matches!(report().await, Err(ProtocolError::Http(_))));
        }
    }

    fn sample_report() -> DiskUsageReport {
        DiskUsageReport {
            volumes: vec![
                DiskVolume {
                    label: "home",
                    total_bytes: 994662584320,
                    used_bytes: 871203905536,
                    available_bytes: 72818462720,
                },
                DiskVolume {
                    label: "state",
                    total_bytes: 10,
                    used_bytes: 4,
                    available_bytes: 6,
                },
            ],
        }
    }

    #[test]
    fn disk_usage_body_has_the_wire_shape() {
        assert_eq!(
            serde_json::to_value(sample_report()).unwrap(),
            serde_json::json!({"volumes":[
                {"label":"home","totalBytes":994662584320u64,"usedBytes":871203905536u64,"availableBytes":72818462720u64},
                {"label":"state","totalBytes":10,"usedBytes":4,"availableBytes":6}
            ]})
        );
    }

    #[tokio::test]
    async fn disk_usage_is_put_and_the_response_body_is_ignored() {
        let server = crate::test_support::MockServer::start(vec![(204, ""), (200, "not json")]);
        let client = Api::for_loopback_test(&server.url());
        client.disk_usage(&sample_report()).await.unwrap();
        client.disk_usage(&sample_report()).await.unwrap();
        let requests = server.requests();
        assert_eq!(requests[0].method, "PUT");
        assert_eq!(requests[0].path, "/agent/v1/disk-usage");
        assert_eq!(requests[0].header("content-type"), Some("application/json"));
        let body: serde_json::Value = serde_json::from_str(&requests[0].body).unwrap();
        assert_eq!(body["volumes"][0]["label"], "home");
    }

    #[tokio::test]
    async fn disk_usage_failures_are_errors_not_panics() {
        let server = crate::test_support::MockServer::start(vec![(404, ""), (429, "")]);
        let client = Api::for_loopback_test(&server.url());
        for expected in [StatusCode::NOT_FOUND, StatusCode::TOO_MANY_REQUESTS] {
            let error = client.disk_usage(&sample_report()).await.unwrap_err();
            assert!(matches!(error, ProtocolError::Http(status) if status == expected));
        }
    }

    #[tokio::test]
    async fn oversized_disk_usage_requests_are_not_sent() {
        let server = crate::test_support::MockServer::start(vec![(204, "")]);
        let client = Api::for_loopback_test(&server.url());
        let report = DiskUsageReport {
            volumes: vec![sample_report().volumes[0].clone(); 200],
        };
        assert!(matches!(
            client.disk_usage(&report).await,
            Err(ProtocolError::RequestTooLarge { .. })
        ));
        assert!(server.requests().is_empty());
    }

    /// Certificates for the trust tests: a CA key whose certificate can be
    /// reissued, as `setup.py --renew-ca` does, and server certificates under it.
    mod trust {
        use rcgen::{
            BasicConstraints, CertificateParams, DnType, ExtendedKeyUsagePurpose, IsCa, Issuer,
            KeyPair, KeyUsagePurpose, PKCS_ECDSA_P256_SHA256,
        };
        use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer};
        use time::{Duration, OffsetDateTime};

        pub fn key() -> KeyPair {
            KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap()
        }

        pub fn key_copy(key: &KeyPair) -> KeyPair {
            KeyPair::from_pem(&key.serialize_pem()).unwrap()
        }

        fn ca_params(days_left: i64) -> CertificateParams {
            let mut params = CertificateParams::new(Vec::<String>::new()).unwrap();
            params
                .distinguished_name
                .push(DnType::CommonName, "Fleet test CA");
            params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
            params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
            let now = OffsetDateTime::now_utc();
            params.not_before = now - Duration::days(400);
            params.not_after = now + Duration::days(days_left);
            params
        }

        pub fn ca_pem(key: &KeyPair, days_left: i64) -> String {
            ca_params(days_left).self_signed(key).unwrap().pem()
        }

        /// A server certificate for `localhost`, and its key, signed by `key`.
        pub fn server_certificate(
            key: KeyPair,
            days_left: i64,
        ) -> (CertificateDer<'static>, PrivateKeyDer<'static>) {
            let issuer = Issuer::new(ca_params(3650), key);
            let server_key = self::key();
            let mut params = CertificateParams::new(vec!["localhost".to_owned()]).unwrap();
            params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];
            params.use_authority_key_identifier_extension = true;
            let now = OffsetDateTime::now_utc();
            params.not_before = now - Duration::days(30);
            params.not_after = now + Duration::days(days_left);
            let certificate = params.signed_by(&server_key, &issuer).unwrap();
            (
                certificate.der().clone(),
                PrivatePkcs8KeyDer::from(server_key.serialize_der()).into(),
            )
        }

        pub fn identity_pem() -> Vec<u8> {
            let key = self::key();
            let certificate = CertificateParams::new(Vec::<String>::new())
                .unwrap()
                .self_signed(&key)
                .unwrap();
            format!("{}{}", certificate.pem(), key.serialize_pem()).into_bytes()
        }
    }

    /// Serves one TLS connection with `provider` and answers its request with
    /// [`POLL`]. Returns the port.
    fn serve_poll(
        provider: rustls::crypto::CryptoProvider,
        certificate: (CertificateDer<'static>, PrivateKeyDer<'static>),
    ) -> u16 {
        use std::io::{Read, Write};
        let config = rustls::ServerConfig::builder_with_provider(provider.into())
            .with_safe_default_protocol_versions()
            .unwrap()
            .with_no_client_auth()
            .with_single_cert(vec![certificate.0], certificate.1)
            .unwrap();
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        std::thread::spawn(move || {
            let (mut tcp, _) = listener.accept().unwrap();
            let mut connection = rustls::ServerConnection::new(config.into()).unwrap();
            let mut tls = rustls::Stream::new(&mut connection, &mut tcp);
            // A client that refuses the certificate ends the connection here.
            if tls.read(&mut [0; 4096]).is_ok() {
                let response = format!(
                    "HTTP/1.1 200 OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{POLL}",
                    POLL.len()
                );
                let _ = tls.write_all(response.as_bytes());
                let _ = tls.flush();
            }
        });
        port
    }

    /// Polls a Server that uses the same TLS stack as the Agent.
    async fn poll_trusting(
        ca_pem: &str,
        certificate: (CertificateDer<'static>, PrivateKeyDer<'static>),
    ) -> Result<PollResponse, ProtocolError> {
        let provider = rustls::crypto::aws_lc_rs::default_provider();
        poll_with(provider, ca_pem, certificate).await
    }

    async fn poll_with(
        provider: rustls::crypto::CryptoProvider,
        ca_pem: &str,
        certificate: (CertificateDer<'static>, PrivateKeyDer<'static>),
    ) -> Result<PollResponse, ProtocolError> {
        let port = serve_poll(provider, certificate);
        Api::new(
            &format!("https://localhost:{port}"),
            ca_pem.as_bytes(),
            Some(&trust::identity_pem()),
        )?
        .poll()
        .await
    }

    // rustls deprecated its ring provider, which has no post-quantum key
    // exchange. The Agent's provider must reach a Server that offers only that.
    #[tokio::test]
    async fn an_agent_negotiates_post_quantum_key_exchange() {
        let provider = rustls::crypto::CryptoProvider {
            kx_groups: vec![rustls::crypto::aws_lc_rs::kx_group::X25519MLKEM768],
            ..rustls::crypto::aws_lc_rs::default_provider()
        };
        let key = trust::key();
        let ca_pem = trust::ca_pem(&key, 300);
        let certificate = trust::server_certificate(key, 90);
        poll_with(provider, &ca_pem, certificate).await.unwrap();
    }

    #[tokio::test]
    async fn a_server_certificate_renewed_under_the_same_ca_needs_nothing_from_the_agent() {
        let key = trust::key();
        let ca_pem = trust::ca_pem(&key, 300);
        let first = trust::server_certificate(trust::key_copy(&key), 10);
        let renewed = trust::server_certificate(trust::key_copy(&key), 90);
        assert_ne!(first.0, renewed.0);
        poll_trusting(&ca_pem, first).await.unwrap();
        poll_trusting(&ca_pem, renewed).await.unwrap();
    }

    // Extending the CA relies on this: an enrolled Agent keeps the CA certificate
    // it received, and rustls takes only the name and key from a trust anchor.
    // If an upgrade makes this fail, Agents stop connecting when that certificate
    // expires, so docs/technical-design/tls-certificates.md must change first.
    #[tokio::test]
    async fn an_agent_keeps_trusting_a_ca_whose_certificate_it_holds_has_expired() {
        let key = trust::key();
        let expired_ca_pem = trust::ca_pem(&key, -1);
        let certificate = trust::server_certificate(key, 90);
        poll_trusting(&expired_ca_pem, certificate).await.unwrap();
    }

    #[tokio::test]
    async fn every_certificate_in_a_ca_file_is_trusted() {
        let key = trust::key();
        let bundle = format!(
            "{}{}",
            trust::ca_pem(&trust::key(), 300),
            trust::ca_pem(&key, 300)
        );
        let certificate = trust::server_certificate(key, 90);
        poll_trusting(&bundle, certificate).await.unwrap();
    }

    #[tokio::test]
    async fn the_expired_ca_trusts_only_its_own_key() {
        let expired_ca_pem = trust::ca_pem(&trust::key(), -1);
        let certificate = trust::server_certificate(trust::key(), 90);
        assert!(matches!(
            poll_trusting(&expired_ca_pem, certificate).await,
            Err(ProtocolError::Transport(_))
        ));
    }

    #[tokio::test]
    async fn an_agent_refuses_a_server_certificate_from_another_ca() {
        let ca_pem = trust::ca_pem(&trust::key(), 300);
        let certificate = trust::server_certificate(trust::key(), 90);
        assert!(matches!(
            poll_trusting(&ca_pem, certificate).await,
            Err(ProtocolError::Transport(_))
        ));
    }

    #[tokio::test]
    async fn an_agent_refuses_an_expired_server_certificate_under_a_trusted_ca() {
        let key = trust::key();
        let ca_pem = trust::ca_pem(&key, 300);
        let certificate = trust::server_certificate(key, -1);
        assert!(matches!(
            poll_trusting(&ca_pem, certificate).await,
            Err(ProtocolError::Transport(_))
        ));
    }

    fn sample_telemetry() -> TelemetryReport {
        crate::telemetry::fixture()
    }

    #[tokio::test]
    async fn telemetry_is_put_and_the_response_body_is_ignored() {
        let server = crate::test_support::MockServer::start(vec![(204, ""), (200, "not json")]);
        let client = Api::for_loopback_test(&server.url());
        client.telemetry(&sample_telemetry()).await.unwrap();
        client.telemetry(&sample_telemetry()).await.unwrap();
        let requests = server.requests();
        assert_eq!(requests[0].method, "PUT");
        assert_eq!(requests[0].path, "/agent/v1/telemetry");
        assert_eq!(requests[0].header("content-type"), Some("application/json"));
        let body: serde_json::Value = serde_json::from_str(&requests[0].body).unwrap();
        assert_eq!(body["agentVersion"], "0.9.0");
    }

    #[tokio::test]
    async fn telemetry_failures_are_errors_not_panics() {
        let server = crate::test_support::MockServer::start(vec![(404, ""), (429, "")]);
        let client = Api::for_loopback_test(&server.url());
        for expected in [StatusCode::NOT_FOUND, StatusCode::TOO_MANY_REQUESTS] {
            let error = client.telemetry(&sample_telemetry()).await.unwrap_err();
            assert!(matches!(error, ProtocolError::Http(status) if status == expected));
        }
    }

    #[tokio::test]
    async fn oversized_telemetry_requests_are_not_sent() {
        let server = crate::test_support::MockServer::start(vec![(204, "")]);
        let client = Api::for_loopback_test(&server.url());
        let mut report = sample_telemetry();
        report.hostname = Some("x".repeat(MAX_TELEMETRY_REQUEST_BYTES));
        assert!(matches!(
            client.telemetry(&report).await,
            Err(ProtocolError::RequestTooLarge { .. })
        ));
        assert!(server.requests().is_empty());
    }
}
