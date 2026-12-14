import { S, api, value, fmt, sensorName, hwShort, toU, fromU, tUnit, debounce, uid, ago, fmtTime } from '../core.js';
import { h, icon, clear, seg, toggle, selectEl, numInput, sensorPicker, toast, confirmDialog } from '../ui.js';
import { eventRow } from './overview.js';

let root, rules = [], rulesEl, activeEl, logEl, level = 'all', timer = null, lastSaved = '', editSeq = 0, savedSeq = 0, oldest = null, paged = false, prefill = null;
const clone = o => JSON.parse(JSON.stringify(o));

const save = debounce(async () => {
  const seq = editSeq;
  lastSaved = JSON.stringify(rules);
  try { await api.put('/api/config/alerts', rules); savedSeq = Math.max(savedSeq, seq); }
  catch (e) { toast(e.message, 'err', 5000); savedSeq = editSeq; rules = clone(S.config.alerts); renderRules(); }
}, 400);
function changed() { editSeq++; save(); }

const isTemp = r => S.byId.get(r.sensorId)?.type === 'Temperature';
const shown = r => (isTemp(r) ? +toU(r.threshold).toFixed(1) : r.threshold);
const stored = (r, v) => (isTemp(r) ? fromU(v) : v);
const unitOf = r => {
  const t = S.byId.get(r.sensorId)?.type;
  return t === 'Temperature' ? '°' + tUnit() : t === 'Fan' ? 'RPM' : ['Load', 'Control', 'Level'].includes(t) ? '%' : t === 'Power' ? 'W' : '';
};

function suggest(sensorId) {
  const s = S.byId.get(sensorId);
  const v = value(sensorId);
  if (!s) return { op: 'above', threshold: 80 };
  if (s.type === 'Temperature') return { op: 'above', threshold: Math.max(60, Math.ceil(((v ?? 60) + 15) / 5) * 5) };
  if (s.type === 'Fan') return { op: 'below', threshold: 200 };
  if (s.type === 'Load') return { op: 'above', threshold: 95 };
  return { op: 'above', threshold: Math.ceil((v ?? 0) * 1.2) };
}
function addRule(sensorId = S.picks.cpuTemp) {
  const sg = suggest(sensorId);
  rules.push({ id: uid(), name: null, sensorId, op: sg.op, threshold: sg.threshold, durationSec: 10, level: 'warning', notify: true, enabled: true });
  changed();
  renderRules();
}

function ruleRow(r) {
  const s = S.byId.get(r.sensorId);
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
        onChange: ids => { r.sensorId = ids[0]; Object.assign(r, suggest(ids[0])); changed(); renderRules(); },
      }) }, h('span', { class: 'ellipsis' }, s ? `${sensorName(r.sensorId)} · ${hwShort(s.hardwareName)}` : 'Missing sensor'), icon('chevron', 12)),
      h('div', null, cur)),
    h('td', null, seg([{ value: 'above', label: 'Above' }, { value: 'below', label: 'Below' }], r.op, v => { r.op = v; changed(); })),
    h('td', { style: { width: '120px' } }, numInput({ value: shown(r), suffix: unitOf(r), step: 1, onChange: v => { r.threshold = stored(r, v); changed(); }, cls: 'sm' })),
    h('td', { style: { width: '100px' } }, numInput({ value: r.durationSec, suffix: 's', min: 0, max: 3600, onChange: v => { r.durationSec = v; changed(); }, cls: 'sm' })),
    h('td', null, selectEl([{ value: 'info', label: 'Info' }, { value: 'warning', label: 'Warning' }, { value: 'critical', label: 'Critical' }], r.level, v => { r.level = v; changed(); }, 'sm')),
    h('td', null, toggle(r.notify, v => { r.notify = v; changed(); }, null, 'Show a Windows notification from the tray')),
    h('td', { class: 'r' }, h('button', { class: 'btn ghost sm icon danger', title: 'Delete rule', onclick: async () => {
      if (!await confirmDialog({ title: 'Delete this alert?', confirm: 'Delete', danger: true })) return;
      rules = rules.filter(x => x !== r); changed(); renderRules();
    } }, icon('trash', 14))));
}

function renderRules() {
  clear(rulesEl);
  rulesEl.append(h('div', { class: 'card-h' }, h('h2', null, 'Alert rules'), h('span', { class: 'sub' }, 'Fire when a sensor stays past a limit for the set time. Saved automatically.'),
    h('div', { class: 'spacer' }), h('button', { class: 'btn primary', onclick: () => addRule() }, icon('plus', 15), 'Add rule')));
  if (!rules.length) { rulesEl.append(h('div', { class: 'empty' }, icon('bell', 28), 'No alert rules')); return; }
  rulesEl.append(h('div', { style: { overflowX: 'auto' } }, h('table', { class: 'table' },
    h('thead', null, h('tr', null, h('th', null, 'On'), h('th', null, 'Name'), h('th', null, 'Sensor'), h('th', null, 'When'), h('th', null, 'Limit'), h('th', null, 'For'), h('th', null, 'Level'), h('th', null, 'Notify'), h('th'))),
    h('tbody', null, rules.map(ruleRow)))));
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

async function loadLog(more = false) {
  paged = more || (paged && more);
  const lv = level === 'all' ? '' : `&level=${level}`;
  const to = more && oldest ? `&to=${oldest - 1}` : '';
  try {
    const ev = await api.get(`/api/events?limit=150${lv}${to}`);
    const box = logEl.querySelector('.ev-list');
    if (!more) clear(box);
    ev.forEach(e => box.append(eventRow(e)));
    if (ev.length) oldest = ev[ev.length - 1].ts;
    if (!more && !ev.length) box.append(h('div', { class: 'empty small' }, icon('ok', 22), 'No events'));
    logEl.querySelector('.more').hidden = ev.length < 150;
  } catch { /* offline */ }
}

function build() {
  clear(root);
  rulesEl = h('div', { class: 'card' });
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
  mount(el, params) {
    root = el;
    rules = clone(S.config.alerts || []);
    lastSaved = JSON.stringify(rules);
    build();
    prefill = params.get('new');
    if (prefill && S.byId.has(prefill)) { addRule(prefill); history.replaceState(null, '', '#/alerts'); toast('Rule added — adjust the limit below', 'info'); }
    timer = setInterval(() => { if (!paged && document.visibilityState === 'visible') loadLog(); }, 15000);
  },
  params(p) { const id = p.get('new'); if (id && S.byId.has(id)) { addRule(id); history.replaceState(null, '', '#/alerts'); } return true; },
  unmount() { clearInterval(timer); if (editSeq !== savedSeq) save.flush(); root = null; },
  tick() {
    renderActive();
    rulesEl?.querySelectorAll('[data-id]').forEach(el => { const s = S.byId.get(el.dataset.id); if (s) el.textContent = 'now ' + fmt(s.type, value(el.dataset.id)); });
  },
  config() {
    if (editSeq !== savedSeq) return;
    const server = S.config.alerts || [];
    if (JSON.stringify(server) === lastSaved) return;
    rules = clone(server);
    lastSaved = JSON.stringify(rules);
    renderRules();
  },
};
