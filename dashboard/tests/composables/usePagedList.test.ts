import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { defineComponent, h } from 'vue';
import { ApiError } from '@/api/client';
import type { Page } from '@/api/types';
import { usePagedList, type MorePage } from '@/composables/usePagedList';
import { useView } from '@/composables/useView';
import { FLEET_KEY, type FleetContext } from '@/context';

/** A read the test answers by hand. */
function deferred<T>() {
  let resolve!: (v: T) => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

function harness(options: { failure?: string; keep?: (n: number) => boolean } = {}) {
  const reads: Array<{ after: string; signal: AbortSignal; answer: ReturnType<typeof deferred<MorePage<number>>> }> = [];
  const toasts: string[] = [];
  let list!: ReturnType<typeof usePagedList<number>>;
  const wrapper = mount(defineComponent({
    setup() {
      list = usePagedList<number>({
        view: useView(), ...options,
        fetch: (after, signal) => {
          const answer = deferred<MorePage<number>>();
          reads.push({ after, signal, answer });
          return answer.promise;
        },
      });
      return () => h('div');
    },
  }), { global: { provide: { [FLEET_KEY as symbol]: { toasts: { fail: (_: unknown, title: string) => toasts.push(title) } } as unknown as FleetContext } } });
  return { wrapper, list: () => list, reads, toasts };
}
const page = (items: number[], nextCursor: string | null): Page<number> => ({ items, nextCursor });

describe('usePagedList', () => {
  it('starts from a first page, appends each later page and stops at the end', async () => {
    const { list, reads } = harness();
    list().reset(page([1, 2], 'c1'));
    expect(list().items.value).toEqual([1, 2]);
    const more = list().more();
    expect(list().loadingMore.value).toBe(true);
    void list().more();
    expect(reads.map(r => r.after), 'one read at a time').toEqual(['c1']);
    reads[0]!.answer.resolve(page([3], null));
    expect(await more).toBeNull();
    expect(list().items.value).toEqual([1, 2, 3]);
    expect(list().next.value).toBeNull();
    expect(list().loadingMore.value).toBe(false);
    await list().more();
    expect(reads, 'nothing after the last page').toHaveLength(1);
  });

  it('a cancel without a new first page lets the next "load older" run', async () => {
    const { list, reads } = harness();
    list().reset(page([1, 2], 'c1'));
    const first = list().more();
    list().cancel();
    expect(list().loadingMore.value, 'the button is usable again').toBe(false);
    reads[0]!.answer.resolve(page([3], 'c2'));
    expect(await first).toBeNull();
    expect(list().items.value, 'a cancelled answer is not applied').toEqual([1, 2]);
    void list().more();
    expect(reads.map(r => r.after)).toEqual(['c1', 'c1']);
  });

  it('keeps only accepted items and applies what the page brought before its items', async () => {
    const { list, reads } = harness({ keep: n => n > 0 });
    list().reset(page([-1, 1], 'c1'));
    expect(list().items.value).toEqual([1]);
    const seen: number[][] = [];
    const more = list().more();
    reads[0]!.answer.resolve({ ...page([2, -2], null), commit: () => seen.push(list().items.value) });
    await more;
    expect(seen).toEqual([[1]]);
    expect(list().items.value).toEqual([1, 2]);
  });

  it('a new first page drops the read in flight: its answer is ignored and its request aborted', async () => {
    const { list, reads } = harness();
    list().reset(page([1], 'c1'));
    const more = list().more();
    list().cancel();
    expect(reads[0]!.signal.aborted).toBe(true);
    list().reset(page([10], 'c9'));
    reads[0]!.answer.resolve(page([2], 'c2'));
    expect(await more).toBeNull();
    expect(list().items.value).toEqual([10]);
    expect(list().next.value).toBe('c9');
    expect(list().loadingMore.value).toBe(false);
  });

  it('a failed read is toasted with the given title, or returned to the caller without one', async () => {
    const titled = harness({ failure: 'Could not load older things' });
    titled.list().reset(page([1], 'c1'));
    const a = titled.list().more();
    titled.reads[0]!.answer.reject(new ApiError('down', 503, null));
    expect(await a).toBeNull();
    expect(titled.toasts).toEqual(['Could not load older things']);
    expect(titled.list().loadingMore.value).toBe(false);
    expect(titled.list().next.value, 'the cursor stays for another try').toBe('c1');

    const plain = harness();
    plain.list().reset(page([1], 'c1'));
    const b = plain.list().more();
    const failure = new ApiError('down', 503, null);
    plain.reads[0]!.answer.reject(failure);
    expect(await b).toBe(failure);
    expect(plain.toasts).toEqual([]);
  });

  it('leaving the view drops the read', async () => {
    const { wrapper, list, reads } = harness();
    list().reset(page([1], 'c1'));
    const more = list().more();
    wrapper.unmount();
    expect(reads[0]!.signal.aborted).toBe(true);
    reads[0]!.answer.resolve(page([2], null));
    expect(await more).toBeNull();
    expect(list().items.value).toEqual([1]);
  });
});
