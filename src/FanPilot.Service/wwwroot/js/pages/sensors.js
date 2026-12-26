import { S, api, putLists, value, minOf, maxOf, fmt, severity, sensorName, isHidden, unitGroup, liveSeries, seedHistory, go, debounce, browserStore } from '../core.js';
import { h, icon, clear, hwIcon, menu, toggle, promptDialog, guard, toast, paintTemp, afterPress } from '../ui.js';
import { sparkline } from '../charts.js';

const TYPE_CHIPS = [
  ['all', 'All'], ['Temperature', 'Temperatures'], ['Fan', 'Fans'], ['Control', 'Fan duty'], ['Load', 'Load'],
  ['Power', 'Power'], ['Clock', 'Clocks'], ['Voltage', 'Voltages'], ['other', 'Other'],
];
const MAIN_TYPES = new Set(TYPE_CHIPS.map(t => t[0]));
const TYPE_ORDER = ['Temperature', 'Fan', 'Control', 'Load', 'Power', 'Clock', 'Voltage', 'Current', 'Data', 'SmallData', 'Throughput', 'Level', 'Factor', 'Frequency', 'Flow', 'Energy', 'Noise', 'TimeSpan', 'Timing', 'Humidity'];

let root, listEl, q = '', type = browserStore.get('fp.s.type') || 'all', showHidden = false;
let rows = new Map(), visible = new Set(), io = null;
const collapsed = new Set(JSON.parse(browserStore.get('fp.s.collapsed') || '[]'));
const pendingSeed = new Set();
const flushSeed = debounce(() => { const ids = [...pendingSeed]; pendingSeed.clear(); seedHistory(ids, 600).then(() => ids.forEach(drawSpark)); }, 250);

function trayList() { return S.config.traySensors?.length ? S.config.traySensors : (S.picks.tray || []); }
function trayIcon() { return S.config.trayIconSensor || S.picks.cpuTemp; }

function matches(s) {
  if (!showHidden && isHidden(s.id)) return false;
  if (type !== 'all') {
    if (type === 'other') { if (MAIN_TYPES.has(s.type)) return false; }
    else if (s.type !== type) return false;
  }
  if (!q) return true;
  return `${sensorName(s.id)} ${s.name} ${s.hardwareName} ${s.type} ${unitGroup(s.type)}`.toLowerCase().includes(q);
}

const setLists = (patch, msg) => guard(putLists(patch), msg);

function rowMenu(anchor, s) {
  const pinned = S.config.dashboardSensors.includes(s.id);
  const inTray = trayList().includes(s.id);
  const isIcon = trayIcon() === s.id;
  menu(anchor, [
    { title: sensorName(s.id) },
    { label: 'Rename…', icon: 'edit', onClick: async () => {
      const name = await promptDialog({ title: 'Rename sensor', label: `${s.name} · ${s.hardwareName} (leave empty for the original name)`, value: S.config.sensorPrefs?.[s.id]?.name || '', placeholder: s.name });
      if (name != null) guard(api.put('/api/config/sensor', { id: s.id, name }), 'Renamed');
    } },
    { label: pinned ? 'Unpin from Overview' : 'Pin to Overview', icon: 'pin', checked: pinned, onClick: () => togglePin(s) },
    { label: 'Show in tray flyout', icon: 'window', checked: inTray, onClick: () => {
      if (!inTray && trayList().length >= 16) return toast('The tray panel holds up to 16 sensors. Remove another one first.', 'info');
      const list = inTray ? trayList().filter(x => x !== s.id) : [...trayList(), s.id];
      setLists({ traySensors: list }, !inTray ? 'Added to tray' : list.length ? 'Removed from tray' : 'The tray panel chooses its sensors itself again');
    } },
    { label: 'Use as tray icon', icon: 'bolt', checked: isIcon, onClick: () => setLists(isIcon ? { clearTrayIcon: true } : { trayIconSensor: s.id }, 'Tray icon updated') },
    '-',
    { label: 'History', icon: 'history', onClick: () => go('history', { ids: s.id, range: '6h' }) },
    { label: 'Add alert…', icon: 'bell', onClick: () => { S.newAlert = s.id; go('alerts'); } },
    '-',
    { label: isHidden(s.id) ? 'Unhide' : 'Hide', icon: isHidden(s.id) ? 'eye' : 'eyeOff', onClick: () => guard(api.put('/api/config/sensor', { id: s.id, hidden: !isHidden(s.id) }), isHidden(s.id) ? 'Sensor visible again' : 'Hidden — show it again with “Show hidden”') },
  ], { align: 'right' });
}
function togglePin(s) {
  let list = S.config.dashboardSensors;
  const pinned = list.includes(s.id);
  if (!pinned && list.length >= 16) list = list.filter(id => S.byId.has(id)); // the ones of devices that are gone make room
  if (!pinned && list.length >= 16) { toast('Up to 16 pinned sensors', 'info'); return; }
  setLists({ dashboardSensors: pinned ? list.filter(x => x !== s.id) : [...list, s.id] }, pinned ? 'Unpinned' : 'Pinned to Overview');
}

function sensorRow(s) {
  const v = h('b', { class: 'num' }), mn = h('td', { class: 'r faint num' }), mx = h('td', { class: 'r faint num' });
  const cv = h('canvas', { class: 'spark' });
  const pinned = S.config.dashboardSensors.includes(s.id);
  const custom = S.config.sensorPrefs?.[s.id]?.name;
  const tr = h('tr', { class: `sensor-row${isHidden(s.id) ? ' hidden-s' : ''}`, 'data-id': s.id },
    h('td', null,
      h('div', { class: 'row', style: { gap: '6px' } }, sensorName(s.id), pinned ? icon('pin', 12, 'pin-dot') : null, trayIcon() === s.id ? h('span', { class: 'badge', title: 'Shown on the tray icon' }, 'tray icon') : null),
      custom ? h('div', { class: 'sub' }, s.name) : null),
    h('td', { style: { width: '100px' } }, cv),
    mn, mx,
    h('td', { class: 'r', style: { width: '110px' } }, v),
    h('td', { class: 'acts', style: { width: '96px' } },
      h('button', { class: `btn ghost sm icon${pinned ? ' on' : ''}`, title: pinned ? 'Unpin from Overview' : 'Pin to Overview', onclick: () => togglePin(s) }, icon('pin', 14)),
      h('button', { class: 'btn ghost sm icon', title: 'History', onclick: () => go('history', { ids: s.id, range: '6h' }) }, icon('history', 14)),
      h('button', { class: 'btn ghost sm icon', title: 'More', onclick: e => rowMenu(e.currentTarget, s) }, icon('more', 14))));
  rows.set(s.id, { s, v, mn, mx, cv, tr });
  io.observe(tr);
  return tr;
}

function updateRow(r) {
  if (!r) return;
  const v = value(r.s.id);
  r.v.textContent = fmt(r.s.type, v);
  if (r.s.type === 'Temperature') paintTemp(r.v, r.s.id, severity(r.s.id, v));
  r.mn.textContent = fmt(r.s.type, minOf(r.s.id));
  r.mx.textContent = fmt(r.s.type, maxOf(r.s.id));
}
function drawSpark(id) {
  const r = rows.get(id);
  if (r && visible.has(id)) sparkline(r.cv, liveSeries(id, 600).v);
}

function render() {
  io?.disconnect();
  rows = new Map();
  visible = new Set();
  io = new IntersectionObserver(entries => {
    for (const e of entries) {
      const id = e.target.dataset.id;
      if (e.isIntersecting) { visible.add(id); pendingSeed.add(id); flushSeed(); updateRow(rows.get(id)); drawSpark(id); }
      else visible.delete(id);
    }
  }, { root: document.getElementById('page'), rootMargin: '200px' });
  clear(listEl);

  const byHw = new Map();
  for (const s of S.sensors) {
    if (!matches(s)) continue;
    if (!byHw.has(s.hardwareId)) byHw.set(s.hardwareId, []);
    byHw.get(s.hardwareId).push(s);
  }
  let total = 0;
  for (const hw of S.meta.hardware) {
    const list = byHw.get(hw.id);
    if (!list?.length) continue;
    total += list.length;
    const tbody = h('tbody');
    const groups = new Map();
    for (const s of list) { if (!groups.has(s.type)) groups.set(s.type, []); groups.get(s.type).push(s); }
    const types = [...groups.keys()].sort((a, b) => (TYPE_ORDER.indexOf(a) + 1 || 99) - (TYPE_ORDER.indexOf(b) + 1 || 99));
    for (const t of types) {
      tbody.append(h('tr', { class: 'group-row' }, h('td', { colspan: 6 }, unitGroup(t))));
      for (const s of groups.get(t)) tbody.append(sensorRow(s));
    }
    const det = h('details', { class: 'card hw-card', 'data-hw': hw.id, open: !collapsed.has(hw.id) || !!q },
      h('summary', null,
        h('span', { class: 'hw-icon' }, icon(hwIcon(hw.type), 18)),
        h('div', null, h('b', null, hw.name), h('div', { class: 'sub faint small' }, `${hw.type.replace(/([a-z])([A-Z])/g, '$1 $2')} · ${list.length} sensor${list.length === 1 ? '' : 's'}`)),
        icon('chevron', 18, 'chev')),
      h('table', { class: 'table' },
        h('thead', null, h('tr', null, h('th', null, 'Sensor'), h('th', null, 'Last 10 min'), h('th', { class: 'r' }, 'Min'), h('th', { class: 'r' }, 'Max'), h('th', { class: 'r' }, 'Now'), h('th'))),
        tbody));
    det.addEventListener('toggle', () => {
      if (q) return;
      det.open ? collapsed.delete(hw.id) : collapsed.add(hw.id);
      browserStore.set('fp.s.collapsed', JSON.stringify([...collapsed]));
    });
    listEl.append(det);
  }
  if (!total) listEl.append(h('div', { class: 'card empty' }, icon('search', 28), 'No sensors match'));
  countEl.textContent = `${total} of ${S.sensors.length} sensors`;
  rows.forEach(updateRow);
}

/** Draws the list again, with the same part of it in view and the keyboard on the same button. */
function redraw() {
  if (!listEl?.isConnected) return; // another page by now
  const page = document.getElementById('page'), y = page.scrollTop, was = listEl.contains(document.activeElement) ? document.activeElement : null;
  const row = was?.closest('tr[data-id]'), card = was?.closest('details'), at = row ? [...row.querySelectorAll('button')].indexOf(was) : -1;
  render();
  if (page.scrollTop !== y) page.scrollTo({ top: y, behavior: 'instant' });
  if (row) rows.get(row.dataset.id)?.tr.querySelectorAll('button')[at]?.focus({ preventScroll: true });
  else if (card) [...listEl.querySelectorAll('details')].find(d => d.dataset.hw === card.dataset.hw)?.querySelector('summary').focus({ preventScroll: true });
}

let countEl, chipsEl;
function build() {
  clear(root);
  const search = h('input', { class: 'input', placeholder: 'Search sensors, devices…', value: q });
  search.addEventListener('input', debounce(() => { q = search.value.trim().toLowerCase(); render(); }, 150));
  chipsEl = h('div', { class: 'row wrap' });
  const drawChips = () => {
    clear(chipsEl);
    for (const [v, label] of TYPE_CHIPS) chipsEl.append(h('button', { class: `chip${type === v ? ' on' : ''}`, onclick: () => { type = v; browserStore.set('fp.s.type', v); drawChips(); render(); } }, label));
  };
  drawChips();
  countEl = h('span', { class: 'faint small' });
  root.append(h('div', { class: 'card stack' },
    h('div', { class: 'row wrap', style: { gap: '12px' } },
      h('div', { class: 'search grow', style: { minWidth: '220px', maxWidth: '420px' } }, icon('search', 16), search),
      countEl, h('div', { class: 'spacer grow' }),
      toggle(showHidden, v => { showHidden = v; render(); }, 'Show hidden'),
      h('button', { class: 'btn', title: 'Collapse or expand every device', onclick: () => {
        const all = [...listEl.querySelectorAll('details.hw-card')];
        const open = all.some(d => d.open);
        all.forEach(d => { d.open = !open; });
      } }, icon('layout', 15), 'Expand / collapse'),
      h('button', { class: 'btn', onclick: () => guard(api.post('/api/sensors/reset-minmax'), 'Min / max reset') }, icon('refresh', 15), 'Reset min / max')),
    chipsEl));
  listEl = h('div', { class: 'stack' });
  root.append(listEl);
  render();
}

export default {
  title: 'Sensors',
  mount(el) { root = el; build(); },
  unmount() { io?.disconnect(); io = null; },
  tick() { visible.forEach(id => { const r = rows.get(id); if (r) { updateRow(r); drawSpark(id); } }); },
  config() { afterPress(redraw); },
  meta() { afterPress(redraw); }, // also after every new connection: the search field stays
};
