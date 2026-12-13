/**
 * The controller of one machine page. `NodeView` creates it and provides it to the tabs, so what belongs to the machine (the
 * loaded record, tab data, the disk refresh in progress, the rename/revoke/remove flows) survives tab changes and dies with the page.
 * This file loads the machine and wires the parts together: `nodeTabs.ts` (what the tabs read), `nodeDisk.ts` (disk refresh),
 * `nodeAgentUpdate.ts` (Update Agent and Cancel) and `nodeAdmin.ts` (rename, revoke, remove); retry and the issue states are shared with
 * the Problems page (`composables/useNodeActions.ts`, `composables/useIssueState.ts`).
 *
 * Staleness rules (ported from view-node.js):
 * - The router keys `NodeView` by alias, so a page is exactly one stay on one machine. `view.visit()` taken before a mutation says,
 *   after the `await`, whether the user is still there: only then may the answer repaint, close a dialog or navigate.
 *   Switching tabs keeps the page, so a mutation started on one tab still follows the user on another.
 * - Every load goes through a lane (`useLoad` for the machine, one lane per tab group): only the newest counts and the older request is aborted.
 * - The disk refresh is a POST followed by a bounded poll with an independent deadline. Leaving the page aborts both.
 * - An Agent update is followed the same way (see `nodeAgentUpdate.ts`).
 */
import { computed, inject, type ComputedRef, type InjectionKey } from 'vue';
import type { Issue, NodeDetail } from '@/api/types';
import { useIssueState } from '@/composables/useIssueState';
import { useLoad } from '@/composables/useLoad';
import { useNodeActions } from '@/composables/useNodeActions';
import { useView, type ViewScope } from '@/composables/useView';
import { useFleet } from '@/context';
import { now } from '@/lib/format';
import { fromDetail, health as modelHealth, osText, patchIssue, type Health, type IssueLevel, type NodeDetailView } from '@/lib/model';
import { targetLabel } from '@/lib/targets';
import type { NodeTab } from '@/router';
import { createNodeAdmin } from './nodeAdmin';
import { createAgentUpdate } from './nodeAgentUpdate';
import { createDiskRefresh } from './nodeDisk';
import { failuresOf, problemsOf, type ProblemEntry } from './nodeModel';
import { createNodeTabs } from './nodeTabs';

export { ACTIVITY_PAGE } from './nodeTabs';
export { DISK_GRACE_MS, DISK_POLL_MS, DISK_WAIT_MS, type DiskPhase, type DiskRun } from './nodeDisk';
export { UPDATE_POLL_MS, UPDATE_WAIT_MS, type UpdateRun } from './nodeAgentUpdate';
export type { FormNote, NodeDialog } from './nodeAdmin';

/** How old the loaded machine may be before a tab change reads it again (the old dashboard's `cacheAt` rule). */
export const STALE_MS = 15_000;

export interface Loaded {
  missing: false;
  node: NodeDetailView;
  issues: Issue[];
  /** `false` when `GET issues` failed: the page degrades to the failed Targets of the machine record. */
  issuesOk: boolean;
}
export interface Missing {
  missing: true;
}

/** What the parts of the page share: the stay, the loaded machine, a way to patch it and to read it again. */
export interface NodePageCore {
  alias: string;
  view: ViewScope;
  node: ComputedRef<NodeDetailView | null>;
  patchLoaded(fn: (d: Loaded) => Loaded): void;
  /** Reads the machine and the current tab again without replacing the page (after a retry, a revoke, a disk answer or a vanished issue). */
  reload(): Promise<void>;
}

export function createNodePage(getAlias: () => string, getTab: () => NodeTab) {
  const { api, catalog, summary, shell, session } = useFleet();
  const view = useView();
  const alias = getAlias();

  /* ---------------------------------------------------------------- the machine */
  /** When the machine was last read successfully (`now()`); a tab change reads it again once it is older than `STALE_MS`. */
  let loadedAt = 0;
  /* The first load joins the `GET issues` the navigation started for the Problems badge, so a visit reads the issues once. Later loads
     (after an action, a vanished issue or a stale tab change) read them again, and that read updates the badge as well. */
  let first = true;
  const core = useLoad<Loaded | Missing>(async token => {
    const fresh = !first;
    first = false;
    let detail: NodeDetail;
    let issues: Issue[] | null;
    try {
      [detail, , issues] = await Promise.all([
        api.get('nodes/{node}', { path: { node: alias }, signal: token.signal }),
        catalog.load(),
        summary.issues({ fresh }),
      ]);
    } catch (e) {
      if ((e as { code?: string } | null)?.code !== 'node_not_found') throw e;
      token.check();
      return { missing: true };
    }
    token.check();
    shell.markLoaded();
    loadedAt = now();
    return { missing: false, node: fromDetail(detail), issues: issues ?? [], issuesOk: !!issues };
  }, { view });

  const loaded: ComputedRef<Loaded | null> = computed(() => {
    const d = core.data.value;
    return d && !d.missing ? d : null;
  });
  const node: ComputedRef<NodeDetailView | null> = computed(() => loaded.value?.node ?? null);
  const issues = computed(() => loaded.value?.issues ?? []);
  const issuesOk = computed(() => loaded.value?.issuesOk ?? false);
  const missing = computed(() => core.data.value?.missing === true);
  function patchLoaded(fn: (d: Loaded) => Loaded): void {
    const d = loaded.value;
    if (d) core.data.value = fn(d);
  }

  const failures = computed(() => (node.value ? failuresOf(node.value) : []));
  const problems: ComputedRef<ProblemEntry[]> = computed(() => (node.value ? problemsOf(node.value, issues.value, catalog) : []));
  const openProblems = computed(() => problems.value.filter(p => p.st.key === 'open'));
  const health: ComputedRef<Health | null> = computed(() => (node.value ? modelHealth(node.value, failures.value, code => catalog.title(code)) : null));
  const worst: ComputedRef<IssueLevel> = computed(() => openProblems.value[0]?.level ?? 'info');
  const os = computed(() => (node.value ? osText(node.value) : null));

  /* ---------------------------------------------------------------- the parts */
  const tabs = createNodeTabs({ view, node });
  async function reload(): Promise<void> {
    await core.run({ quiet: true });
    await tabs.loadTab(getTab(), true);
  }
  const ctx: NodePageCore = { alias, view, node, patchLoaded, reload };

  let tabSeq = 0;
  /**
   * The tab (or the machine) on screen changed: read what the tab shows. When the machine was last read more than `STALE_MS` ago it is read
   * again first, quietly (the page keeps its content, a newer read supersedes this one, as in `reload()`), so a Target that failed while the
   * visitor was on another tab shows up on Problems.
   */
  async function showTab(which: NodeTab): Promise<void> {
    const seq = ++tabSeq;
    if (node.value && now() - loadedAt > STALE_MS) {
      await core.run({ quiet: true });
      if (seq !== tabSeq) return; // another tab change owns the reading now
      await tabs.loadTab(which, true);
      return;
    }
    await tabs.loadTab(which);
  }

  const actions = useNodeActions(view);
  async function retry(targetName: string): Promise<void> {
    const n = node.value;
    if (!n) return;
    const t = n.targets.find(x => x.name === targetName) ?? { name: targetName };
    await actions.retry(n.id + ':' + targetName, n.id, targetName, `${targetLabel(t)} on ${n.alias}`, reload);
  }
  const { busy: issueBusy, change: changeIssue } = useIssueState({
    onUpdated: item => patchLoaded(d => ({ ...d, issues: patchIssue(d.issues, item) })),
    onGone: reload,
  }, view);

  return {
    alias, core, loaded, node, issues, issuesOk, missing, failures, problems, openProblems, health, worst, os,
    ...tabs, showTab, reload, retrying: actions.retrying, retry, issueBusy, changeIssue,
    ...createDiskRefresh(ctx), ...createAgentUpdate(ctx, actions), ...createNodeAdmin(ctx),
    canAdmin: computed(() => session.can('admin')),
  };
}

export type NodePage = ReturnType<typeof createNodePage>;
export const NODE_PAGE: InjectionKey<NodePage> = Symbol('node-page');
export function useNodePage(): NodePage {
  const page = inject(NODE_PAGE, null);
  if (!page) throw new Error('useNodePage() needs a NodeView above it.');
  return page;
}
