/**
 * What the tabs of a machine page read besides the machine: the check-ins of Overview, the Activity timeline (attempts and audit events,
 * each paged with its own cursor) and the recent attempts of the failed Targets on Problems. Each group has its own lane, so only the
 * newest read of a group counts.
 */
import { computed, reactive, ref, type ComputedRef } from 'vue';
import type { AuditEvent, CheckinBucket, IssueStateKey, NodeAttempt, Page } from '@/api/types';
import { usePagedList } from '@/composables/usePagedList';
import { useFleet } from '@/context';
import { isSilent } from '@/lib/errors';
import type { NodeDetailView } from '@/lib/model';
import type { NodeTab } from '@/router';
import { activityEvents, type ActivityEvent } from './nodeModel';
import type { NodePageCore } from './nodePage';

export const ACTIVITY_PAGE = 25;
const NONE = { items: [], nextCursor: null };

export function createNodeTabs({ view, node }: Pick<NodePageCore, 'view' | 'node'>) {
  const { api, catalog, toasts } = useFleet();
  const hours = ref(168);
  const tab = reactive({
    checkins: {} as Record<number, CheckinBucket[]>,
    checkinsErr: null as Error | null,
    attemptsErr: null as Error | null,
    auditErr: null as Error | null,
    /** The first page of Activity has arrived (or failed). */
    activityReady: false,
    tAttempts: new Map<string, NodeAttempt[]>(),
    actFilter: 'all',
    probState: 'open' as IssueStateKey,
  });
  const lanes = { checkins: view.lane(), activity: view.lane(), problems: view.lane() };
  const nodeId = (): string => node.value!.id;
  /* A new first page of Activity (`reset`) drops a "load older" in flight, so it cannot append to the new list. */
  const attempts = usePagedList<NodeAttempt>({
    view, fetch: (after, signal) => api.page('nodes/{node}/attempts', { path: { node: nodeId() }, query: { limit: ACTIVITY_PAGE, after }, signal }),
  });
  const audit = usePagedList<AuditEvent>({
    view, fetch: (after, signal) => api.page('audit', { query: { node: nodeId(), order: 'newest', limit: ACTIVITY_PAGE, after }, signal }),
  });
  const activityMore = computed(() => !!(attempts.next.value || audit.next.value));
  const loadingMoreActivity = computed(() => attempts.loadingMore.value || audit.loadingMore.value);

  async function loadCheckins(id: string, force = false): Promise<void> {
    const h = hours.value;
    if (!force && tab.checkins[h]) return;
    const token = lanes.checkins.begin();
    tab.checkinsErr = null;
    try {
      const r = await api.get('nodes/{node}/checkins', { path: { node: id }, query: { hours: h }, signal: token.signal });
      if (!token.isCurrent()) return;
      tab.checkins = { ...tab.checkins, [h]: r?.buckets || [] };
    } catch (e) {
      if (!token.isCurrent() || isSilent(e)) return;
      tab.checkinsErr = e as Error;
    }
  }

  async function loadActivity(id: string): Promise<void> {
    const token = lanes.activity.begin();
    const read = <T>(job: Promise<Page<T>>): Promise<{ page: Page<T> | null; error: Error | null }> =>
      job.then(page => ({ page, error: null }), e => {
        if (isSilent(e)) throw e;
        return { page: null, error: e as Error };
      });
    try {
      const [a, b] = await Promise.all([
        read(api.page('nodes/{node}/attempts', { path: { node: id }, query: { limit: ACTIVITY_PAGE }, signal: token.signal })),
        read(api.page('audit', { query: { node: id, order: 'newest', limit: ACTIVITY_PAGE }, signal: token.signal })),
      ]);
      if (!token.isCurrent()) return;
      tab.attemptsErr = a.error;
      attempts.reset(a.page ?? NONE);
      tab.auditErr = b.error;
      audit.reset(b.page ?? NONE);
      tab.activityReady = true;
    } catch {
      /* cancelled: whatever replaced this load owns the state */
    }
  }

  async function loadProblems(id: string, n: NodeDetailView): Promise<void> {
    const token = lanes.problems.begin();
    const next = new Map(tab.tAttempts);
    try {
      await Promise.all(n.targets.filter(x => x.state === 'failed').slice(0, 5).map(t =>
        api.get('nodes/{node}/attempts', { path: { node: id }, query: { target: t.name, limit: 8 }, signal: token.signal }).then(
          r => { next.set(t.name, r?.items || []); },
          e => {
            if (isSilent(e)) throw e;
            next.delete(t.name);
          },
        )));
    } catch {
      return;
    }
    if (token.isCurrent()) tab.tAttempts = next;
  }

  /** Reads what a tab shows for the machine on screen. Called when the tab (or the machine) changes and after a reload. */
  async function loadTab(which: NodeTab, force = false): Promise<void> {
    const n = node.value;
    if (!n) return;
    if (which === 'overview') await loadCheckins(n.id, force);
    else if (which === 'activity') await loadActivity(n.id);
    else if (which === 'problems') await loadProblems(n.id, n);
  }

  async function setRange(h: number): Promise<void> {
    hours.value = h;
    const n = node.value;
    if (n) await loadCheckins(n.id);
  }

  /** "Load older activity": the next page of both lists, one toast if either fails. */
  async function loadMoreActivity(): Promise<void> {
    if (!node.value || loadingMoreActivity.value) return;
    const failures = await Promise.all([attempts.more(), audit.more()]);
    const failure = failures.find(Boolean);
    if (failure) toasts.fail(failure, 'Could not load older activity');
  }

  const activity: ComputedRef<ActivityEvent[]> = computed(() =>
    (node.value ? activityEvents(node.value, attempts.items.value, audit.items.value, audit.next.value, catalog) : []));

  return { hours, tab, activity, activityMore, loadingMoreActivity, loadTab, setRange, loadMoreActivity };
}
