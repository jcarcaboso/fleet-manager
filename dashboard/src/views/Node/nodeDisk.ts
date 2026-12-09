/**
 * The disk refresh of a machine page: a POST, then a bounded poll of the machine with an independent deadline until the Agent answers.
 * Leaving the page aborts both; switching tabs does not.
 */
import { computed, reactive, ref } from 'vue';
import type { ErrorBody } from '@/api/types';
import { useFleet } from '@/context';
import { ms, now } from '@/lib/format';
import { diskDetail, type DiskView } from '@/lib/model';
import type { NodePageCore } from './nodePage';

/** The Node detail has no poll interval, so two poll intervals are taken as 2.5 minutes. */
export const DISK_POLL_MS = 5000;
export const DISK_WAIT_MS = 150_000;
/** The deadline allows the last read, due at `DISK_WAIT_MS`, a moment to answer. */
export const DISK_GRACE_MS = 1000;

export type DiskPhase = 'requesting' | 'waiting' | 'answered' | 'timeout' | 'error';
export interface DiskRun {
  phase: DiskPhase;
  tone: '' | 'warning' | 'critical';
  message: string;
  requestedAt: string | null;
}
interface ApiLikeError { code?: string | null; status?: number; message?: string; details?: ErrorBody | null }

export function createDiskRefresh({ view, node, patchLoaded, reload }: NodePageCore) {
  const { api, toasts } = useFleet();
  const disk = ref<DiskRun | null>(null);
  const diskBusy = computed(() => disk.value?.phase === 'requesting' || disk.value?.phase === 'waiting');
  let diskPoll: { stop(): void } | null = null;
  const stopDiskPoll = (): void => {
    diskPoll?.stop();
    diskPoll = null;
  };
  const newerDisk = (cur: DiskView | null, next: DiskView): boolean => !cur || !cur.measuredAt || !next.measuredAt || (ms(next.measuredAt) ?? 0) >= (ms(cur.measuredAt) ?? 0);
  function diskFail(run: DiskRun, e: ApiLikeError): void {
    run.phase = 'error';
    run.tone = e.status === 403 ? 'warning' : 'critical';
    run.message = e.code === 'node_revoked' || e.status === 409 ? 'This machine has been revoked, so it cannot answer a disk refresh.' : e.message || 'The refresh was not requested.';
  }

  async function refreshDisk(): Promise<void> {
    const n = node.value;
    if (!n || n.revoked || diskBusy.value) return;
    stopDiskPoll();
    const visit = view.visit();
    const run = reactive<DiskRun>({ phase: 'requesting', tone: '', message: '', requestedAt: null });
    disk.value = run;
    let res;
    try {
      res = await api.post('nodes/{node}/disk-usage/refresh', { path: { node: n.id }, signal: visit.signal });
    } catch (e) {
      if (!visit.isCurrent() || disk.value !== run) return;
      diskFail(run, e as ApiLikeError);
      const status = (e as { status?: number }).status;
      if (status !== 403 && status !== 409) toasts.fail(e, 'Disk refresh was not requested');
      return;
    }
    if (!visit.isCurrent() || disk.value !== run) return;
    run.requestedAt = res?.refreshRequestedAt || new Date().toISOString();
    run.phase = 'waiting';
    const startedAt = now();
    patchLoaded(d => ({ ...d, node: { ...d.node, disk: { measuredAt: d.node.disk?.measuredAt ?? null, volumes: d.node.disk?.volumes ?? [], refreshRequestedAt: run.requestedAt } } }));
    /* The first read is one interval after the request; the deadline is independent of the reads and aborts one that never answers. */
    diskPoll = view.poll<DiskView | null>(async token => diskDetail((await api.get('nodes/{node}', { path: { node: n.id }, signal: token.signal })).disk), {
      intervalMs: DISK_POLL_MS, timeoutMs: DISK_WAIT_MS + DISK_GRACE_MS, immediate: false,
      done: d => {
        if (disk.value !== run || run.phase !== 'waiting') return true;
        const current = node.value?.disk ?? null;
        if (d && newerDisk(current, d)) patchLoaded(l => ({ ...l, node: { ...l.node, disk: d } }));
        if (d && d.measuredAt && (ms(d.measuredAt) ?? 0) > (ms(run.requestedAt) ?? 0)) {
          run.phase = 'answered';
          /* Reload quietly so the Problems tab count and the disk issues follow the new measurement. */
          if (visit.isCurrent()) void reload();
          return true;
        }
        if (now() - startedAt >= DISK_WAIT_MS) {
          run.phase = 'timeout';
          return true;
        }
        return false;
      },
      onError: e => {
        if ((e as { code?: string } | null)?.code === 'node_not_found' && disk.value === run && run.phase === 'waiting') {
          diskFail(run, e as ApiLikeError);
          return 'stop';
        }
        return undefined;
      },
      onTimeout: () => {
        if (disk.value === run && run.phase === 'waiting') run.phase = 'timeout';
      },
    });
  }

  return { disk, diskBusy, refreshDisk };
}
