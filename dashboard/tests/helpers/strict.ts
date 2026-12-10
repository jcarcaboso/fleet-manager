import type { MockServer } from '@/api/mock';
import { responseProblems } from './openapi';

/**
 * The mock refuses a request body the Server would refuse (an unknown member, a wrong type, a missing required member: 400 invalid_request,
 * `api/mock/bind.ts`). A view that sends such a body would then fail in its own way, which a test may not look at, so every mock a test creates
 * through `mountApp`, `componentHarness` or `mockApi` is watched, and `tests/setup.ts` fails the test that made the mock refuse a body.
 * A test that sends malformed bodies on purpose through the app's client says so with `allowMalformedBodies()`.
 *
 * The same mocks are also held to the Operator OpenAPI document: every successful response they gave must match its schema
 * (`helpers/openapi.ts`), so a mock that drifts from the Server fails whichever test saw the drift. A test that removes fields from the
 * mock's records to play an older Server says so with `allowOlderServer()`: missing properties are then accepted, nothing else.
 */
const watched = new Set<MockServer>();
const answered = new Set<MockServer>();
let allowed = false;
let older = false;

export function allowOlderServer(): void {
  older = true;
}

export function watchMock(mock: MockServer): MockServer {
  watched.add(mock);
  answered.add(mock);
  return mock;
}

/** Called by `tests/setup.ts` after each test: the successful responses of the watched mocks that do not match the Operator document. */
export function checkResponses(): string[] {
  const out = [...answered].flatMap(m => m.calls.flatMap(c => (c.status === null || c.responseText === null ? [] : responseProblems(c.method, c.path, c.status, c.responseText))));
  answered.clear();
  const missingOnly = older;
  older = false;
  return missingOnly ? out.filter(problem => !problem.endsWith(': missing')) : out;
}

export function allowMalformedBodies(): void {
  allowed = true;
}

/** The refused requests of the watched mocks since the last call (and forgets the mocks). */
export function takeMalformed(): string[] {
  const out = [...watched].flatMap(m => m.calls.filter(c => c.malformed).map(c => `${c.method} ${c.path} ${JSON.stringify(c.body)}`));
  watched.clear();
  return out;
}

/** Called by `tests/setup.ts` after each test: what the test did wrong, or an empty list. */
export function checkMalformed(): string[] {
  const refused = takeMalformed();
  const ok = allowed;
  allowed = false;
  return ok ? [] : refused;
}
