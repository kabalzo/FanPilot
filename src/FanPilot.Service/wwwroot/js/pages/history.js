import { S, api, value, fmt, sensorLabel, hwShort, unitGroup, axisFormatter, fmtTime, clamp, debounce, now as clock, browserStore } from '../core.js';
import { h, icon, clear, seg, sensorPicker, procCell, toggle } from '../ui.js';
import { TimeChart, seriesColor } from '../charts.js';
import { eventRow } from './overview.js';

const RANGES = [['1h', 3600, '1 hour'], ['6h', 21600, '6 hours'], ['24h', 86400, '24 hours'], ['7d', 604800, '7 days'], ['30d', 2592000, '30 days'], ['1y', 31536000, '1 year']];
const TYPE_ORDER = ['Temperature', 'Fan', 'Control', 'Load', 'Power', 'Clock', 'Voltage', 'Current', 'Data', 'SmallData', 'Throughput'];
const TIER = { raw: 'full detail', minute: '1-minute averages', hour: '1-hour averages' };

const st = { ids: [], range: '6h', from: null, to: null, sel: null, sort: 'cpu', table: false };
const EVENTS = 500; // the newest ones, loaded at a time
const hiddenLines = new Set(); // chosen in a legend; kept when the charts are made again
const slots = new Map(); // id -> colour slot: colour follows the sensor, never its position
let root, chartsEl, chipsEl, tierEl, procCard, evCard, tableEl, customEl, rangeSeg, charts = [], data = null, failed = null, events = [], seq = 0, procSeq = 0, evSeq = 0, timer = null, groupsKey = '';

function slotFor(id) {
  if (!slots.has(id)) {
    const used = new Set(slots.values());
    let i = 0;
    while (used.has(i)) i++;
    slots.set(id, i);
  }
  return slots.get(id);
}
function setIds(ids) {
  st.ids = [...new Set(ids)].filter(id => S.byId.has(id) || st.ids.includes(id)).slice(0, 8); // a chosen one may only be missing for a moment
  for (const id of [...slots.keys()]) if (!st.ids.includes(id)) { slots.delete(id); hiddenLines.delete(id); }
  st.ids.forEach(slotFor);
}
function defaults() {
  const p = S.picks;
  // The busiest fan, preferring the CPU fan (unplugged headers read 0 RPM).
  const fans = S.sensors.filter(s => s.type === 'Fan' && (value(s.id) || 0) > 50);
  const fan = (fans.find(s => /cpu/i.test(s.name)) || fans.sort((a, b) => value(b.id) - value(a.id))[0])?.id;
  return [p.cpuTemp, p.gpuTemp, p.cpuLoad, p.gpuLoad, fan].filter(Boolean);
}
function windowSec() {
  const to = Math.floor(clock() / 1000);
  if (st.range === 'custom' && st.from && st.to) {
    // An address can contain anything. Nothing is kept for longer than some years, and a chart of centuries takes forever.
    const t = Math.min(st.to, to + 86400), f = Math.max(st.from, t - 20 * 366 * 86400);
    if (f < t) return [f, t];
  }
  const span = RANGES.find(r => r[0] === st.range)?.[1] || 21600;
  return [to - span, to];
}
function syncUrl() {
  const p = new URLSearchParams({ ids: st.ids.join(','), range: st.range });
  if (st.range === 'custom') { p.set('from', st.from); p.set('to', st.to); }
  history.replaceState(null, '', '#/history?' + p.toString());
  browserStore.set('fp.h', JSON.stringify({ ids: st.ids, range: st.range === 'custom' ? '6h' : st.range }));
}

function apply(params) {
  const saved = JSON.parse(browserStore.get('fp.h') || 'null');
  const ids = params.get('ids');
  setIds(ids ? ids.split(',') : st.ids.length ? st.ids : saved?.ids?.length ? saved.ids : defaults());
  if (!st.ids.length) setIds(defaults());
  st.range = params.get('range') || saved?.range || '6h';
  st.sel = null;
  const f = +params.get('from'), t = +params.get('to'), at = +params.get('at');
  if (f && t) { st.range = 'custom'; st.from = f; st.to = t; }
  if (at) {
    const span = RANGES.find(r => r[0] === st.range)?.[1] || 3600;
    const now = Math.floor(clock() / 1000);
    st.to = Math.min(now, at + span / 2);
    st.from = st.to - span;
    st.range = 'custom';
    st.sel = [at * 1000 - 150000, at * 1000 + 150000];
  }
}

// ------------------------------------------------------------------ data
let procsAt = 0, loading = false;
/** @param auto the regular refresh */
async function load(auto = false) {
  if (auto && loading) return; // it would replace a request that only takes long
  loading = true;
  const my = ++seq;
  const [f, t] = windowSec();
  for (const el of [chartsEl, tableEl]) el?.classList.add('loading-dim');
  const pts = clamp(Math.round((chartsEl?.clientWidth || 1000) / 1.5), 200, 1500);
  try {
    const [hist, ev] = await Promise.all([
      st.ids.length ? api.get(`/api/history?ids=${encodeURIComponent(st.ids.join(','))}&from=${f}&to=${t}&points=${pts}`) : null,
      api.get(`/api/events?from=${f}&to=${t}&limit=${EVENTS}`),
    ]);
    if (my !== seq || !root) return;
    data = hist;
    failed = null;
    events = ev;
    renderCharts(f * 1000, t * 1000);
    renderTable();
    renderEvents();
    // Adding up the programs of a long range takes the service a while, and one more minute hardly changes the result.
    if (!auto || t - f <= 86400 || Date.now() - procsAt > 300000) loadProcs();
  } catch (e) {
    if (my !== seq || !root) return;
    // Nothing of the range before may stay: it would look like this one.
    data = null;
    failed = e.message;
    events = [];
    groupsKey = ''; // the charts are gone: build them again next time
    charts.forEach(c => c.chart.destroy());
    charts = [];
    clear(chartsEl).append(problem());
    if (tierEl) tierEl.textContent = '';
    renderTable();
    renderEvents();
    loadProcs();
  } finally {
    if (my === seq) { loading = false; for (const el of [chartsEl, tableEl]) el?.classList.remove('loading-dim'); }
  }
}
const problem = () => h('div', { class: 'empty' }, icon('alert', 26), 'Could not load history: ' + failed);

function seriesFor(id) {
  const s = data?.series?.[id];
  return { id, name: sensorLabel(id), color: seriesColor(slotFor(id)), avg: s?.avg || [], min: s?.min, max: s?.max };
}

/** The chosen sensors that exist now: none while the hardware is being detected. */
const shown = () => st.ids.filter(id => S.byId.has(id));

function buildGroups() {
  charts.forEach(c => c.chart.destroy());
  charts = [];
  clear(chartsEl);
  const byType = new Map();
  for (const id of shown()) {
    const t = S.byId.get(id).type;
    if (!byType.has(t)) byType.set(t, []);
    byType.get(t).push(id);
  }
  const types = [...byType.keys()].sort((a, b) => (TYPE_ORDER.indexOf(a) + 1 || 99) - (TYPE_ORDER.indexOf(b) + 1 || 99));
  const height = types.length > 2 ? 170 : types.length === 2 ? 210 : 280;
  for (const type of types) {
    const ids = byType.get(type);
    const legend = h('div', { class: 'legend' });
    const host = h('div');
    chartsEl.append(h('div', { class: 'chart-group' }, h('div', { class: 'cg-h' }, h('h3', null, unitGroup(type)), legend), host));
    const g = { type, ids, legend, items: [] };
    g.chart = new TimeChart(host, {
      hiddenIds: hiddenLines,
      height,
      format: v => fmt(type, v),
      axisFormat: axisFormatter(type),
      zero: ['Load', 'Fan', 'Control', 'Power'].includes(type),
      max: ['Load', 'Control'].includes(type) ? 100 : undefined,
      minSpan: type === 'Temperature' ? 8 : type === 'Fan' ? 300 : type === 'Load' ? 10 : 0,
      onCross: (t, src) => { for (const c of charts) if (c.chart !== src) c.chart.setCross(t); updateLegends(t); },
      onSelect: (a, b) => select(a, b),
      onClick: t => select(t - 150000, t + 150000),
    });
    for (const id of ids) {
      const b = h('b');
      const li = h('span', { class: `li${hiddenLines.has(id) ? ' off' : ''}`, title: `${S.byId.get(id).hardwareName} — click to show / hide` }, h('span', { class: 'key', style: { background: seriesColor(slotFor(id)) } }), b, h('span', null, sensorLabel(id)));
      li.addEventListener('click', () => { g.chart.toggleSeries(id); li.classList.toggle('off'); });
      legend.append(li);
      g.items.push({ id, b });
    }
    charts.push(g);
  }
  if (!types.length) chartsEl.append(h('div', { class: 'empty' }, icon('history', 30), 'Pick sensors to chart', h('button', { class: 'btn primary', onclick: e => openPicker(e.currentTarget) }, icon('plus', 15), 'Add sensors')));
}

function renderCharts(x0, x1) {
  const key = shown().map(id => id + S.byId.get(id).hardwareName + sensorLabel(id)).join('|');
  if (key !== groupsKey || !charts.length) {
    const page = document.getElementById('page'), y = page.scrollTop;
    groupsKey = key;
    buildGroups();
    if (page.scrollTop !== y) page.scrollTo({ top: y, behavior: 'instant' });
  }
  if (tierEl) tierEl.textContent = data ? `Showing ${TIER[data.tier] || data.tier}` : '';
  const t = (data?.t || []).map(x => x * 1000);
  const evMarks = events.map(e => ({ t: e.ts * 1000, level: e.level, text: e.message }));
  for (const g of charts) {
    g.chart.setData({ t, step: (data?.step || 60) * 1000, series: g.ids.map(seriesFor) }, x0, x1);
    g.chart.setEvents(evMarks.filter(e => e.level !== 'info' || g === charts[0]));
    const refs = [...new Set((S.config.alerts || []).filter(a => a.enabled && g.ids.includes(a.sensorId)).map(a => a.threshold))].slice(0, 2)
      .map(v => ({ value: v, label: `Alert ${fmt(g.type, v)}` }));
    g.chart.setRefs(refs);
    g.chart.setSelection(st.sel?.[0] ?? null, st.sel?.[1]);
  }
  updateLegends(null);
}

function updateLegends(tm) {
  for (const g of charts) {
    const i = tm == null ? -1 : g.chart.nearest(tm);
    for (const it of g.items) {
      const a = data?.series?.[it.id]?.avg || [];
      let v = null;
      if (i >= 0) v = a[i];
      else for (let k = a.length - 1; k >= 0; k--) if (a[k] != null) { v = a[k]; break; }
      it.b.textContent = fmt(g.type, v);
    }
  }
}

function select(a, b) {
  st.sel = [a, b];
  charts.forEach(c => c.chart.setSelection(a, b));
  loadProcs();
  renderEvents();
}
function clearSel() {
  st.sel = null;
  charts.forEach(c => c.chart.setSelection(null));
  loadProcs();
  renderEvents();
}

// ------------------------------------------------------------------ processes
async function loadProcs() {
  let [f, t] = st.sel ? [Math.floor(st.sel[0] / 1000), Math.ceil(st.sel[1] / 1000)] : windowSec();
  if (t - f < 180) { const m = (f + t) / 2; f = Math.floor(m - 90); t = Math.ceil(m + 90); }
  const my = ++procSeq;
  procsAt = Date.now();
  let rows = [], error = null;
  try { rows = await api.get(`/api/history/processes?from=${f}&to=${t}&limit=15&sort=${st.sort}`); } catch (e) { error = e.message; }
  if (my !== procSeq || !procCard) return;
  clear(procCard);
  const zoom = st.sel && h('button', { class: 'btn sm', onclick: () => {
    st.range = 'custom'; st.from = Math.floor(st.sel[0] / 1000); st.to = Math.ceil(st.sel[1] / 1000); st.sel = null; rangeSeg.set('custom'); renderCustom(); syncUrl(); load();
  } }, icon('zoom', 14), 'Zoom in');
  procCard.append(h('div', { class: 'card-h' },
    h('h2', null, 'What was running'),
    h('span', { class: 'sub' }, st.sel ? `${fmtTime(st.sel[0])} – ${fmtTime(st.sel[1])}` : 'whole range · click or drag on a chart to narrow it down'),
    st.sel && h('button', { class: 'btn ghost sm', onclick: clearSel }, icon('x', 14), 'Clear'),
    zoom,
    h('div', { class: 'spacer' }),
    seg([{ value: 'cpu', label: 'CPU' }, { value: 'gpu', label: 'GPU' }, { value: 'mem', label: 'Memory' }, { value: 'peak', label: 'Peak CPU' }], st.sort, v => { st.sort = v; loadProcs(); })));
  if (error) {
    procCard.append(h('div', { class: 'empty small' }, icon('alert', 24), 'Could not load the processes: ' + error));
    return;
  }
  if (!rows.length) {
    procCard.append(h('div', { class: 'empty small' }, icon('search', 24), 'No process data for this period', h('div', { class: 'faint' }, 'Processes are logged once a minute while the service runs.')));
    return;
  }
  const maxCpu = Math.max(1, ...rows.map(r => r.cpuPeak));
  const bar = (v, max, txt, title) => h('td', { class: 'r', title }, h('div', { class: 'bar-cell' }, h('span', null, txt), h('div', { class: 'meter thin' }, h('i', { style: { width: clamp((v / max) * 100, 0, 100) + '%' } }))));
  const mem = mb => (mb >= 1024 ? (mb / 1024).toFixed(1) + ' GB' : Math.round(mb) + ' MB');
  procCard.append(h('div', { style: { overflowX: 'auto' } }, h('table', { class: 'table' },
    h('thead', null, h('tr', null, h('th', null, 'Process'), h('th', { class: 'r' }, 'Avg CPU'), h('th', { class: 'r' }, 'Peak CPU'), h('th', { class: 'r' }, 'Avg GPU'), h('th', { class: 'r' }, 'Memory'), h('th', { class: 'r' }, 'Seen'))),
    h('tbody', null, rows.map(r => h('tr', null,
      h('td', { style: { maxWidth: '280px' } }, procCell(r.name, r.description, r.instances)),
      bar(r.cpu, maxCpu, r.cpu.toFixed(1) + '%', 'Average share of all CPU cores'),
      h('td', { class: 'r num' }, r.cpuPeak.toFixed(1) + '%'),
      h('td', { class: 'r num', title: r.gpuPeak ? `Peak ${r.gpuPeak.toFixed(0)}%` : '' }, r.gpu ? r.gpu.toFixed(1) + '%' : '—'),
      h('td', { class: 'r num' }, mem(r.memMb)),
      h('td', { class: 'r num faint' }, r.minutes >= 60 ? `${(r.minutes / 60).toFixed(1)} h` : `${r.minutes} min`)))))));
}

async function renderEvents() {
  if (!evCard) return;
  const my = ++evSeq;
  let list = events, cut = events.length >= EVENTS;
  if (st.sel) {
    const f = Math.floor(st.sel[0] / 1000) - 60, t = Math.ceil(st.sel[1] / 1000) + 60;
    list = events.filter(e => e.ts >= f && e.ts <= t);
    // Older ones than those loaded for the whole range.
    if (cut && events.at(-1).ts >= f) {
      try { list = await api.get(`/api/events?from=${f}&to=${t}&limit=${EVENTS}`); } catch { /* offline */ }
      if (my !== evSeq || !evCard) return;
    }
    cut = list.length >= EVENTS;
  }
  const top = evCard.querySelector('.ev-list')?.scrollTop || 0;
  clear(evCard);
  const count = cut ? `the newest ${EVENTS}` : `${list.length}`;
  evCard.append(h('div', { class: 'card-h' }, h('h2', null, 'Events'), h('span', { class: 'sub' }, failed ? '' : !st.sel ? `${count} in this range` : cut ? `${count} around the selection` : 'around the selection')));
  const box = h('div', { class: 'ev-list', style: { maxHeight: '380px', overflow: 'auto' } });
  list.forEach(e => box.append(eventRow(e)));
  if (!list.length) box.append(failed ? problem() : h('div', { class: 'empty small' }, icon('ok', 22), 'No events'));
  evCard.append(box);
  box.scrollTop = top;
}

function renderTable() {
  if (!tableEl) return;
  clear(tableEl);
  tableEl.hidden = !st.table;
  chartsEl.hidden = st.table;
  if (!st.table) return;
  if (failed) { tableEl.append(problem()); return; }
  const body = h('tbody');
  for (const id of shown()) {
    const s = S.byId.get(id), d = data?.series?.[id];
    const avg = (d?.avg || []).filter(v => v != null);
    const mn = Math.min(...(d?.min || d?.avg || []).filter(v => v != null));
    const mx = Math.max(...(d?.max || d?.avg || []).filter(v => v != null));
    const mean = avg.length ? avg.reduce((a, b) => a + b, 0) / avg.length : null;
    body.append(h('tr', null,
      h('td', null, h('div', { class: 'row' }, h('span', { class: 'key', style: { width: '12px', height: '2px', background: seriesColor(slotFor(id)), display: 'inline-block' } }), sensorLabel(id)), h('div', { class: 'sub' }, hwShort(s.hardwareName))),
      h('td', { class: 'r num' }, avg.length ? fmt(s.type, mn) : '—'),
      h('td', { class: 'r num' }, fmt(s.type, mean)),
      h('td', { class: 'r num' }, avg.length ? fmt(s.type, mx) : '—'),
      h('td', { class: 'r num' }, avg.length ? fmt(s.type, avg[avg.length - 1]) : '—'),
      h('td', { class: 'r num faint' }, avg.length)));
  }
  tableEl.append(h('table', { class: 'table' },
    h('thead', null, h('tr', null, h('th', null, 'Sensor'), h('th', { class: 'r' }, 'Min'), h('th', { class: 'r' }, 'Average'), h('th', { class: 'r' }, 'Max'), h('th', { class: 'r' }, 'Last'), h('th', { class: 'r' }, 'Points'))),
    body));
}

// ------------------------------------------------------------------ toolbar
function renderChips() {
  clear(chipsEl);
  for (const id of shown()) {
    chipsEl.append(h('span', { class: 'chip on', title: S.byId.get(id).hardwareName },
      h('span', { class: 'key', style: { background: seriesColor(slotFor(id)) } }), h('span', { class: 'ellipsis' }, sensorLabel(id)),
      h('span', { class: 'x', title: 'Remove', onclick: () => { setIds(st.ids.filter(x => x !== id)); afterIds(); } }, icon('x', 12))));
  }
  chipsEl.append(h('button', { class: 'chip', onclick: e => openPicker(e.currentTarget) }, icon('plus', 12), st.ids.length ? 'Add / remove' : 'Add sensors'));
}
const afterIds = debounce(() => { renderChips(); syncUrl(); load(); }, 50);
function openPicker(anchor) {
  sensorPicker(anchor, { selected: shown(), max: 8, title: 'Chart up to 8 sensors', onChange: ids => { setIds([...ids, ...st.ids.filter(id => !S.byId.has(id))]); afterIds(); } });
}
function toLocalInput(sec) {
  const d = new Date(sec * 1000);
  const p = n => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}`;
}
function renderCustom() {
  clear(customEl);
  customEl.hidden = st.range !== 'custom';
  if (customEl.hidden) return;
  const [f, t] = windowSec();
  const a = h('input', { class: 'input', type: 'datetime-local', value: toLocalInput(f) });
  const b = h('input', { class: 'input', type: 'datetime-local', value: toLocalInput(t) });
  const applyBtn = h('button', { class: 'btn primary', onclick: () => {
    const fa = Math.floor(new Date(a.value).getTime() / 1000), tb = Math.floor(new Date(b.value).getTime() / 1000);
    if (!(tb > fa)) return;
    st.from = fa; st.to = tb; st.sel = null; syncUrl(); load();
  } }, 'Show');
  customEl.append(h('span', { class: 'label-sm' }, 'From'), a, h('span', { class: 'label-sm' }, 'to'), b, applyBtn);
}
function shift(dir) {
  const [f, t] = windowSec();
  const span = t - f;
  const now = Math.floor(clock() / 1000);
  let nf = f + dir * span / 2, nt = t + dir * span / 2;
  if (nt > now) { nt = now; nf = now - span; }
  st.range = 'custom'; st.from = Math.floor(nf); st.to = Math.floor(nt); st.sel = null;
  rangeSeg.set('custom');
  renderCustom(); syncUrl(); load();
}

function build() {
  charts.forEach(c => c.chart.destroy());
  clear(root);
  charts = [];
  groupsKey = '';
  rangeSeg = seg([...RANGES.map(([v, , title]) => ({ value: v, label: v, title })), { value: 'custom', label: 'Custom' }], st.range, v => {
    if (v === 'custom') { const [f, t] = windowSec(); st.from = f; st.to = t; }
    st.range = v; st.sel = null; renderCustom(); syncUrl(); load();
  });
  chipsEl = h('div', { class: 'row wrap' });
  customEl = h('div', { class: 'row wrap' });
  tierEl = h('span', { class: 'faint small' });
  const exportBtn = h('button', { class: 'btn', title: 'Download the charted sensors as CSV', onclick: () => {
    const [f, t] = st.sel ? [Math.floor(st.sel[0] / 1000), Math.ceil(st.sel[1] / 1000)] : windowSec();
    const a = h('a', { href: `/api/export.csv?ids=${encodeURIComponent(st.ids.join(','))}&from=${f}&to=${t}`, download: '' });
    document.body.append(a); a.click(); a.remove();
  } }, icon('download', 15), 'CSV');
  root.append(h('div', { class: 'card stack', style: { gap: '10px' } },
    h('div', { class: 'row wrap', style: { gap: '10px' } },
      rangeSeg,
      h('button', { class: 'btn icon', title: 'Earlier', onclick: () => shift(-1) }, h('span', { style: { transform: 'rotate(90deg)', display: 'inline-flex' } }, icon('chevron', 16))),
      h('button', { class: 'btn icon', title: 'Later', onclick: () => shift(1) }, h('span', { style: { transform: 'rotate(-90deg)', display: 'inline-flex' } }, icon('chevron', 16))),
      h('button', { class: 'btn', title: 'Jump to now', onclick: () => { st.range = st.range === 'custom' ? '6h' : st.range; st.sel = null; rangeSeg.set(st.range); renderCustom(); syncUrl(); load(); } }, 'Now'),
      tierEl,
      h('div', { class: 'spacer grow' }),
      toggle(st.table, v => { st.table = v; renderTable(); if (!v) load(); }, 'Table view'),
      exportBtn),
    customEl,
    chipsEl));
  chartsEl = h('div');
  tableEl = h('div', { hidden: true, style: { overflowX: 'auto' } });
  procCard = h('div', { class: 'card' });
  evCard = h('div', { class: 'card' });
  root.append(h('div', { class: 'card' }, chartsEl, tableEl), h('div', { class: 'grid-2' }, procCard, evCard));
  renderChips();
  renderCustom();
  syncUrl();
  load();
}

export default {
  title: 'History',
  mount(el, params) {
    root = el;
    apply(params);
    build();
    timer = setInterval(() => { if (st.range !== 'custom' && document.visibilityState === 'visible') load(true); }, 20000);
  },
  params(p) { apply(p); build(); return true; },
  unmount() { clearInterval(timer); charts.forEach(c => c.chart.destroy()); charts = []; root = null; chartsEl = null; procCard = null; evCard = null; tableEl = null; },
  config() { renderChips(); groupsKey = ''; // names and colours may be different
    if (data) renderCharts(...windowSec().map(x => x * 1000));
    renderTable(); },
  meta() {
    if (!S.sensors.length) return; // while the hardware is being detected
    // Also after every new connection, so what the user is doing in the toolbar stays.
    renderChips();
    load(true);
  },
};
