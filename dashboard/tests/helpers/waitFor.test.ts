import { afterEach, describe, expect, it, vi } from 'vitest';
import { waitFor } from './app';

afterEach(() => { vi.useRealTimers(); });

describe('waitFor under fake timers', () => {
  it('keeps waiting for real work, such as a lazy import, after the fake clock has run past the timeout', async () => {
    let done = false;
    // Captured before faking, so this stands in for work that takes wall-clock time whatever the fake clock says.
    const realSetTimeout = globalThis.setTimeout;
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
    realSetTimeout(() => { done = true; }, 150);
    await expect(waitFor(() => done, { timeout: 500 })).resolves.toBe(true);
  });

  it('still gives up once both the fake and the real budget are spent', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
    await expect(waitFor(() => false, { timeout: 50, label: 'never' })).rejects.toThrow('Timed out waiting for never');
  });
});
