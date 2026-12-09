import type { AllOptions, ApiClient, RequestOptions } from './client';
import { segment } from './client';
import type { paths } from './generated/operator';
import type { Account, AccountList, AccountScopeRequest, CreateAccountRequest, DeleteAccountResponse, Page, ResetPasswordRequest, SourceStatus } from './types';

/**
 * The typed endpoint layer over `ApiClient`. A route is named by its path template, exactly as in the Operator OpenAPI document
 * without the `/operator/v1/` prefix (`'nodes/{node}/attempts'`); its path parameters, query, body and response type come from the
 * generated types (`generated/operator.ts`), so a wrong route, a missing parameter or a misspelt query key does not compile:
 *
 *     const detail = await api.get('nodes/{node}', { path: { node: alias }, signal: token.signal });   // NodeDetail
 *     await api.post('nodes/{node}/retry', { path: { node: id }, body: { target } });
 *     const scans = await api.page('source/scans', { query: { limit: 20 }, signal });                  // Page<SourceScan>
 *
 * Path parameters are percent-encoded here (`segment`), one segment each. Every call goes through the `ApiClient` given to
 * `createApi`, which owns the session cookie, the CSRF token, timeouts and error mapping.
 */

/** One route and method: its path parameters, query, JSON body and successful response (`never`: it has none). */
interface Endpoint<Path, Query, Body, Response> {
  path: Path;
  query: Query;
  body: Body;
  response: Response;
}

type Json<C> = C extends { content: { 'application/json': infer B } } ? B : void;
type Success<O> = O extends { responses: infer R } ? { [S in keyof R]: S extends 200 | 201 | 202 ? Json<R[S]> : never }[keyof R] : never;
type PathOf<O> = O extends { parameters: { path: infer P } } ? P : never;
type QueryOf<O> = O extends { parameters: { query?: infer Q } } ? ([Q] extends [undefined] ? never : NonNullable<Q>) : never;
type BodyOf<O> = O extends { requestBody: { content: { 'application/json': infer B } } } ? B : never;
type FromOperation<O> = Endpoint<PathOf<O>, QueryOf<O>, BodyOf<O>, Success<O>>;

type Method = 'get' | 'post';
const PREFIX = '/operator/v1/';
type OperatorRoutes = {
  [P in keyof paths as P extends `${typeof PREFIX}${infer R}` ? R : never]: {
    [M in Method as paths[P] extends { [K in M]: object } ? M : never]: FromOperation<paths[P][M]>;
  };
};

/** Routes only `/dashboard/api` has (accounts): they are not in the Operator document, so their types are written here. */
interface DashboardRoutes {
  accounts: { get: Endpoint<never, never, never, AccountList>; post: Endpoint<never, never, CreateAccountRequest, Account> };
  'accounts/{name}/scope': { post: Endpoint<{ name: string }, never, AccountScopeRequest, Account> };
  'accounts/{name}/password': { post: Endpoint<{ name: string }, never, ResetPasswordRequest, Account> };
  'accounts/{name}/delete': { post: Endpoint<{ name: string }, never, never, DeleteAccountResponse> };
}
/** Where the document cannot say it: `GET source/status` is an empty 200 (read as `null`) while the source was never scanned. */
interface Overrides {
  'source/status': { get: Endpoint<never, never, never, SourceStatus | null> };
}

export type Routes = Omit<OperatorRoutes, keyof Overrides> & Overrides & DashboardRoutes;
type With<M extends Method> = { [P in keyof Routes]: Routes[P] extends { [K in M]: Endpoint<unknown, unknown, unknown, unknown> } ? P : never }[keyof Routes];
export type GetRoute = With<'get'>;
export type PostRoute = With<'post'>;
type EndpointOf<P extends keyof Routes, M extends Method> = Routes[P] extends { [K in M]: infer E } ? E : never;
/** The successful response of a route. */
export type ResponseOf<P extends keyof Routes, M extends Method = 'get'> = EndpointOf<P, M> extends Endpoint<unknown, unknown, unknown, infer R> ? R : never;

type Field<K extends string, T, Optional extends boolean> = [T] extends [never] ? object : Optional extends true ? { [k in K]?: T } : { [k in K]: T };
/** What a call takes: `path` when the template has parameters, `query` when the route has one, `body` when it takes one, and the request options. */
export type Args<E> = E extends Endpoint<infer Path, infer Query, infer Body, unknown>
  ? Field<'path', Path, false> & Field<'query', Query, true> & Field<'body', Body, false> & Pick<RequestOptions, 'signal' | 'timeoutMs'>
  : never;
/** The arguments are optional when nothing in them is required. */
type Rest<A> = object extends A ? [args?: A] : [args: A];

type Item<P extends GetRoute> = ResponseOf<P> extends { items: Array<infer T>; nextCursor: unknown } ? T : never;
/** Lists that page with `limit`, `after` and `nextCursor`. */
export type PagedRoute = { [P in GetRoute]: [Item<P>] extends [never] ? never : P }[GetRoute];

export interface Api {
  get<P extends GetRoute>(route: P, ...args: Rest<Args<EndpointOf<P, 'get'>>>): Promise<ResponseOf<P>>;
  post<P extends PostRoute>(route: P, ...args: Rest<Args<EndpointOf<P, 'post'>>>): Promise<ResponseOf<P, 'post'>>;
  /** One page of a list; `limit` defaults to 100. */
  page<P extends PagedRoute>(route: P, ...args: Rest<Args<EndpointOf<P, 'get'>>>): Promise<Page<Item<P>>>;
  /** Follows the cursor up to `maxPages` (default 10), for lists a screen needs whole. `truncated`: there was more. */
  all<P extends PagedRoute>(route: P, ...args: Rest<Args<EndpointOf<P, 'get'>> & Pick<AllOptions, 'maxPages'>>): Promise<{ items: Item<P>[]; truncated: boolean }>;
}

interface Loose {
  path?: Record<string, string | number>;
  query?: Record<string, string | number | boolean | null | undefined>;
  body?: unknown;
  signal?: AbortSignal;
  timeoutMs?: number;
  maxPages?: number;
}

/** Fills a path template: each `{name}` becomes its parameter as one percent-encoded segment. */
export function fillPath(route: string, params: Loose['path'] = {}): string {
  return route.replace(/\{(\w+)\}/g, (_, name: string) => {
    const value = params[name];
    if (value === undefined || value === '') throw new Error(`Missing path parameter ${name} for ${route}`);
    return segment(String(value));
  });
}

const options = (a: Loose): RequestOptions => ({ ...(a.signal ? { signal: a.signal } : {}), ...(a.timeoutMs !== undefined ? { timeoutMs: a.timeoutMs } : {}) });

/**
 * The typed endpoints over a client. Each call looks the client's method up when it runs, so a test may replace `client.get` and the like.
 * The methods are async: a missing path parameter rejects like any other failure instead of throwing at the call.
 */
export function createApi(client: ApiClient): Api {
  const loose = (args: unknown[]): Loose => (args[0] ?? {}) as Loose;
  return {
    async get(route: string, ...args: unknown[]) {
      const a = loose(args);
      return client.get(fillPath(route, a.path), a.query, options(a));
    },
    async post(route: string, ...args: unknown[]) {
      const a = loose(args);
      return client.post(fillPath(route, a.path), a.body, options(a));
    },
    async page(route: string, ...args: unknown[]) {
      const a = loose(args);
      return client.page(fillPath(route, a.path), a.query, options(a));
    },
    async all(route: string, ...args: unknown[]) {
      const a = loose(args);
      return client.all(fillPath(route, a.path), { params: a.query ?? {}, ...(a.maxPages !== undefined ? { maxPages: a.maxPages } : {}), signal: a.signal });
    },
  } as Api;
}
