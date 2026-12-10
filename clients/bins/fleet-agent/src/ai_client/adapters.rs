use super::{ContextLimits, ModelCache, Receipt, Reconciler};
use anyhow::{Result, bail};
use std::{
    collections::BTreeMap,
    fmt,
    hash::{Hash, Hasher},
    path::{Path, PathBuf},
};

mod antigravity;
mod claude;
mod codex;
pub(super) mod opencode;

/// Every AI client the Agent configures, one row each. Adding a client means
/// an adapter module and a row here. The rows match the Server's
/// `AiClientRegistry`, which `contracts/operator/ai-clients.json` lists; the
/// tests below compare the two.
const CLIENTS: [Client; 4] = [
    Client {
        name: "codex",
        target_path: ".codex",
        agent_file: "AGENTS.md",
        skills: None,
        capability: None,
        behaviour: &codex::BEHAVIOUR,
    },
    Client {
        name: "opencode",
        target_path: ".config/opencode",
        agent_file: "AGENTS.md",
        skills: None,
        capability: None,
        behaviour: &opencode::BEHAVIOUR,
    },
    Client {
        name: "claude",
        target_path: ".claude",
        agent_file: "CLAUDE.md",
        skills: Some((".claude/skills", "claude-skills")),
        capability: None,
        behaviour: &claude::BEHAVIOUR,
    },
    Client {
        name: "antigravity",
        target_path: ".gemini",
        agent_file: "GEMINI.md",
        skills: Some((".gemini/config/skills", "antigravity")),
        capability: Some("antigravity"),
        behaviour: &antigravity::BEHAVIOUR,
    },
];

/// One AI client: where the Server may point its Targets and how the Agent
/// configures it.
struct Client {
    /// The client's name in Assignments, Target names and receipts.
    name: &'static str,
    /// The directory below home that holds the client's agent file and
    /// configuration: the path of its `ai-client/` and `agent-file/` Targets.
    target_path: &'static str,
    agent_file: &'static str,
    /// The client's own `skills/<name>` Target, at a fixed directory below
    /// home, and the capability the Agent announces for it.
    skills: Option<(&'static str, &'static str)>,
    /// The capability the Agent announces before the Server serves the
    /// client's `ai-client/` and `agent-file/` Targets, if one is needed. The
    /// tests check that `protocol` announces it.
    #[cfg_attr(not(test), expect(dead_code))]
    capability: Option<&'static str>,
    behaviour: &'static Behaviour,
}

type Config<'a> = Option<&'a [u8]>;
type RemoveKey = fn(Config<'_>) -> Result<Option<Vec<u8>>>;

/// What an adapter module provides.
pub(super) struct Behaviour {
    /// The config file, given the client's directory.
    pub(super) config_path: fn(&Path) -> PathBuf,
    /// Renders the Fleet settings into the config and writes any auxiliary
    /// state they refer to.
    pub(super) apply_proxy: fn(&Proxy<'_>) -> Result<Rendered>,
    /// A receipt for Fleet settings found in the config without a receipt,
    /// given the Agent's state directory.
    pub(super) orphan_receipt: fn(&Path, Config<'_>) -> Result<Option<Receipt>>,
    pub(super) restore: fn(Config<'_>, &Receipt) -> Result<Vec<u8>>,
    pub(super) config_is_empty: fn(&[u8]) -> Result<bool>,
    /// For a client whose configuration holds the CLIProxy key itself rather
    /// than a reference to the Agent's key file: the config without the key,
    /// or `None` when Fleet owns no setting holding it. Its file is then
    /// always private to the user.
    pub(super) remove_key: Option<RemoveKey>,
    /// A file in the Agent's state directory that the settings refer to,
    /// removed with them.
    pub(super) auxiliary_state: Option<&'static str>,
    /// A check on the config file before Fleet reads or writes it, given the
    /// home directory.
    pub(super) check_managed_file: Option<fn(&Path, &Path) -> Result<()>>,
}

/// The input of [`Behaviour::apply_proxy`].
pub(super) struct Proxy<'a> {
    pub(super) state: &'a Path,
    pub(super) old: Option<&'a [u8]>,
    pub(super) previous: Option<&'a Receipt>,
    pub(super) base_url: &'a str,
    pub(super) model: Option<&'a str>,
    /// The models this client may use, in catalog order.
    pub(super) models: &'a [String],
    pub(super) efforts: &'a BTreeMap<String, Vec<String>>,
    pub(super) context_limits: &'a BTreeMap<String, ContextLimits>,
    /// The Agent's private CLIProxy key file.
    pub(super) key_path: &'a Path,
    /// Whether the Server's catalog routes models to clients.
    pub(super) routed: bool,
}

/// A client config with the Fleet settings applied, its receipt, and whether
/// Fleet-owned settings had been changed outside Fleet and were overwritten.
#[derive(Debug)]
pub(super) struct Rendered {
    pub(super) bytes: Vec<u8>,
    pub(super) receipt: Receipt,
    pub(super) drifted: bool,
}

/// A client from [`CLIENTS`]. Serialized as its name.
#[derive(Clone, Copy)]
pub(super) struct Adapter(&'static Client);

impl PartialEq for Adapter {
    fn eq(&self, other: &Self) -> bool {
        self.name() == other.name()
    }
}

impl Eq for Adapter {}

impl Hash for Adapter {
    fn hash<H: Hasher>(&self, state: &mut H) {
        self.name().hash(state);
    }
}

impl fmt::Debug for Adapter {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(self.name())
    }
}

impl serde::Serialize for Adapter {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(self.name())
    }
}

impl<'de> serde::Deserialize<'de> for Adapter {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let name = std::borrow::Cow::<str>::deserialize(deserializer)?;
        Self::find(&name).map_err(|_| {
            serde::de::Error::invalid_value(serde::de::Unexpected::Str(&name), &"an AI client")
        })
    }
}

/// The directory and file name of a client's agent file below home.
pub(super) fn agent_file(client: &str) -> Option<(&'static str, &'static str)> {
    Adapter::find(client)
        .ok()
        .map(|adapter| (adapter.0.target_path, adapter.0.agent_file))
}

/// The fixed directory below home of a client's own Skills Target.
pub(super) fn skills_path(client: &str) -> Option<&'static str> {
    Adapter::find(client)
        .ok()
        .and_then(|adapter| adapter.0.skills.map(|(path, _)| path))
}

impl Adapter {
    pub(super) fn find(name: &str) -> Result<Self> {
        CLIENTS
            .iter()
            .find(|client| client.name == name)
            .map(Self)
            .ok_or_else(|| anyhow::anyhow!("unsupported AI client"))
    }

    pub(super) const fn name(self) -> &'static str {
        self.0.name
    }

    /// Whether the client's configuration holds the CLIProxy key itself
    /// rather than a reference to the Agent's key file. Its file is then
    /// always private to the user.
    pub(super) const fn holds_secret(self) -> bool {
        self.0.behaviour.remove_key.is_some()
    }

    /// The Target path of the client's configuration, relative to the home
    /// directory, as Assignments name it.
    pub(super) const fn target_path(self) -> &'static str {
        self.0.target_path
    }

    pub(super) fn config_path(self, reconciler: &Reconciler) -> PathBuf {
        (self.0.behaviour.config_path)(&reconciler.home.join(self.target_path()))
    }

    pub(super) fn apply_proxy(
        self,
        reconciler: &Reconciler,
        old: Option<&[u8]>,
        previous: Option<&Receipt>,
        base_url: &str,
        model: Option<&str>,
        cache: &ModelCache,
    ) -> Result<Rendered> {
        // Per-model metadata is only used for the endpoint it was cached for.
        let metadata = Some(cache).filter(|cache| cache.base_url == base_url);
        let routing = metadata.and_then(|cache| cache.client_routing.as_ref());
        let skip_claude = metadata.is_none_or(|cache| cache.skip_claude_models_for_other_clients);
        let allowed_models: Vec<String> = cache
            .models
            .iter()
            .filter(|model| {
                routing.map_or_else(
                    // Without routes, Claude models may be kept for the Claude client.
                    || {
                        !skip_claude
                            || self.name() == "claude"
                            || !model.to_ascii_lowercase().starts_with("claude-")
                    },
                    |routing| routing.allows(self, model),
                )
            })
            .cloned()
            .collect();
        let models = allowed_models.as_slice();
        if models.is_empty() {
            bail!("no allowed CLIProxy models for {}", self.name());
        }
        if model.is_some_and(|selected| !models.iter().any(|model| model == selected)) {
            bail!("selected CLIProxy model is not allowed for {}", self.name());
        }
        let (efforts, context_limits) = metadata
            .map(|cache| (cache.reasoning_levels.clone(), cache.context_limits.clone()))
            .unwrap_or_default();
        (self.0.behaviour.apply_proxy)(&Proxy {
            state: &reconciler.state,
            old,
            previous,
            base_url,
            model,
            models,
            efforts: &efforts,
            context_limits: &context_limits,
            key_path: &reconciler.state.join("api-key"),
            routed: routing.is_some(),
        })
    }

    pub(super) fn check_managed_file(self, reconciler: &Reconciler, path: &Path) -> Result<()> {
        self.0
            .behaviour
            .check_managed_file
            .map_or(Ok(()), |check| check(&reconciler.home, path))
    }

    /// A receipt for Fleet settings found in the config without a receipt,
    /// so that native mode can remove them. `None` when there are none.
    pub(super) fn orphan_receipt(
        self,
        reconciler: &Reconciler,
        old: Option<&[u8]>,
    ) -> Result<Option<Receipt>> {
        (self.0.behaviour.orphan_receipt)(&reconciler.state, old)
    }

    /// The config without the CLIProxy key, for a client whose configuration
    /// holds the key itself, when Fleet owns the setting that holds it.
    /// `None` when there is no such key to remove.
    pub(super) fn remove_key(self, old: Option<&[u8]>) -> Result<Option<Vec<u8>>> {
        self.0
            .behaviour
            .remove_key
            .map_or(Ok(None), |remove| remove(old))
    }

    pub(super) fn restore(self, old: Option<&[u8]>, receipt: &Receipt) -> Result<Vec<u8>> {
        (self.0.behaviour.restore)(old, receipt)
    }

    pub(super) fn config_is_empty(self, bytes: &[u8]) -> Result<bool> {
        (self.0.behaviour.config_is_empty)(bytes)
    }

    pub(super) fn remove_auxiliary_state(self, reconciler: &Reconciler) -> Result<()> {
        self.0.behaviour.auxiliary_state.map_or(Ok(()), |name| {
            super::config_file::remove_state_file(&reconciler.state.join(name))
        })
    }
}

/// `config_is_empty` of a client whose config is a JSON object.
fn json_object_is_empty(bytes: &[u8]) -> Result<bool> {
    Ok(serde_json::from_slice::<serde_json::Value>(bytes)?
        .as_object()
        .is_some_and(|object| object.is_empty()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{Value, json};

    /// The Server's `AiClientRegistry`, which the dashboard is also checked
    /// against. A client added to one of the three and not the others fails
    /// one of the three test suites.
    const REGISTRY: &str = include_str!("../../../../../contracts/operator/ai-clients.json");

    #[test]
    fn clients_match_the_server_registry() {
        let registry: Value = serde_json::from_str(REGISTRY).unwrap();
        let by_id = |a: &Value, b: &Value| a["id"].as_str().cmp(&b["id"].as_str());
        let mut expected: Vec<Value> = registry["clients"]
            .as_array()
            .unwrap()
            .iter()
            .map(|client| {
                json!({
                    "id": client["id"],
                    "configPath": client["configPath"],
                    "agentFile": client["agentFile"],
                    "capability": client["capability"],
                    "skills": client["skills"],
                })
            })
            .collect();
        expected.sort_by(by_id);
        let mut actual: Vec<Value> = CLIENTS
            .iter()
            .map(|client| {
                json!({
                    "id": client.name,
                    "configPath": client.target_path,
                    "agentFile": client.agent_file,
                    "capability": client.capability,
                    "skills": client.skills.map(|(path, capability)| {
                        json!({ "path": path, "capability": capability })
                    }),
                })
            })
            .collect();
        actual.sort_by(by_id);
        assert_eq!(
            actual, expected,
            "the Agent's AI clients (CLIENTS) differ from contracts/operator/ai-clients.json"
        );
    }

    #[test]
    fn the_agent_announces_every_client_capability() {
        for client in CLIENTS {
            for capability in client
                .capability
                .into_iter()
                .chain(client.skills.map(|(_, capability)| capability))
            {
                assert!(
                    crate::protocol::CAPABILITIES
                        .split(',')
                        .any(|announced| announced == capability),
                    "{capability}"
                );
            }
        }
    }

    #[test]
    fn registered_adapters_resolve_by_name() {
        for client in CLIENTS {
            assert_eq!(Adapter::find(client.name).unwrap().name(), client.name);
        }
        assert!(Adapter::find("unknown").is_err());
        assert_eq!(
            serde_json::to_string(&Adapter::find("opencode").unwrap()).unwrap(),
            r#""opencode""#
        );
        assert_eq!(
            serde_json::from_str::<Adapter>(r#""antigravity""#).unwrap(),
            Adapter::find("antigravity").unwrap()
        );
        assert!(serde_json::from_str::<Adapter>(r#""unknown""#).is_err());
        assert!(serde_json::from_str::<Adapter>(r#""Codex""#).is_err());
    }

    #[test]
    fn supported_clients_pair_with_their_target_paths() {
        assert!(crate::ai_client::supports("codex", ".codex"));
        assert!(crate::ai_client::supports("opencode", ".config/opencode"));
        assert!(crate::ai_client::supports("claude", ".claude"));
        assert!(crate::ai_client::supports("antigravity", ".gemini"));
        assert!(!crate::ai_client::supports("codex", ".claude"));
        assert!(!crate::ai_client::supports("unknown", ".codex"));
    }
}
