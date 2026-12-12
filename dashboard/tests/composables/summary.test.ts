import { flushPromises } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import type { Api } from '@/api/endpoints';
import type { Issue } from '@/api/types';
import { createNavSummary } from '@/composables/summary';

interface PendingRead {
  answer(items: Issue[]): void;
  fail(error: unknown): void;
}

/** An Api whose `GET issues` reads stay open until the test answers them, in any order. */
function openReads(): { api: Api; reads: PendingRead[] } {
  const reads: PendingRead[] = [];
  const api = {
    get: (path: string) =>
      path === 'issues'
        ? new Promise((resolve, reject) => reads.push({ answer: items => resolve({ items }), fail: reject }))
        : Promise.resolve({ catalogs: [] }),
  } as unknown as Api;
  return { api, reads };
}

const issue = (id: string) => ({ id }) as unknown as Issue;

describe('the navigation summary: which issues answer the badge shows', () => {
  it('keeps the newer answer when an older read answers late', async () => {
    const { api, reads } = openReads();
    const summary = createNavSummary(api);
    void summary.issues();
    void summary.issues({ fresh: true });
    reads[1].answer([issue('new')]);
    await flushPromises();
    reads[0].answer([issue('old')]);
    await flushPromises();
    expect(summary.state.issues).toEqual([issue('new')]);
  });

  it('keeps the answer of the read before when the newest read fails', async () => {
    const { api, reads } = openReads();
    const summary = createNavSummary(api);
    void summary.issues();
    const newest = summary.issues({ fresh: true });
    reads[0].answer([issue('older')]);
    reads[1].fail(new Error('the Server answered 503'));
    expect(await newest).toBeNull();
    expect(summary.state.issues).toEqual([issue('older')]);
  });

  it('drops an answer that arrives after a reset', async () => {
    const { api, reads } = openReads();
    const summary = createNavSummary(api);
    void summary.issues();
    summary.reset();
    reads[0].answer([issue('previous session')]);
    await flushPromises();
    expect(summary.state.issues).toBeNull();
  });
});
