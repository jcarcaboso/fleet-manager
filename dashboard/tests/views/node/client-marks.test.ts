/**
 * The Installed tab draws each Target's AI client as a white initial on a coloured tile (`.mono-ic.m-<client id>`, or `.m-other`).
 * A client without a rule gets no background, so its white initial disappears. Antigravity shipped like that. All tile colours live in
 * pages.css so this check sees them.
 */
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { aiClients } from '@/api/aiClients';

const pages = readFileSync(resolve(process.cwd(), 'src/styles/pages.css'), 'utf8');

describe('AI client marks', () => {
  it.each([...aiClients.map(c => c.id), 'other'])('.m-%s has a background', id => {
    expect(pages).toMatch(new RegExp(`\\.m-${id}\\{[^}]*background:`));
  });
});
