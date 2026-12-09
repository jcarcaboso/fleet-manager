use super::ActionError;
use crate::protocol::{Api, Assignment, CLIPROXY_BASE_URL_NOT_ALLOWED, ProtocolError};
use anyhow::{Result, bail};

pub fn validate(assignment: &Assignment) -> Result<()> {
    let Some(ai) = &assignment.ai_client else {
        bail!("AI-client Target has no connection");
    };
    let valid_mode = match ai.mode.as_str() {
        "native" => ai.base_url.is_none() && ai.model.is_none(),
        "cliproxy" => {
            ai.base_url.as_ref().is_some_and(|url| url.len() <= 2048)
                && ai.model.as_ref().is_none_or(|model| model.len() <= 200)
        }
        _ => false,
    };
    if assignment.target_name != format!("ai-client/{}", ai.client)
        || assignment.target.base != "home"
        || !assignment.skills.is_empty()
        || assignment.file.is_some()
        || ai.schema != "fleet.ai-client/v1"
        || !crate::ai_client::supports(&ai.client, &assignment.target.path)
        || !valid_mode
    {
        bail!("unsupported Target descriptor");
    }
    Ok(())
}

pub fn recover(reconciler: &crate::ai_client::Reconciler, assignment: &Assignment) -> Result<()> {
    validate(assignment)?;
    reconciler.recover(&assignment.ai_client.as_ref().unwrap().client)
}

pub async fn apply(
    reconciler: &crate::ai_client::Reconciler,
    api: &Api,
    assignment: &Assignment,
) -> std::result::Result<Vec<String>, ActionError> {
    validate(assignment).map_err(ActionError::invalid_assignment)?;
    // Fleet-owned settings changed outside Fleet are repaired and reported as
    // drift of the client's config file, relative to the home directory.
    reconciler
        .reconcile(api, assignment.ai_client.as_ref().unwrap())
        .await
        .map(|repaired| {
            repaired
                .and_then(|path| fleet_reconcile::report_path(&path))
                .into_iter()
                .collect()
        })
        .map_err(|failure| {
            // The Server refused the key for this endpoint: retrying cannot
            // help until an Operator changes the source or the allowlist.
            let refused = failure
                .error
                .downcast_ref::<ProtocolError>()
                .is_some_and(|error| error.is_refusal(CLIPROXY_BASE_URL_NOT_ALLOWED));
            let code = if refused {
                CLIPROXY_BASE_URL_NOT_ALLOWED
            } else {
                "ai_client_reconcile_failed"
            };
            let error = ActionError::new(code, failure.error).with_step(failure.step);
            match failure.config_path {
                Some(path) => error.with_path(&path),
                None => error,
            }
        })
}
