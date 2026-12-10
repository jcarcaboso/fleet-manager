/**
 * The generated API types and the mock against `contracts/operator/openapi.json`, the Operator OpenAPI document the Server publishes
 * (the Server's `OpenApiContractTests` keep the file equal to it).
 */
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import openapiTS, { astToString, COMMENT_HEADER } from 'openapi-typescript';
import { describe, expect, it } from 'vitest';
import { contract } from '../helpers/contracts';
import { mockApi } from '../helpers/mock';
import { OPENAPI, responseProblems, routeFor, schema, validate } from '../helpers/openapi';

const GENERATED = resolve(dirname(fileURLToPath(import.meta.url)), '../../src/api/generated/operator.ts');

describe('generated types', () => {
  it('src/api/generated/operator.ts is what `npm run gen:api` makes of the committed document', async () => {
    const expected = COMMENT_HEADER + astToString(await openapiTS(structuredClone(OPENAPI) as never));
    expect(readFileSync(GENERATED, 'utf8') === expected, 'src/api/generated/operator.ts is stale: run `npm run gen:api` in dashboard/').toBe(true);
  });
});

describe('the contract fixtures', () => {
  /* The fixtures the Server tests serialize or read (contracts/operator/*.json), against the schemas of the routes that return them. */
  const FIXTURES: Record<string, string> = {
    'desired-revision': 'DesiredRevisionDetail',
    'enrollment-link': 'EnrollmentLinkStatus',
    'enrollment-links-page': 'PageOfEnrollmentLinkStatus',
    errors: 'ItemListOfErrorCatalogEntry',
    issues: 'ItemListOfOperatorIssue',
    'node-attempts-page': 'PageOfNodeAttemptStatus',
    'node-checkins': 'NodeCheckins',
    'node-detail': 'NodeDetail',
    'nodes-page': 'PageOfNodeStatus',
    'rollout-attempts-page': 'PageOfAttemptStatus',
    rollout: 'RolloutDetail',
    'source-scans-page': 'PageOfSourceScanEntry',
  };
  it.each(Object.entries(FIXTURES))('%s.json matches %s', (fixture, name) => {
    expect(validate(schema(name), contract(fixture))).toEqual([]);
  });
});

describe('the validator', () => {
  const node = contract<Record<string, unknown>>('node-detail');
  it('finds an extra property, a missing one, a wrong type, a bad time and a value outside an enum', () => {
    const { platform: _platform, ...withoutPlatform } = node;
    expect(validate(schema('NodeDetail'), { ...node, extra: 1 })).toEqual(['$.extra: not in the schema']);
    expect(validate(schema('NodeDetail'), withoutPlatform)).toEqual(['$.platform: missing']);
    expect(validate(schema('NodeDetail'), { ...node, revoked: 'no' })).toEqual(['$.revoked: string where the schema allows boolean']);
    expect(validate(schema('NodeDetail'), { ...node, lastContactAt: '25 Oct 2026' })).toEqual(['$.lastContactAt: "25 Oct 2026" is not an ISO 8601 UTC time']);
    expect(validate(schema('NodeDetail'), { ...node, freshness: 'asleep' })).toEqual(['$.freshness: "asleep" is not one of ["fresh","stale","never_contacted"]']);
    expect(validate(schema('NodeDetail'), { ...node, agent: { ...(node.agent as object), version: 8 } })).toEqual(['$.agent.version: integer where the schema allows string']);
  });
  it('maps dashboard paths to the documented routes, literal segments first', () => {
    expect(routeFor('POST', 'nodes/rename')?.template).toBe('nodes/rename');
    expect(routeFor('GET', 'nodes/studio-mini')?.template).toBe('nodes/{node}');
    expect(routeFor('POST', 'nodes/studio-mini/agent-update/cancel')?.template).toBe('nodes/{node}/agent-update/cancel');
    expect(responseProblems('GET', 'nothing/here', 200, '{}')).toEqual(['GET nothing/here: the route is not in the Operator OpenAPI document']);
    expect(responseProblems('GET', 'accounts', 200, '{"anything":1}')).toEqual([]);
    expect(responseProblems('GET', 'nodes', 404, '{"code":"x"}')).toEqual([]);
  });
});

describe('the mock', () => {
  /* Routes of the document the dashboard never calls and the mock does not implement. */
  const UNUSED = new Set(['GET metrics', 'POST enrollment-tokens', 'POST credentials/{id}/revoke']);

  it('answers every documented route the dashboard uses, and every answer matches its schema', async () => {
    const { api, mock } = mockApi({ releaseDelay: 0 });
    const nodes = await api.all<{ nodeId: string; name: string; revoked: boolean }>('nodes');
    const live = nodes.items.filter(n => !n.revoked);
    for (const n of nodes.items) {
      await api.get(`nodes/${n.nodeId}`);
      await api.get(`nodes/${encodeURIComponent(n.name)}/attempts`);
      await api.get(`nodes/${n.nodeId}/checkins`, { hours: 24 });
    }
    const { items: issues } = await api.get<{ items: Array<{ id: string; code: string; nodeId: string | null; target: string | null }> }>('issues');
    const errors = await api.get<{ items: Array<{ code: string }> }>('errors');
    await api.get(`errors/${errors.items[0]!.code}`);
    await api.get('source/status');
    await api.page('source/scans');
    const revisions = await api.all<{ desiredRevisionId: string }>('desired-revisions', { params: { order: 'newest' } });
    for (const r of revisions.items) await api.get(`desired-revisions/${r.desiredRevisionId}`);
    const rollouts = await api.all<{ rolloutId: string }>('rollouts');
    for (const r of rollouts.items) {
      await api.get(`rollouts/${r.rolloutId}`);
      await api.page(`rollouts/${r.rolloutId}/attempts`);
    }
    await api.page('warnings');
    await api.page('audit', { order: 'newest' });
    const links = await api.all<{ id: string; state: string }>('enrollment-links');
    await api.get(`enrollment-links/${links.items[0]!.id}`);
    await api.get('cliproxy/status');
    const selection = await api.get<{ catalogs: Array<{ baseUrl: string; version: number; policy: unknown }> }>('cliproxy/selection');

    const failed = issues.find(i => i.code === 'assignment_failed')!;
    await api.post(`nodes/${failed.nodeId}/retry`, { target: failed.target });
    await api.post(`nodes/${live[0]!.nodeId}/disk-usage/refresh`, {});
    const outdated = issues.find(i => i.code === 'agent_outdated')!;
    await api.post(`nodes/${outdated.nodeId}/agent-update`);
    await api.post(`nodes/${outdated.nodeId}/agent-update/cancel`);
    await api.post('agent-updates', { allOutdated: true });
    await api.post('nodes/rename', { currentAlias: live[1]!.name, alias: live[1]!.name + '-renamed' });
    const current = await api.get<{ items: Array<{ id: string }> }>('issues');
    await api.post('issues/state', { id: current.items[0]!.id, action: 'snooze', hours: 4 });
    await api.post('source/rescan', {});
    const created = await api.post<{ id: string }>('enrollment-links', { alias: 'schema-check', expiresInSeconds: 900 });
    await api.post(`enrollment-links/${created.id}/revoke`, {});
    const sel = selection.catalogs[0]!;
    await api.post('cliproxy/selection', { baseUrl: sel.baseUrl, version: sel.version, policy: sel.policy });
    await api.post('cliproxy/refresh', {});
    const last = live.at(-1)!;
    await api.post(`nodes/${last.nodeId}/revoke`, {});
    await api.post(`nodes/${last.nodeId}/remove`, { alias: last.name });

    const answered = mock.calls.filter(c => c.status !== null && c.status < 300);
    expect(answered.flatMap(c => responseProblems(c.method, c.path, c.status!, c.responseText!))).toEqual([]);
    const seen = new Set(answered.map(c => routeFor(c.method, c.path)).filter(r => r !== null).map(r => `${r.method} ${r.template}`));
    const documented = Object.entries(OPENAPI.paths).flatMap(([path, item]) => Object.keys(item).map(m => `${m.toUpperCase()} ${path.replace('/operator/v1/', '')}`));
    expect(documented.filter(route => !seen.has(route) && !UNUSED.has(route))).toEqual([]);
  });
});
