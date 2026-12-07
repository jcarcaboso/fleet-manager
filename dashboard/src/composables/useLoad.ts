import { getCurrentInstance, inject, ref, shallowRef, watch, type Ref, type ShallowRef } from 'vue';
import { FLEET_KEY } from '@/context';
import { isSilent } from '@/lib/errors';
import type { Lane, Token } from '@/lib/lanes';
import { useView, type ViewScope } from './useView';

export interface LoadOptions {
  /** Start loading at once (default `true`). */
  immediate?: boolean;
  /** When this changes the data is loaded again; the load in flight is aborted and can never commit. */
  key?: () => unknown;
  /** Share a `useView()` scope (otherwise the load makes its own). */
  view?: ViewScope;
  /** Keep the previous data while a new load runs for another key (default: data is cleared on a key change). */
  keepData?: boolean;
}

export interface RunOptions {
  /**
   * A refresh in the background: `loading` stays false and the old data stays on screen until the new data commits. If it fails while
   * data is on screen, the data stays: the error goes to `refreshError` and a toast, not to `error`. If the error page is already showing,
   * the new failure replaces its error, without a toast.
   */
  quiet?: boolean;
}

export interface LoadState<T> {
  /** The last committed result, or `undefined` before the first one. */
  data: ShallowRef<T | undefined>;
  /** The last committed error (silent errors are never stored), which replaces the page. Cleared when a load commits. */
  error: ShallowRef<Error | null>;
  /** The error of the last quiet run that failed while data was on screen (the data stays). Cleared when a load commits. */
  refreshError: ShallowRef<Error | null>;
  /** `true` from the start of a load until its result commits; stays false for quiet runs. */
  loading: Ref<boolean>;
  /** `true` while a quiet run is in flight. */
  refreshing: Ref<boolean>;
  /** Starts a new load. Never rejects; resolves to the data, or `undefined` when it failed or was superseded. */
  run(options?: RunOptions): Promise<T | undefined>;
  /**
   * The user asked to load again (Refresh, Try again, Check again). Like `run()`, but when the page is replaced by its loading state and
   * comes back, the button the user pressed is gone and the keyboard focus with it; so the first heading that mounts next takes focus
   * (`shell.focusPending`, the same rule as after a navigation). A quiet reload keeps the page and the focus.
   */
  reload(options?: RunOptions): Promise<T | undefined>;
  /** The lane behind it, for `lane.current()` and `lane.cancel()`. */
  lane: Lane;
  view: ViewScope;
}

/**
 * The shared pattern for a view's loads: one lane, one `AbortController` per run, and a generation counter, so a response
 * for a load that has since been replaced (or whose view is gone) can never change state.
 *
 *     const { data, error, loading } = useLoad(async token => {
 *       const nodes = await api.all<NodeListItem>('nodes', { maxPages: 5, signal: token.signal });
 *       token.check();               // after awaits that use something other than the API client
 *       return nodes.items.map(fromList);
 *     });
 *
 * Commit rule: a run commits `data`/`error`/`loading` only if its token is still current. A superseded or aborted run
 * changes nothing; whatever replaced it owns the state.
 */
export function useLoad<T>(loader: (token: Token) => Promise<T>, options: LoadOptions = {}): LoadState<T> {
  const view = options.view ?? useView();
  const fleet = getCurrentInstance() ? inject(FLEET_KEY, null) : null;
  const shell = fleet?.shell;
  const lane = view.lane();
  const data = shallowRef<T | undefined>();
  const error = shallowRef<Error | null>(null);
  const refreshError = shallowRef<Error | null>(null);
  const loading = ref(false);
  const refreshing = ref(false);

  async function run({ quiet = false }: RunOptions = {}): Promise<T | undefined> {
    const token = lane.begin();
    if (quiet) refreshing.value = true;
    else {
      loading.value = true;
      refreshing.value = false;
    }
    try {
      const value = await loader(token);
      if (!token.isCurrent()) return undefined;
      data.value = value;
      error.value = null;
      refreshError.value = null;
      return value;
    } catch (e) {
      if (!token.isCurrent() || isSilent(e)) return undefined;
      const failure = e instanceof Error ? e : new Error(String(e));
      if (quiet && data.value !== undefined && !error.value) {
        refreshError.value = failure;
        fleet?.toasts.fail(failure, 'Could not refresh this page');
      } else {
        error.value = failure;
        refreshError.value = null;
      }
      return undefined;
    } finally {
      if (token.isCurrent()) {
        loading.value = false;
        refreshing.value = false;
      }
    }
  }

  if (options.key) {
    watch(options.key, () => {
      if (!options.keepData) data.value = undefined;
      error.value = null;
      refreshError.value = null;
      void run();
    }, { flush: 'sync' });
  }
  if (options.immediate !== false) void run();
  function reload(opts: RunOptions = {}): Promise<T | undefined> {
    if (!opts.quiet && shell) shell.focusPending = true;
    return run(opts);
  }
  return { data, error, refreshError, loading, refreshing, run, reload, lane, view };
}
