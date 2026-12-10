/**
 * Update Agent and Cancel on a machine page. An active update (after Update Agent, or when the page opens on one) is followed: the machine
 * is read every `UPDATE_POLL_MS` until the update finishes and the Agent reports the new version, or `UPDATE_WAIT_MS` passes.
 */
import { reactive, watch } from 'vue';
import type { AgentUpdate } from '@/api/types';
import { useNodeActions } from '@/composables/useNodeActions';
import { useFleet } from '@/context';
import { isSilent, serverMessage } from '@/lib/errors';
import { agentUpdateOf, canUpdateAgent, fromDetail, updatePending } from '@/lib/model';
import type { NodePageCore } from './nodePage';

/** While an Agent update is active the machine is read this often, for at most `UPDATE_WAIT_MS` (the Agent rolls back by itself after 10 minutes without a poll). */
export const UPDATE_POLL_MS = 5000;
export const UPDATE_WAIT_MS = 600_000;

/** Update Agent and Cancel: the request in flight, and why the last one was refused. */
export interface UpdateRun {
  busy: 'request' | 'cancel' | null;
  error: { text: string; tone: 'warning' | 'critical' } | null;
}

export function createAgentUpdate({ view, node, patchLoaded, reload }: NodePageCore, actions: ReturnType<typeof useNodeActions>) {
  const { api, toasts } = useFleet();
  const update = reactive<UpdateRun>({ busy: null, error: null });
  let updatePoll: { stop(): void } | null = null;
  const patchUpdate = (u: AgentUpdate | null): void => patchLoaded(d => ({ ...d, node: { ...d.node, update: agentUpdateOf(u) } }));

  /**
   * Follows an active update until the Agent finishes it and reports the new version, which comes with telemetry after the success.
   * Started after Update Agent and whenever the loaded machine has a pending update (`updatePending`).
   */
  function followUpdate(): void {
    const n = node.value;
    if (!n || updatePoll || !updatePending(n)) return;
    const id = n.id;
    updatePoll = view.poll(token => api.get('nodes/{node}', { path: { node: id }, signal: token.signal }), {
      intervalMs: UPDATE_POLL_MS, timeoutMs: UPDATE_WAIT_MS, immediate: false,
      done: d => {
        const next = fromDetail(d);
        patchLoaded(l => (l.node.id === id ? { ...l, node: { ...l.node, agent: next.agent, update: next.update, lastContactAt: next.lastContactAt, freshness: next.freshness } } : l));
        if (updatePending(next)) return false;
        /* Finished: read the machine and its issues again, so health, the Problems count and agent_update_failed follow the result. */
        void reload();
        return true;
      },
      onError: e => ((e as { code?: string } | null)?.code === 'node_not_found' ? 'stop' : undefined),
      onStop: () => { updatePoll = null; },
    });
  }
  watch(() => node.value?.update?.state, () => followUpdate());

  async function updateAgent(): Promise<void> {
    const n = node.value;
    if (!n || update.busy || !canUpdateAgent(n)) return;
    const visit = view.visit();
    update.busy = 'request';
    update.error = null;
    /* Not tied to the page: the first request of a release can take minutes while the Server mirrors it, and it is sent either way. */
    const result = await actions.requestAgentUpdate(n.id, n.alias, { forbiddenInline: true });
    update.busy = null;
    if (!result) return;
    if ('refusal' in result) {
      if (visit.isCurrent()) update.error = { text: result.refusal.text, tone: result.refusal.tone };
      /* The Agent may have changed meanwhile (updated, started an update, or the machine was revoked). */
      if (visit.isCurrent() && result.refusal.status === 409) await reload();
      return;
    }
    if (!visit.isCurrent()) return;
    patchUpdate(result.update);
    followUpdate();
  }

  async function cancelUpdate(): Promise<void> {
    const n = node.value;
    if (!n || update.busy || n.update?.state !== 'requested') return;
    const visit = view.visit();
    update.busy = 'cancel';
    update.error = null;
    let res: AgentUpdate | null = null;
    try {
      res = await api.post('nodes/{node}/agent-update/cancel', { path: { node: n.id } });
    } catch (e) {
      update.busy = null;
      if (isSilent(e)) return;
      const status = (e as { status?: number }).status;
      const why = { text: serverMessage(e, 'The update was not requested.'), tone: status === 403 || status === 409 ? 'warning' as const : 'critical' as const };
      if (visit.isCurrent()) update.error = why;
      if (status !== 403) toasts.push('The update was not cancelled', { tone: why.tone, text: why.text, sticky: true });
      if (visit.isCurrent() && status === 409) await reload();
      return;
    }
    update.busy = null;
    toasts.push(`Update cancelled for ${n.alias}`, { text: 'The Agent keeps its current version.' });
    if (!visit.isCurrent()) return;
    updatePoll?.stop();
    patchUpdate(res);
  }

  return { update, updateAgent, cancelUpdate };
}
