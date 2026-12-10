/** Rename, Revoke and Remove on a machine page (admin). */
import { ref } from 'vue';
import { useRouter } from 'vue-router';
import { useFleet } from '@/context';
import { nodeRoute } from '@/router';
import type { NodePageCore } from './nodePage';

export interface FormNote {
  text: string;
  err: boolean;
  /** Neither an error nor a success ("That is already the alias."): no `is-ok` / `is-err` class. */
  neutral?: boolean;
}
export interface NodeDialog {
  kind: 'revoke' | 'remove';
  /** The machine the dialog was opened for. */
  id: string;
  alias: string;
  busy: boolean;
  error: string | null;
}

const errorText = (e: unknown): string => (e as { message?: string } | null)?.message || 'Something went wrong.';

export function createNodeAdmin({ alias, view, node, reload }: NodePageCore) {
  const { api, toasts, renameNotes, gallery } = useFleet();
  const router = useRouter();

  const note = renameNotes.get(alias);
  renameNotes.delete(alias);
  const renameMsg = ref<FormNote | null>(note ? { text: note, err: false } : null);
  const renameInvalid = ref(false);
  const renaming = ref(false);

  async function rename(raw: string): Promise<void> {
    const n = node.value;
    if (!n || renaming.value) return;
    const visit = view.visit();
    const v = raw.trim();
    if (v === n.alias) {
      renameMsg.value = { text: 'That is already the alias.', err: false, neutral: true };
      return;
    }
    if (!v || v.length > 200) {
      renameMsg.value = { text: 'Choose a nonblank alias of at most 200 characters.', err: true };
      renameInvalid.value = true;
      return;
    }
    renameInvalid.value = false;
    renaming.value = true;
    try {
      await api.post('nodes/rename', { body: { currentAlias: n.alias, alias: v } });
    } catch (e) {
      renaming.value = false;
      if (visit.isCurrent()) {
        renameMsg.value = { text: errorText(e), err: true };
        renameInvalid.value = true;
      }
      toasts.fail(e, 'Rename failed');
      return;
    }
    renaming.value = false;
    gallery.search = ''; // the old `galleryReset`: the renamed machine must be visible in the gallery
    if (visit.isCurrent()) {
      renameNotes.set(v, `Renamed from ${n.alias}. Update its entry in fleet.yml too.`);
      toasts.push('Alias changed', { text: 'Update its entry in fleet.yml too.' });
      /* The new page takes the note when it is created. A navigation that did not happen (cancelled, or the guard sent the visitor away) must not leave it for a later page. */
      let moved = false;
      try { moved = !(await router.push(nodeRoute(v, 'settings'))); } catch { /* treated as not moved */ }
      if (!moved) renameNotes.delete(v);
    } else {
      toasts.push(`${n.alias} is now ${v}`, { text: 'Update its entry in fleet.yml too.' });
    }
  }

  const dialog = ref<NodeDialog | null>(null);
  function openDialog(kind: 'revoke' | 'remove'): void {
    const n = node.value;
    if (!n || (kind === 'revoke' && n.revoked)) return;
    dialog.value = { kind, id: n.id, alias: n.alias, busy: false, error: null };
  }
  function closeDialog(): void {
    if (dialog.value && !dialog.value.busy) dialog.value = null;
  }
  /** The route changed (Back, Forward, a tab link): the dialog goes, even while it is busy. Its late answer finds `dialog.value !== d` and touches nothing. */
  function dismissDialog(): void {
    dialog.value = null;
  }

  async function confirmRevoke(): Promise<void> {
    const d = dialog.value;
    if (!d || d.kind !== 'revoke' || d.busy) return;
    const visit = view.visit();
    d.busy = true;
    d.error = null;
    try {
      await api.post('nodes/{id}/revoke', { path: { id: d.id } });
    } catch (e) {
      d.busy = false;
      d.error = errorText(e);
      toasts.fail(e);
      return;
    }
    if (dialog.value === d) dialog.value = null;
    toasts.push(`${d.alias} revoked`, { text: 'Node access revoked. Stop its Agent on the machine.' });
    if (visit.isCurrent()) await reload();
  }

  async function confirmRemove(): Promise<void> {
    const d = dialog.value;
    if (!d || d.kind !== 'remove' || d.busy) return;
    const visit = view.visit();
    d.busy = true;
    d.error = null;
    try {
      await api.post('nodes/{id}/remove', { path: { id: d.id }, body: { alias: d.alias } });
    } catch (e) {
      d.busy = false;
      d.error = errorText(e);
      toasts.fail(e);
      return;
    }
    /* The machine is gone either way. Only the page it was removed from goes back to the list. */
    gallery.search = ''; // the old `galleryReset`
    const stay = visit.isCurrent();
    if (dialog.value === d) dialog.value = null;
    toasts.push(`${d.alias} removed`, { text: 'Its alias is available for a new enrollment.' });
    if (stay) await router.push({ name: 'machines' });
  }

  return { renameMsg, renameInvalid, renaming, rename, dialog, openDialog, closeDialog, dismissDialog, confirmRevoke, confirmRemove };
}
