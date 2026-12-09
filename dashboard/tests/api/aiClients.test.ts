import { describe, expect, it } from 'vitest';
import { aiClients } from '@/api/aiClients';
import { contract } from '../helpers/contracts';

/** A client in `contracts/operator/ai-clients.json`, which the Server writes from its `AiClientRegistry`. */
interface RegistryClient {
  id: string;
  displayName: string;
  configPath: string;
  agentFile: string;
  modes: string[];
  defaultRoutes: string[];
}

describe('AI clients', () => {
  it('match the Server registry, so a client added to one and not the other fails here', () => {
    const byId = (a: { id: string }, b: { id: string }) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0);
    const registry = contract<{ clients: RegistryClient[] }>('ai-clients').clients
      .map(c => ({ id: c.id, name: c.displayName, configPath: c.configPath, agentFile: c.agentFile, modes: c.modes, defaultRoutes: c.defaultRoutes }))
      .sort(byId);
    const listed = aiClients
      .map(c => ({ id: c.id, name: c.name, configPath: c.configPath, agentFile: c.agentFile, modes: [...c.modes], defaultRoutes: [...c.defaultRoutes] }))
      .sort(byId);
    expect(listed).toEqual(registry);
  });
});
