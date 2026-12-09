import { contract } from './contracts';

/**
 * Checks JSON against `contracts/operator/openapi.json`, the Operator OpenAPI document the Server publishes (the Server's
 * `OpenApiContractTests` keep the file equal to it). A small validator for the part of JSON Schema that document uses: `$ref`, `type`
 * (also as a list with `null`), `properties`, `required`, `additionalProperties`, `items`, `oneOf`, `enum` and the `date-time` and `uuid`
 * formats. Anything else in a schema is ignored, never accepted silently as a match of something it does not check.
 */

/* eslint-disable @typescript-eslint/no-explicit-any */
type SchemaObject = Record<string, any>;
interface Operation {
  responses?: Record<string, { content?: Record<string, { schema?: SchemaObject }> }>;
}

export const OPENAPI = contract<{ paths: Record<string, Record<string, Operation>>; components: { schemas: Record<string, SchemaObject> } }>('openapi');

const PREFIX = '/operator/v1/';
/** Routes only `/dashboard/api` has (session and accounts): they are not in the Operator document. */
const DASHBOARD_ONLY = /^(csrf|login|logout|session|account\/password|accounts(\/[^/]+\/(scope|password|delete))?)$/;
/** The Server answers an empty 200 while it has never scanned the source. */
const MAY_BE_EMPTY = new Set(['GET source/status']);

const DATE_TIME = /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,7})?Z$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function resolve(schema: SchemaObject): SchemaObject {
  const ref = schema.$ref as string | undefined;
  if (!ref) return schema;
  const name = ref.replace('#/components/schemas/', '');
  const target = OPENAPI.components.schemas[name];
  if (!target) throw new Error(`Unknown schema reference ${ref}`);
  return resolve(target);
}

function typeOf(value: unknown): string {
  if (value === null) return 'null';
  if (Array.isArray(value)) return 'array';
  if (typeof value === 'number') return Number.isInteger(value) ? 'integer' : 'number';
  return typeof value;
}

/** What is wrong with `value` as an instance of `schema`, one line per problem; empty when it matches. */
export function validate(schema: SchemaObject, value: unknown, at = '$'): string[] {
  const s = resolve(schema);
  if (s.oneOf) {
    const matches = (s.oneOf as SchemaObject[]).map(option => validate(option, value, at));
    const ok = matches.filter(m => m.length === 0).length;
    if (ok === 1) return [];
    if (ok > 1) return [`${at}: matches more than one of oneOf`];
    /* Report the option of the value's own type (the object of `null | Object`), not the mismatch with `null`. */
    const sameType = (s.oneOf as SchemaObject[]).findIndex(option => [resolve(option).type].flat().includes(typeOf(value)));
    return sameType >= 0 ? matches[sameType]! : matches[0]!;
  }
  if (s.enum && !(s.enum as unknown[]).includes(value)) return [`${at}: ${JSON.stringify(value)} is not one of ${JSON.stringify(s.enum)}`];
  if (s.type !== undefined) {
    const types = Array.isArray(s.type) ? (s.type as string[]) : [s.type as string];
    const actual = typeOf(value);
    if (!types.includes(actual) && !(actual === 'integer' && types.includes('number'))) return [`${at}: ${actual} where the schema allows ${types.join(' or ')}`];
  }
  if (typeof value === 'string') {
    if (s.format === 'date-time' && !DATE_TIME.test(value)) return [`${at}: ${JSON.stringify(value)} is not an ISO 8601 UTC time`];
    if (s.format === 'uuid' && !UUID.test(value)) return [`${at}: ${JSON.stringify(value)} is not a UUID`];
  }
  const problems: string[] = [];
  if (Array.isArray(value) && s.items) value.forEach((item, i) => problems.push(...validate(s.items, item, `${at}[${i}]`)));
  if (typeOf(value) === 'object') {
    const object = value as Record<string, unknown>;
    const properties = (s.properties ?? {}) as Record<string, SchemaObject>;
    for (const name of (s.required ?? []) as string[]) if (!(name in object)) problems.push(`${at}.${name}: missing`);
    for (const [name, item] of Object.entries(object)) {
      if (properties[name]) problems.push(...validate(properties[name], item, `${at}.${name}`));
      else if (s.additionalProperties === false) problems.push(`${at}.${name}: not in the schema`);
      else if (s.additionalProperties && typeof s.additionalProperties === 'object') problems.push(...validate(s.additionalProperties, item, `${at}.${name}`));
    }
  }
  return problems;
}

/** A schema of `components.schemas` by name. */
export const schema = (name: string): SchemaObject => {
  if (!OPENAPI.components.schemas[name]) throw new Error(`The Operator document has no schema ${name}`);
  return { $ref: `#/components/schemas/${name}` };
};

interface Route {
  method: string;
  template: string;
  pattern: RegExp;
  literals: number;
  operation: Operation;
}
const ROUTES: Route[] = Object.entries(OPENAPI.paths).flatMap(([path, item]) => {
  const template = path.slice(PREFIX.length);
  const pattern = new RegExp('^' + template.split('/').map(part => (/^\{.+\}$/.test(part) ? '[^/]+' : part.replace(/[.*+?^$()|[\]\\]/g, '\\$&'))).join('/') + '$');
  const literals = template.split('/').filter(part => !part.startsWith('{')).length;
  return Object.entries(item).map(([method, operation]) => ({ method: method.toUpperCase(), template, pattern, literals, operation }));
});

/** The documented operation for a `/dashboard/api` path (without the query), preferring literal segments over parameters (`nodes/rename`). */
export function routeFor(method: string, path: string): Route | null {
  return ROUTES.filter(r => r.method === method && r.pattern.test(path)).sort((a, b) => b.literals - a.literals)[0] ?? null;
}

/** What is wrong with a successful response of `/dashboard/api/<path>` according to the Operator document. Error responses are not checked. */
export function responseProblems(method: string, path: string, status: number, text: string): string[] {
  if (status < 200 || status > 299 || DASHBOARD_ONLY.test(path)) return [];
  const route = routeFor(method, path);
  if (!route) return [`${method} ${path}: the route is not in the Operator OpenAPI document`];
  const response = route.operation.responses?.[String(status)];
  if (!response) return [`${method} ${path}: status ${status} is not documented`];
  const body = response.content?.['application/json']?.schema;
  if (!body) return [];
  if (text === '') return MAY_BE_EMPTY.has(`${method} ${route.template}`) ? [] : [`${method} ${path}: empty body`];
  return validate(body, JSON.parse(text)).map(problem => `${method} ${path} ${status}: ${problem}`);
}
