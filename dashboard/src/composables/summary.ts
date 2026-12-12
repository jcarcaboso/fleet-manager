import { reactive } from 'vue';
import type { Api } from '@/api/endpoints';
import type { Issue } from '@/api/types';
import { now } from '@/lib/format';
import { isSilent } from '@/lib/errors';
import { errorCount } from '@/lib/model';

export interface SummaryState {
  /** Open errors (the Problems badge). */
  errors: number;
  /** A model catalog is failing (the Models badge). */
  modelsBad: boolean;
  /** When the summary was last requested, epoch ms. */
  at: number;
  /** The last `GET issues` items, or `null` before the first read. */
  issues: Issue[] | null;
}

export interface NavSummary {
  readonly state: SummaryState;
  /**
   * Reads `GET issues` and `GET cliproxy/status` for the navigation badges. Reads within 20 s of the last one are skipped
   * unless `force`; a call without `force` while a refresh is in flight waits for that one. A forced refresh always reads again, so it
   * sees what an action just changed. A failed read keeps the previous value; nothing is thrown.
   */
  refresh(force?: boolean): Promise<SummaryState>;
  /**
   * `GET issues` for a page that shows them (the machine page), which also updates the Problems badge. Joins a read already in flight
   * (the one the navigation started) unless `fresh`. Resolves to `null` when the read failed; rejects only with a silent error.
   */
  issues(options?: { fresh?: boolean }): Promise<Issue[] | null>;
  reset(): void;
}

export function createNavSummary(api: Api): NavSummary {
  const state = reactive<SummaryState>({ errors: 0, modelsBad: false, at: 0, issues: null });
  let controller = new AbortController();
  let issuesSeq = 0;
  /** The start number of the read whose answer the badge shows. */
  let issuesShown = 0;
  let issuesRead: Promise<Issue[] | null> | null = null;
  let refreshing: Promise<SummaryState> | null = null;

  /*
   * An answer changes the badge unless a read that started later has already answered. So an older answer that arrives late cannot
   * undo a fresh one, and when the newest read fails the badge still gets the answer of the read before it.
   */
  function readIssues(): Promise<Issue[] | null> {
    const signal = controller.signal;
    const seq = ++issuesSeq;
    const read: Promise<Issue[] | null> = api.get('issues', { signal }).then(
      result => {
        const items = result.items || [];
        if (seq > issuesShown && !signal.aborted) {
          issuesShown = seq;
          state.issues = items;
          state.errors = errorCount(items);
        }
        return items;
      },
      (e: unknown) => { if (isSilent(e)) throw e; return null; },
    ).finally(() => { if (issuesRead === read) issuesRead = null; });
    issuesRead = read;
    return read;
  }

  return {
    state,
    refresh(force = false) {
      if (!force && refreshing) return refreshing;
      if (!force && now() - state.at < 20000) return Promise.resolve(state);
      state.at = now();
      const signal = controller.signal;
      const run: Promise<SummaryState> = Promise.all([
        readIssues(),
        api.get('cliproxy/status', { signal }).then(
          status => { if (!signal.aborted) state.modelsBad = (status.catalogs || []).some(c => c.outcome === 'failed'); },
          (e: unknown) => { if (isSilent(e)) throw e; },
        ),
      ]).then(
        () => state,
        /* signed out or cancelled: the 401 handler already switched to the sign-in page */
        () => state,
      ).finally(() => { if (refreshing === run) refreshing = null; });
      refreshing = run;
      return run;
    },
    issues({ fresh = false } = {}) {
      return (!fresh && issuesRead) || readIssues();
    },
    reset() {
      /* Reads still open keep the aborted signal, so their answers are dropped. */
      controller.abort();
      controller = new AbortController();
      issuesRead = null;
      refreshing = null;
      state.errors = 0;
      state.modelsBad = false;
      state.at = 0;
      state.issues = null;
    },
  };
}
