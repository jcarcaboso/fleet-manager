import { getCurrentInstance, inject, ref, shallowRef, type Ref, type ShallowRef } from 'vue';
import type { Page } from '@/api/types';
import { FLEET_KEY } from '@/context';
import { isSilent } from '@/lib/errors';
import type { ViewScope } from './useView';

/** A page read by `more()`. `commit` applies what the read brought besides the items, once the read is known to still count. */
export type MorePage<T> = Page<T> & { commit?(): void };

export interface PagedListOptions<T> {
  /** The view whose stay bounds the reads (`useView()`, or `useLoad(...).view`). */
  view: ViewScope;
  /** Reads the page after the cursor `after`. */
  fetch(after: string, signal: AbortSignal): Promise<MorePage<T>>;
  /** Keeps only the items it accepts (for example, events with a valid time). */
  keep?(item: T): boolean;
  /** The toast title when a later page fails. Without it nothing is shown and `more()` resolves to the error. */
  failure?: string;
}

export interface PagedList<T> {
  /** The items read so far, first page first. */
  items: ShallowRef<T[]>;
  /** The cursor of the next page, `null` at the end. */
  next: Ref<string | null>;
  /** `true` while `more()` reads a page. */
  loadingMore: Ref<boolean>;
  /** Starts over from a first page (read by the view's own load) and drops a `more()` in flight. */
  reset(page: Page<T>): void;
  /** Drops a `more()` in flight: its answer is ignored. Call it when a new first page starts loading. */
  cancel(): void;
  /**
   * Reads the next page and appends it; does nothing while a read runs or at the end. Resolves to the error of a failed read when there
   * is no `failure` toast to show it, else to `null` (also for a read that was dropped).
   */
  more(): Promise<unknown>;
}

/**
 * The "Load older …" pattern of a list the Server pages with a cursor. The view reads the first page together with the rest of its data
 * and hands it to `reset()`; `more()` follows the cursor, one read at a time, in a lane of the view, so a newer first page (`cancel()`,
 * `reset()`) or leaving the view drops the read and its answer.
 */
export function usePagedList<T>(options: PagedListOptions<T>): PagedList<T> {
  const toasts = getCurrentInstance() ? inject(FLEET_KEY, null)?.toasts : undefined;
  const lane = options.view.lane();
  const items = shallowRef<T[]>([]);
  const next = ref<string | null>(null);
  const loadingMore = ref(false);
  const kept = (list: T[]): T[] => (options.keep ? list.filter(options.keep) : list);

  function reset(page: Page<T>): void {
    lane.cancel();
    items.value = kept(page.items);
    next.value = page.nextCursor;
    loadingMore.value = false;
  }

  async function more(): Promise<unknown> {
    const after = next.value;
    if (loadingMore.value || !after) return null;
    const token = lane.begin();
    loadingMore.value = true;
    let failure: unknown = null;
    try {
      const page = await options.fetch(after, token.signal);
      token.check();
      page.commit?.();
      items.value = items.value.concat(kept(page.items));
      next.value = page.nextCursor;
    } catch (e) {
      if (!token.isCurrent()) return null;
      if (options.failure) toasts?.fail(e, options.failure);
      else if (!isSilent(e)) failure = e;
    }
    if (token.isCurrent()) loadingMore.value = false;
    return failure;
  }

  /** Drops the "load older" in flight, if any, and frees the button even when no new first page follows (a quiet reload that failed). */
  function cancel(): void {
    lane.cancel();
    loadingMore.value = false;
  }

  return { items, next, loadingMore, reset, cancel, more };
}
