// In-app updates: the service downloads and verifies the new setup program, the tray app starts it.
import { S, on, emit, api, host } from './core.js';
import { toast, guard } from './ui.js';

const sleep = ms => new Promise(r => setTimeout(r, ms));
const onThisPc = ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);
let busy = false;

/** { available, url, phase, version, percent, error } when there is a newer version (and this PC may install it). */
export const updateInfo = () => (onThisPc && S.status?.update?.available ? S.status.update : null);

async function follow() {
  while (S.status?.update?.phase === 'downloading') {
    await sleep(300);
    S.status.update = await api.get('/api/updates');
    emit('update');
  }
}

async function install() {
  if (host.available) host.send('installUpdate');
  else await guard(api.post('/api/updates/install'));
  toast('Starting setup. Windows asks for permission first.', 'info', 6000);
}

/** The Update / Install button: download if needed, then start setup. */
export async function runUpdate() {
  if (busy) return;
  busy = true;
  try {
    if (S.status.update.phase === 'ready') S.status.update = await api.get('/api/updates'); // the download may be gone meanwhile
    if (S.status.update?.phase !== 'ready') {
      S.status.update = await guard(api.post('/api/updates/download'));
      emit('update');
      await follow();
      if (S.status.update?.phase === 'error') { toast(S.status.update.error, 'err', 8000); return; }
    }
    if (S.status.update?.phase === 'ready') await install();
  } catch { /* guard showed it, or the service stopped */ } finally { busy = false; emit('update'); }
}

// A download started from another window or before a reload.
on('status', async () => {
  if (busy || S.status?.update?.phase !== 'downloading') return;
  busy = true;
  try { await follow(); } catch { /* offline */ } finally { busy = false; }
});
