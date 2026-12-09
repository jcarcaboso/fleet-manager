import { aiClients } from './aiClients';
import type { ModelClient, ModelRoutingGroup, SelectionPolicy } from './types';

const routable = aiClients.filter(c => (c.modes as readonly string[]).includes('cliproxy'));
export const modelClients = Object.fromEntries(routable.map(c => [c.id, c.name])) as Record<ModelClient, string>;
export const allModelClients: ModelClient[] = routable.map(c => c.id);
export const routingGroups = { claude: 'Claude models', gpt: 'GPT models', gemini: 'Gemini models', other: 'Other models' } satisfies Record<ModelRoutingGroup, string>;
export const allRoutingGroups = Object.keys(routingGroups) as ModelRoutingGroup[];
const defaults = Object.fromEntries(allRoutingGroups.map(group =>
  [group, routable.filter(c => (c.defaultRoutes as readonly string[]).includes(group)).map(c => c.id)])) as Record<ModelRoutingGroup, ModelClient[]>;

export const routingGroup = (id: string): ModelRoutingGroup =>
  /^claude-/i.test(id) ? 'claude' : /^gpt-/i.test(id) ? 'gpt' : /^gemini-/i.test(id) ? 'gemini' : 'other';

export const routedClients = (policy: SelectionPolicy, group: ModelRoutingGroup): readonly ModelClient[] =>
  /* The Server accepts only these client names in a saved routing. */
  (policy.clientRouting?.[group] as readonly ModelClient[] | undefined) ?? (group === 'claude' && policy.skipClaudeModelsForOtherClients === false ? allModelClients : defaults[group]);
