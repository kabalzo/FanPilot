import { S, api, inOrder, loadConfig, value, fmt, sensorName, hwShort, toU, fromU, tUnit, debounce, uid, ago, fmtTime, adopt } from '../core.js';
import { h, icon, clear, seg, toggle, selectEl, numInput, sensorPicker, toast, confirmDialog, afterPress, typingIn, keepFocus } from '../ui.js';
import { eventRow } from './overview.js';

let root, rules = [], rulesEl, activeEl, logEl, level = 'all', timer = null, lastSaved = '', editSeq = 0, savedSeq = 0, oldest = null, paged = false, later = false;
const clone = o => JSON.parse(JSON.stringify(o));

const save = debounce(async () => {
  const seq = editSeq;
  lastSaved = JSON.stringify(rules);
  const before = S.config.alerts;
  S.config.alerts = clone(rules); // coming back to this page before the service's answer must not show the old ones
  const body = clone(rules);
  try { await inOrder(() => api.put('/api/config/alerts', body)); savedSeq = Math.max(savedSeq, seq); }
  catch (e) {
    toast(e.message, 'err', 5000);
    S.config.alerts = before; // in case the service doesn't answer at all
    await loadConfig().catch(() => {});
    savedSeq = editSeq;
    rules = clone(S.config.alerts);
    lastSaved = JSON.stringify(rules);
    if (root) renderRules();
  }
}, 400);
addEventListener('pagehide', () => { if (editSeq !== savedSeq) save.flush(); });
function changed() { editSeq++; save(); }

const MB = 1048576;
// The type is the one the row was drawn with: while hardware is being detected no sensor is known, and a number would be taken for another unit.
/** The limit in the unit next to its field; the service has °C and bytes per second. */
const shown = (type, v) => (type === 'Temperature' ? +toU(v).toFixed(1) : type === 'Throughput' ? +(v / MB).toFixed(3) : v);
const stored = (type, v) => (type === 'Temperature' ? fromU(v) : type === 'Throughput' ? v * MB : v);
const UNITS = { Fan: 'RPM', Load: '%', Control: '%', Level: '%', Humidity: '%', Power: 'W', Clock: 'MHz', Voltage: 'V', Current: 'A', Throughput: 'MB/s', Data: 'GB', SmallData: 'MB', Frequency: 'Hz', Flow: 'L/h', Energy: 'mWh', Noise: 'dBA', TimeSpan: 's', Timing: 'ns' };
const unitOf = type => (type === 'Temperature' ? '°' + tUnit() : UNITS[type] || '');

function suggest(sensorId) {
  const s = S.byId.get(sensorId);
  const v = value(sensorId);
  if (!s) return { op: 'above', threshold: 80 };
  if (s.type === 'Temperature') return { op: 'above', threshold: Math.max(60, Math.ceil(((v ?? 60) + 15) / 5) * 5) };
  if (s.type === 'Fan') return { op: 'below', threshold: 200 };
  if (s.type === 'Load') return { op: 'above', threshold: 95 };
  if (s.type === 'Throughput') return { op: 'above', threshold: Math.max(1, Math.ceil((v ?? 0) * 1.2 / MB)) * MB };
  return { op: 'above', threshold: Math.ceil((v ?? 0) * 1.2) };
}
function addRule(sensorId = S.picks.cpuTemp ?? S.sensors.find(s => s.type === 'Temperature')?.id ?? S.sensors[0]?.id) {
  if (!sensorId) { toast('There are no sensors to watch.', 'err'); return; }
  const sg = suggest(sensorId);
  rules.push({ id: uid(), name: null, sensorId, op: sg.op, threshold: sg.threshold, durationSec: 10, level: 'warning', notify: true, enabled: true });
  changed();
  renderRules();
}

/** The rule as it is now: another window may have changed the list while a dialog or menu was open. */
function current(r) {
  const now = rules.find(x => x.id === r.id);
  if (!now) toast('This alert was deleted in another window.', 'info');
  return now;
}

function ruleRow(r) {
  const s = S.byId.get(r.sensorId), type = s?.type;
  const name = h('input', { class: 'input sm', value: r.name || '', placeholder: s ? `${sensorName(r.sensorId)} ${r.op}` : 'Name', style: { width: '100%' } });
  name.addEventListener('change', () => { r.name = name.value.trim() || null; changed(); });
  const cur = h('span', { class: 'faint small num' }, s ? 'now ' + fmt(s.type, value(r.sensorId)) : '');
  cur.dataset.id = r.sensorId;
  return h('tr', null,
    h('td', null, toggle(r.enabled, v => { r.enabled = v; changed(); })),
    h('td', { style: { minWidth: '160px' } }, name),
    h('td', { style: { minWidth: '200px' } },
      h('button', { class: 'btn sm', style: { maxWidth: '260px' }, onclick: e => sensorPicker(e.currentTarget, {
        multi: false, selected: [r.sensorId], title: 'Watch which sensor?',
        onChange: ids => { const x = current(r); if (x && x.sensorId !== ids[0]) { x.sensorId = ids[0]; Object.assign(x, suggest(ids[0])); changed(); } renderRules(); },
      }) }, h('span', { class: 'ellipsis' }, s ? `${sensorName(r.sensorId)} · ${hwShort(s.hardwareName)}` : 'Missing sensor'), icon('chevron', 12)),
      h('div', null, cur)),
    h('td', null, seg([{ value: 'above', label: 'Above' }, { value: 'below', label: 'Below' }], r.op, v => { r.op = v; changed(); })),
    h('td', { style: { width: '130px' } }, type ? numInput({ value: shown(type, r.threshold), suffix: unitOf(type), step: 1, onChange: v => { r.threshold = stored(type, v); changed(); }, cls: 'sm' })
      : h('span', { class: 'faint', title: 'Can be changed when the sensor is there again' }, '—')),
    h('td', { style: { width: '100px' } }, numInput({ value: r.durationSec, suffix: 's', min: 0, max: 3600, onChange: v => { r.durationSec = v; changed(); }, cls: 'sm' })),
    h('td', null, selectEl([{ value: 'info', label: 'Info' }, { value: 'warning', label: 'Warning' }, { value: 'critical', label: 'Critical' }], r.level, v => { r.level = v; changed(); }, 'sm')),
    h('td', null, toggle(r.notify, v => { r.notify = v; changed(); }, null, 'Show a Windows notification from the tray')),
    h('td', { class: 'r' }, h('button', { class: 'btn ghost sm icon danger', title: 'Delete rule', onclick: async () => {
      if (!await confirmDialog({ title: 'Delete this alert?', confirm: 'Delete', danger: true })) return;
      if (current(r)) { rules = rules.filter(x => x.id !== r.id); changed(); }
      renderRules();
    } }, icon('trash', 14))));
}

let unit;
function renderRules() { keepFocus(rulesEl, drawRules); }
function drawRules() {
  unit = tUnit();
  clear(rulesEl);
  rulesEl.append(h('div', { class: 'card-h' }, h('h2', null, 'Alert rules'), h('span', { class: 'sub' }, 'Fire when a sensor stays past a limit for the set time. Saved automatically.'),
    h('div', { class: 'spacer' }), h('button', { class: 'btn primary', onclick: () => addRule() }, icon('plus', 15), 'Add rule')));
  if (!rules.length) { rulesEl.append(h('div', { class: 'empty' }, icon('bell', 28), 'No alert rules')); return; }
  rulesEl.append(h('div', { style: { overflowX: 'auto' } }, h('table', { class: 'table' },
    h('thead', null, h('tr', null, h('th', null, 'On'), h('th', null, 'Name'), h('th', null, 'Sensor'), h('th', null, 'When'), h('th', null, 'Limit'), h('th', null, 'For'), h('th', null, 'Level'), h('th', null, 'Notify'), h('th'))),
    h('tbody', null, rules.map(ruleRow)))));
}

/** Changes from outside count at once, so that the next edit here doesn't undo them. */
function takeRules() {
  const server = S.config.alerts || [];
  if (editSeq !== savedSeq || JSON.stringify(server) === lastSaved) return false;
  adopt(rules, server);
  lastSaved = JSON.stringify(server);
  return true;
}
/** They are drawn when it isn't under the user's fingers. */
function redrawRules() {
  if (!root) return;
  if (typingIn(rulesEl)) { later = true; return; }
  later = false;
  takeRules();
  renderRules();
}

function renderActive() {
  const list = S.tick?.alerts || [];
  clear(activeEl);
  activeEl.hidden = !list.length;
  if (!list.length) return;
  activeEl.append(h('div', { class: 'card-h' }, h('h2', null, 'Active now')));
  for (const a of list) {
    activeEl.append(h('div', { class: `ev ${a.level}` }, icon(a.level === 'critical' ? 'alert' : 'temp', 16), h('div', null, h('b', null, a.name + ' · '), a.message), h('time', { title: fmtTime(a.since) }, 'since ' + ago(new Date(a.since).getTime()))));
  }
}

let logSeq = 0;
async function loadLog(more = false) {
  const my = ++logSeq;
  const was = paged;
  paged = more;
  const lv = level === 'all' ? '' : `&level=${level}`;
  const to = more && oldest ? `&before=${oldest}` : '';
  try {
    const ev = await api.get(`/api/events?limit=150${lv}${to}`);
    if (my !== logSeq || !root) return; // a later request replaced this one
    const box = logEl.querySelector('.ev-list');
    if (!more) clear(box);
    ev.forEach(e => box.append(eventRow(e)));
    if (ev.length) oldest = ev[ev.length - 1].id;
    if (!more && !ev.length) box.append(h('div', { class: 'empty small' }, icon('ok', 22), 'No events'));
    logEl.querySelector('.more').hidden = ev.length < 150;
  } catch (e) {
    if (my !== logSeq || !root || !more) return; // offline: the page says so already
    paged = was;
    toast(e.message, 'err');
  }
}

function build() {
  clear(root);
  rulesEl = h('div', { class: 'card', onfocusout: () => { if (later) setTimeout(() => afterPress(redrawRules)); } });
  activeEl = h('div', { class: 'card', hidden: true });
  logEl = h('div', { class: 'card' },
    h('div', { class: 'card-h' }, h('h2', null, 'Event log'), h('span', { class: 'sub' }, 'Alerts, profile switches, safety overrides, service starts'), h('div', { class: 'spacer' }),
      seg([{ value: 'all', label: 'All' }, { value: 'warning', label: 'Warnings' }, { value: 'critical', label: 'Critical' }], level, v => { level = v; oldest = null; loadLog(); })),
    h('div', { class: 'ev-list' }),
    h('button', { class: 'btn more', style: { marginTop: '10px' }, hidden: true, onclick: () => loadLog(true) }, 'Load older'));
  root.append(activeEl, rulesEl, logEl);
  renderRules();
  renderActive();
  loadLog();
}

export default {
  title: 'Alerts & log',
  mount(el) {
    root = el;
    rules = clone(S.config.alerts || []);
    lastSaved = JSON.stringify(rules);
    build();
    // From the Sensors page. Not in the address, where any web site could put it.
    const wanted = S.newAlert;
    S.newAlert = null;
    if (wanted && S.byId.has(wanted)) { addRule(wanted); toast('Rule added — adjust the limit below', 'info'); }
    timer = setInterval(() => { if (!paged && document.visibilityState === 'visible') loadLog(); }, 15000);
  },
  params() { return true; },
  unmount() { clearInterval(timer); if (editSeq !== savedSeq) save.flush(); root = null; },
  tick() {
    renderActive();
    rulesEl?.querySelectorAll('[data-id]').forEach(el => { const s = S.byId.get(el.dataset.id); if (s) el.textContent = 'now ' + fmt(s.type, value(el.dataset.id)); });
  },
  config() {
    const news = takeRules();
    if (unit !== tUnit()) renderRules(); // at once: a number typed now would mean something else
    else if (news) afterPress(redrawRules);
  },
  meta() { afterPress(redrawRules); },
};
