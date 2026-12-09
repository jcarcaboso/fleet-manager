import { reactive } from 'vue';
import type { AgentUpdate } from '@/api/types';
import { useFleet } from '@/context';
import { isSilent, serverMessage } from '@/lib/errors';
import { useView, type ViewScope } from './useView';

/** Why an Agent update request was refused: the Server's explanation, and how serious it is (403 and 409 are warnings). */
export interface UpdateRefusal {
  text: string;
  tone: 'warning' | 'critical';
  status: number | undefined;
}

export type UpdateResult = { update: AgentUpdate } | { refusal: UpdateRefusal } | null;

/**
 * What the Problems page and the machine page both do to a Node: retry a failed Target and request an Agent update. The requests are
 * not tied to the view (what the user asked for is sent even when they leave at once); what follows on screen is the caller's.
 */
export function useNodeActions(view: ViewScope = useView()) {
  const { api, toasts } = useFleet();
  /** The retries in flight, by the caller's key. */
  const retrying = reactive(new Set<string>());

  /**
   * `POST nodes/{node}/retry` for one failed Target, then `after()` if the view that asked is still on screen. `what` names it in the toast
   * ("Retry requested for <what>"). A second retry with the same key while one runs does nothing.
   */
  async function retry(key: string, node: string, target: string, what: string, after: () => Promise<unknown>): Promise<void> {
    if (retrying.has(key)) return;
    const visit = view.visit();
    retrying.add(key);
    try {
      await api.post('nodes/{node}/retry', { path: { node }, body: { target } });
      toasts.push(`Retry requested for ${what}`, { text: 'The Agent applies it on its next poll.' });
    } catch (e) {
      toasts.fail(e, 'Retry was not requested');
    }
    retrying.delete(key);
    if (visit.isCurrent()) await after();
  }

  /**
   * `POST nodes/{node}/agent-update` without a time limit: the first request of a release can take minutes while the Server mirrors it.
   * Says so in a toast either way; a refusal is not toasted when it is a 403 and `forbiddenInline` (the caller shows it next to the
   * button). Resolves to the update, the refusal, or `null` for a cancelled request.
   */
  async function requestAgentUpdate(node: string, alias: string | null, { forbiddenInline = false } = {}): Promise<UpdateResult> {
    let update: AgentUpdate;
    try {
      update = await api.post('nodes/{node}/agent-update', { path: { node }, timeoutMs: 0 });
    } catch (e) {
      if (isSilent(e)) return null;
      const status = (e as { status?: number }).status;
      const refusal: UpdateRefusal = { text: serverMessage(e, 'The update was not requested.'), tone: status === 403 || status === 409 ? 'warning' : 'critical', status };
      if (!(forbiddenInline && status === 403)) toasts.push('Agent update was not requested', { tone: refusal.tone, text: refusal.text, sticky: true });
      return { refusal };
    }
    toasts.push(`Update requested for ${alias}`, { text: `The Agent installs ${update?.targetVersion ?? 'the new version'} after its next check-in.` });
    return { update };
  }

  return { retrying, retry, requestAgentUpdate };
}
