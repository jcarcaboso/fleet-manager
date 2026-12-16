/**
 * Wire types of the Operator API under `/dashboard/api`.
 *
 * The response and request types of the Operator routes are generated: `src/api/generated/operator.ts` comes from
 * `contracts/operator/openapi.json` (`npm run gen:api`), which the Server tests keep equal to the document the Server publishes.
 * The names below are aliases of those schemas, so the rest of the app does not depend on the Server's C# type names.
 *
 * Hand-written here: the routes only the dashboard has (`csrf`, `login`, `session`, `logout`, `account/password`, `accounts`), which are not
 * in the Operator document; the conventions (`Page`, `ErrorBody`, `QueryParams`); and the vocabularies the dashboard knows for fields the
 * Server sends as plain strings (`Scope`, `IssueSeverity`, …). JSON is camelCase, enums are snake_case, timestamps are ISO 8601 UTC strings.
 */
import type { AiClientId } from './aiClients';
import type { components } from './generated/operator';

/** A schema of the Operator OpenAPI document. */
export type Schema<K extends keyof components['schemas']> = components['schemas'][K];

/**
 * `T` with the fields `K` optional: the current Server always sends them, but a Server released before they existed does not,
 * so the dashboard must handle their absence.
 */
export type FromOlderServer<T, K extends keyof T> = Omit<T, K> & Partial<Pick<T, K>>;

/** ISO 8601 UTC timestamp, for example `2026-10-25T14:29:10Z`. */
export type IsoTime = string;
/** Node ID or enrollment link ID etc. (a UUID). */
export type Uuid = string;

/* ------------------------------------------------------------------ conventions */

/** Operator scope. `admin` includes `operate`, which includes `read`. */
export type Scope = 'read' | 'operate' | 'admin';

/** A list response. `nextCursor` is opaque and valid only with the `order` it came from. */
export interface Page<T> {
  items: T[];
  nextCursor: string | null;
}

/** Every error response body: the HTTP status carries the class, `code` is snake_case. Some codes add fields (see `pinned_model_excluded`). */
export interface ErrorBody {
  code: string;
  message: string;
  [extra: string]: unknown;
}

/** Query parameters accepted by `ApiClient.get`. `undefined`, `null` and `''` are left out of the URL. */
export type QueryParams = Record<string, string | number | boolean | null | undefined>;

/* ------------------------------------------------------------------ session and accounts (dashboard-only routes, hand-written) */

export interface SessionInfo {
  actor: string;
  scope: Scope;
  /** `true` until the account replaces a password it was given (the default `fleet` account, a new or reset account). */
  mustChangePassword: boolean;
}
export interface CsrfResponse {
  token: string;
}
export interface LoginRequest {
  name: string;
  password: string;
}
export interface ChangePasswordRequest {
  currentPassword: string;
  newPassword: string;
}
/** A dashboard account (`GET accounts`, admin only). Names are lowercase. */
export interface Account {
  name: string;
  scope: Scope;
  mustChangePassword: boolean;
  createdAt: string;
  updatedAt: string;
}
export interface AccountList {
  items: Account[];
}
export interface CreateAccountRequest {
  name: string;
  password: string;
  scope: Scope;
}
export interface AccountScopeRequest {
  scope: Scope;
}
export interface ResetPasswordRequest {
  password: string;
}
export type LoginResponse = SessionInfo;
export interface LogoutResponse {
  signedOut: boolean;
}
export interface DeleteAccountResponse {
  deleted: boolean;
}

/* ------------------------------------------------------------------ vocabularies of string fields */

/** `macos` and `linux` today; a newer Agent may report another value, so the dashboard treats it as free text. */
export type Platform = 'macos' | 'linux' | (string & {});
export type InstallMethod = 'managed' | 'homebrew' | 'cargo' | 'binary';
export type ServiceManager = 'systemd' | 'launchd' | 'none';
/** Step names an Agent reports for a failed Attempt. A newer Agent may send another one. */
export type AttemptStep = 'lock' | 'download' | 'verify' | 'stage' | 'activate' | 'recover' | 'receipt' | 'configure' | 'validate' | (string & {});
/** `requested`, `downloading` and `restarting` are active; the others are finished. A newer Server may send another state. */
export type AgentUpdateState = 'requested' | 'downloading' | 'restarting' | 'succeeded' | 'failed' | 'cancelled' | (string & {});
export type IssueSeverity = 'error' | 'warning';
export type IssueStateKey = 'open' | 'acknowledged' | 'snoozed';
export type IssueAction = 'acknowledge' | 'snooze' | 'reopen';
export type ErrorSource = 'agent' | 'server' | 'issue';
export type CatalogOutcome = 'succeeded' | 'failed';
export type ModelRoutingGroup = 'claude' | 'gpt' | 'gemini' | 'other';
/** An AI client that can use a CLIProxy connection and so be named in a model route. */
export type ModelClient = AiClientId;

/* ------------------------------------------------------------------ nodes */

export type Freshness = Schema<'FreshnessState'>;
export type AssignmentState = Schema<'ConvergenceState'>;
/** Assignments or Targets per state. */
export type StateCounts = Schema<'TargetStateCounts'>;

/** The fullest volume of a Node, in `GET nodes` items. `null` when the Node never reported. */
export type NodeListDisk = Schema<'NodeDiskSummary'>;
export type DiskVolume = Schema<'NodeDiskVolume'>;
/** `GET nodes/{node}` disk. `null` when the Node never reported and no refresh is pending. */
export type NodeDisk = Schema<'NodeDisk'>;
/** `selfUpdate` and `latestVersion` are missing from older Servers. */
export type NodeListAgent = FromOlderServer<Schema<'NodeAgentSummary'>, 'selfUpdate' | 'latestVersion'>;
export type NodeAgent = FromOlderServer<Schema<'NodeAgent'>, 'selfUpdate'>;
/** The latest update of a Node's Agent (`GET nodes` items and `GET nodes/{node}`). `null` when the Node never had one. */
export type AgentUpdate = Schema<'AgentUpdateStatus'>;
/** An item of `GET nodes`. */
export type NodeListItem = Schema<'NodeStatus'>;
export type NodeCredential = Schema<'NodeCredentialStatus'>;
export type TargetDesiredRevision = Schema<'DesiredRevisionStatus'>;
export type TargetLatestAttempt = Schema<'NodeLatestAttempt'>;
export type TargetSkill = Schema<'SnapshotSkill'>;
export type TargetFile = Schema<'SnapshotFile'>;
export type TargetAiClient = Schema<'NodeAiClientStatus'>;
export type NodeTarget = Schema<'NodeTargetStatus'>;
/** Files the Agent repaired in a Target it owns. */
export type DriftEvent = Schema<'NodeDriftEvent'>;
/** `GET nodes/{node}`. */
export type NodeDetail = Schema<'NodeDetail'>;
/** An item of `GET nodes/{node}/attempts` (newest first). */
export type NodeAttempt = Schema<'NodeAttemptStatus'>;
export type CheckinBucket = Schema<'CheckinBucket'>;
export type CheckinsResponse = Schema<'NodeCheckins'>;

export type RetryRequest = Schema<'RetryRequest'>;
export type RetryResponse = Schema<'RetryResult'>;
export type RenameRequest = Schema<'OperatorRenameAliasRequest'>;
export type RenameResponse = Schema<'NodeAliasResult'>;
export type RevokeNodeResponse = Schema<'RevokeResult'>;
export type RemoveNodeRequest = Schema<'RemoveNodeRequest'>;
export type RemoveNodeResponse = Schema<'RemoveResult'>;
export type DiskRefreshResponse = Schema<'DiskRefreshRequested'>;
/** `POST agent-updates` (admin): either `nodes` (1 to 500 Node IDs or aliases) or `allOutdated: true`, never both. */
export type AgentUpdatesRequest = Schema<'AgentUpdatesRequest'>;
/** One Node's result: the requested update, or why it was not requested (`code` and `message` as in an error body). */
export type AgentUpdateResult = Schema<'AgentUpdateResult'>;
export type AgentUpdatesResponse = Schema<'AgentUpdatesResponse'>;

/* ------------------------------------------------------------------ issues and the error catalog */

/** `state` is missing from Servers before issue states. */
export type Issue = FromOlderServer<Schema<'OperatorIssue'>, 'state'>;
/** `GET issues` is not paged and holds at most 200 items. */
export type IssuesResponse = Schema<'ItemListOfOperatorIssue'>;
export type IssueStateRequest = Schema<'IssueStateRequest'>;
/** `POST issues/state` answers with the updated issue. */
export type IssueStateResponse = Issue;
export type ErrorCatalogEntry = Schema<'ErrorCatalogEntry'>;
export type ErrorsResponse = Schema<'ItemListOfErrorCatalogEntry'>;

/* ------------------------------------------------------------------ source, revisions, rollouts, audit */

export type ScanOutcome = Schema<'SourceScanOutcome'>;
export type SourceStatus = Schema<'SourceScanStatus'>;
export type SourceScan = Schema<'SourceScanEntry'>;
/** `POST source/rescan`: `outcome` and, depending on it, the other fields. */
export type RescanResponse = Schema<'SourceRescanResponse'>;
export type CommitInfo = Schema<'CommitMetadata'>;
/** An item of `GET desired-revisions`. `commit` is `null` for a revision accepted before commit metadata was recorded. */
export type DesiredRevisionItem = Schema<'DesiredRevisionSummary'>;
export type RevisionSkillChanges = Schema<'SkillChanges'>;
export type RevisionTargetChanges = Schema<'TargetChanges'>;
/** `GET desired-revisions/{id}`: the revision, the previous one and what changed. */
export type DesiredRevisionDetail = Schema<'DesiredRevisionDetail'>;
/** An item of `GET rollouts`: the assignments per state sit at the top level. */
export type RolloutItem = Schema<'RolloutStatus'>;
export type RolloutTargetState = Schema<'RolloutTargetProgress'>;
export type RolloutNode = Schema<'RolloutNodeProgress'>;
/** `GET rollouts/{id}`: at most 500 Nodes, ordered by name. */
export type RolloutDetail = Schema<'RolloutDetail'>;
/** An item of `GET rollouts/{id}/attempts`. */
export type RolloutAttempt = Schema<'AttemptStatus'>;
/** An item of `GET warnings`. */
export type RevisionWarning = Schema<'WarningStatus'>;
export type AuditEvent = Schema<'AuditEventStatus'>;

/* ------------------------------------------------------------------ enrollment */

export type EnrollmentLinkState = Schema<'EnrollmentLinkState'>;
/** Tokens and links are never returned by the list routes. */
export type EnrollmentLink = Schema<'EnrollmentLinkStatus'>;
export type CreateEnrollmentLinkRequest = Schema<'LinkRequest'>;
/** The only response that carries the one-time `link` (`SERVER_ORIGIN/enroll#fleet-v1=…`). */
export type CreateEnrollmentLinkResponse = Schema<'EnrollmentLinkCreated'>;
export type RevokeLinkResponse = Schema<'RevokeResult'>;

/* ------------------------------------------------------------------ CLIProxy */

export type CatalogStatus = Schema<'CliProxyCatalogStatus'>;
export type CliProxyStatus = Schema<'CliProxyStatus'>;
export type SelectionPolicy = Schema<'CliProxySelectionPolicy'>;
export type SelectionModel = Schema<'CliProxySelectionModel'>;
export type CatalogSelection = Schema<'CliProxySelectionCatalog'>;
export type CliProxySelectionResponse = Schema<'CliProxySelectionList'>;
export type SaveSelectionRequest = Schema<'SelectionRequest'>;
export type SaveSelectionResponse = Schema<'CliProxySelectionSaved'>;
/** The 409 body of `pinned_model_excluded` lists the models a Node is assigned. */
export interface PinnedModelExcludedBody extends ErrorBody {
  code: 'pinned_model_excluded';
  models: string[];
}
