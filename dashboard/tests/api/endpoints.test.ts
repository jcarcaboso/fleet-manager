import { describe, expect, expectTypeOf, it } from 'vitest';
import { createApi, fillPath } from '@/api/endpoints';
import type { AccountList, NodeAttempt, NodeDetail, Page, SourceStatus } from '@/api/types';
import { mockApi } from '../helpers/mock';

describe('fillPath', () => {
  it('puts each parameter in as one percent-encoded segment', () => {
    expect(fillPath('nodes/{node}/attempts', { node: 'rack/A 100%' })).toBe('nodes/rack%2FA%20100%25/attempts');
    expect(fillPath('issues')).toBe('issues');
    expect(() => fillPath('nodes/{node}', {})).toThrow('Missing path parameter node for nodes/{node}');
    expect(() => fillPath('nodes/{node}', { node: '' })).toThrow('Missing path parameter node');
  });
});

describe('createApi', () => {
  it('sends the filled path, the query and the body through the client', async () => {
    const { mock, api: client } = mockApi();
    const api = createApi(client);
    const detail = await api.get('nodes/{node}', { path: { node: 'studio-mini' } });
    expect(detail.name).toBe('studio-mini');
    const page = await api.page('nodes/{node}/attempts', { path: { node: 'studio-mini' }, query: { limit: 2 } });
    expect(page.items.length).toBeLessThanOrEqual(2);
    const all = await api.all('audit', { query: { order: 'newest' }, maxPages: 1 });
    expect(all.items.length).toBeGreaterThan(0);
    await api.post('nodes/{node}/retry', { path: { node: 'studio-mini' }, body: { target: 'skills' } }).catch(() => null);
    const calls = mock.calls.map(c => `${c.method} ${c.path} ${JSON.stringify(c.query)} ${c.method === 'POST' ? JSON.stringify(c.body) : ''}`.trim());
    expect(calls).toContain('GET nodes/studio-mini {}');
    expect(calls).toContain('GET nodes/studio-mini/attempts {"limit":"2"}');
    expect(calls).toContain('GET audit {"limit":"100","order":"newest"}');
    expect(calls).toContain('POST nodes/studio-mini/retry {} {"target":"skills"}');
  });

  it('a missing path parameter rejects, so `.catch()` sees it', async () => {
    const api = createApi(mockApi().api);
    const call = api.get('nodes/{node}', { path: { node: '' } });
    await expect(call).rejects.toThrow('Missing path parameter node');
  });

  it('looks the client method up on each call, so a test can replace it', async () => {
    const { api: client } = mockApi();
    const api = createApi(client);
    const seen: string[] = [];
    client.get = (async (path: string) => { seen.push(path); return null; }) as typeof client.get;
    await api.get('source/status');
    expect(seen).toEqual(['source/status']);
  });

  it('types routes, parameters, bodies and responses from the Operator document', () => {
    const api = createApi(mockApi().api);
    expectTypeOf(api.get<'nodes/{node}'>).returns.resolves.toEqualTypeOf<NodeDetail>();
    expectTypeOf(api.page<'nodes/{node}/attempts'>).returns.resolves.toEqualTypeOf<Page<NodeAttempt>>();
    expectTypeOf(api.get<'source/status'>).returns.resolves.toEqualTypeOf<SourceStatus | null>();
    expectTypeOf(api.get<'accounts'>).returns.resolves.toEqualTypeOf<AccountList>();
    const never = (): void => {
      // @ts-expect-error not a route
      void api.get('nodes/{alias}');
      // @ts-expect-error the path parameter is required
      void api.get('nodes/{node}');
      // @ts-expect-error not a query parameter of this route
      void api.get('nodes/{node}/checkins', { path: { node: 'x' }, query: { days: 1 } });
      // @ts-expect-error the body is required
      void api.post('nodes/{node}/retry', { path: { node: 'x' } });
      // @ts-expect-error GET only
      void api.post('nodes/{node}/checkins', { path: { node: 'x' } });
      // @ts-expect-error not a paged list
      void api.page('nodes/{node}', { path: { node: 'x' } });
    };
    expect(typeof never).toBe('function');
  });
});
