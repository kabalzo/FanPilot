// FanPilot core: API, live store (SSE), formatting, names, theme, host bridge.

// ------------------------------------------------------------------ events
const listeners = new Map();
export function on(evt, fn) {
  if (!listeners.has(evt)) listeners.set(evt, new Set());
  listeners.get(evt).add(fn);
  return () => listeners.get(evt)?.delete(fn);
}
export function emit(evt, data) {
  listeners.get(evt)?.forEach(fn => { try { fn(data); } catch (e) { console.error(evt, e); } });
}

// ------------------------------------------------------------------ api
async function errorText(r) {
  try { const j = await r.clone().json(); return j.error || j.title || r.statusText; } catch { return (await r.text()) || r.statusText; }
}
export const api = {
  async get(path) {
    const r = await fetch(path, { cache: 'no-store' });
    if (!r.ok) throw new Error(await errorText(r));
    const ct = r.headers.get('content-type') || '';
    return ct.includes('json') ? r.json() : r.text();
  },
  async send(method, path, body) {
    const r = await fetch(path, {
      method,
      headers: { 'Content-Type': 'application/json', 'X-FanPilot': '1' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    if (!r.ok) throw new Error(await errorText(r));
    const t = await r.text();
    return t ? JSON.parse(t) : null;
  },
  put(p, b) { return this.send('PUT', p, b); },
  post(p, b) { return this.send('POST', p, b ?? {}); },
  del(p) { return this.send('DELETE', p); },
};

// ------------------------------------------------------------------ store
export const S = {
  meta: null,          // { version, sensors, hardware, picks }
  sensors: [],
  byId: new Map(),     // id -> sensor info (+ i index)
  hwById: new Map(),
  picks: {},
  tick: null,
  config: null,
  cfgVersion: -1,
  connected: false,
  status: null,
  ring: null,          // { n, len, head, t: Float64Array, v: Float32Array, ns }
};

const RING = 600; // seconds of live history kept in the page

function setMeta(m) {
  S.meta = m;
  S.sensors = m.sensors;
  S.picks = m.picks || {};
  S.byId = new Map(m.sensors.map((s, i) => [s.id, { ...s, i }]));
  S.hwById = new Map(m.hardware.map(h => [h.id, h]));
  const ns = m.sensors.length;
  S.ring = { n: RING, len: 0, head: 0, ns, t: new Float64Array(RING), v: new Float32Array(RING * ns).fill(NaN) };
  seed.clear();
  emit('meta', m);
}

function pushRing(tick) {
  const r = S.ring;
  if (!r || tick.v.length !== r.ns) return;
  const i = r.head;
  r.t[i] = tick.t;
  const base = i * r.ns;
  for (let k = 0; k < r.ns; k++) { const v = tick.v[k]; r.v[base + k] = v == null ? NaN : v; }
  r.head = (i + 1) % r.n;
  r.len = Math.min(r.len + 1, r.n);
}

// History fetched from the service to pre-fill the live views (id -> { t: ms[], v: [], step: ms }).
const seed = new Map();
const seeding = new Map();
/** Pre-fills the last `seconds` of the given sensors from the history database (once per sensor). */
export async function seedHistory(ids, seconds = RING) {
  const need = ids.filter(id => id && !seed.has(id) && !seeding.has(id));
  if (need.length) {
    const p = (async () => {
      const to = Math.floor(Date.now() / 1000), from = to - seconds;
      try {
        const r = await api.get(`/api/history?ids=${encodeURIComponent(need.join(','))}&from=${from}&to=${to}&points=${seconds}`);
        const t = r.t.map(x => x * 1000);
        for (const id of need) seed.set(id, { t, v: r.series[id]?.avg || [], step: r.step * 1000 });
      } catch { for (const id of need) seed.set(id, { t: [], v: [], step: 1000 }); }
      finally { for (const id of need) seeding.delete(id); }
    })();
    for (const id of need) seeding.set(id, p);
  }
  await Promise.all(ids.map(id => seeding.get(id)).filter(Boolean));
}

/** Live series for one sensor: seeded history, then the in-page ring. { t: [], v: [], step } oldest first. */
export function liveSeries(id, seconds = RING) {
  const r = S.ring, s = S.byId.get(id);
  const out = { t: [], v: [], step: 1000 };
  if (!r || !s) return out;
  const cutoff = Date.now() - seconds * 1000;
  const first = r.len ? r.t[(r.head - r.len + r.n) % r.n] : Infinity;
  const sd = seed.get(id);
  if (sd) {
    out.step = Math.max(out.step, sd.step);
    for (let k = 0; k < sd.t.length; k++) {
      if (sd.t[k] < cutoff || sd.t[k] >= first - 500) continue;
      out.t.push(sd.t[k]);
      out.v.push(sd.v[k] ?? null);
    }
  }
  for (let k = 0; k < r.len; k++) {
    const idx = (r.head - r.len + k + r.n) % r.n;
    if (r.t[idx] < cutoff) continue;
    out.t.push(r.t[idx]);
    const v = r.v[idx * r.ns + s.i];
    out.v.push(Number.isNaN(v) ? null : v);
  }
  return out;
}

/**
 * Puts live series on one timeline: every time any of them was read. History is fetched per sensor at different
 * moments, so its timestamps rarely match between sensors; each series takes its nearest reading instead.
 * Readings further away than half of what the chart draws as a gap don't count, so real gaps stay.
 */
export function alignSeries(series) {
  const step = Math.max(1000, ...series.map(s => s.step || 0));
  const reach = Math.max(step * 3.5, 5000) / 2;
  const t = [...new Set(series.flatMap(s => s.t))].sort((a, b) => a - b);
  const values = series.map(s => {
    let k = 0;
    return t.map(x => {
      while (k + 1 < s.t.length && Math.abs(s.t[k + 1] - x) <= Math.abs(s.t[k] - x)) k++;
      return s.t.length && Math.abs(s.t[k] - x) <= reach ? s.v[k] : null;
    });
  });
  return { t, step, values };
}

export function value(id) {
  const s = S.byId.get(id);
  if (!s || !S.tick) return null;
  return S.tick.v[s.i] ?? null;
}
export function minOf(id) { const s = S.byId.get(id); return s && S.tick ? S.tick.mn[s.i] : null; }
export function maxOf(id) { const s = S.byId.get(id); return s && S.tick ? S.tick.mx[s.i] : null; }

let cfgLoading = null;
export async function loadConfig() {
  if (cfgLoading) return cfgLoading;
  cfgLoading = (async () => {
    try {
      const r = await api.get('/api/config');
      S.config = r.config;
      S.cfgVersion = r.version;
      applyTheme();
      emit('config', S.config);
    } finally { cfgLoading = null; }
  })();
  return cfgLoading;
}

export async function loadStatus() {
  try { S.status = await api.get('/api/status'); emit('status', S.status); } catch { /* offline */ }
  return S.status;
}

let es = null;
export function connect() {
  es?.close();
  es = new EventSource('/api/live');
  es.addEventListener('meta', e => setMeta(JSON.parse(e.data)));
  es.addEventListener('tick', e => {
    const t = JSON.parse(e.data);
    S.tick = t;
    if (!S.connected) { S.connected = true; emit('conn', true); }
    if (t.cfgv !== S.cfgVersion) loadConfig();
    if (t.ready) pushRing(t);
    emit('tick', t);
  });
  es.onerror = () => {
    if (S.connected) { S.connected = false; emit('conn', false); }
  };
}

// ------------------------------------------------------------------ units & formatting
export const tUnit = () => (S.config?.temperatureUnit === 'F' ? 'F' : 'C');
export const toU = c => (tUnit() === 'F' ? c * 9 / 5 + 32 : c);
export const fromU = u => (tUnit() === 'F' ? (u - 32) * 5 / 9 : u);
export const deltaToU = d => (tUnit() === 'F' ? d * 9 / 5 : d);
export const deltaFromU = d => (tUnit() === 'F' ? d * 5 / 9 : d);

const nf0 = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });
const nf1 = new Intl.NumberFormat(undefined, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
const nf2 = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const nf3 = new Intl.NumberFormat(undefined, { minimumFractionDigits: 3, maximumFractionDigits: 3 });

export function bytes(b, suffix = '') {
  const u = ['B', 'KB', 'MB', 'GB', 'TB'];
  let i = 0;
  while (Math.abs(b) >= 1024 && i < u.length - 1) { b /= 1024; i++; }
  return [i === 0 ? nf0.format(b) : nf1.format(b), u[i] + suffix];
}

/** Returns [number, unit] for a sensor type. */
export function parts(type, v) {
  if (v == null || Number.isNaN(v)) return ['—', ''];
  switch (type) {
    case 'Temperature': return [nf0.format(toU(v)), '°' + tUnit()];
    case 'Fan': return [nf0.format(v), 'RPM'];
    case 'Load': case 'Control': case 'Level': case 'Humidity': return [nf0.format(v), '%'];
    case 'Power': return [v < 10 ? nf1.format(v) : nf0.format(v), 'W'];
    case 'Clock': return v >= 1000 ? [nf2.format(v / 1000), 'GHz'] : [nf0.format(v), 'MHz'];
    case 'Voltage': return [nf3.format(v), 'V'];
    case 'Current': return [nf2.format(v), 'A'];
    case 'Throughput': return bytes(v, '/s');
    case 'Data': return v >= 1024 ? [nf2.format(v / 1024), 'TB'] : [nf1.format(v), 'GB'];
    case 'SmallData': return v >= 1024 ? [nf1.format(v / 1024), 'GB'] : [nf0.format(v), 'MB'];
    case 'Frequency': return [nf0.format(v), 'Hz'];
    case 'Flow': return [nf1.format(v), 'L/h'];
    case 'Energy': return [nf0.format(v), 'mWh'];
    case 'Noise': return [nf0.format(v), 'dBA'];
    case 'TimeSpan': return [dur(v), ''];
    case 'Timing': return [nf1.format(v), 'ns'];
    default: return [Math.abs(v) < 10 ? nf2.format(v) : nf1.format(v), ''];
  }
}
export function fmt(type, v) {
  const [n, u] = parts(type, v);
  if (!u) return n;
  return u.startsWith('°') ? n + ' ' + u : n + ' ' + u;
}
export function dur(sec) {
  sec = Math.round(sec);
  const d = Math.floor(sec / 86400), h = Math.floor(sec % 86400 / 3600), m = Math.floor(sec % 3600 / 60);
  return d ? `${d}d ${h}h` : h ? `${h}h ${m}m` : m ? `${m}m ${sec % 60}s` : `${sec}s`;
}
export function fmtTime(ms, withDate = false) {
  const d = new Date(ms);
  const today = new Date().toDateString() === d.toDateString();
  const t = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  return withDate || !today ? d.toLocaleDateString([], { month: 'short', day: 'numeric' }) + ' ' + t : t;
}
export function ago(ms) {
  const s = Math.max(0, (Date.now() - ms) / 1000);
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return new Date(ms).toLocaleDateString([], { month: 'short', day: 'numeric' });
}
/** Axis-friendly formatter for a sensor type (compact, unit appended). */
export function axisFormatter(type) {
  return v => {
    if (type === 'Temperature') return nf0.format(toU(v)) + '°';
    if (type === 'Throughput') return bytes(v, '/s').join(' ');
    if (type === 'Fan') return v >= 10000 ? nf0.format(v / 1000) + 'K' : nf0.format(v);
    const [n, u] = parts(type, v);
    return u === '%' ? n + '%' : n;
  };
}

// ------------------------------------------------------------------ names
export function sensorName(id) {
  return S.config?.sensorPrefs?.[id]?.name || S.byId.get(id)?.name || id;
}
/** Name that makes sense without its device next to it (tiles, legends, chips). */
export function sensorLabel(id) {
  const custom = S.config?.sensorPrefs?.[id]?.name;
  const s = S.byId.get(id);
  if (custom || !s) return custom || id;
  const board = ['SuperIO', 'Motherboard', 'EmbeddedController'].includes(s.hardwareType);
  if (board && /^(CPU|CPU Socket)$/i.test(s.name)) return 'CPU socket';
  if (board && /^(System|Motherboard)$/i.test(s.name)) return 'Motherboard';
  if (s.hardwareType === 'Cpu' && !/^CPU/i.test(s.name)) return 'CPU ' + s.name;
  if (s.hardwareType === 'Storage' && /^(Composite )?Temperature( #?\d)?$/i.test(s.name)) return hwShort(s.hardwareName);
  return s.name;
}
export function isHidden(id) { return !!S.config?.sensorPrefs?.[id]?.hidden; }
export function hwShort(name = '') {
  return name.replace(/^(NVIDIA|AMD|Intel\(R\)|Intel)\s+/i, '').replace(/\s+(GeForce|Radeon)\s+/i, ' ').trim();
}
export function fullName(id) {
  const s = S.byId.get(id);
  return s ? `${sensorName(id)} · ${hwShort(s.hardwareName)}` : id;
}
/** Keep Cool is on (and fan control isn't paused). */
export const keepCoolOn = () => !!(S.config?.keepCool && S.config.controlEnabled);
export function controlName(c) { return c?.name || c?.sensorName || 'Fan'; }

export const unitGroup = type => ({
  Temperature: 'Temperatures', Fan: 'Fan speeds', Control: 'Fan duty', Load: 'Load', Power: 'Power', Clock: 'Clocks',
  Voltage: 'Voltages', Current: 'Current', Throughput: 'Throughput', Data: 'Data', SmallData: 'Data (MB)', Level: 'Levels',
  Factor: 'Factors', Flow: 'Flow', Frequency: 'Frequency', Energy: 'Energy', Timing: 'Timings',
}[type] || type);

// ------------------------------------------------------------------ temperature colours
// Default bands (cool / moderate / hot per kind of component) and each sensor's band come from the
// service in /api/meta; the user's own ranges (Settings) are in config.tempRanges. The tray gets
// levels computed by the service with the same rules, so the dashboard and the tray always agree.
const lastLevel = new Map();

/** Default band by key ({ key, name, moderate, hot }), or null. */
export const defaultBand = key => S.meta?.tempBands?.bands.find(b => b.key === key) || null;
/** A band with the user's range applied ({ key, name, moderate, hot, custom }). */
export function effectiveBand(b) {
  const r = b && S.config?.tempRanges?.[b.key];
  return r ? { ...b, moderate: r.moderate, hot: r.hot, custom: true } : b;
}
/** The colour band of a temperature sensor, with the user's range applied, or null. */
export function tempBand(id) {
  const key = S.meta?.tempBands?.sensors?.[id];
  return key ? effectiveBand(defaultBand(key)) : null;
}

/**
 * Temperature level: -1 no colour, 0 cool, 1 moderate, 2 hot. An "above" alert rule can only make
 * hot start sooner. Live readings (sticky) step down only a couple of degrees below a threshold,
 * so a value at a boundary doesn't flicker; pass sticky=false for one-off values such as a peak.
 */
export function severity(id, c, sticky = true) {
  const L = c == null ? null : tempLimits(id);
  if (!L) return -1;
  const { moderate, hot } = L;
  let level = c >= hot ? 2 : c >= moderate ? 1 : 0;
  if (sticky) {
    const prev = lastLevel.get(id);
    if (prev > level && c > (prev === 2 ? hot : moderate) - (S.meta.tempBands.hysteresis ?? 2)) level = prev;
    lastLevel.set(id, level);
  }
  return level;
}
/** A sensor's band with the thresholds that apply to it ({ name, moderate, hot }), or null. */
export function tempLimits(id) {
  const b = tempBand(id);
  if (!b) return null;
  const rule = S.config?.alerts?.find(a => a.enabled && a.sensorId === id && a.op === 'above');
  const hot = rule ? Math.min(b.hot, rule.threshold) : b.hot;
  return { name: b.name, moderate: hot < b.hot ? Math.min(b.moderate, hot - 5) : b.moderate, hot };
}
/** Tooltip for a coloured temperature, e.g. "Moderate. CPU: cool below 60 °C, moderate 60–80 °C, hot from 80 °C". */
export function tempTitle(id, lvl) {
  const L = lvl < 0 ? null : tempLimits(id);
  if (!L) return '';
  const t = v => fmt('Temperature', v);
  return `${sevLabel(lvl)}. ${L.name}: cool below ${t(L.moderate)}, moderate ${t(L.moderate)}–${t(L.hot)}, hot from ${t(L.hot)}`;
}
/** CSS class that colours a temperature value. */
export const tempClass = lvl => (lvl === 2 ? 't-hot' : lvl === 1 ? 't-mod' : lvl === 0 ? 't-cool' : '');
export const sevLabel = lvl => (lvl === 2 ? 'Hot' : lvl === 1 ? 'Moderate' : lvl === 0 ? 'Cool' : '');

// ------------------------------------------------------------------ theme
export function applyTheme() {
  const ui = S.config?.ui || {};
  let theme = ui.theme || 'dark';
  if (theme === 'system') theme = matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
  const root = document.documentElement;
  root.dataset.theme = theme;
  if (ui.accent) root.style.setProperty('--accent', ui.accent);
  document.body.classList.toggle('no-anim', ui.animations === false);
  try { localStorage.setItem('fp.theme', JSON.stringify({ theme, accent: ui.accent })); } catch { /* private mode */ }
  host.send('theme', { dark: theme === 'dark', bg: getComputedStyle(root).getPropertyValue('--bg').trim() });
  emit('theme', theme);
}
matchMedia('(prefers-color-scheme: light)').addEventListener('change', () => { if (S.config?.ui?.theme === 'system') applyTheme(); });

// ------------------------------------------------------------------ WebView2 host bridge
export const host = {
  available: !!(window.chrome && window.chrome.webview),
  layout: null,
  topmost: false,
  send(cmd, value) {
    if (this.available) window.chrome.webview.postMessage({ cmd, value });
  },
};
if (host.available) {
  window.chrome.webview.addEventListener('message', e => {
    const m = e.data || {};
    if (m.type === 'layout') { host.layout = m.value; host.topmost = !!m.topmost; emit('host', m); }
    if (m.type === 'navigate' && m.value) location.hash = m.value;
  });
}

// ------------------------------------------------------------------ misc
export function debounce(fn, ms) {
  let t;
  const d = (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); };
  d.flush = (...a) => { clearTimeout(t); fn(...a); };
  return d;
}
export const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
export const uid = () => Math.random().toString(36).slice(2, 12);
export const nowSec = () => Math.floor(Date.now() / 1000);
export function activeProfile() {
  const c = S.config;
  return c?.profiles.find(p => p.id === c.activeProfileId) || c?.profiles[0];
}
export function go(name, params) {
  const q = params ? '?' + new URLSearchParams(params).toString() : '';
  location.hash = `#/${name}${q}`;
}
