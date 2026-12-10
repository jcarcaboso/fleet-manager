import type { ModelRoutingGroup } from './types';

/**
 * The AI clients Fleet configures, in the order the dashboard lists them. The Server's `AiClientRegistry` is the source:
 * `tests/api/aiClients.test.ts` compares this list with `contracts/operator/ai-clients.json`, which the Server writes from it.
 * `short` is the dashboard's own compact label. A client a newer Server sends that is not listed here is shown by its id.
 */
export const aiClients = [
  { id: 'claude', name: 'Claude Code', short: 'Claude', configPath: '.claude', agentFile: 'CLAUDE.md', modes: ['native', 'cliproxy'], defaultRoutes: ['claude'] },
  { id: 'codex', name: 'Codex', short: 'Codex', configPath: '.codex', agentFile: 'AGENTS.md', modes: ['native', 'cliproxy'], defaultRoutes: ['gpt'] },
  { id: 'opencode', name: 'OpenCode', short: 'OpenCode', configPath: '.config/opencode', agentFile: 'AGENTS.md', modes: ['native', 'cliproxy'], defaultRoutes: ['gpt', 'other'] },
  { id: 'antigravity', name: 'Antigravity', short: 'Antigravity', configPath: '.gemini', agentFile: 'GEMINI.md', modes: ['native', 'cliproxy'], defaultRoutes: ['gemini'] },
] as const satisfies readonly {
  id: string;
  name: string;
  short: string;
  configPath: string;
  agentFile: string;
  modes: readonly ('native' | 'cliproxy')[];
  defaultRoutes: readonly ModelRoutingGroup[];
}[];

export type AiClient = (typeof aiClients)[number];
export type AiClientId = AiClient['id'];

/** The listed client with this id, or `undefined`. */
export const aiClient = (id: string | null | undefined): AiClient | undefined => aiClients.find(c => c.id === id);
