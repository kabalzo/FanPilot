import { S, api, value, maxOf, minOf, parts, fmt, sensorLabel, hwShort, severity, liveSeries, alignSeries, seedHistory, axisFormatter, ago, go, controlName, fmtTime, clamp, browserStore } from '../core.js';
import { h, icon, clear, procCell, fanState, fanBadge, wire, seg, paintTemp, hotBadge, keepFocus } from '../ui.js';
import { TimeChart, sparkline, seriesColor, cssVar } from '../charts.js';

const WINDOW = 600; // seconds shown in the live views
let root, tiles = [], tilesEl, tilesRo, chart, chartMode = browserStore.get('fp.ov.mode') || 'temp', legendEl, fanList, fanEls = new Map(), fanKey = '', procBody, procSort = 'cpu', procTimer, evList, evTimer, pinnedEl, pinnedRows = [];

// Nothing on this page may change size because a reading changed (9.9 W → 10 W, a "Hot" badge, a
// process with a description): on a narrow screen that re-wraps text, a whole row of cards grows,
// and it shrinks back a second later. Sizes come from the window width and fixed slots instead.

// ------------------------------------------------------------------ tiles
/** A row of small stats (label above value) in equal columns, so values never re-wrap the tile. */
function statRow(items) {
  return h('div', { class: 't-stats num' }, items.map(m => h('div', null, h('span', null, m.label), m.b)));
}

function sensorTile({ id, label, ic, hero = false, meta = [] }) {
  const s = S.byId.get(id);
  const num = h('span'), unit = h('small'), sevSlot = h('span', { class: 't-sev' });
  const metaEls = meta.filter(m => m.id === 'max' || (m.id && S.byId.has(m.id))).map(m => ({ ...m, b: h('b') }));
  const spark = h('canvas', { class: 'spark' });
  const el = h('div', { class: `card tile${hero ? ' hero' : ''}`, title: 'Open history', onclick: () => go('history', { ids: id, range: '6h' }) },
    h('div', { class: 't-label' }, icon(ic, 16), label, h('span', { class: 't-hw ellipsis' }, hwShort(s?.hardwareName))),
    h('div', { class: 't-value num' }, num, unit, sevSlot),
    metaEls.length ? statRow(metaEls) : null,
    spark);
  return {
    el,
    update() {
      const v = value(id);
      const [n, u] = parts(s.type, v);
      num.textContent = n;
      unit.textContent = u;
      const sev = severity(id, v);
      paintTemp(num, id, sev);
      if (sevSlot.dataset.sev !== String(sev === 2)) { clear(sevSlot).append(hotBadge(sev) || ''); sevSlot.dataset.sev = sev === 2; }
      for (const m of metaEls) {
        const mid = m.id === 'max' ? id : m.id, mv = m.id === 'max' ? maxOf(id) : value(m.id);
        m.b.textContent = fmt(S.byId.get(mid).type, mv);
        paintTemp(m.b, mid, severity(mid, mv, m.id !== 'max'));
      }
      sparkline(spark, liveSeries(id, WINDOW).v);
    },
  };
}

function memoryTile() {
  const p = S.picks;
  if (!p.memLoad) return null;
  const num = h('span'), meter = h('i'), used = h('b'), avail = h('b');
  const stats = [p.memUsed && { label: 'Used', b: used }, p.memAvail && { label: 'Free', b: avail }].filter(Boolean);
  const el = h('div', { class: 'card tile', onclick: () => go('history', { ids: p.memLoad, range: '6h' }) },
    h('div', { class: 't-label' }, icon('memory', 16), 'Memory'),
    h('div', { class: 't-value num' }, num, h('small', null, '% used')),
    h('div', { class: 'meter' }, meter),
    stats.length ? statRow(stats) : null);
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

// Integrated GPUs draw from the CPU package, so adding them would count those watts twice.
const isIntegratedGpu = hw => (hw.type === 'GpuIntel' && !/\bArc\b/i.test(hw.name))
  || (hw.type === 'GpuAmd' && /Radeon(\(TM\))?( Vega \d+| \d+M)? Graphics$/i.test(hw.name.trim()));

/**
 * One power reading per device that stands for the whole device (CPU package, GPU board power),
 * so they can be added up; parts of a device (per core, per rail) are left out. A power supply
 * that reports its total output measures the whole PC, so when there is one it gives the total.
 */
function powerSources() {
  const p = S.picks, groups = new Map();
  for (const s of S.sensors) {
    if (s.type !== 'Power') continue;
    if (!groups.has(s.hardwareId)) groups.set(s.hardwareId, []);
    groups.get(s.hardwareId).push(s);
  }
  const named = (list, ...names) => {
    for (const n of names) { const hit = list.find(s => s.name.toLowerCase() === n); if (hit) return hit; }
    for (const n of names) { const hit = list.find(s => s.name.toLowerCase().includes(n)); if (hit) return hit; }
    return list.length === 1 ? list[0] : null;
  };
  const devices = [];
  let psu = null;
  for (const [hwId, list] of groups) {
    const hw = S.hwById.get(hwId);
    if (!hw) continue;
    if (hw.type === 'Psu') { psu ||= list.find(s => /total|output/i.test(s.name)) || null; continue; }
    const cpu = hw.type === 'Cpu';
    if (!cpu && !(hw.type.startsWith('Gpu') && !isIntegratedGpu(hw))) continue;
    // The tiles' own picks first, so the CPU and GPU tiles and this one show the same reading.
    const pick = list.find(s => s.id === p.cpuPower || s.id === p.gpuPower)
      || (cpu ? named(list, 'package', 'cpu package') : named(list, 'gpu package', 'gpu power', 'gpu total', 'total', 'board power', 'package'));
    if (pick) devices.push({ id: pick.id, kind: cpu ? 'CPU' : 'GPU', hw: hw.name });
  }
  devices.sort((a, b) => (a.kind === b.kind ? 0 : a.kind === 'CPU' ? -1 : 1));
  for (const kind of ['CPU', 'GPU']) {
    const same = devices.filter(d => d.kind === kind);
    if (same.length > 1) same.forEach((d, i) => { d.kind += ' ' + (i + 1); });
  }
  return { devices, psu: psu?.id || null };
}

function powerTile() {
  const { devices, psu } = powerSources();
  if (!devices.length && !psu) return null;
  const num = h('span'), bar = h('div', { class: 'meter split' });
  const rows = devices.map((d, i) => ({ ...d, color: seriesColor(i), b: h('b', { class: 'num' }) }));
  // With a PSU total, what the CPU and GPU don't account for is the rest of the PC.
  if (psu) rows.push({ id: null, kind: 'Rest of PC', hw: 'Board, drives, fans and PSU losses', color: cssVar('--axis'), b: h('b', { class: 'num' }) });
  for (const r of rows) { r.seg = h('i', { style: { background: r.color } }); bar.append(r.seg); }
  const covers = devices.map(d => d.kind).join(' + ');
  const ids = [psu, ...devices.map(d => d.id)].filter(Boolean);
  const el = h('div', {
    class: 'card tile',
    title: psu ? 'Total from the power supply' : `Total of ${covers}. The motherboard, drives, fans and power-supply losses aren't measured, so the PC draws more at the wall.`,
    onclick: () => go('history', { ids: ids.join(','), range: '6h' }),
  },
    h('div', { class: 't-label' }, icon('bolt', 16), 'Power', h('span', { class: 't-hw ellipsis' }, psu ? 'Power supply' : covers)),
    h('div', { class: 't-value num' }, num, h('small', null, 'W')),
    bar,
    h('div', { class: 't-list' }, rows.map(r => h('div', { class: 'r', title: r.hw },
      h('i', { class: 'dot', style: { background: r.color } }), h('span', null, r.kind), h('span', { class: 'faint ellipsis' }, r.id ? hwShort(r.hw) : ''), r.b))));
  return {
    el,
    update() {
      const vals = devices.map(d => value(d.id));
      const known = vals.filter(v => v != null);
      const sum = known.reduce((a, v) => a + v, 0);
      const total = psu ? value(psu) : known.length ? sum : null;
      if (psu) vals.push(total != null ? Math.max(0, total - sum) : null);
      num.textContent = parts('Power', total)[0];
      rows.forEach((r, i) => {
        r.b.textContent = fmt('Power', vals[i]);
        r.seg.style.width = (total > 0 && vals[i] != null ? clamp(vals[i] / total * 100, 0, 100) : 0) + '%';
      });
    },
  };
}

function listTile(title, ic, ids) {
  ids = ids.filter(id => S.byId.has(id));
  if (!ids.length) return null;
  const rows = ids.map(id => ({ id, name: h('span', { class: 'ellipsis' }), b: h('b', { class: 'num' }), sev: h('span') }));
  const names = () => rows.forEach(r => { r.name.textContent = sensorLabel(r.id); r.name.title = `${sensorLabel(r.id)} · ${S.byId.get(r.id)?.hardwareName ?? ''}`; });
  names();
  const el = h('div', { class: 'card tile', onclick: () => go('history', { ids: ids.join(','), range: '6h' }) },
    h('div', { class: 't-label' }, icon(ic, 16), title),
    h('div', { class: 't-list' }, rows.map(r => h('div', { class: 'r' }, r.name, r.sev, r.b))));
  return {
    el,
    names,
    update() {
      for (const r of rows) {
        const v = value(r.id);
        r.b.textContent = fmt(S.byId.get(r.id).type, v);
        const sev = severity(r.id, v);
        paintTemp(r.b, r.id, sev);
        if (r.sev.dataset.sev !== String(sev === 2)) { clear(r.sev).append(hotBadge(sev) || ''); r.sev.dataset.sev = sev === 2; }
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

/** The lines the user has hidden. Kept when the chart is made again, as after each new connection. */
const hiddenLines = new Set();
function buildChart(host) {
  chart?.destroy();
  const type = MODE_TYPE[chartMode];
  chart = new TimeChart(host, {
    hiddenIds: hiddenLines,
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
// The widest reading each chart mode shows, so every legend value gets a slot that fits it.
const LEGEND_WIDEST = { temp: () => fmt('Temperature', 100), load: () => fmt('Load', 100), power: () => fmt('Power', 888), fans: () => fmt('Fan', 8888) };
let legendIds = '';
function renderLegend(ids) {
  legendIds = ids.join();
  clear(legendEl);
  ids.forEach((id, i) => {
    const li = h('span', { class: `li${chart?.hiddenIds.has(id) ? ' off' : ''}`, 'data-id': id, title: 'Show / hide' },
      h('span', { class: 'key', style: { background: seriesColor(i) } }), h('b'), h('span', null, sensorLabel(id)));
    li.addEventListener('click', () => { chart.toggleSeries(id); li.classList.toggle('off'); });
    legendEl.append(li);
  });
  // Fixed-width values: otherwise 999 → 1,001 RPM re-wraps the legend and the card jumps.
  const b = legendEl.querySelector('.li b');
  legendEl.style.removeProperty('--legend-v');
  if (b) {
    b.textContent = LEGEND_WIDEST[chartMode]();
    const w = b.getBoundingClientRect().width;
    if (w) legendEl.style.setProperty('--legend-v', Math.ceil(w) + 'px');
    b.textContent = '';
  }
}
function updateChart() {
  if (!chart) return;
  const ids = chartSeries();
  if (ids.join() !== legendIds) { renderLegend(ids); seedHistory(ids, WINDOW).then(() => updateChart()); } // a fan started, say
  const type = MODE_TYPE[chartMode];
  const now = S.tick?.t || Date.now();
  const { t, step, values } = alignSeries(ids.map(id => liveSeries(id, WINDOW)));
  const data = { t, step, series: ids.map((id, i) => ({ id, name: sensorLabel(id), color: seriesColor(i), avg: values[i] })) };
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
    for (const id of c.followerFanIds) paired.add(id); // drawn next to the fan they follow
    rows.push({ key: ['c:' + c.id, ...c.followerFanIds].join('>'), name: controlName(c), rpm: c.issue === 'no-rpm' ? null : c.rpm, pct: c.percent, state: fanState(c), ctl: c });
  }
  for (const s of fanSensors()) if (!paired.has(s.id)) rows.push({ key: 's:' + s.id, name: sensorLabel(s.id), rpm: value(s.id), pct: null, state: null, sensor: s });
  // Spinning fans first; the order is sticky so rows do not jump around as speeds change.
  const spun = r => (r.ctl?.pairedFanId ? (maxOf(r.ctl.pairedFanId) || 0) : r.sensor ? (maxOf(r.sensor.id) || 0) : (r.rpm || 0)) > 50;
  return [...rows.filter(spun), ...rows.filter(r => !spun(r))];
}
const isReady = () => !!S.tick?.ready;
function renderFans() {
  const rows = fanRows();
  const key = rows.map(r => r.key + '=' + r.name).join('|') || (isReady() ? 'none' : S.tick?.status);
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
      const name = h('div', { class: 'name ellipsis' }, r.name);
      const follows = (r.ctl?.followerFanIds || []).map(id => ({ id, rpm: h('div', { class: 'rpm' }) }));
      const row = h('div', { class: `fan-row${follows.length ? ' linked' : ''}`, title: 'Open in Fans' , onclick: () => go('fans'), style: { cursor: 'pointer' } },
        glyph,
        follows.length ? [h('div', { style: { minWidth: 0 } }, name, rpm), h('div', { class: 'follows' }, follows.map(f => h('div', { class: 'follow', title: `${sensorLabel(f.id)} follows ${r.name}` }, wire(),
          h('div', { class: 'readonly' }, h('div', { class: 'name ellipsis' }, sensorLabel(f.id)), f.rpm))))] : [name, rpm],
        h('div', { class: 'meta' }, badge, h('div', { class: 'meter thin' }, meter), pct));
      r.el = { row, glyph, rpm, meter, pct, badge, follows };
      fanList.append(row);
      fanEls.set(r.key, r.el);
    }
    if (!rows.length) fanList.append(!isReady() ? h('div', { class: 'empty' }, icon('fan', 28), S.tick?.status || '') : h('div', { class: 'empty' }, icon('fan', 28), 'No fans detected', h('div', { class: 'small' }, 'Motherboard fan headers need the service to run as administrator with the PawnIO driver.')));
  }
  for (const r of rows) {
    const e = fanEls.get(r.key);
    if (!e) continue;
    const rpm = r.rpm;
    const rpmText = v => (v == null ? '—' : `${Math.round(v).toLocaleString()} RPM`);
    e.rpm.textContent = rpmText(rpm);
    for (const f of e.follows) f.rpm.textContent = rpmText(value(f.id));
    const pct = r.pct ?? (r.sensor && maxOf(r.sensor.id) ? (rpm / maxOf(r.sensor.id)) * 100 : null);
    e.meter.style.width = clamp(pct || 0, 0, 100) + '%';
    e.pct.textContent = r.pct != null ? Math.round(r.pct) + '%' : '';
    const spinning = (rpm || 0) > 50 || (rpm == null && (r.pct || 0) > 0 && r.ctl?.issue !== 'no-rpm');
    e.row.classList.toggle('on', spinning);
    e.row.classList.toggle('idle', !spinning);
    e.glyph.style.setProperty('--spin', (rpm ? clamp(900 / rpm, 0.18, 2.5) : 1.2) + 's');
    e.glyph.style.setProperty('--play', spinning ? 'running' : 'paused');
    const st = r.state || 'sensor';
    if (e.badge.dataset.s !== st) {
      e.badge.dataset.s = st;
      clear(e.badge).append(r.state ? fanBadge(st) : h('span', { class: 'badge', title: 'FanPilot can read this fan but not control it' }, 'Read only'));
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
  const tbl = h('table', { class: 'table pinned' }, h('tbody'));
  for (const id of ids) {
    const s = S.byId.get(id);
    const b = h('b', { class: 'num' }), mn = h('td', { class: 'r faint lowhigh' }), mx = h('td', { class: 'r faint lowhigh' }), cv = h('canvas', { class: 'spark', style: { width: '120px', height: '24px', display: 'block' } });
    tbl.tBodies[0].append(h('tr', { style: { cursor: 'pointer' }, onclick: () => go('history', { ids: id, range: '6h' }) },
      h('td', null, h('div', null, sensorLabel(id)), h('div', { class: 'sub' }, hwShort(s.hardwareName))), h('td', null, cv), mn, mx, h('td', { class: 'r' }, b)));
    pinnedRows.push({ id, s, b, mn, mx, cv });
  }
  pinnedEl.append(h('div', { style: { overflowX: 'auto' } }, tbl));
}
function updatePinned() {
  for (const r of pinnedRows) {
    r.b.textContent = fmt(r.s.type, value(r.id));
    r.mn.textContent = '↓ ' + fmt(r.s.type, minOf(r.id));
    r.mx.textContent = '↑ ' + fmt(r.s.type, maxOf(r.id));
    sparkline(r.cv, liveSeries(r.id, WINDOW).v);
  }
}

// ------------------------------------------------------------------ tile grid
// As many tiles per row as fit, with the rows balanced (5 tiles: 3 + 2, not 4 + 1) and a short last
// row stretched to the full width. Depends only on the width, never on what the tiles show.
const TILE_MIN = 200, TILE_GAP = 16;
const gcd = (a, b) => (b ? gcd(b, a % b) : a);
function layoutTiles() {
  const n = tilesEl?.children.length, w = tilesEl?.clientWidth;
  if (!n || !w) return;
  const fit = clamp(Math.floor((w + TILE_GAP) / (TILE_MIN + TILE_GAP)), 1, n);
  const rows = Math.ceil(n / fit), per = Math.ceil(n / rows), last = n - per * (rows - 1);
  const cols = per * last / gcd(per, last);
  const key = `${cols}/${per}/${last}`;
  if (tilesEl.dataset.layout === key) return;
  tilesEl.dataset.layout = key;
  tilesEl.style.gridTemplateColumns = `repeat(${cols}, minmax(0, 1fr))`;
  [...tilesEl.children].forEach((t, i) => { t.style.gridColumn = `span ${i < per * (rows - 1) ? cols / per : cols / last}`; });
}

// ------------------------------------------------------------------ page
function build() {
  const p = S.picks;
  clear(root);
  tiles = [];
  if (p.cpuTemp) tiles.push(sensorTile({ id: p.cpuTemp, label: 'CPU', ic: 'cpu', hero: true, meta: [{ label: 'Load', id: p.cpuLoad }, { label: 'Power', id: p.cpuPower }, { label: 'Peak', id: 'max' }] }));
  if (p.gpuTemp) tiles.push(sensorTile({ id: p.gpuTemp, label: 'GPU', ic: 'gpu', meta: [{ label: 'Hot spot', id: p.gpuHotSpot }, { label: 'Load', id: p.gpuLoad }, { label: 'Power', id: p.gpuPower }] }));
  const power = powerTile();
  if (power) tiles.push(power);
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
      seg(modes, chartMode, m => { chartMode = m; browserStore.set('fp.ov.mode', m); buildChart(chartHost); })),
    legendEl, chartHost);

  fanList = h('div', { class: 'fan-list' });
  fanKey = '';
  const fansCard = h('div', { class: 'card' },
    h('div', { class: 'card-h' }, h('h2', null, 'Fans & pumps'), h('div', { class: 'spacer' }), h('a', { href: '#/fans', class: 'small' }, 'Control →')), fanList);

  procBody = h('tbody');
  const procCard = h('div', { class: 'card' },
    h('div', { class: 'card-h' }, h('h2', null, 'Top processes'), h('span', { class: 'sub' }, 'right now'), h('div', { class: 'spacer' }),
      seg([{ value: 'cpu', label: 'CPU' }, { value: 'gpu', label: 'GPU' }, { value: 'mem', label: 'Memory' }], procSort, v => { procSort = v; loadProcs(); })),
    h('div', { style: { overflowX: 'auto' } }, h('table', { class: 'table' }, h('thead', null, h('tr', null, h('th', null, 'Process'), h('th', { class: 'r' }, 'CPU'), h('th', { class: 'r' }, 'GPU'), h('th', { class: 'r' }, 'Memory'))), procBody)));

  evList = h('div', { class: 'ev-list' });
  const evCard = h('div', { class: 'card' }, h('div', { class: 'card-h' }, h('h2', null, 'Recent events'), h('div', { class: 'spacer' }), h('a', { href: '#/alerts', class: 'small' }, 'All events →')), evList);

  pinnedEl = h('div', { class: 'card', hidden: true });

  tilesEl = h('div', { class: 'tiles' }, tiles.map(t => t.el));
  tilesRo?.disconnect();
  tilesRo = new ResizeObserver(layoutTiles);
  tilesRo.observe(tilesEl);
  root.append(
    tilesEl,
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
  unmount() { clearInterval(procTimer); clearInterval(evTimer); chart?.destroy(); chart = null; tilesRo?.disconnect(); tilesRo = null; },
  tick,
  meta() { keepFocus(root, build); },
  config() { tiles.forEach(t => t.names?.()); fanKey = ''; renderFans(); renderPinned(); renderLegend(chartSeries()); updateChart(); },
};
