<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef } from 'vue';
import { onBeforeRouteLeave } from 'vue-router';
import { allModelClients, allRoutingGroups, modelClients, routedClients, routingGroup, routingGroups } from '@/api/modelRouting';
import type { CatalogStatus, CliProxySelectionResponse, CliProxyStatus, ModelClient, ModelRoutingGroup, PinnedModelExcludedBody, SaveSelectionResponse } from '@/api/types';
import EmptyState from '@/components/EmptyState.vue';
import ErrorState from '@/components/ErrorState.vue';
import Icon from '@/components/Icon.vue';
import InlineError from '@/components/InlineError.vue';
import LoadingBlock from '@/components/LoadingBlock.vue';
import LockNote from '@/components/LockNote.vue';
import MdText from '@/components/MdText.vue';
import PageHead from '@/components/PageHead.vue';
import ScopeButton from '@/components/ScopeButton.vue';
import StatusGlyph from '@/components/StatusGlyph.vue';
import StatusPill from '@/components/StatusPill.vue';
import { useLoad } from '@/composables/useLoad';
import { useFleet } from '@/context';
import type { Token } from '@/lib/lanes';
import { isSilent } from '@/lib/errors';
import { hostOf, ms, now, num, rel, span, until } from '@/lib/format';
import {
  effective, families, familyBase, familyKey, interval, isDirty, makeEntry, preserveVisible, unsavedText, type SelectionEntry,
} from './modelsPolicy';
import { catchUpModelsPage, registerModelsPage } from './modelsPage';

/**
 * Models: CLIProxy catalog status and the per-proxy model selection. API: GET cliproxy/status, GET cliproxy/selection, GET errors,
 * POST cliproxy/refresh (operate), POST cliproxy/selection (operate).
 *
 * A save or refresh outlives the screen that started it. When its answer arrives for a screen that is gone (or replaced by a newer
 * load) nothing of that screen is painted: it is reported in a toast, and the Models page that is open now, if any, is reloaded
 * quietly so it shows the saved state.
 *
 * Reading the selections again (a quiet reload, Refresh models, a refused save) keeps the unsaved policy of every edited entry, so an edit
 * on another proxy tab is never lost. When the selection's version is unchanged the edit moves onto the fresh entry (a catalog refresh
 * changes the models but not the version); when it changed, the old entry stays as it is and its save is refused as stale. Leaving the
 * page, reloading or closing the tab with unsaved changes asks first.
 */
const { api, catalog, session, summary, shell, shared, toasts } = useFleet();

const status = shallowRef<CliProxyStatus | null>(null);
const sel = ref<SelectionEntry[]>([]);
const selErr = shallowRef<Error | null>(null);
const tab = ref(0);
const msg = ref('');
const saving = ref(false);

/* Returns the selections without touching state, so the caller can drop a result that a newer load has replaced. */
async function readSelection(token: Token): Promise<{ sel: SelectionEntry[]; err: Error | null }> {
  try {
    const r = await api.get<CliProxySelectionResponse>('cliproxy/selection', undefined, { signal: token.signal });
    return { sel: (r?.catalogs ?? []).map(makeEntry), err: null };
  } catch (e) {
    if (isSilent(e)) throw e;
    return { sel: [], err: e as Error };
  }
}
/* The fresh entries with the unsaved edits kept, except those of `discard` (whose save was refused). An edit made on the same version
   moves onto the fresh entry, with its models; one made on an older version keeps its old entry, so its save is refused as stale. */
function keepEdits(fresh: SelectionEntry[], discard?: string): SelectionEntry[] {
  const edited = new Map(sel.value.filter(e => e.baseUrl !== discard && isDirty(e)).map(e => [e.baseUrl, e]));
  return fresh.map(e => {
    const kept = edited.get(e.baseUrl);
    if (!kept) return e;
    return kept.version === e.version ? { ...e, policy: kept.policy, saved: kept.saved } : kept;
  });
}
async function loadSelection(token: Token, discard?: string): Promise<void> {
  const r = await readSelection(token);
  token.check();
  sel.value = keepEdits(r.sel, discard);
  selErr.value = r.err;
}

const load = useLoad(async token => {
  const [st, selection] = await Promise.all([api.get<CliProxyStatus>('cliproxy/status', undefined, { signal: token.signal }), readSelection(token), catalog.load()]);
  token.check();
  status.value = st;
  sel.value = keepEdits(selection.sel);
  selErr.value = selection.err;
  msg.value = '';
  saving.value = false;
  void summary.refresh();
  shell.markLoaded();
  return true;
});
const { data, error, loading, reload } = load;
registerModelsPage(() => { void load.run({ quiet: true }); });

/* The entry whose save is in flight: leaving does not lose it, the save outlives the page. Matched by base URL, as a reload can replace
   the entry object while the save runs. */
let inFlight: SelectionEntry | null = null;
const unsaved = (): SelectionEntry[] =>
  session.signedIn ? sel.value.filter(e => isDirty(e) && !(saving.value && e.baseUrl === inFlight?.baseUrl)) : [];
onBeforeRouteLeave(() => {
  const list = unsaved();
  if (!list.length) return true;
  return window.confirm(`${list.map(e => unsavedText(e, hostOf(e.baseUrl))).join('; ')}. Leave this page and discard them?`);
});
/* Reloading, closing the tab or going to another site: the browser asks with its own text. */
function onBeforeUnload(ev: BeforeUnloadEvent): void {
  if (!unsaved().length) return;
  ev.preventDefault();
  ev.returnValue = ''; // older browsers ask only when returnValue is set
}
onMounted(() => window.addEventListener('beforeunload', onBeforeUnload));
onBeforeUnmount(() => window.removeEventListener('beforeunload', onBeforeUnload));

const cur = computed(() => Math.min(tab.value, Math.max(0, sel.value.length - 1)));
const entry = computed(() => sel.value[cur.value]);
const groups = computed(() => {
  const current = entry.value;
  if (!current) return [];
  return allRoutingGroups.map(key => ({
    key, label: routingGroups[key], clients: routedClients(current.policy, key),
    families: families({ models: current.models.filter(model => routingGroup(model.id) === key) }),
  })).filter(group => group.families.length);
});
const cats = computed(() => status.value?.catalogs ?? []);
const refreshing = computed(() => shared.refreshing);

const ok = (c: CatalogStatus): boolean => c.outcome !== 'failed';
const lastOld = (c: CatalogStatus): string | null => (c.lastSuccess ? span(now() - (ms(c.lastSuccess) ?? now())) : null);

/* ------------------------------------------------------------------ editor */
const off = computed(() => !session.can('operate') || saving.value);
function toggleIncludeNew(): void {
  const e = entry.value;
  if (!e) return;
  preserveVisible(e);
  e.policy.includeNew = !e.policy.includeNew;
}
function setRoute(group: ModelRoutingGroup, clients: readonly ModelClient[]): void {
  const e = entry.value;
  if (e && clients.length) e.policy.clientRouting = { ...e.policy.clientRouting, [group]: [...clients] };
}
function toggleClient(group: ModelRoutingGroup, client: ModelClient): void {
  if (!entry.value) return;
  const clients = routedClients(entry.value.policy, group);
  setRoute(group, clients.includes(client) ? clients.filter(item => item !== client) : [...clients, client]);
}
function toggleFamily(key: string): void {
  const e = entry.value;
  if (!e) return;
  const enable = !familyBase(e.policy, key);
  const dis = new Set(e.policy.disabledFamilies);
  const en = new Set(e.policy.enabledFamilies);
  if (enable) { dis.delete(key); en.add(key); } else { dis.add(key); en.delete(key); }
  e.policy.disabledFamilies = [...dis];
  e.policy.enabledFamilies = [...en];
  for (const m of e.models.filter(x => familyKey(x) === key)) delete e.policy.modelOverrides[m.id];
}
function toggleModel(famKey: string, id: string, checked: boolean): void {
  const e = entry.value;
  if (!e) return;
  if (checked === familyBase(e.policy, famKey)) delete e.policy.modelOverrides[id];
  else e.policy.modelOverrides[id] = checked;
}
function reset(): void {
  const e = entry.value;
  if (e) e.policy = JSON.parse(e.saved);
}

/* ------------------------------------------------------------------ save */
async function save(): Promise<void> {
  const e = entry.value;
  const tok = load.lane.current();
  if (!e || !tok || saving.value) return;
  preserveVisible(e);
  saving.value = true;
  inFlight = e;
  const host = hostOf(e.baseUrl);
  msg.value = `Saving selection for ${host}…`;
  let saved: SaveSelectionResponse | null = null;
  type Failure = Error & { code?: string | null; details?: unknown; silent?: boolean };
  let failure = null as Failure | null;
  try {
    saved = await api.post<SaveSelectionResponse>('cliproxy/selection', { baseUrl: e.baseUrl, version: e.version, policy: e.policy });
  } catch (err) {
    failure = err as Failure;
  }
  if (failure) {
    if (failure.silent) {
      if (tok.isCurrent()) saving.value = false;
      return;
    }
    toasts.fail(failure, 'Selection was not saved');
    if (!tok.isCurrent()) { catchUpModelsPage(); return; }
    if (failure.code === 'stale_selection' || failure.code === 'catalog_unavailable') {
      try { await loadSelection(tok, e.baseUrl); } catch { return; } // a newer load took over
      msg.value = failure.message;
    } else {
      const pinned = failure.code === 'pinned_model_excluded' ? (failure.details as Partial<PinnedModelExcludedBody> | null)?.models : undefined;
      msg.value = failure.message + (pinned?.length ? ` Pinned models: ${pinned.join(', ')}.` : '');
    }
  } else if (saved) {
    toasts.push('Selection saved', { text: `${host}. Agents receive it on their next poll.` });
    if (!tok.isCurrent()) { catchUpModelsPage(); return; }
    const at = sel.value.findIndex(x => x.baseUrl === e.baseUrl);
    if (at >= 0) sel.value[at] = makeEntry(saved.catalog);
    msg.value = `Selection saved for ${host}. Agents receive it on their next poll.`;
  }
  saving.value = false;
}

/* ------------------------------------------------------------------ refresh */
async function refreshModels(): Promise<void> {
  if (shared.refreshing) return;
  const tok = load.lane.current();
  shared.refreshing = true;
  toasts.push('Refreshing model catalogs', { tone: 'info', text: 'Fetching models and reasoning efforts from CLIProxy…' });
  let reloaded = false;
  try {
    const st = await api.post<CliProxyStatus>('cliproxy/refresh', {});
    const all = st.catalogs || [];
    const bad = all.filter(c => c.outcome === 'failed');
    const good = all.length - bad.length;
    shared.lastRefresh = bad.length
      ? { level: 'warning', kind: 'bang', label: 'Refreshed', text: `Refreshed. ${good} catalog${good === 1 ? '' : 's'} updated; ${bad.map(c => `${hostOf(c.baseUrl)} still fails (${c.errorCode || 'refresh_failed'})`).join(', ')}.` }
      : { level: 'good', kind: 'check', label: 'Refreshed', text: all.length ? 'Refreshed. All catalogs updated.' : 'Refreshed. No catalogs yet. Set cliproxy.base-url in fleet.yml and sync the repository.' };
    toasts.push(bad.length ? 'A catalog is still failing' : 'Model catalogs refreshed', { tone: bad.length ? 'warning' : 'good', text: shared.lastRefresh.text });
    if (tok?.isCurrent()) { status.value = st; await loadSelection(tok); } else reloaded = true;
  } catch (e) {
    toasts.fail(e, 'Model refresh could not be confirmed');
  }
  shared.refreshing = false;
  void summary.refresh(true);
  if (reloaded) catchUpModelsPage();
}
</script>

<template>
  <LoadingBlock v-if="loading" />
  <div v-else class="wrap">
    <ErrorState v-if="error" :error="error" what="Models" @retry="reload()" />
    <template v-else-if="data && status">
      <PageHead title="Models" sub="CLIProxy model catalogs that Fleet sends to AI clients. They refresh on their own schedule, independently of the repository.">
        <template #actions>
          <ScopeButton level="operate" cls="btn-secondary" data-act="refresh-models" :disabled="refreshing" @click="refreshModels()"><Icon name="sync" :class="{ spin: refreshing }" />{{ refreshing ? 'Refreshing…' : 'Refresh models' }}</ScopeButton>
        </template>
      </PageHead>
      <div class="keybar">
        <StatusGlyph v-if="status.enabled" level="good" kind="check" /><StatusGlyph v-else level="critical" kind="x" />
        <span><b>{{ status.enabled ? 'Fleet key configured' : 'No CLIProxy key' }}</b> <span class="muted">· set as FLEET_CLIPROXY_API_KEY on the Server, never in Git</span></span>
        <span class="keybar-sep"></span>
        <span><Icon name="clock" />Refreshes every {{ interval(status.intervalSeconds) }}</span>
      </div>
      <p v-if="shared.lastRefresh" class="result" role="status"><StatusGlyph :level="shared.lastRefresh.level" :kind="shared.lastRefresh.kind" />{{ shared.lastRefresh.text }}</p>
      <LockNote level="operate" />
      <div v-if="!status.enabled" class="callout callout--warning">
        <StatusGlyph level="warning" kind="bang" />
        <div><b>Model sync is disabled</b><p>Configure the CLIProxy API key on the Server to fetch model catalogs.</p></div>
      </div>
      <EmptyState v-else-if="!cats.length" icon="spark" title="No CLIProxy catalogs yet" text="Set cliproxy.base-url in fleet.yml and sync the repository. The catalog appears on the next refresh; no machine is needed." />
      <div v-if="cats.length" class="cols">
        <section v-for="c in cats" :key="c.baseUrl" class="panel cat" :class="{ 'cat--err': !ok(c) }">
          <header class="cat-head">
            <span class="cat-ic"><Icon name="server" /></span>
            <div><h2 class="mono">{{ hostOf(c.baseUrl) }}</h2><p class="mono small muted">{{ c.baseUrl }}</p></div>
            <StatusPill v-if="ok(c)" level="good" kind="check" label="Healthy" />
            <StatusPill v-else level="critical" kind="x" label="Refresh failing" />
          </header>
          <dl class="kv kv--grid kv--3">
            <div><dt>Models</dt><dd>{{ num(c.modelCount) }}</dd></div>
            <div><dt>Last success</dt><dd>{{ c.lastSuccess ? rel(c.lastSuccess) : 'Never' }}</dd></div>
            <div><dt>Next refresh</dt><dd>{{ c.nextRefresh ? until(c.nextRefresh) : '—' }}</dd></div>
          </dl>
          <div v-if="!ok(c)" class="callout callout--critical">
            <StatusGlyph level="critical" kind="x" />
            <div>
              <b><code>{{ c.errorCode || 'refresh_failed' }}</code><template v-if="catalog.get(c.errorCode)">: {{ catalog.get(c.errorCode)?.title }}</template></b>
              <p><template v-if="catalog.get(c.errorCode)"><MdText :text="catalog.get(c.errorCode)?.explanation" /> </template>{{ c.modelCount ? `Agents keep the last valid catalog${lastOld(c) ? `, ${lastOld(c)} old` : ''}, so AI clients keep working. New models will not arrive until this is fixed.` : 'No catalog is available yet.' }}</p>
              <RouterLink class="more" :to="{ name: 'problems' }">See Problems<Icon name="arrowR" /></RouterLink>
            </div>
          </div>
        </section>
      </div>
      <section class="panel">
        <header class="panel-head row">
          <div><h2>Model selection</h2><p>Choose which models Fleet publishes to each AI client. Each proxy has its own settings. Models pinned in fleet.yml must stay available to their assigned client.</p></div>
          <div v-if="sel.length > 1" class="seg-ctl" role="group" aria-label="Catalog">
            <button v-for="(e, k) in sel" :key="e.baseUrl" type="button" data-act="sel-tab" :data-v="k" :aria-pressed="k === cur" @click="tab = k">{{ hostOf(e.baseUrl) }}<span v-if="isDirty(e)" class="dirty-dot" aria-label="unsaved changes"></span></button>
          </div>
        </header>
        <InlineError v-if="selErr" :error="selErr" what="the model selection" />
        <p id="sel-msg" class="field-msg" role="status">{{ msg }}</p>
        <template v-if="entry">
          <div class="sel-opts">
            <div class="opt">
              <button type="button" role="switch" class="switch" :aria-checked="entry.policy.includeNew" data-act="sel-flag" data-flag="includeNew" :disabled="off" aria-label="Enable newly discovered families by default" @click="toggleIncludeNew()"><span></span></button>
              <div><b>Enable newly discovered families by default</b><p>New models in an enabled family follow its switch. Only families first discovered later use this default.</p></div>
            </div>
          </div>
          <section v-for="group in groups" :key="group.key" class="model-group" :aria-label="group.label">
            <h3>{{ group.label }}</h3>
            <div class="model-routes" role="group" :aria-label="`Publish ${group.label.toLowerCase()} to`">
              <span class="muted small">Publish to</span>
              <label v-for="client in allModelClients" :key="client" class="model-check">
                <input type="checkbox" :value="client" :checked="group.clients.includes(client)" :disabled="off || (group.clients.length === 1 && group.clients.includes(client))" @change="toggleClient(group.key, client)">
                <span>{{ modelClients[client] }}</span>
              </label>
              <button type="button" class="btn btn-secondary btn-sm" :disabled="off || group.clients.length === allModelClients.length" @click="setRoute(group.key, allModelClients)">Publish to all</button>
            </div>
            <div class="fams">
              <fieldset v-for="f in group.families" :key="f.key" class="fam">
                <legend class="sr">{{ f.label }} models</legend>
                <div class="fam-head">
                  <span class="fam-name">{{ f.label }}</span>
                  <span class="muted small">{{ f.models.filter(m => effective(entry!.policy, m)).length }} of {{ f.models.length }} selected</span>
                  <button type="button" role="switch" class="switch" :aria-checked="familyBase(entry.policy, f.key)" data-act="sel-fam" :data-fam="f.key" :disabled="off" :aria-label="`Sync ${f.label} models`" @click="toggleFamily(f.key)"><span></span></button>
                </div>
                <ul class="models">
                  <li v-for="m in f.models" :key="m.id">
                    <label class="model-check"><input type="checkbox" :data-sel-model="m.id" :data-fam="f.key" :checked="effective(entry.policy, m)" :disabled="off" @change="toggleModel(f.key, m.id, ($event.target as HTMLInputElement).checked)"><span class="mono">{{ m.id }}</span></label>
                    <span v-if="(m.reasoningLevels || []).length" class="levels" aria-label="Reasoning levels"><span v-for="r in m.reasoningLevels" :key="r" class="lvl">{{ r }}</span></span>
                  </li>
                </ul>
              </fieldset>
            </div>
          </section>
          <div class="sel-bar" :class="{ 'is-dirty': isDirty(entry) }" role="status">
            <span>{{ isDirty(entry) ? unsavedText(entry, hostOf(entry.baseUrl)) : 'All changes saved' }}</span>
            <button type="button" class="btn btn-secondary btn-sm" data-act="sel-reset" :disabled="!isDirty(entry) || saving" @click="reset()">Reset</button>
            <ScopeButton level="operate" cls="btn-primary btn-sm" data-act="sel-save" :disabled="!isDirty(entry) || saving" @click="save()">{{ saving ? 'Saving…' : 'Save selection' }}</ScopeButton>
          </div>
        </template>
        <div v-else-if="!selErr" class="empty-mini"><Icon name="spark" /><p>No model selections are available. Set cliproxy.base-url in fleet.yml, sync the repository, then refresh models.</p></div>
      </section>
    </template>
  </div>
</template>
