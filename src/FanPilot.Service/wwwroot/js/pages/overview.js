import { S, api, value, maxOf, minOf, parts, fmt, sensorLabel, hwShort, severity, sevClass, sevLabel, liveSeries, seedHistory, axisFormatter, ago, go, controlName, fmtTime, clamp } from '../core.js';
import { h, icon, clear, procCell, stateBadge, seg } from '../ui.js';
import { TimeChart, sparkline, seriesColor } from '../charts.js';

const WINDOW = 600; // seconds shown in the live views
let root, tiles = [], chart, chartMode = localStorage.getItem('fp.ov.mode') || 'temp', legendEl, fanList, fanEls = new Map(), fanKey = '', procBody, procSort = 'cpu', procTimer, evList, evTimer, pinnedEl, pinnedRows = [];

function sevBadge(sev) {
  return sev ? h('span', { class: `badge ${sevClass(sev)} t-sev` }, icon('temp', 12), sevLabel(sev)) : null;
}

// ------------------------------------------------------------------ tiles
function sensorTile({ id, label, ic, hero = false, meta = [] }) {
  const s = S.byId.get(id);
  const num = h('span'), unit = h('small'), sevSlot = h('span');
  const metaEls = meta.filter(m => m.id === 'max' || (m.id && S.byId.has(m.id))).map(m => ({ ...m, b: h('b') }));
  const spark = h('canvas', { class: 'spark' });
  const el = h('div', { class: `card tile${hero ? ' hero' : ''}`, title: 'Open history', onclick: () => go('history', { ids: id, range: '6h' }) },
    h('div', { class: 't-label' }, icon(ic, 16), label, h('span', { class: 't-hw ellipsis' }, hwShort(s?.hardwareName))),
    h('div', { class: 't-value num' }, num, unit, sevSlot),
    metaEls.length ? h('div', { class: 't-meta num' }, metaEls.map(m => h('span', null, m.label + ' ', m.b))) : null,
    spark);
  return {
    el,
    update() {
      const v = value(id);
      const [n, u] = parts(s.type, v);
      num.textContent = n;
      unit.textContent = u;
      const sev = s.type === 'Temperature' ? severity(id, v) : 0;
      if (sevSlot.dataset.sev !== String(sev)) { clear(sevSlot).append(sevBadge(sev) || ''); sevSlot.dataset.sev = sev; }
      for (const m of metaEls) m.b.textContent = m.id === 'max' ? fmt(s.type, maxOf(id)) : fmt(S.byId.get(m.id).type, value(m.id));
      sparkline(spark, liveSeries(id, WINDOW).v);
    },
  };
}

function memoryTile() {
  const p = S.picks;
  if (!p.memLoad) return null;
  const num = h('span'), meter = h('i'), used = h('b'), avail = h('b');
  const el = h('div', { class: 'card tile', onclick: () => go('history', { ids: p.memLoad, range: '6h' }) },
    h('div', { class: 't-label' }, icon('memory', 16), 'Memory'),
    h('div', { class: 't-value num' }, num, h('small', null, '% used')),
    h('div', { class: 'meter' }, meter),
    h('div', { class: 't-meta num' }, p.memUsed ? h('span', null, 'Used ', used) : null, p.memAvail ? h('span', null, 'Free ', avail) : null));
  return {
    el,
    update() {
      const v = value(p.memLoad);
      num.textContent = v == null ? '—' : Math.round(v);
      meter.style.width = clamp(v || 0, 0, 100) + '%';
      meter.parentElement.className = 'meter' + (v >= 90 ? ' crit' : v >= 80 ? ' warn' : '');
      if (p.memUsed) used.textContent = fmt('Data', value(p.memUsed));
      if (p.memAvail) avail.textContent = fmt('Data', value(p.memAvail));
    },
  };
}

function listTile(title, ic, ids) {
  ids = ids.filter(id => S.byId.has(id));
  if (!ids.length) return null;
  const rows = ids.map(id => ({ id, b: h('b', { class: 'num' }), sev: h('span') }));
  const el = h('div', { class: 'card tile', onclick: () => go('history', { ids: ids.join(','), range: '6h' }) },
    h('div', { class: 't-label' }, icon(ic, 16), title),
    h('div', { class: 't-list' }, rows.map(r => h('div', { class: 'r' }, h('span', { class: 'ellipsis', title: `${sensorLabel(r.id)} · ${S.byId.get(r.id).hardwareName}` }, sensorLabel(r.id)), r.sev, r.b))));
  return {
    el,
    update() {
      for (const r of rows) {
        const v = value(r.id);
        r.b.textContent = fmt(S.byId.get(r.id).type, v);
        const sev = severity(r.id, v);
        if (r.sev.dataset.sev !== String(sev)) { clear(r.sev).append(sev ? h('span', { class: `badge ${sevClass(sev)}` }, icon('temp', 12), sevLabel(sev)) : ''); r.sev.dataset.sev = sev; }
      }
    },
  };
}

// ------------------------------------------------------------------ live chart
function chartSeries() {
  const p = S.picks;
  let ids;
  if (chartMode === 'temp') ids = [p.cpuTemp, p.gpuTemp, p.gpuHotSpot, ...(p.otherTemps || [])];
  else if (chartMode === 'load') ids = [p.cpuLoad, p.gpuLoad, p.memLoad];
  else if (chartMode === 'power') ids = [p.cpuPower, p.gpuPower];
  else ids = fanSensors().map(f => f.id);
  return [...new Set(ids.filter(id => id && S.byId.has(id)))].slice(0, 8);
}
function fanSensors() {
  return S.sensors.filter(s => s.type === 'Fan' && (maxOf(s.id) || 0) > 0);
}
const MODE_TYPE = { temp: 'Temperature', load: 'Load', power: 'Power', fans: 'Fan' };

function buildChart(host) {
  chart?.destroy();
  const type = MODE_TYPE[chartMode];
  chart = new TimeChart(host, {
    height: 240,
    format: v => fmt(type, v),
    axisFormat: axisFormatter(type),
    bands: false,
    zero: chartMode !== 'temp',
    minSpan: type === 'Temperature' ? 10 : type === 'Load' ? 20 : type === 'Fan' ? 400 : 20,
    max: type === 'Load' ? 100 : undefined,
    onClick: t => go('history', { at: Math.round(t / 1000), range: '1h' }),
  });
  const ids = chartSeries();
  seedHistory(ids, WINDOW).then(updateChart);
  renderLegend(ids);
  updateChart();
}
function renderLegend(ids) {
  clear(legendEl);
  ids.forEach((id, i) => {
    const li = h('span', { class: 'li', 'data-id': id, title: 'Show / hide' },
      h('span', { class: 'key', style: { background: seriesColor(i) } }), h('b'), h('span', null, sensorLabel(id)));
    li.addEventListener('click', () => { chart.toggleSeries(id); li.classList.toggle('off'); });
    legendEl.append(li);
  });
}
function updateChart() {
  if (!chart) return;
  const ids = chartSeries();
  const type = MODE_TYPE[chartMode];
  const now = S.tick?.t || Date.now();
  // Align every series on the first series' timestamps (they share the same ticks).
  const series = ids.map((id, i) => ({ id, name: sensorLabel(id), color: seriesColor(i), ...liveSeries(id, WINDOW) }));
  const base = series.reduce((a, b) => (b.t.length > a.t.length ? b : a), { t: [] }).t;
  const data = {
    t: base, step: 1000,
    series: series.map(s => {
      const map = new Map(s.t.map((t, k) => [Math.round(t / 500), s.v[k]]));
      return { id: s.id, name: s.name, color: s.color, avg: base.map(t => map.get(Math.round(t / 500)) ?? null) };
    }),
  };
  chart.setData(data, now - WINDOW * 1000, now);
  legendEl.querySelectorAll('.li').forEach(li => { li.querySelector('b').textContent = fmt(type, value(li.dataset.id)); });
}

// ------------------------------------------------------------------ fans
function fanRows() {
  const t = S.tick;
  const rows = [];
  const paired = new Set();
  for (const c of t.controls) {
    if (c.pairedFanId) paired.add(c.pairedFanId);
    rows.push({ key: 'c:' + c.id, name: controlName(c), rpm: c.rpm, pct: c.percent, state: c.state, stalled: c.stalled, ctl: c });
  }
  for (const s of fanSensors()) if (!paired.has(s.id)) rows.push({ key: 's:' + s.id, name: sensorLabel(s.id), rpm: value(s.id), pct: null, state: null, sensor: s });
  // Spinning fans first; the order is sticky so rows do not jump around as speeds change.
  const spun = r => (r.ctl?.pairedFanId ? (maxOf(r.ctl.pairedFanId) || 0) : r.sensor ? (maxOf(r.sensor.id) || 0) : (r.rpm || 0)) > 50;
  return [...rows.filter(spun), ...rows.filter(r => !spun(r))];
}
function renderFans() {
  const rows = fanRows();
  const key = rows.map(r => r.key).join('|');
  if (key !== fanKey) {
    fanKey = key;
    clear(fanList);
    fanEls.clear();
    for (const r of rows) {
      const glyph = h('div', { class: 'fan-glyph' }, icon('fan', 18));
      const rpm = h('div', { class: 'rpm' });
      const meter = h('i');
      const pct = h('span', { class: 'num', style: { minWidth: '34px', textAlign: 'right' } });
      const badge = h('span');
      const row = h('div', { class: 'fan-row', title: 'Open in Fans' , onclick: () => go('fans'), style: { cursor: 'pointer' } },
        glyph, h('div', { class: 'name ellipsis' }, r.name), rpm,
        h('div', { class: 'meta' }, badge, h('div', { class: 'meter thin' }, meter), pct));
      r.el = { row, glyph, rpm, meter, pct, badge };
      fanList.append(row);
      fanEls.set(r.key, r.el);
    }
    if (!rows.length) fanList.append(h('div', { class: 'empty' }, icon('fan', 28), 'No fans detected', h('div', { class: 'small' }, 'Motherboard fan headers need the service to run as administrator with the PawnIO driver.')));
  }
  for (const r of rows) {
    const e = fanEls.get(r.key);
    if (!e) continue;
    const rpm = r.rpm;
    e.rpm.textContent = rpm == null ? '—' : `${Math.round(rpm).toLocaleString()} RPM`;
    const pct = r.pct ?? (r.sensor && maxOf(r.sensor.id) ? (rpm / maxOf(r.sensor.id)) * 100 : null);
    e.meter.style.width = clamp(pct || 0, 0, 100) + '%';
    e.pct.textContent = r.pct != null ? Math.round(r.pct) + '%' : '';
    const spinning = (rpm || 0) > 50 || (rpm == null && (r.pct || 0) > 0);
    e.row.classList.toggle('on', spinning);
    e.row.classList.toggle('idle', !spinning);
    e.glyph.style.setProperty('--spin', (rpm ? clamp(900 / rpm, 0.18, 2.5) : 1.2) + 's');
    e.glyph.style.setProperty('--play', spinning ? 'running' : 'paused');
    const st = r.stalled ? 'stalled' : r.state;
    if (e.badge.dataset.s !== st) {
      e.badge.dataset.s = st || '';
      clear(e.badge).append(r.stalled ? h('span', { class: 'badge crit' }, icon('alert', 12), 'Stalled') : r.state ? stateBadge(r.state) : h('span', { class: 'badge' }, 'Sensor'));
    }
  }
}

// ------------------------------------------------------------------ processes & events
async function loadProcs() {
  try {
    const r = await api.get('/api/processes?limit=40');
    const key = { cpu: 'cpu', gpu: 'gpu', mem: 'memMb' }[procSort];
    const items = [...r.items].sort((a, b) => b[key] - a[key]).slice(0, 8);
    const maxMem = Math.max(1, ...items.map(i => i.memMb));
    clear(procBody);
    for (const p of items) {
      const bar = (v, max, txt) => h('td', { class: 'r' }, h('div', { class: 'bar-cell' }, h('span', null, txt), h('div', { class: 'meter thin' }, h('i', { style: { width: clamp((v / max) * 100, 0, 100) + '%' } }))));
      procBody.append(h('tr', null,
        h('td', { style: { maxWidth: '260px' } }, procCell(p.name, p.description, p.instances)),
        bar(p.cpu, 100, p.cpu.toFixed(1) + '%'),
        bar(p.gpu, 100, p.gpu ? p.gpu.toFixed(0) + '%' : '—'),
        bar(p.memMb, maxMem, p.memMb >= 1024 ? (p.memMb / 1024).toFixed(1) + ' GB' : Math.round(p.memMb) + ' MB')));
    }
    if (!items.length) procBody.append(h('tr', null, h('td', { colspan: 4, class: 'faint' }, 'Collecting process data…')));
  } catch { /* offline */ }
}
async function loadEvents() {
  try {
    const ev = await api.get('/api/events?limit=6');
    clear(evList);
    for (const e of ev) evList.append(eventRow(e));
    if (!ev.length) evList.append(h('div', { class: 'empty small' }, icon('ok', 24), 'Nothing to report yet'));
  } catch { /* offline */ }
}
export function eventRow(e) {
  const ic = e.level === 'critical' ? 'alert' : e.level === 'warning' ? 'temp' : 'info';
  return h('div', { class: `ev ${e.level}` }, icon(ic, 16),
    h('div', null, e.message),
    h('time', { title: fmtTime(e.ts * 1000, true) }, ago(e.ts * 1000)));
}

// ------------------------------------------------------------------ pinned
function renderPinned() {
  const ids = (S.config.dashboardSensors?.length ? S.config.dashboardSensors : []).filter(id => S.byId.has(id));
  pinnedRows = [];
  clear(pinnedEl);
  pinnedEl.hidden = !ids.length;
  if (!ids.length) return;
  seedHistory(ids, WINDOW);
  pinnedEl.append(h('div', { class: 'card-h' }, h('h2', null, 'Pinned sensors'), h('span', { class: 'sub' }, 'Pin or unpin on the Sensors page'), h('div', { class: 'spacer' }),
    h('button', { class: 'btn sm ghost', onclick: () => go('history', { ids: ids.slice(0, 8).join(','), range: '6h' }) }, icon('history', 14), 'History')));
  const tbl = h('table', { class: 'table' }, h('tbody'));
  for (const id of ids) {
    const s = S.byId.get(id);
    const b = h('b', { class: 'num' }), mn = h('td', { class: 'r faint' }), mx = h('td', { class: 'r faint' }), cv = h('canvas', { class: 'spark', style: { width: '120px', height: '24px', display: 'block' } });
    tbl.tBodies[0].append(h('tr', { style: { cursor: 'pointer' }, onclick: () => go('history', { ids: id, range: '6h' }) },
      h('td', null, h('div', null, sensorLabel(id)), h('div', { class: 'sub' }, hwShort(s.hardwareName))), h('td', null, cv), mn, mx, h('td', { class: 'r' }, b)));
    pinnedRows.push({ id, s, b, mn, mx, cv });
  }
  pinnedEl.append(tbl);
}
function updatePinned() {
  for (const r of pinnedRows) {
    r.b.textContent = fmt(r.s.type, value(r.id));
    r.mn.textContent = '↓ ' + fmt(r.s.type, minOf(r.id));
    r.mx.textContent = '↑ ' + fmt(r.s.type, maxOf(r.id));
    sparkline(r.cv, liveSeries(r.id, WINDOW).v);
  }
}

// ------------------------------------------------------------------ page
function build() {
  const p = S.picks;
  clear(root);
  tiles = [];
  if (p.cpuTemp) tiles.push(sensorTile({ id: p.cpuTemp, label: 'CPU', ic: 'cpu', hero: true, meta: [{ label: 'Load', id: p.cpuLoad }, { label: 'Power', id: p.cpuPower }, { label: 'Peak', id: 'max' }] }));
  if (p.gpuTemp) tiles.push(sensorTile({ id: p.gpuTemp, label: 'GPU', ic: 'gpu', meta: [{ label: 'Hot spot', id: p.gpuHotSpot }, { label: 'Load', id: p.gpuLoad }, { label: 'Power', id: p.gpuPower }] }));
  const other = listTile('System temperatures', 'temp', p.otherTemps || []);
  if (other) tiles.push(other);
  const mem = memoryTile();
  if (mem) tiles.push(mem);
  seedHistory([p.cpuTemp, p.gpuTemp].filter(Boolean), WINDOW).then(() => tiles.forEach(t => t.update()));

  const chartHost = h('div');
  legendEl = h('div', { class: 'legend' });
  const modes = [{ value: 'temp', label: 'Temperatures' }, { value: 'load', label: 'Load' }, { value: 'fans', label: 'Fans' }, { value: 'power', label: 'Power' }];
  const chartCard = h('div', { class: 'card' },
    h('div', { class: 'card-h' }, h('h2', null, 'Live'), h('span', { class: 'sub' }, 'Last 10 minutes · click for history at that moment'), h('div', { class: 'spacer' }),
      seg(modes, chartMode, m => { chartMode = m; localStorage.setItem('fp.ov.mode', m); buildChart(chartHost); })),
    legendEl, chartHost);

  fanList = h('div', { class: 'fan-list' });
  fanKey = '';
  const fansCard = h('div', { class: 'card' },
    h('div', { class: 'card-h' }, h('h2', null, 'Fans & pumps'), h('div', { class: 'spacer' }), h('a', { href: '#/fans', class: 'small' }, 'Control →')), fanList);

  procBody = h('tbody');
  const procCard = h('div', { class: 'card' },
    h('div', { class: 'card-h' }, h('h2', null, 'Top processes'), h('span', { class: 'sub' }, 'right now'), h('div', { class: 'spacer' }),
      seg([{ value: 'cpu', label: 'CPU' }, { value: 'gpu', label: 'GPU' }, { value: 'mem', label: 'Memory' }], procSort, v => { procSort = v; loadProcs(); })),
    h('table', { class: 'table' }, h('thead', null, h('tr', null, h('th', null, 'Process'), h('th', { class: 'r' }, 'CPU'), h('th', { class: 'r' }, 'GPU'), h('th', { class: 'r' }, 'Memory'))), procBody));

  evList = h('div', { class: 'ev-list' });
  const evCard = h('div', { class: 'card' }, h('div', { class: 'card-h' }, h('h2', null, 'Recent events'), h('div', { class: 'spacer' }), h('a', { href: '#/alerts', class: 'small' }, 'All events →')), evList);

  pinnedEl = h('div', { class: 'card', hidden: true });

  root.append(
    h('div', { class: 'tiles' }, tiles.map(t => t.el)),
    h('div', { class: 'grid-2' },
      h('div', { class: 'stack' }, chartCard, pinnedEl, procCard),
      h('div', { class: 'stack' }, fansCard, evCard)));
  buildChart(chartHost);
  renderPinned();
  tick();
  loadProcs();
  loadEvents();
}

function tick() {
  tiles.forEach(t => t.update());
  updateChart();
  renderFans();
  updatePinned();
}

export default {
  title: 'Overview',
  mount(el) {
    root = el;
    build();
    procTimer = setInterval(loadProcs, 5000);
    evTimer = setInterval(loadEvents, 15000);
  },
  unmount() { clearInterval(procTimer); clearInterval(evTimer); chart?.destroy(); chart = null; },
  tick,
  meta() { build(); },
  config() { renderPinned(); renderLegend(chartSeries()); updateChart(); },
};
