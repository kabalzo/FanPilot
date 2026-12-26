import { S, on, api, inOrder, sensorLabel, fmt, effectiveBand, toU, fromU, tUnit, deltaToU, deltaFromU, bytes, dur, loadConfig, putLists, loadStatus, host } from '../core.js';
import { h, icon, clear, seg, toggle, selectEl, numInput, field, sensorPicker, toast, guard, confirmDialog, afterPress, keepFocus } from '../ui.js';
import { updateInfo, runUpdate } from '../update.js';

const ACCENTS = ['#3b82f6', '#06b6d4', '#14b8a6', '#22c55e', '#f59e0b', '#f97316', '#ef4444', '#ec4899', '#8b5cf6'];
let root, later = false, dbEl, diagEl, restartEl, updateBtn, fanAppsRow, timer;

async function put(patch, msg) {
  // Right away, because the next change may come before the service's answer and builds on this one.
  const before = {};
  for (const k of Object.keys(patch)) before[k] = S.config[k];
  Object.assign(S.config, patch);
  S.unsaved.push(patch);
  if (root && unit !== tUnit()) rebuild(); // a number typed now would be taken in the new unit, so show that one
  const saved = () => { S.unsaved = S.unsaved.filter(p => p !== patch); };
  try {
    // One after the other: the last change has to arrive last.
    const answer = inOrder(() => api.put('/api/config/settings', patch)); // also right away when the page closes
    const r = await guard(answer, msg);
    saved();
    if (r) restartEl.hidden = !r.restartRequired;
    loadConfig().catch(() => {}); // an answer that is on its way may be older than this change
    return r;
  } catch (e) {
    saved();
    for (const k of Object.keys(patch)) if (S.config[k] === patch[k]) S.config[k] = before[k];
    if (root) build(); // the controls show the refused value
    loadConfig().catch(() => {});
    throw e;
  }
}
/** For buttons, which have nothing to put back: put() already showed the error. */
const putQuiet = (patch, msg) => put(patch, msg).catch(() => {});
/** The service still uses another port or network setting than the one chosen. */
const needsRestart = () => S.status?.port != null && (S.status.port !== S.config.port || S.status.lanAccess !== S.config.lanAccess);
const setRow = (title, desc, control) => h('div', { class: 'set-row' }, h('div', null, h('div', { class: 't' }, title), desc ? h('div', { class: 'd' }, desc) : null), control);
const section = (title, sub, ...children) => h('div', { class: 'card' }, h('div', { class: 'card-h' }, h('h2', null, title), sub ? h('span', { class: 'sub' }, sub) : null), ...children);

function appearance() {
  const c = S.config;
  const sw = h('div', { class: 'swatches' });
  for (const a of ACCENTS) sw.append(h('button', { class: `swatch${c.ui.accent?.toLowerCase() === a ? ' on' : ''}`, title: a, style: { background: a }, onclick: () => putQuiet({ ui: { ...S.config.ui, accent: a } }) }));
  return section('Appearance', null,
    setRow('Theme', null, seg([{ value: 'dark', label: 'Dark' }, { value: 'light', label: 'Light' }, { value: 'system', label: 'System' }], c.ui.theme, v => put({ ui: { ...S.config.ui, theme: v } }))),
    setRow('Accent colour', null, sw),
    setRow('Temperature unit', 'Used everywhere, including the tray', seg([{ value: 'C', label: '°C' }, { value: 'F', label: '°F' }], c.temperatureUnit, v => put({ temperatureUnit: v }))),
    setRow('Animations', 'Spinning fans and transitions', toggle(c.ui.animations, v => put({ ui: { ...S.config.ui, animations: v } }))));
}

function tempColours() {
  const tb = S.meta?.tempBands;
  if (!tb?.bands?.length) return null;
  const t = v => fmt('Temperature', v);
  const unit = '°' + tUnit();
  const ranges = S.config.tempRanges || {};
  const current = () => ({ ...S.config.tempRanges }); // it may have changed since this was drawn
  const custom = Object.keys(ranges).length > 0;
  const save = (next, msg) => put({ tempRanges: next }, msg).catch(() => build());
  const lo = Math.round(toU(-20)), hi = Math.round(toU(150));
  const hd = (cls, label) => h('span', { class: 'hd' }, h('i', { class: `sw ${cls}` }), label);

  const rows = tb.bands.flatMap(def => {
    const b = effectiveBand(def);
    let mIn, hIn;
    const commit = () => {
      const m = fromU(parseFloat(mIn.querySelector('input').value)), hot = fromU(parseFloat(hIn.querySelector('input').value));
      if (!(hot >= m + 1)) { toast(`${def.name}: hot has to start above moderate.`, 'err', 5000); build(); return; }
      const r = { moderate: Math.round(m * 10) / 10, hot: Math.round(hot * 10) / 10 };
      const next = current();
      if (r.moderate === def.moderate && r.hot === def.hot) delete next[def.key]; else next[def.key] = r;
      save(next, 'Saved');
    };
    mIn = numInput({ value: Math.round(toU(b.moderate)), suffix: unit, min: lo, max: hi - 1, width: '92px', onChange: commit });
    hIn = numInput({ value: Math.round(toU(b.hot)), suffix: unit, min: lo + 1, max: hi, width: '92px', onChange: commit });
    mIn.title = `${def.name}: moderate (amber) from this temperature`;
    hIn.title = `${def.name}: hot (red) from this temperature`;
    return [
      h('div', null, h('div', null, def.name), b.custom ? h('div', { class: 'sub' }, `Default ${t(def.moderate)} / ${t(def.hot)}`) : null),
      h('span', { class: 't-cool' }, `below ${t(b.moderate)}`),
      mIn, hIn,
      b.custom
        ? h('button', { class: 'btn ghost sm', title: `${def.name}: back to ${t(def.moderate)} / ${t(def.hot)}`, onclick: () => { const next = current(); delete next[def.key]; save(next, `${def.name} reset`); } }, 'Reset')
        : h('span'),
    ];
  });

  return section('Temperature colours', 'Blue cool · amber moderate · red hot, on the dashboard and the tray',
    h('div', { class: 't-legend num' },
      h('span', { class: 'hd' }, 'Component'), hd('t-cool', 'Cool'), hd('t-mod', 'Moderate from'), hd('t-hot', 'Hot from'), h('span'),
      rows),
    h('div', { class: 'row wrap', style: { marginTop: '12px', alignItems: 'flex-start' } },
      h('div', { class: 'faint grow', style: { fontSize: '12px', minWidth: '220px' } },
        `An "above" alert rule on a sensor makes hot start at its threshold when that is lower. A colour steps back down only once the reading is ${Math.round(deltaToU(tb.hysteresis ?? 2))} ${unit} below the line, so it doesn't flicker.`),
      custom ? h('button', { class: 'btn sm', onclick: () => save({}, 'Temperature colours reset') }, icon('refresh', 14), 'Reset all') : null));
}

function tray() {
  const c = S.config;
  const list = c.traySensors?.length ? c.traySensors : (S.picks.tray || []);
  const known = list.filter(id => S.byId.has(id)), gone = list.filter(id => !S.byId.has(id)); // those may only be missing for a moment
  const limit = Math.max(16, list.length), max = Math.max(16, known.length); // a longer list, from an earlier version, isn't cut
  const iconId = c.trayIconSensor || S.picks.cpuTemp;
  const chips = h('div', { class: 'row wrap' }, known.map(id => h('span', { class: 'chip on', title: S.byId.get(id).hardwareName }, h('span', { class: 'ellipsis' }, sensorLabel(id)))));
  return section('Tray', 'Click the tray icon for the live panel, double-click for the dashboard, right-click for quick actions',
    setRow('Number on the tray icon', iconId && S.byId.has(iconId) ? `${sensorLabel(iconId)} · ${S.byId.get(iconId).hardwareName}` : 'CPU temperature',
      h('button', { class: 'btn', onclick: e => sensorPicker(e.currentTarget, { multi: false, selected: [iconId], title: 'Show on the tray icon', filter: s => ['Temperature', 'Fan', 'Load', 'Power'].includes(s.type),
        onChange: ids => guard(putLists({ trayIconSensor: ids[0] }), 'Tray icon updated') }) }, 'Choose…')),
    setRow('Panel sensors', c.traySensors?.length ? `${list.length} chosen` : 'Automatic (CPU, GPU, system temps, fans, load, power)',
      h('div', { class: 'row' },
        h('button', { class: 'btn', disabled: !S.sensors.length, onclick: e => sensorPicker(e.currentTarget, { selected: known, max, title: `Tray panel (up to ${max})`,
          onChange: ids => guard(putLists({ traySensors: ids.length ? [...ids, ...gone].slice(0, limit) : [] })) }) }, 'Choose…'),
        c.traySensors?.length ? h('button', { class: 'btn ghost', onclick: () => guard(putLists({ traySensors: [] }), 'Back to automatic') }, 'Reset') : null)),
    h('div', { style: { paddingTop: '6px' } }, chips));
}

function safety() {
  const s = S.config.safety;
  const upd = patch => put({ safety: { ...S.config.safety, ...patch } }, 'Saved');
  const temp = (key, label, max) => field(label, numInput({ value: Math.round(toU(s[key])), min: Math.round(toU(60)), max: Math.round(toU(max)), suffix: '°' + tUnit(), onChange: v => upd({ [key]: fromU(v) }).catch(() => {}) }), `At most ${fmt('Temperature', max)}`);
  return section('Safety', 'Applies to fans FanPilot manages (not BIOS ones)',
    setRow('Safety override', `Run managed fans at 100% from the limits below. When it is off, they still do from ${fmt('Temperature', 105)} (CPU) or ${fmt('Temperature', 100)} (GPU)`, toggle(s.enabled, v => upd({ enabled: v }))),
    h('div', { class: 'fields', style: { padding: '12px 0' } },
      temp('cpuCritical', 'CPU limit', 105),
      temp('gpuCritical', 'GPU limit', 100),
      field('Release after cooling', numInput({ value: Math.round(deltaToU(s.releaseDelta)), suffix: '°', min: Math.round(deltaToU(2)), max: Math.round(deltaToU(30)), onChange: v => upd({ releaseDelta: deltaFromU(v) }).catch(() => {}) }), 'Degrees below the limit')),
    setRow('Full speed if a sensor disappears', 'A fan whose curve loses its temperature sensor goes to 100%', toggle(s.fullSpeedOnSensorLoss, v => upd({ fullSpeedOnSensorLoss: v }))),
    fanAppsRow = setRow('Warn about other fan software', 'Shows a banner when another program, such as iCUE, could be controlling the same fans', toggle(S.config.warnOtherFanApps, v => put({ warnOtherFanApps: v }, 'Saved'))));
}

function sampling() {
  const c = S.config;
  const n = (key, label, opts) => field(label, numInput({ value: c[key], whole: true, suffix: opts.suffix, min: opts.min, max: opts.max, onChange: v => putQuiet({ [key]: v }, 'Saved') }), opts.hint);
  dbEl ??= h('div'); // the same one again: an empty one would be shorter until the service answers, and the page would jump
  loadDb();
  return section('Sampling & history', 'Everything is logged to a local database',
    setRow('Update rate', 'How often sensors are read and fans adjusted', selectEl([{ value: '500', label: '0.5 s' }, { value: '1000', label: '1 s (recommended)' }, { value: '2000', label: '2 s' }, { value: '3000', label: '3 s' }], String(c.pollIntervalMs), v => put({ pollIntervalMs: +v }, 'Saved'))),
    setRow('Per-process GPU usage', 'Records which programs use the GPU (uses about 15 MB extra memory)', toggle(c.trackGpuPerProcess, v => put({ trackGpuPerProcess: v }, 'Saved'))),
    h('div', { class: 'fields', style: { padding: '12px 0' } },
      n('logIntervalSec', 'Log every', { suffix: 's', min: 1, max: 60, hint: 'Full-detail history' }),
      n('processIntervalSec', 'Sample processes every', { suffix: 's', min: 2, max: 60 }),
      n('rawRetentionDays', 'Keep full detail', { suffix: 'days', min: 1, max: 30 }),
      n('minuteRetentionDays', 'Keep 1-min averages', { suffix: 'days', min: 1, max: 365 }),
      n('hourRetentionDays', 'Keep 1-hour averages', { suffix: 'days', min: 30, max: 3650, hint: 'At least as long as the 1-min averages' }),
      n('processRetentionDays', 'Keep process history', { suffix: 'days', min: 1, max: 365 }),
      n('eventRetentionDays', 'Keep events', { suffix: 'days', min: 7, max: 3650 })),
    dbEl);
}
async function cleanUp() {
  try {
    const r = await guard(api.post('/api/db/purge', { all: false }));
    if (r.held) {
      if (!await confirmDialog({ title: 'Is the date right?', message: `The clock of the PC FanPilot runs on has jumped ahead, to ${new Date(r.now).toLocaleString()}. With a wrong date, all your history would look old and be deleted. Clean up only if this date is right.`, confirm: 'Date is right, clean up', danger: true })) return;
      await guard(api.post('/api/db/purge', { all: false, force: true }));
    }
    toast('Old data removed');
    loadDb();
  } catch { /* guard showed it */ }
}
async function loadDb() {
  try {
    const d = await api.get('/api/db');
    clear(dbEl).append(
      h('div', { class: 'sep' }),
      d.saved ? '' : h('div', { class: 'banner warn', style: { marginBottom: '12px' } }, icon('alert', 18), h('div', { class: 'grow' }, 'The database can\'t be opened or written, for example because the disk is full or another program is using it. New history may be lost. FanPilot keeps trying.')),
      h('div', { class: 'row wrap', style: { gap: '18px' } },
        h('dl', { class: 'kv grow' },
          h('dt', null, 'Database'), h('dd', null, bytes(d.sizeBytes).join(' '), d.path ? h('span', { class: 'faint' }, ' · ' + d.path) : null),
          h('dt', null, 'Full detail'), h('dd', null, `${d.raw.rows.toLocaleString()} rows`, d.raw.oldest ? h('span', { class: 'faint' }, ` · since ${new Date(d.raw.oldest * 1000).toLocaleString()}`) : null),
          h('dt', null, '1-min averages'), h('dd', null, `${d.minute.rows.toLocaleString()} rows`),
          h('dt', null, '1-hour averages'), h('dd', null, `${d.hour.rows.toLocaleString()} rows`, d.hour.oldest ? h('span', { class: 'faint' }, ` · since ${new Date(d.hour.oldest * 1000).toLocaleDateString()}`) : null),
          h('dt', null, 'Processes'), h('dd', null, `${d.processes.rows.toLocaleString()} rows`),
          h('dt', null, 'Events'), h('dd', null, d.events.rows.toLocaleString())),
        h('div', { class: 'stack', style: { gap: '8px' } },
          h('button', { class: 'btn', onclick: cleanUp }, icon('refresh', 15), 'Clean up now'),
          h('button', { class: 'btn danger', onclick: async () => {
            if (!await confirmDialog({ title: 'Delete all history?', message: 'Every logged temperature, fan speed, process sample and event is removed. Settings stay.', confirm: 'Delete everything', danger: true })) return;
            try { await guard(api.post('/api/db/purge', { all: true }), 'History deleted'); } catch { /* guard showed it */ }
            loadDb();
          } }, icon('trash', 15), 'Delete all history'))));
  } catch (e) { if (S.connected && dbEl) clear(dbEl).append(h('div', { class: 'sep' }), h('div', { class: 'hint' }, e.message)); }
}

function hardware() {
  const hw = S.config.hardware;
  const items = [['cpu', 'Processor'], ['gpu', 'Graphics cards'], ['motherboard', 'Motherboard & fan headers'], ['controller', 'Fan controllers & AIO coolers'], ['memory', 'Memory'], ['storage', 'Drives'], ['network', 'Network'], ['psu', 'Power supply'], ['battery', 'Battery'], ['powerMonitor', 'Power monitors']];
  const grid = h('div', { class: 'fields', style: { gridTemplateColumns: 'repeat(auto-fill, minmax(230px, 1fr))', padding: '6px 0 12px' } },
    items.map(([k, label]) => toggle(hw[k], v => put({ hardware: { ...S.config.hardware, [k]: v } }, 'Saved — hardware reloads in a few seconds'), label)));
  return section('Hardware', 'Turn off what you do not need for a lighter footprint',
    grid,
    h('div', { class: 'hint', style: { paddingBottom: '8px' } }, 'While FanPilot controls a fan, it always reads the processor and graphics cards, because the overheating protection needs their temperatures. Some USB devices have no automatic mode and get a fixed speed instead: an NZXT GRID+ V3 40% when it is opened, an ARCTIC controller 30% when FanPilot stops. After FanPilot has controlled them, an NZXT Kraken stays at 60% (pump) and 40% (fans), a Razer controller at 50%.'),
    setRow('Hide virtual network adapters', 'Hyper-V, WSL, VPN and filter adapters clutter the list', toggle(hw.hideVirtualNetwork, v => put({ hardware: { ...S.config.hardware, hideVirtualNetwork: v } }, 'Saved'))));
}

function access() {
  const c = S.config;
  restartEl = h('div', { class: 'banner warn', hidden: !needsRestart() },
    icon('refresh', 18), h('div', { class: 'grow' }, S.status?.portTaken && S.status.portTaken === c.port
      ? `Another program uses port ${c.port}, so FanPilot is on port ${S.status.port} for now. Choose a different port, or close that program and restart the service.`
      : 'Restart the service to apply the new port or network setting.'),
    h('button', { class: 'btn sm', onclick: restart }, 'Restart service'));
  return section('Access', 'The dashboard is served by the FanPilot service on this PC',
    setRow('Allow other devices on my network', 'Read-only: phones and other PCs can view the dashboard at http://<this-pc>:' + (S.status?.port ?? c.port) + ' but cannot change anything. Windows Firewall blocks them until you allow this port in it', toggle(c.lanAccess, v => put({ lanAccess: v }, 'Saved'))),
    setRow('Port', 'Local web port (1024–65535)', numInput({ value: c.port, whole: true, min: 1024, max: 65535, width: '120px', onChange: v => putQuiet({ port: v }, 'Saved') })),
    restartEl);
}
async function restart() {
  if (!await confirmDialog({ title: 'Restart the FanPilot service?', message: 'Fans return to BIOS control for a few seconds while it restarts.', confirm: 'Restart' })) return;
  try { await guard(api.post('/api/service/restart'), 'Restarting…'); } catch { return; }
  // With a taken port, whatever answers there may be the other program.
  if (S.config.port === S.status?.port || S.config.port === S.status?.portTaken) return;
  // Go to the new port as soon as something answers there.
  const url = `${location.protocol}//${location.hostname}:${S.config.port}/`;
  for (let i = 0; i < 60; i++) {
    await new Promise(r => setTimeout(r, 1000));
    try { await fetch(url, { mode: 'no-cors', cache: 'no-store' }); location.href = url + location.hash; return; } catch { /* not yet */ }
  }
  toast(`FanPilot does not answer on port ${S.config.port} yet. Open it from the tray icon.`, 'err', 8000);
}

function diagnostics() {
  diagEl ??= h('div');
  renderDiag();
  const setCheck = async on => {
    await put({ checkForUpdates: on }, 'Saved');
    if (on) { await api.post('/api/updates/check').catch(() => {}); renderDiag(); }
  };
  const checkNow = async e => {
    const btn = e.currentTarget;
    btn.disabled = true;
    try {
      const r = await guard(api.post('/api/updates/check-now'));
      toast(r.available ? `FanPilot ${r.available} is available` : 'FanPilot is up to date', r.available ? 'info' : 'ok');
      renderDiag();
    } catch { /* guard showed it */ } finally { btn.disabled = false; }
  };
  updateBtn = h('button', { class: 'btn primary', onclick: runUpdate });
  syncUpdateBtn();
  return section('About & diagnostics', null,
    setRow('Check for updates', 'Asks GitHub for a newer release once each time FanPilot starts', h('div', { class: 'row wrap', style: { justifyContent: 'flex-end' } },
      updateBtn,
      h('button', { class: 'btn', onclick: checkNow }, icon('refresh', 15), 'Check now'),
      toggle(S.config.checkForUpdates, setCheck))),
    diagEl);
}
function syncUpdateBtn() {
  const u = updateInfo();
  if (!updateBtn) return;
  updateBtn.hidden = !u;
  if (!u) return;
  updateBtn.disabled = u.phase === 'downloading';
  updateBtn.textContent = u.phase === 'downloading' ? `Downloading ${u.percent}%` : u.phase === 'ready' ? `Install ${u.available}` : `Update to ${u.available}`;
}
on('status', () => { syncUpdateBtn(); if (root) restartEl.hidden = !needsRestart(); });
on('update', syncUpdateBtn);
async function renderDiag() {
  const st = await loadStatus();
  if (!st || !diagEl) return;
  let devices = [];
  try { devices = await api.get('/api/status/devices'); } catch { /* ignore */ }
  const yes = (ok, good, bad) => h('span', { class: 'row', style: { gap: '6px' } }, icon(ok ? 'ok' : 'alert', 14), ok ? good : bad);
  clear(diagEl).append(
    h('div', { class: 'grid-2e', style: { marginTop: '14px' } },
      h('dl', { class: 'kv', style: { margin: 0 } },
        h('dt', null, 'Version'), h('dd', null, 'FanPilot ' + st.version,
          st.update?.available ? [' · ', h('a', { href: st.update.url, target: '_blank', rel: 'noopener' }, `${st.update.available} is available`)]
            : st.update ? h('span', { class: 'faint' }, ' · up to date') : null),
        h('dt', null, 'Running'), h('dd', null, `${dur((Date.now() - st.startedAt) / 1000)}${st.asService ? ' · as a Windows service' : ' · as a regular program'}`),
        h('dt', null, 'Administrator'), h('dd', null, yes(st.elevated, 'Yes', 'No — limited sensors, no fan control')),
        h('dt', null, 'PawnIO driver'), h('dd', null, yes(st.pawnIO, 'Installed', 'Not installed — no CPU temperature, motherboard sensors or fan headers')),
        h('dt', null, 'Sensors'), h('dd', null, `${st.sensors} sensors · ${st.controls} fan outputs · ${st.managed} managed`),
        h('dt', null, 'Update cycle'), h('dd', null, `${st.tickMs.toFixed(0)} ms per reading`),
        h('dt', null, 'Memory'), h('dd', null, `${st.privateMb} MB private · ${st.memoryMb} MB working set`),
        h('dt', null, 'Other fan apps'), h('dd', null, st.conflicts.length ? st.conflicts.join(', ') : 'None detected'),
        h('dt', null, 'Data folder'), h('dd', null, st.dataDir),
        h('dt', null, 'System'), h('dd', null, `${st.machine} · ${st.os} · ${st.cores} threads`),
        h('dt', null, 'Runtime'), h('dd', null, st.runtime)),
      h('div', null,
        h('div', { class: 'faint', style: { fontSize: '13px', padding: '0 8px' } }, 'Slowest devices to read'),
        h('table', { class: 'table' }, h('tbody', null, devices.slice(0, 8).map(d => h('tr', null, h('td', null, d.name, h('div', { class: 'sub' }, d.type)), h('td', { class: 'r num' }, d.ms.toFixed(1) + ' ms'))))))),
    h('div', { class: 'row wrap', style: { marginTop: '14px' } },
      h('button', { class: 'btn', onclick: async () => {
        const txt = await guard(api.get('/api/report'));
        try { await navigator.clipboard.writeText(txt); toast('Hardware report copied'); }
        catch { const w = window.open('', '_blank'); if (w) { w.document.body.style.whiteSpace = 'pre'; w.document.body.textContent = txt; } }
      } }, icon('copy', 15), 'Copy hardware report'),
      h('button', { class: 'btn', onclick: () => guard(api.post('/api/sensors/reset-minmax'), 'Min / max reset') }, icon('refresh', 15), 'Reset min / max'),
      h('button', { class: 'btn', onclick: restart }, icon('power', 15), 'Restart service'),
      host.available ? h('button', { class: 'btn', onclick: () => host.send('openExternal', location.origin + '/') }, icon('external', 15), 'Open in browser') : null),
    h('div', { class: 'hint', style: { marginTop: '12px' } },
      'Hardware access by LibreHardwareMonitor (MPL 2.0) with the PawnIO driver. Design inspired by FanControl and OpenHardwareMonitor.'));
}

let unit;
function build() {
  unit = tUnit();
  clear(root);
  root.append(h('div', { class: 'grid-2e' },
    h('div', { class: 'stack' }, appearance(), tempColours(), tray(), safety(), access()),
    h('div', { class: 'stack' }, sampling(), hardware(), diagnostics())));
}

function rebuild() {
  // Not while the user is typing in a number field. In another unit that number would mean something else, though.
  const sameUnit = unit === tUnit();
  if (!root || (sameUnit && document.activeElement?.type === 'number' && root.contains(document.activeElement))) { later = true; return; }
  later = false;
  keepFocus(root, build);
}

export default {
  title: 'Settings',
  mount(el, params) {
    root = el;
    build();
    root.addEventListener('focusout', () => setTimeout(() => { if (later) afterPress(rebuild); }));
    if (params?.get('show') === 'fan-apps') fanAppsRow.scrollIntoView({ block: 'center' });
    timer = setInterval(() => { if (document.visibilityState === 'visible') loadDb(); }, 60000);
  },
  unmount() { clearInterval(timer); root = diagEl = dbEl = null; },
  config() { afterPress(rebuild); },
  meta() { afterPress(rebuild); }, // the pickers and the lists of sensors were empty while hardware was being detected
};
