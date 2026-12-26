// FanPilot charts — canvas, HiDPI, no dependencies.
// Specs: 2px lines, ~12% min/max bands, hairline solid grid, crosshair + one tooltip listing every
// series (values lead), dashed 1.5px reference lines, one y-axis per chart (small multiples by unit).

import { h, clear } from './ui.js';
import { toU, tUnit, fromU, fmtTime } from './core.js';

export const cssVar = (name, el = document.documentElement) => getComputedStyle(el).getPropertyValue(name).trim();
export const seriesColor = i => cssVar(`--s${(i % 8) + 1}`);
export function alpha(color, a) {
  const c = color.trim();
  if (c.startsWith('#')) {
    const n = c.length === 4 ? c.slice(1).split('').map(x => x + x).join('') : c.slice(1, 7);
    const v = parseInt(n, 16);
    return `rgba(${v >> 16 & 255},${v >> 8 & 255},${v & 255},${a})`;
  }
  return c;
}
const dpr = () => window.devicePixelRatio || 1;

function niceStep(range, target) {
  const raw = range / Math.max(1, target);
  const mag = 10 ** Math.floor(Math.log10(raw));
  const n = raw / mag;
  return (n < 1.5 ? 1 : n < 3 ? 2 : n < 7 ? 5 : 10) * mag;
}
export function niceTicks(min, max, target = 5) {
  if (!(max > min)) max = min + 1;
  const step = niceStep(max - min, target);
  const ticks = [];
  for (let v = Math.ceil(min / step) * step; v <= max + step * 1e-6; v += step) ticks.push(+v.toFixed(10));
  return { ticks, step };
}

const TSTEPS = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800, 604800, 1209600, 2592000].map(s => s * 1000);
function timeTicks(t0, t1, width) {
  const want = Math.max(2, Math.floor(width / 90));
  const step = TSTEPS.find(s => (t1 - t0) / s <= want) || TSTEPS[TSTEPS.length - 1];
  const tz = ms => new Date(ms).getTimezoneOffset() * 60000; // then, not now: it changes twice a year
  const ticks = [];
  if (step >= 86400000) {
    // By calendar day: a day is 23 or 25 hours long when the clocks change.
    const d = new Date(t0);
    d.setHours(0, 0, 0, 0);
    for (; d.getTime() <= t1; d.setDate(d.getDate() + step / 86400000)) if (d.getTime() >= t0) ticks.push(d.getTime());
    return { ticks, step };
  }
  for (let local = Math.ceil((t0 - tz(t0)) / step) * step, last = t0 - 1; ; local += step) {
    const t = local + tz(local + tz(local));
    if (t > t1) break;
    if (t > last) ticks.push(last = t); // an hour that is skipped would come twice
  }
  return { ticks, step };
}
function timeLabel(ms, step) {
  const d = new Date(ms);
  if (step >= 86400000 || (d.getHours() === 0 && d.getMinutes() === 0 && step >= 3600000))
    return d.toLocaleDateString([], { month: 'short', day: 'numeric' });
  const o = { hour: '2-digit', minute: '2-digit' };
  if (step < 60000) o.second = '2-digit';
  return d.toLocaleTimeString([], o);
}
// Zooming the page, or moving its window to another monitor, can change the scale without changing any size.
const shown = new Set();
setInterval(() => { for (const chart of shown) if (chart.w && wrongScale(chart)) chart.draw(); }, 500);
const wrongScale = chart => chart.cv.width !== Math.round(chart.w * dpr()) || chart.cv.height !== Math.round(chart.hgt * dpr());

const bisect = (arr, x) => { let lo = 0, hi = arr.length - 1; while (lo < hi) { const m = (lo + hi) >> 1; if (arr[m] < x) lo = m + 1; else hi = m; } return lo; };

/**
 * Time-series chart. data = { t: [ms...], step: ms, series: [{ id, name, color, avg: [], min?: [], max?: [] }] }
 */
export class TimeChart {
  constructor(host, opts = {}) {
    this.o = { height: 220, format: v => String(v), axisFormat: null, fixed: null, onCross: null, onSelect: null, onClick: null, bands: true, minSpan: 0, ...opts };
    this.cv = h('canvas');
    this.tip = h('div', { class: 'chart-tip', hidden: true });
    this.el = h('div', { class: 'tchart' }, this.cv, this.tip);
    host.append(this.el);
    this.data = { t: [], series: [], step: 1000 };
    this.hiddenIds = this.o.hiddenIds ?? new Set();
    this.events = [];
    this.refs = [];
    this.cross = null;
    this.sel = null;
    this.drag = null;
    this.ro = new ResizeObserver(() => this.resize());
    this.ro.observe(this.el);
    shown.add(this);
    this.bind();
  }
  destroy() { shown.delete(this); this.ro.disconnect(); this.el.remove(); }
  setData(d, x0, x1) {
    this.data = d;
    this.x0 = x0 ?? d.t[0] ?? Date.now() - 600000;
    this.x1 = x1 ?? d.t[d.t.length - 1] ?? Date.now();
    if (this.x1 <= this.x0) this.x1 = this.x0 + 60000;
    this.draw();
  }
  setEvents(ev) { this.events = ev || []; this.draw(); }
  setRefs(refs) { this.refs = refs || []; this.draw(); }
  setCross(t) { this.cross = t; this.draw(); if (t == null) this.tip.hidden = true; }
  setSelection(a, b) { this.sel = a == null ? null : [Math.min(a, b), Math.max(a, b)]; this.draw(); }
  toggleSeries(id) { this.hiddenIds.has(id) ? this.hiddenIds.delete(id) : this.hiddenIds.add(id); this.draw(); }
  resize() {
    const w = this.el.clientWidth;
    if (!w) return;
    this.w = w;
    this.hgt = this.o.height;
    this.fit();
    this.cv.style.height = this.hgt + 'px';
    this._draw();
  }
  fit() { this.cv.width = Math.round(this.w * dpr()); this.cv.height = Math.round(this.hgt * dpr()); }
  draw() {
    if (this._raf) return;
    this._raf = requestAnimationFrame(() => { this._raf = 0; this._draw(); });
  }

  visibleSeries() { return this.data.series.filter(s => !this.hiddenIds.has(s.id)); }

  yDomain() {
    if (this.o.fixed) return this.o.fixed;
    let lo = Infinity, hi = -Infinity;
    const { t } = this.data;
    const i0 = Math.max(0, bisect(t, this.x0) - 1), i1 = Math.min(t.length - 1, bisect(t, this.x1));
    for (const s of this.visibleSeries()) {
      for (let i = i0; i <= i1; i++) {
        const a = s.min?.[i] ?? s.avg[i], b = s.max?.[i] ?? s.avg[i];
        if (a != null && a < lo) lo = a;
        if (b != null && b > hi) hi = b;
      }
    }
    for (const r of this.refs) { if (r.value < lo) lo = r.value; if (r.value > hi) hi = r.value; }
    if (!Number.isFinite(lo)) { lo = 0; hi = 1; }
    if (this.o.zero && lo > 0) lo = 0;
    const span = Math.max(hi - lo, this.o.minSpan || 0, Math.abs(hi) * 0.02, 1e-6);
    const mid = (hi + lo) / 2;
    if (hi - lo < span) { lo = mid - span / 2; hi = mid + span / 2; }
    const pad = (hi - lo) * 0.08;
    lo -= pad; hi += pad;
    if (this.o.zero && lo < 0 && (this.data.series.every(s => s.avg.every(v => v == null || v >= 0)))) lo = 0;
    if (this.o.max != null) hi = Math.min(hi, this.o.max);
    return [lo, hi];
  }

  _draw() {
    if (!this.w) return;
    if (wrongScale(this)) this.fit();
    const ctx = this.cv.getContext('2d');
    const r = dpr();
    ctx.setTransform(r, 0, 0, r, 0, 0);
    ctx.clearRect(0, 0, this.w, this.hgt);
    const grid = cssVar('--grid'), axis = cssVar('--axis'), text2 = cssVar('--text-3'), surface = cssVar('--surface-1');
    ctx.font = '11px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif';

    const [lo, hi] = this.yDomain();
    const { ticks: yt } = niceTicks(lo, hi, Math.max(2, Math.floor(this.hgt / 48)));
    const fmtAxis = this.o.axisFormat || this.o.format;
    const ylabels = yt.map(fmtAxis);
    const padL = Math.ceil(Math.max(24, ...ylabels.map(s => ctx.measureText(s).width)) + 12);
    const pad = { l: padL, r: 14, t: 10, b: 22 };
    this.pad = pad;
    const W = this.w - pad.l - pad.r, H = this.hgt - pad.t - pad.b;
    this.plot = { W, H };
    const X = t => pad.l + ((t - this.x0) / (this.x1 - this.x0)) * W;
    const Y = v => pad.t + (1 - (v - lo) / (hi - lo)) * H;
    this.X = X;

    // grid + y labels
    ctx.lineWidth = 1;
    ctx.fillStyle = text2;
    ctx.textAlign = 'right';
    ctx.textBaseline = 'middle';
    yt.forEach((v, i) => {
      const y = Math.round(Y(v)) + 0.5;
      if (y < pad.t - 1 || y > pad.t + H + 1) return;
      ctx.strokeStyle = grid;
      ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(pad.l + W, y); ctx.stroke();
      ctx.fillText(ylabels[i], pad.l - 8, y);
    });
    // baseline
    ctx.strokeStyle = axis;
    ctx.beginPath(); ctx.moveTo(pad.l, pad.t + H + 0.5); ctx.lineTo(pad.l + W, pad.t + H + 0.5); ctx.stroke();
    // x labels
    const { ticks: xt, step: xs } = timeTicks(this.x0, this.x1, W);
    ctx.textAlign = 'center';
    ctx.textBaseline = 'top';
    let lastRight = -Infinity;
    for (const t of xt) {
      const x = X(t), label = timeLabel(t, xs), w = ctx.measureText(label).width;
      if (x - w / 2 < lastRight + 8 || x - w / 2 < pad.l - 10 || x + w / 2 > this.w) continue;
      ctx.fillText(label, x, pad.t + H + 6);
      lastRight = x + w / 2;
    }

    // selection
    if (this.sel) {
      const a = Math.max(pad.l, X(this.sel[0])), b = Math.min(pad.l + W, X(this.sel[1]));
      ctx.fillStyle = alpha(cssVar('--accent'), 0.13);
      ctx.fillRect(a, pad.t, Math.max(1, b - a), H);
    }

    ctx.save();
    ctx.beginPath(); ctx.rect(pad.l, pad.t - 2, W, H + 4); ctx.clip();

    const { t, step } = this.data;
    const gap = Math.max(step * 3.5, 5000);
    // Older readings can be further apart than the newer ones ("Log every" goes up to 60 s): evenly spaced ones belong together.
    const apart = (a, b) => {
      const d = t[b] - t[a];
      return d > gap && !(d <= 75000 && (t[a] - t[a - 1] >= d / 2 || t[b + 1] - t[b] >= d / 2));
    };
    // reference lines under data
    for (const ref of this.refs) {
      const y = Y(ref.value);
      ctx.strokeStyle = cssVar('--text-2');
      ctx.lineWidth = 1.5;
      ctx.setLineDash([6, 4]);
      ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(pad.l + W, y); ctx.stroke();
      ctx.setLineDash([]);
    }
    for (const s of this.visibleSeries()) {
      // band
      if (this.o.bands && s.min && s.max && s.min.some((v, i) => v != null && s.max[i] != null && s.max[i] - v > 1e-6)) {
        ctx.fillStyle = alpha(s.color, 0.12);
        let seg = [];
        const flush = () => {
          if (seg.length > 1) {
            ctx.beginPath();
            seg.forEach((i, k) => (k ? ctx.lineTo(X(t[i]), Y(s.max[i])) : ctx.moveTo(X(t[i]), Y(s.max[i]))));
            for (let k = seg.length - 1; k >= 0; k--) ctx.lineTo(X(t[seg[k]]), Y(s.min[seg[k]]));
            ctx.closePath(); ctx.fill();
          }
          seg = [];
        };
        for (let i = 0; i < t.length; i++) {
          if (s.min[i] == null || s.max[i] == null || (seg.length && apart(seg[seg.length - 1], i))) flush();
          if (s.min[i] != null && s.max[i] != null) seg.push(i);
        }
        flush();
      }
      // line
      ctx.strokeStyle = s.color;
      ctx.lineWidth = 2;
      ctx.lineJoin = 'round';
      ctx.lineCap = 'round';
      ctx.beginPath();
      let pen = false, prev = 0;
      for (let i = 0; i < t.length; i++) {
        const v = s.avg[i];
        if (v == null) { pen = false; continue; }
        const x = X(t[i]), y = Y(v);
        if (!pen || apart(prev, i)) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        pen = true; prev = i;
      }
      ctx.stroke();
    }
    ctx.restore();

    // reference labels
    ctx.font = '11px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif';
    // Labels sit at the left end, above their line; a label that would collide goes below its line.
    let lastY = -Infinity;
    for (const ref of [...this.refs].sort((a, b) => b.value - a.value)) {
      const y = Y(ref.value);
      if (y < pad.t || y > pad.t + H) continue;
      let ly = y - 4;
      if (ly - lastY < 13) ly = y + 14;
      lastY = ly;
      const w = ctx.measureText(ref.label).width;
      ctx.fillStyle = alpha(surface.startsWith('#') ? surface : '#000000', 0.85);
      ctx.fillRect(pad.l + 4, ly - 12, w + 6, 13);
      ctx.fillStyle = cssVar('--text-2');
      ctx.textAlign = 'left';
      ctx.textBaseline = 'bottom';
      ctx.fillText(ref.label, pad.l + 7, ly);
    }

    // event markers along the top edge
    const sevColor = { critical: cssVar('--crit'), warning: cssVar('--warn'), info: cssVar('--text-3') };
    for (const e of this.events) {
      if (e.t < this.x0 || e.t > this.x1) continue;
      const x = X(e.t);
      ctx.fillStyle = surface;
      ctx.beginPath(); ctx.arc(x, pad.t + 4, 5, 0, Math.PI * 2); ctx.fill();
      ctx.fillStyle = sevColor[e.level] || sevColor.info;
      ctx.beginPath(); ctx.arc(x, pad.t + 4, 3.5, 0, Math.PI * 2); ctx.fill();
    }

    // crosshair
    if (this.cross != null && this.cross >= this.x0 && this.cross <= this.x1 && t.length) {
      const i = this.nearest(this.cross);
      const x = Math.round(X(t[i])) + 0.5;
      ctx.strokeStyle = cssVar('--text-3');
      ctx.lineWidth = 1;
      ctx.beginPath(); ctx.moveTo(x, pad.t); ctx.lineTo(x, pad.t + H); ctx.stroke();
      for (const s of this.visibleSeries()) {
        const v = s.avg[i];
        if (v == null) continue;
        ctx.fillStyle = surface;
        ctx.beginPath(); ctx.arc(x, Y(v), 6, 0, Math.PI * 2); ctx.fill();
        ctx.fillStyle = s.color;
        ctx.beginPath(); ctx.arc(x, Y(v), 4, 0, Math.PI * 2); ctx.fill();
      }
    }
  }

  nearest(tm) {
    const t = this.data.t;
    if (!t.length) return -1;
    let i = bisect(t, tm);
    if (i > 0 && Math.abs(t[i - 1] - tm) < Math.abs(t[i] - tm)) i--;
    return i;
  }
  timeAt(px) {
    const { l } = this.pad || { l: 0 };
    const W = this.plot?.W || 1;
    return this.x0 + ((px - l) / W) * (this.x1 - this.x0);
  }

  showTip(px, py) {
    const t = this.data.t;
    const i = this.nearest(this.cross);
    if (i < 0) { this.tip.hidden = true; return; }
    clear(this.tip);
    this.tip.append(h('div', { class: 'tt' }, fmtTime(t[i], (this.x1 - this.x0) > 86400000)));
    const rows = this.visibleSeries().map(s => ({ s, v: s.avg[i], mx: s.max?.[i], mn: s.min?.[i] }))
      .sort((a, b) => (b.v ?? -Infinity) - (a.v ?? -Infinity));
    for (const { s, v, mx, mn } of rows) {
      const range = mx != null && mn != null && mx - mn > 1e-6 ? ` (${this.o.format(mn)} – ${this.o.format(mx)})` : '';
      this.tip.append(h('div', { class: 'tr' }, h('span', { class: 'key', style: { background: s.color } }), h('b', null, v == null ? '—' : this.o.format(v)), h('span', null, s.name + range)));
    }
    const near = this.events.filter(e => Math.abs(this.X(e.t) - this.X(t[i])) < 8);
    for (const e of near.slice(0, 3)) this.tip.append(h('div', { class: 'ev' }, e.text));
    this.tip.hidden = false;
    const tw = this.tip.offsetWidth, th = this.tip.offsetHeight;
    let x = px + 16;
    if (x + tw > this.w) x = px - tw - 16;
    let y = Math.max(0, Math.min(py - th / 2, this.hgt - th));
    this.tip.style.left = Math.max(0, x) + 'px';
    this.tip.style.top = y + 'px';
  }

  bind() {
    const pos = e => { const r = this.cv.getBoundingClientRect(); return [e.clientX - r.left, e.clientY - r.top]; };
    this.cv.addEventListener('pointermove', e => {
      if (!this.data.t.length) return;
      const [px, py] = pos(e);
      const tm = Math.max(this.x0, Math.min(this.x1, this.timeAt(px)));
      const i = this.nearest(tm);
      this.cross = this.data.t[i];
      if (this.drag) { this.drag.b = tm; this.setSelection(this.drag.a, this.drag.b); }
      this.o.onCross?.(this.cross, this);
      this.draw();
      this.showTip(px, py);
    });
    this.cv.addEventListener('pointerleave', () => {
      this.cross = null; this.tip.hidden = true; this.o.onCross?.(null, this); this.draw();
    });
    this.cv.addEventListener('pointerdown', e => {
      if (e.button !== 0 || !this.data.t.length) return;
      this.cv.setPointerCapture(e.pointerId);
      const [px] = pos(e);
      this.drag = { a: this.timeAt(px), b: this.timeAt(px), x: px, sel: this.sel };
    });
    // The finger turned out to scroll the page.
    this.cv.addEventListener('pointercancel', () => {
      if (!this.drag) return;
      this.sel = this.drag.sel;
      this.drag = this.cross = null;
      this.tip.hidden = true;
      this.o.onCross?.(null, this);
      this.draw();
    });
    this.cv.addEventListener('pointerup', e => {
      if (!this.drag) return;
      const [px] = pos(e);
      const d = this.drag;
      this.drag = null;
      if (Math.abs(px - d.x) > 6 && this.o.onSelect) {
        this.o.onSelect(Math.min(d.a, d.b), Math.max(d.a, d.b));
      } else {
        if (this.o.onSelect) this.setSelection(null);
        this.o.onClick?.(this.cross ?? this.timeAt(px));
      }
    });
  }
}

/** Single-series sparkline (de-emphasised line, accent end dot). */
export function sparkline(canvas, values, { color, min, max } = {}) {
  const w = canvas.clientWidth, hh = canvas.clientHeight;
  if (!w || !hh) return;
  const r = dpr();
  if (canvas.width !== Math.round(w * r)) { canvas.width = Math.round(w * r); canvas.height = Math.round(hh * r); }
  const ctx = canvas.getContext('2d');
  ctx.setTransform(r, 0, 0, r, 0, 0);
  ctx.clearRect(0, 0, w, hh);
  const v = values.filter(x => x != null);
  if (v.length < 2) return;
  let lo = min ?? Math.min(...v), hi = max ?? Math.max(...v);
  if (hi - lo < 1e-6) { lo -= 1; hi += 1; }
  const pad = 3;
  const X = i => pad + (i / (values.length - 1)) * (w - pad * 2);
  const Y = x => pad + (1 - (x - lo) / (hi - lo)) * (hh - pad * 2);
  ctx.strokeStyle = color || cssVar('--text-3');
  ctx.lineWidth = 1.5;
  ctx.lineJoin = 'round';
  ctx.beginPath();
  let pen = false;
  values.forEach((x, i) => { if (x == null) { pen = false; return; } pen ? ctx.lineTo(X(i), Y(x)) : ctx.moveTo(X(i), Y(x)); pen = true; });
  ctx.stroke();
  const li = values.length - 1;
  if (values[li] != null) {
    ctx.fillStyle = cssVar('--accent');
    ctx.beginPath(); ctx.arc(X(li), Y(values[li]), 2.6, 0, Math.PI * 2); ctx.fill();
  }
}

/** Small XY line (calibration: duty → RPM). */
export function xyMini(canvas, pts, { xLabel = '%', yFmt = v => v } = {}) {
  const w = canvas.clientWidth, hh = canvas.clientHeight;
  if (!w) return;
  const r = dpr();
  canvas.width = Math.round(w * r); canvas.height = Math.round(hh * r);
  const ctx = canvas.getContext('2d');
  ctx.setTransform(r, 0, 0, r, 0, 0);
  ctx.clearRect(0, 0, w, hh);
  if (!pts?.length) return;
  const maxY = Math.max(...pts.map(p => p.y), 1);
  const pad = { l: 34, r: 8, t: 6, b: 16 };
  const W = w - pad.l - pad.r, H = hh - pad.t - pad.b;
  const X = x => pad.l + (x / 100) * W, Y = y => pad.t + (1 - y / maxY) * H;
  ctx.font = '10px "Segoe UI",system-ui,sans-serif';
  ctx.fillStyle = cssVar('--text-3');
  ctx.strokeStyle = cssVar('--grid');
  [0, maxY / 2, maxY].forEach(v => { const y = Math.round(Y(v)) + .5; ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(pad.l + W, y); ctx.stroke(); ctx.textAlign = 'right'; ctx.textBaseline = 'middle'; ctx.fillText(yFmt(v), pad.l - 5, y); });
  ctx.textAlign = 'center'; ctx.textBaseline = 'top';
  [0, 50, 100].forEach(x => ctx.fillText(x + xLabel, X(x), pad.t + H + 3));
  const s = [...pts].sort((a, b) => a.x - b.x);
  ctx.strokeStyle = cssVar('--s1'); ctx.lineWidth = 2; ctx.lineJoin = 'round';
  ctx.beginPath(); s.forEach((p, i) => (i ? ctx.lineTo(X(p.x), Y(p.y)) : ctx.moveTo(X(p.x), Y(p.y)))); ctx.stroke();
  for (const p of s) { ctx.fillStyle = cssVar('--surface-1'); ctx.beginPath(); ctx.arc(X(p.x), Y(p.y), 4.5, 0, 7); ctx.fill(); ctx.fillStyle = cssVar('--s1'); ctx.beginPath(); ctx.arc(X(p.x), Y(p.y), 3, 0, 7); ctx.fill(); }
}

/**
 * Fan-curve editor: temperature (x, °C internally, shown in user unit) → duty % (y).
 * Drag points, double-click to add, right-click / Delete to remove, arrow keys to nudge.
 */
export class CurveEditor {
  constructor(host, { onChange, onCommit } = {}) {
    this.onChange = onChange;
    this.onCommit = onCommit;
    this.cv = h('canvas', { tabindex: 0, 'aria-label': 'Fan curve editor' });
    this.tip = h('div', { class: 'chart-tip', hidden: true });
    this.el = h('div', { class: 'curve-editor-wrap' }, this.cv, this.tip);
    host.append(this.el);
    this.points = [];
    this.readOnly = false;
    this.live = null;
    this.band = null;
    this.active = -1;
    this.hover = -1;
    this.ro = new ResizeObserver(() => this.resize());
    this.ro.observe(this.el);
    shown.add(this);
    this.bind();
  }
  /** What the arrow keys changed is reported a moment later: do it now. */
  flush() { if (this._ct) { clearTimeout(this._ct); this._ct = 0; this.commit(); } }
  destroy() { shown.delete(this); this.flush(); this.ro.disconnect(); this.el.remove(); }
  set(points, { readOnly = false, band = null, step = false } = {}) {
    this.points = points.map(p => ({ t: p.t, p: p.p }));
    this.readOnly = readOnly;
    this.band = band;
    this.step = step;
    this.draw();
  }
  setLive(temp, out) { this.live = temp == null ? null : { t: temp, p: out }; this.draw(); }
  resize() {
    const w = this.el.clientWidth, hh = this.cv.clientHeight || 300;
    if (!w) return;
    this.w = w; this.hgt = hh;
    this.fit();
    this._draw();
  }
  fit() { this.cv.width = Math.round(this.w * dpr()); this.cv.height = Math.round(this.hgt * dpr()); }
  draw() { if (!this._raf) this._raf = requestAnimationFrame(() => { this._raf = 0; this._draw(); }); }
  // While a point is dragged the axis stands still; otherwise it would run away from the pointer.
  get tMin() { return this.axis ? this.axis[0] : Math.min(20, ...this.points.map(p => p.t - 5)); }
  get tMax() { return this.axis ? this.axis[1] : Math.max(100, ...this.points.map(p => p.t + 5)); }
  geom() {
    const pad = { l: 44, r: 16, t: 14, b: 28 };
    const W = this.w - pad.l - pad.r, H = this.hgt - pad.t - pad.b;
    const t0 = this.tMin, t1 = this.tMax;
    return {
      pad, W, H,
      X: t => pad.l + ((t - t0) / (t1 - t0)) * W,
      Y: p => pad.t + (1 - p / 100) * H,
      T: x => t0 + ((x - pad.l) / W) * (t1 - t0),
      P: y => (1 - (y - pad.t) / H) * 100,
    };
  }
  _draw() {
    if (!this.w) return;
    if (wrongScale(this)) this.fit();
    const ctx = this.cv.getContext('2d');
    const r = dpr();
    ctx.setTransform(r, 0, 0, r, 0, 0);
    ctx.clearRect(0, 0, this.w, this.hgt);
    const g = this.geom();
    const { pad, W, H, X, Y } = g;
    const accent = cssVar('--accent'), grid = cssVar('--grid'), text3 = cssVar('--text-3'), surface = cssVar('--surface-1');
    ctx.font = '11px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif';
    ctx.lineWidth = 1;
    // y grid
    ctx.fillStyle = text3; ctx.textAlign = 'right'; ctx.textBaseline = 'middle';
    for (let p = 0; p <= 100; p += 20) {
      const y = Math.round(Y(p)) + .5;
      ctx.strokeStyle = p === 0 ? cssVar('--axis') : grid;
      ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(pad.l + W, y); ctx.stroke();
      ctx.fillText(p + '%', pad.l - 8, y);
    }
    // x labels (display unit)
    ctx.textAlign = 'center'; ctx.textBaseline = 'top';
    const u0 = toU(this.tMin), u1 = toU(this.tMax);
    const { ticks } = niceTicks(u0, u1, Math.floor(W / 70));
    for (const u of ticks) {
      const x = X(fromU(u));
      ctx.strokeStyle = grid;
      ctx.beginPath(); ctx.moveTo(Math.round(x) + .5, pad.t); ctx.lineTo(Math.round(x) + .5, pad.t + H); ctx.stroke();
      ctx.fillText(Math.round(u) + '°' + tUnit(), x, pad.t + H + 8);
    }
    // target band
    if (this.band) {
      ctx.fillStyle = alpha(cssVar('--s3'), 0.12);
      ctx.fillRect(X(this.band[0]), pad.t, X(this.band[1]) - X(this.band[0]), H);
    }
    const pts = this.points;
    if (pts.length) {
      // area + line
      const path = () => {
        ctx.beginPath();
        ctx.moveTo(pad.l, Y(pts[0].p));
        pts.forEach((p, i) => {
          if (this.step && i > 0) ctx.lineTo(X(p.t), Y(pts[i - 1].p));
          ctx.lineTo(X(p.t), Y(p.p));
        });
        ctx.lineTo(pad.l + W, Y(pts[pts.length - 1].p));
      };
      path();
      ctx.lineTo(pad.l + W, Y(0)); ctx.lineTo(pad.l, Y(0)); ctx.closePath();
      ctx.fillStyle = alpha(accent, 0.10); ctx.fill();
      path();
      ctx.strokeStyle = accent; ctx.lineWidth = 2; ctx.lineJoin = 'round'; ctx.stroke();
      if (!this.readOnly) {
        pts.forEach((p, i) => {
          const big = i === this.active || i === this.hover;
          ctx.fillStyle = surface; ctx.beginPath(); ctx.arc(X(p.t), Y(p.p), big ? 9 : 7.5, 0, 7); ctx.fill();
          ctx.fillStyle = accent; ctx.beginPath(); ctx.arc(X(p.t), Y(p.p), big ? 6.5 : 5, 0, 7); ctx.fill();
        });
      }
    }
    // live marker
    if (this.live && this.live.t != null) {
      const x = X(Math.max(this.tMin, Math.min(this.tMax, this.live.t)));
      ctx.strokeStyle = cssVar('--text-2'); ctx.lineWidth = 1.5; ctx.setLineDash([6, 4]);
      ctx.beginPath(); ctx.moveTo(x, pad.t); ctx.lineTo(x, pad.t + H); ctx.stroke(); ctx.setLineDash([]);
      if (this.live.p != null) {
        const y = Y(this.live.p);
        ctx.fillStyle = surface; ctx.beginPath(); ctx.arc(x, y, 7, 0, 7); ctx.fill();
        ctx.fillStyle = cssVar('--text'); ctx.beginPath(); ctx.arc(x, y, 4.5, 0, 7); ctx.fill();
      }
      const label = `Now ${Math.round(toU(this.live.t))}°${tUnit()}${this.live.p != null ? ' → ' + Math.round(this.live.p) + '%' : ''}`;
      ctx.font = '600 11.5px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif';
      const tw = ctx.measureText(label).width;
      const lx = Math.min(Math.max(x + 8, pad.l + 4), pad.l + W - tw - 4);
      ctx.fillStyle = cssVar('--text-2'); ctx.textAlign = 'left'; ctx.textBaseline = 'top';
      ctx.fillText(label, lx, pad.t + 4);
    }
  }
  hit(px, py) {
    const g = this.geom();
    let best = -1, bd = 14;
    this.points.forEach((p, i) => { const d = Math.hypot(g.X(p.t) - px, g.Y(p.p) - py); if (d < bd) { bd = d; best = i; } });
    return best;
  }
  showTip(i, px, py) {
    if (i < 0) { this.tip.hidden = true; return; }
    const p = this.points[i];
    clear(this.tip).append(h('div', { class: 'tr' }, h('b', null, `${Math.round(toU(p.t))}°${tUnit()} → ${Math.round(p.p)}%`)));
    this.tip.hidden = false;
    this.tip.style.left = Math.min(px + 14, this.w - this.tip.offsetWidth) + 'px';
    this.tip.style.top = Math.max(0, py - 40) + 'px';
  }
  commit() { this.onCommit?.(this.points.map(p => ({ t: +p.t.toFixed(1), p: Math.round(p.p) }))); }
  bind() {
    const pos = e => { const r = this.cv.getBoundingClientRect(); return [e.clientX - r.left, e.clientY - r.top]; };
    let dragging = false;
    this.cv.addEventListener('pointerdown', e => {
      if (this.readOnly || e.button !== 0) return;
      const [px, py] = pos(e);
      const i = this.hit(px, py);
      this.active = i;
      if (i >= 0) { dragging = this.dragging = true; this.axis = [this.tMin, this.tMax]; this.cv.setPointerCapture(e.pointerId); }
      this.draw();
    });
    this.cv.addEventListener('pointermove', e => {
      const [px, py] = pos(e);
      if (dragging && this.active >= 0) {
        const g = this.geom(), i = this.active, pts = this.points;
        let t = g.T(px), p = g.P(py);
        const lo = i > 0 ? pts[i - 1].t + 1 : -20, hi = i < pts.length - 1 ? pts[i + 1].t - 1 : 150;
        t = Math.max(lo, this.tMin, Math.min(hi, this.tMax, Math.round(t)));
        p = Math.max(0, Math.min(100, Math.round(p)));
        pts[i] = { t, p };
        this.onChange?.(pts);
        this.draw();
        this.showTip(i, px, py);
        return;
      }
      if (this.readOnly) return;
      const i = this.hit(px, py);
      if (i !== this.hover) { this.hover = i; this.cv.style.cursor = i >= 0 ? 'grab' : 'crosshair'; this.draw(); }
      this.showTip(i, px, py);
    });
    const drop = () => { if (dragging) { dragging = this.dragging = false; this.axis = null; this.draw(); this.commit(); } };
    this.cv.addEventListener('pointerup', drop);
    this.cv.addEventListener('pointercancel', drop);
    this.cv.addEventListener('pointerleave', () => { if (!dragging) { this.hover = -1; this.tip.hidden = true; this.draw(); } });
    this.cv.addEventListener('dblclick', e => {
      if (this.readOnly) return;
      const [px, py] = pos(e);
      if (this.hit(px, py) >= 0) return;
      const g = this.geom();
      const t = Math.round(g.T(px)), p = Math.max(0, Math.min(100, Math.round(g.P(py))));
      if (this.points.some(q => Math.abs(q.t - t) < 1)) return;
      this.points.push({ t, p });
      this.points.sort((a, b) => a.t - b.t);
      this.active = this.points.findIndex(q => q.t === t);
      this.draw();
      this.commit();
    });
    this.cv.addEventListener('contextmenu', e => {
      if (this.readOnly) return;
      const [px, py] = pos(e);
      const i = this.hit(px, py);
      if (i >= 0) { e.preventDefault(); this.remove(i); }
    });
    this.cv.addEventListener('keydown', e => {
      if (this.readOnly || !this.points.length) return;
      if (e.key === ' ' || (this.active < 0 && e.key.startsWith('Arrow'))) {
        e.preventDefault();
        this.active = (this.active + (e.shiftKey ? this.points.length - 1 : 1)) % this.points.length;
        if (this.active < 0) this.active = this.points.length - 1;
        this.draw();
        return;
      }
      if (this.active < 0) return;
      const i = this.active, pts = this.points;
      const d = { ArrowUp: [0, 1], ArrowDown: [0, -1], ArrowLeft: [-1, 0], ArrowRight: [1, 0] }[e.key];
      if (d) {
        e.preventDefault();
        const lo = i > 0 ? pts[i - 1].t + 1 : -20, hi = i < pts.length - 1 ? pts[i + 1].t - 1 : 150;
        pts[i] = { t: Math.max(lo, Math.min(hi, pts[i].t + d[0])), p: Math.max(0, Math.min(100, pts[i].p + d[1])) };
        this.draw();
        this.commitSoon();
      } else if (e.key === 'Delete' || e.key === 'Backspace') { e.preventDefault(); this.remove(i); }
    });
  }
  commitSoon() { clearTimeout(this._ct); this._ct = setTimeout(() => { this._ct = 0; this.commit(); }, 400); }
  remove(i) {
    if (this.points.length <= 2) return;
    this.points.splice(i, 1);
    this.active = -1;
    this.hover = -1;
    this.tip.hidden = true;
    this.draw();
    this.commit();
  }
}
