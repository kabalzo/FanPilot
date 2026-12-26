// FanPilot UI toolkit: DOM builder, icons, toasts, dialogs, menus, pickers.
// All text goes in through textContent / text nodes (sensor & process names are untrusted).

import { S, fmt, value, sensorName, hwShort, isHidden, tempClass, tempTitle } from './core.js';

export function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v == null || v === false) continue;
      if (k === 'class') el.className = v;
      else if (k === 'style' && typeof v === 'object') Object.assign(el.style, v);
      else if (k.startsWith('on') && typeof v === 'function') el.addEventListener(k.slice(2).toLowerCase(), v);
      else if (k === 'value') el.value = v;
      else if (k === 'checked') el.checked = !!v;
      else if (k === 'text') el.textContent = v;
      else if (v === true) el.setAttribute(k, '');
      else el.setAttribute(k, v);
    }
  }
  append(el, children);
  return el;
}
function append(el, children) {
  for (const c of children) {
    if (c == null || c === false) continue;
    if (Array.isArray(c)) append(el, c);
    else el.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
}
export const frag = (...c) => { const f = document.createDocumentFragment(); append(f, c); return f; };
let clearing = 0;
export function clear(el) {
  clearing++;
  try { while (el.firstChild) el.firstChild.remove(); } finally { clearing--; }
  return el;
}
// Browsers report a "change" of the field being typed in when it is taken off the page. What is half typed must not be saved.
addEventListener('change', e => { if (clearing) e.stopImmediatePropagation(); }, true);

// The wheel would change the number field that has the keyboard, and it would be saved later without anyone noticing. It scrolls the page instead.
addEventListener('wheel', e => { if (e.target.type === 'number' && e.target === document.activeElement) e.target.blur(); }, { capture: true, passive: true });

// A control that is replaced between pressing and letting go loses the click, and an open list closes. Redraws wait for that.
let pressed = false, openList = null;
const waiting = new Set();
const settle = () => setTimeout(() => {
  if (pressed || openList?.isConnected) return;
  const all = [...waiting];
  waiting.clear();
  all.forEach(f => f());
});
addEventListener('pointerdown', e => { pressed = true; openList = e.target.closest?.('select') || null; }, true);
for (const t of ['pointerup', 'pointercancel', 'blur']) addEventListener(t, e => { if (t === 'blur' && e.target !== window) return; pressed = false; settle(); }, true);
for (const t of ['change', 'focusout']) addEventListener(t, e => { if (e.target === openList) { openList = null; settle(); } }, true);
// Escape closes a list without a "change", and it keeps the keyboard.
for (const t of ['keydown', 'keyup']) addEventListener(t, e => { if (e.key === 'Escape' && openList) { openList = null; settle(); } }, true);
/** Runs now, or as soon as nothing is being clicked. Pass the same function each time: it then runs once. */
export function afterPress(redraw) {
  if (pressed || openList?.isConnected) waiting.add(redraw);
  else redraw();
}
/** What tells a control from all others on its page. */
const keyOf = el => JSON.stringify([el.tagName, el.type, el.closest('.card')?.querySelector('h2')?.textContent, el.closest('.ctl')?.querySelector('.ctl-name')?.textContent, el.closest('.set-row')?.querySelector('.t')?.textContent,
  el.closest('.field')?.querySelector('label')?.textContent, el.closest('.switch')?.textContent, el.closest('[title]')?.title, el.matches('button,a,summary') ? el.textContent : null]);
/**
 * Draws a part of the page again and gives the keyboard back to the control that had it. By name, not by position: some controls come and go,
 * or only appear when the service has answered.
 */
export function keepFocus(part, redraw) {
  const same = key => [...part.querySelectorAll('button,input,select,a,summary,canvas[tabindex]')].filter(el => keyOf(el) === key);
  const was = part.contains(document.activeElement) ? document.activeElement : null, key = was && keyOf(was), at = was ? same(key).indexOf(was) : -1;
  const page = document.getElementById('page'), y = page?.scrollTop; // while the page is empty it can't stay scrolled
  redraw();
  if (page && page.scrollTop !== y) page.scrollTo({ top: y, behavior: 'instant' }); // otherwise it would stop a scroll that is under way
  if (was && !was.isConnected) same(key)[at]?.focus({ preventScroll: true });
}
/** A list in here is open, or was and has the keyboard. */
export const listOpenIn = el => !!el && !!openList?.isConnected && el.contains(openList);
/** Somebody is typing in here. */
export const typingIn = el => !!el && el.contains(document.activeElement) && document.activeElement.matches('input:not([type=range],[type=checkbox])');

// ------------------------------------------------------------------ icons (24px grid, stroke)
const P = {
  overview: '<rect x="3" y="3" width="7" height="9" rx="1.6"/><rect x="14" y="3" width="7" height="5" rx="1.6"/><rect x="14" y="12" width="7" height="9" rx="1.6"/><rect x="3" y="16" width="7" height="5" rx="1.6"/>',
  fan: '<circle cx="12" cy="12" r="1.8"/>' + [0, 90, 180, 270].map(a => `<path transform="rotate(${a} 12 12)" d="M12.6 10.3C12.4 7 13.6 3.6 16.4 3.9c2.6.3 2.4 3.6-.3 5.6-1.1.8-2.3 1.2-3.5.8z"/>`).join(''),
  sensors: '<rect x="6" y="6" width="12" height="12" rx="2"/><rect x="9.5" y="9.5" width="5" height="5" rx="1"/><path d="M9 2.5V5M15 2.5V5M9 19v2.5M15 19v2.5M2.5 9H5M2.5 15H5M19 9h2.5M19 15h2.5"/>',
  history: '<path d="M3 3v18h18"/><path d="M7 15l4-4 3 3 5-6"/>',
  bell: '<path d="M6 8a6 6 0 1 1 12 0c0 7 3 9 3 9H3s3-2 3-9"/><path d="M10.3 21a1.94 1.94 0 0 0 3.4 0"/>',
  settings: '<path d="M4 21v-7M4 10V3M12 21v-9M12 8V3M20 21v-5M20 12V3M1 14h6M9 8h6M17 16h6"/>',
  temp: '<path d="M14 14.76V3.5a2.5 2.5 0 0 0-5 0v11.26a4.5 4.5 0 1 0 5 0z"/>',
  bolt: '<path d="M13 2L3 14h9l-1 8 10-12h-9l1-8z"/>',
  cpu: '<rect x="6" y="6" width="12" height="12" rx="2"/><rect x="9.5" y="9.5" width="5" height="5" rx="1"/><path d="M9 2.5V5M15 2.5V5M9 19v2.5M15 19v2.5M2.5 9H5M2.5 15H5M19 9h2.5M19 15h2.5"/>',
  gpu: '<rect x="2" y="6" width="20" height="12" rx="2"/><circle cx="9" cy="12" r="3"/><path d="M15 10h3M15 14h3"/>',
  drive: '<rect x="2" y="7" width="20" height="10" rx="2"/><path d="M6.5 12h.01M10 12h.01"/>',
  memory: '<rect x="2" y="7" width="20" height="9" rx="1.5"/><path d="M6 16v3M10 16v3M14 16v3M18 16v3M6 10.5h2M11 10.5h2M16 10.5h2"/>',
  network: '<path d="M5 12.55a11 11 0 0 1 14.08 0M1.42 9a16 16 0 0 1 21.16 0M8.53 16.11a6 6 0 0 1 6.95 0M12 20h.01"/>',
  board: '<rect x="3" y="3" width="18" height="18" rx="2"/><path d="M7 7h4v4H7zM15 7h2M15 11h2M7 15h10"/>',
  battery: '<rect x="2" y="7" width="17" height="10" rx="2"/><path d="M22 11v2"/>',
  plus: '<path d="M12 5v14M5 12h14"/>',
  trash: '<path d="M3 6h18M8 6V4h8v2M19 6l-1 14H6L5 6"/>',
  edit: '<path d="M12 20h9"/><path d="M16.5 3.5a2.12 2.12 0 0 1 3 3L7 19l-4 1 1-4 12.5-12.5z"/>',
  pin: '<path d="M12 17v5M9 3h6l-1 7 4 3H6l4-3-1-7z"/>',
  eye: '<path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/>',
  eyeOff: '<path d="M17.94 17.94A10.07 10.07 0 0 1 12 20c-7 0-11-8-11-8a18.45 18.45 0 0 1 5.06-5.94M9.9 4.24A9.12 9.12 0 0 1 12 4c7 0 11 8 11 8a18.5 18.5 0 0 1-2.16 3.19M1 1l22 22"/>',
  more: '<circle cx="5" cy="12" r="1.2"/><circle cx="12" cy="12" r="1.2"/><circle cx="19" cy="12" r="1.2"/>',
  search: '<circle cx="11" cy="11" r="7"/><path d="M21 21l-4.3-4.3"/>',
  check: '<path d="M20 6L9 17l-5-5"/>',
  x: '<path d="M18 6L6 18M6 6l12 12"/>',
  chevron: '<path d="M6 9l6 6 6-6"/>',
  snow: '<path d="M12 2v20M3.3 7l17.4 10M20.7 7L3.3 17"/><path d="M9.5 3.5L12 6l2.5-2.5M9.5 20.5L12 18l2.5 2.5M2.9 10.6l3.4-.9-.9-3.4M21.1 13.4l-3.4.9.9 3.4M2.9 13.4l3.4.9-.9 3.4M21.1 10.6l-3.4-.9.9-3.4"/>',
  wind: '<path d="M9.59 4.59A2 2 0 1 1 11 8H2m10.59 11.41A2 2 0 1 0 14 16H2m15.73-8.27A2.5 2.5 0 1 1 19.5 12H2"/>',
  shield: '<path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>',
  download: '<path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4M7 10l5 5 5-5M12 15V3"/>',
  refresh: '<path d="M23 4v6h-6M1 20v-6h6"/><path d="M3.51 9a9 9 0 0 1 14.85-3.36L23 10M1 14l4.64 4.36A9 9 0 0 0 20.49 15"/>',
  pause: '<rect x="6" y="4" width="4" height="16" rx="1"/><rect x="14" y="4" width="4" height="16" rx="1"/>',
  play: '<path d="M6 4l14 8-14 8V4z"/>',
  alert: '<path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><path d="M12 9v4M12 17h.01"/>',
  info: '<circle cx="12" cy="12" r="10"/><path d="M12 16v-4M12 8h.01"/>',
  link: '<path d="M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.7 1.7"/><path d="M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.7-1.7"/>',
  ok: '<path d="M22 11.08V12a10 10 0 1 1-5.93-9.14"/><path d="M22 4L12 14.01l-3-3"/>',
  target: '<circle cx="12" cy="12" r="9"/><circle cx="12" cy="12" r="5"/><circle cx="12" cy="12" r="1.5"/>',
  snapL: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M12 4v16"/><path d="M5.5 7h4M5.5 10h4" opacity=".7"/>',
  snapR: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M12 4v16"/><path d="M14.5 7h4M14.5 10h4" opacity=".7"/>',
  full: '<path d="M8 3H5a2 2 0 0 0-2 2v3M21 8V5a2 2 0 0 0-2-2h-3M3 16v3a2 2 0 0 0 2 2h3M16 21h3a2 2 0 0 0 2-2v-3"/>',
  exitFull: '<path d="M8 3v3a2 2 0 0 1-2 2H3M21 8h-3a2 2 0 0 1-2-2V3M3 16h3a2 2 0 0 1 2 2v3M16 21v-3a2 2 0 0 1 2-2h3"/>',
  compact: '<rect x="12" y="11" width="9" height="9" rx="1.5"/><path d="M3 15V5a2 2 0 0 1 2-2h12"/>',
  layout: '<rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 12h18M12 3v18"/>',
  external: '<path d="M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6M15 3h6v6M10 14L21 3"/>',
  window: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M3 9h18"/>',
  power: '<path d="M18.36 6.64a9 9 0 1 1-12.73 0M12 2v10"/>',
  copy: '<rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>',
  zoom: '<circle cx="11" cy="11" r="7"/><path d="M21 21l-4.3-4.3M11 8v6M8 11h6"/>',
  graph: '<path d="M3 20c4-1 6-12 10-13s5 5 8 6"/><circle cx="3" cy="20" r="1"/><circle cx="21" cy="13" r="1"/>',
  linear: '<path d="M3 19L21 5"/>',
  flat: '<path d="M3 12h18"/>',
  steps: '<path d="M3 18h6v-6h6V6h6"/>',
  mix: '<path d="M16 3h5v5M4 20L21 3M21 16v5h-5M15 15l6 6M4 4l5 5"/>',
};
export function icon(name, size = 18, cls = '') {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('width', size);
  svg.setAttribute('height', size);
  svg.setAttribute('fill', 'none');
  svg.setAttribute('stroke', 'currentColor');
  svg.setAttribute('stroke-width', '1.7');
  svg.setAttribute('stroke-linecap', 'round');
  svg.setAttribute('stroke-linejoin', 'round');
  svg.setAttribute('aria-hidden', 'true');
  if (cls) svg.setAttribute('class', cls);
  svg.innerHTML = P[name] || P.info; // static, trusted markup
  return svg;
}
export function hwIcon(type = '') {
  if (type === 'Cpu') return 'cpu';
  if (type.startsWith('Gpu')) return 'gpu';
  if (type === 'Storage') return 'drive';
  if (type === 'Memory') return 'memory';
  if (type === 'Network') return 'network';
  if (type === 'Battery') return 'battery';
  if (type === 'Psu' || type === 'PowerMonitor') return 'bolt';
  if (type === 'Cooler') return 'fan';
  return 'board';
}
export function typeIcon(type) {
  return { Temperature: 'temp', Fan: 'fan', Control: 'fan', Load: 'overview', Power: 'bolt', Clock: 'history' }[type] || 'sensors';
}

// ------------------------------------------------------------------ toasts
export function toast(msg, kind = 'ok', ms = 3200) {
  const t = h('div', { class: `toast ${kind}`, role: 'status' }, icon(kind === 'err' ? 'alert' : kind === 'info' ? 'info' : 'ok', 18), h('div', { class: 'grow' }, msg));
  document.getElementById('toasts').append(t);
  setTimeout(() => { t.style.transition = 'opacity .3s'; t.style.opacity = '0'; setTimeout(() => t.remove(), 320); }, ms);
}
export async function guard(promise, okMsg) {
  try { const r = await promise; if (okMsg) toast(okMsg); return r; } catch (e) { toast(e.message || String(e), 'err', 5000); throw e; }
}

// ------------------------------------------------------------------ dialogs
let openDialog = null;
/** Cancels a dialog, for example because the page it belongs to was left. */
export function closeDialog() { openDialog?.(null); }
function dialog(build) {
  return new Promise(resolve => {
    const back = h('div', { class: 'dialog-back' });
    const before = document.activeElement;
    const close = v => { if (openDialog === close) openDialog = null; back.remove(); document.removeEventListener('keydown', key); if (before?.isConnected) before.focus({ preventScroll: true }); resolve(v); };
    const key = e => {
      if (e.key === 'Escape') { close(null); return; }
      if (e.key !== 'Tab') return;
      // Tab stays inside the dialog.
      const all = [...box.querySelectorAll('button,input,select,a[href]')].filter(x => !x.disabled);
      const at = all.indexOf(document.activeElement), next = e.shiftKey ? at - 1 : at + 1;
      if (at < 0 || next < 0 || next >= all.length) { e.preventDefault(); all.at(e.shiftKey ? -1 : 0)?.focus(); }
    };
    const box = build(close);
    box.setAttribute('aria-modal', 'true');
    box.setAttribute('aria-label', box.querySelector('h3')?.textContent || '');
    back.append(box);
    back.addEventListener('mousedown', e => { if (e.target === back) close(null); });
    document.addEventListener('keydown', key);
    document.body.append(back);
    openDialog = close;
    // Enter must not delete anything by accident, so dangerous dialogs start on Cancel.
    const first = box.querySelector('input,select') || box.querySelector('.btn.primary') || box.querySelector('.actions .btn');
    first?.focus();
    first?.select?.(); // a suggested name: typing replaces it
  });
}
export function confirmDialog({ title, message, confirm = 'OK', danger = false }) {
  return dialog(close => h('div', { class: 'dialog', role: 'dialog' },
    h('h3', null, title),
    message && h('div', { class: 'muted' }, message),
    h('div', { class: 'actions' },
      h('button', { class: 'btn', onclick: () => close(false) }, 'Cancel'),
      h('button', { class: `btn ${danger ? 'danger' : 'primary'}`, onclick: () => close(true) }, confirm))))
    .then(v => !!v);
}
export function promptDialog({ title, label, value = '', confirm = 'Save', placeholder = '' }) {
  return dialog(close => {
    const input = h('input', { class: 'input', value, placeholder, style: { width: '100%' } });
    input.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); close(input.value); } }); // or the same key press would click the button that gets the focus back
    return h('div', { class: 'dialog', role: 'dialog' },
      h('h3', null, title),
      h('div', { class: 'field' }, label && h('label', null, label), input),
      h('div', { class: 'actions' },
        h('button', { class: 'btn', onclick: () => close(null) }, 'Cancel'),
        h('button', { class: 'btn primary', onclick: () => close(input.value) }, confirm)));
  });
}

// ------------------------------------------------------------------ popovers & menus
let openPop = null;
export function closePopover() { openPop?.(); }
export function popover(anchor, content, { align = 'left', onClose } = {}) {
  closePopover();
  const pop = h('div', { class: 'popover' }, content);
  document.body.append(pop);
  const place = () => {
    const r = anchor.getBoundingClientRect();
    const pw = pop.offsetWidth, ph = pop.offsetHeight;
    let x = align === 'right' ? r.right - pw : r.left;
    let y = r.bottom + 6;
    if (y + ph > innerHeight - 8) y = Math.max(8, r.top - ph - 6);
    x = Math.max(8, Math.min(x, innerWidth - pw - 8));
    pop.style.left = x + 'px';
    pop.style.top = y + 'px';
  };
  place();
  const away = e => { if (!pop.contains(e.target) && !anchor.contains(e.target)) close(); };
  const key = e => { if (e.key === 'Escape') close(); };
  const width = innerWidth;
  const resized = () => { if (innerWidth !== width) close(); else place(); }; // only the height: the keyboard of a phone
  const close = () => {
    const inside = pop.contains(document.activeElement);
    pop.remove();
    if (inside && anchor.isConnected) anchor.focus({ preventScroll: true });
    document.removeEventListener('mousedown', away, true);
    document.removeEventListener('keydown', key);
    removeEventListener('resize', resized);
    if (openPop === close) openPop = null;
    onClose?.();
  };
  setTimeout(() => {
    document.addEventListener('mousedown', away, true);
    document.addEventListener('keydown', key);
    addEventListener('resize', resized);
  });
  openPop = close;
  return { el: pop, close, place };
}
/** items: [{label, icon, onClick, checked, danger, disabled} | '-' | {title}] */
export function menu(anchor, items, opts) {
  let p;
  const list = items.filter(Boolean).map(it => {
    if (it === '-') return h('div', { class: 'menu-sep' });
    if (it.title) return h('div', { class: 'menu-title' }, it.title);
    return h('button', {
      role: it.checked == null ? 'menuitem' : 'menuitemcheckbox', 'aria-checked': it.checked == null ? null : String(!!it.checked),
      class: `menu-item${it.danger ? ' danger' : ''}`, disabled: it.disabled,
      onclick: () => { p.close(); it.onClick?.(); },
    }, it.icon ? icon(it.icon, 16) : null, h('span', { class: 'grow' }, it.label), it.checked ? icon('check', 16, 'chk') : null);
  });
  const box = h('div', { role: 'menu' }, list);
  box.addEventListener('keydown', e => {
    const all = [...box.querySelectorAll('button:not(:disabled)')], at = all.indexOf(document.activeElement);
    const to = { ArrowDown: (at + 1) % all.length, ArrowUp: (at - 1 + all.length) % all.length, Home: 0, End: all.length - 1 }[e.key];
    if (to == null) return;
    e.preventDefault();
    all[to]?.focus();
  });
  p = popover(anchor, box, opts);
  box.querySelector('button:not(:disabled)')?.focus({ preventScroll: true });
  return p;
}

// ------------------------------------------------------------------ form controls
export function seg(options, current, onChange, cls = '') {
  const el = h('div', { class: `seg ${cls}`, role: 'tablist' });
  const render = cur => {
    clear(el);
    for (const o of options) {
      el.append(h('button', {
        class: o.value === cur ? 'on' : '', role: 'tab', 'aria-selected': String(o.value === cur), title: o.title,
        onclick: () => {
          if (o.value === cur) return;
          const focused = el.contains(document.activeElement);
          render(o.value);
          if (focused) el.querySelector('.on')?.focus();
          onChange(o.value);
        },
      }, o.icon ? icon(o.icon, 15) : null, o.label));
    }
  };
  render(current);
  el.set = render;
  return el;
}
/** When onChange returns a promise that fails, the switch goes back. */
export function toggle(checked, onChange, label, title) {
  const input = h('input', { type: 'checkbox', checked, role: 'switch' });
  input.addEventListener('change', () => {
    const v = input.checked;
    onChange(v)?.catch?.(() => { if (input.checked === v) input.checked = !v; });
  });
  return h('label', { class: 'switch', title }, input, label ? h('span', null, label) : null);
}
export function selectEl(options, current, onChange, cls = '') {
  const el = h('select', { class: `select ${cls}` }, options.map(o =>
    o.group ? h('optgroup', { label: o.group }, o.options.map(x => h('option', { value: x.value, selected: x.value === current }, x.label)))
      : h('option', { value: o.value, selected: o.value === current, disabled: o.disabled }, o.label)));
  let last = el.value;
  el.addEventListener('change', () => {
    const v = el.value, was = last;
    last = v;
    onChange(v)?.catch?.(() => { if (el.value === v) el.value = last = was; });
  });
  return el;
}
/** @param whole only whole numbers; step is just what the arrows of the field do */
export function numInput({ value: v, min, max, step = 1, whole = false, suffix, onChange, width = '100%', cls = '' }) {
  const input = h('input', { class: `input num ${cls}`, type: 'number', value: v, min, max, step, style: { width } });
  let last = v;
  input.addEventListener('change', () => {
    let n = parseFloat(input.value);
    if (!Number.isFinite(n)) { input.value = last; toast('That is not a number, so nothing was changed.', 'info'); return; }
    if (whole) n = Math.round(n);
    if (min != null && n < min) { n = min; toast(`The lowest possible value is ${min}.`, 'info'); }
    if (max != null && n > max) { n = max; toast(`The highest possible value is ${max}.`, 'info'); }
    input.value = last = n;
    onChange(n);
  });
  /** For a value that another field changed. */
  input.show = n => { input.value = last = n; };
  return suffix ? h('span', { class: 'input-suffix', style: { width } }, input, h('span', null, suffix)) : input;
}
/**
 * Slider with − / + buttons. A click moves one step; holding a button repeats. onInput fires on every
 * change (for live labels and previews), onChange once when the user lets go (for saving).
 */
export function range({ value: v, min = 0, max = 100, step = 1, onInput, onChange, disabled, label = 'value' }) {
  const el = h('input', { type: 'range', min, max, step, value: v, disabled, 'aria-label': label });
  const fill = () => el.style.setProperty('--fill', ((el.value - min) / (max - min)) * 100 + '%');
  fill();
  el.addEventListener('input', () => { fill(); onInput?.(+el.value); });
  el.addEventListener('change', () => { if (el.isConnected) onChange?.(+el.value); });

  const nudge = dir => {
    const next = Math.min(max, Math.max(min, +(+el.value + dir * step).toFixed(6)));
    if (next === +el.value) return false;
    el.value = next;
    fill();
    onInput?.(+el.value);
    return true;
  };
  const button = (dir, glyph) => {
    const b = h('button', { type: 'button', class: 'btn sm icon range-btn', disabled,
      title: `${dir < 0 ? 'Decrease' : 'Increase'} (hold to repeat)`, 'aria-label': `${dir < 0 ? 'Decrease' : 'Increase'} ${label}` }, glyph);
    let timer = 0, moved = false;
    const again = () => {
      if (!b.isConnected) { clearInterval(timer); timer = 0; moved = false; return; } // the page was drawn again meanwhile
      moved = nudge(dir) || moved;
    };
    const stop = () => {
      clearTimeout(timer); clearInterval(timer); timer = 0;
      if (moved && b.isConnected) onChange?.(+el.value); // otherwise the page may show another profile by now
      moved = false;
    };
    b.addEventListener('pointerdown', e => {
      if (e.button !== 0 || b.disabled) return;
      e.preventDefault();
      b.setPointerCapture(e.pointerId);
      moved = nudge(dir) || moved;
      timer = setTimeout(() => { timer = setInterval(again, 70); }, 400);
    });
    b.addEventListener('pointerup', stop);
    b.addEventListener('pointercancel', stop);
    b.addEventListener('lostpointercapture', stop);
    // Keyboard (Enter / Space) produces a click with no pointer: one step.
    b.addEventListener('click', e => { if (e.detail === 0 && nudge(dir)) onChange?.(+el.value); });
    return b;
  };
  const wrap = h('div', { class: 'range-wrap' }, button(-1, '−'), el, button(1, '+'));
  wrap.input = el;
  wrap.setValue = x => { el.value = x; fill(); };
  return wrap;
}
export function field(label, control, hint) {
  return h('div', { class: 'field' }, h('label', null, label), control, hint ? h('div', { class: 'hint' }, hint) : null);
}

/** Searchable, grouped sensor checklist in a popover. */
export function sensorPicker(anchor, { filter = () => true, selected = [], max = 8, multi = true, onChange, onClose, title }) {
  const sel = new Set(selected);
  const search = h('input', { class: 'input', placeholder: 'Search sensors…' });
  const list = h('div', { class: 'list' });
  const count = h('span', { class: 'faint small' });
  const render = () => {
    clear(list);
    const q = search.value.trim().toLowerCase();
    let lastHw = null;
    const items = S.sensors.filter(s => filter(s) && (!isHidden(s.id) || sel.has(s.id)))
      .filter(s => !q || `${sensorName(s.id)} ${s.name} ${s.hardwareName} ${s.type}`.toLowerCase().includes(q));
    for (const s of items) {
      if (s.hardwareName !== lastHw) { lastHw = s.hardwareName; list.append(h('div', { class: 'grp' }, hwShort(s.hardwareName))); }
      const cb = h('input', { type: multi ? 'checkbox' : 'radio', name: 'sp', checked: sel.has(s.id) });
      const row = h('label', { class: 'opt' }, cb, h('span', { class: 'grow ellipsis' }, sensorName(s.id)), h('span', { class: 'v' }, fmt(s.type, value(s.id))));
      // Choosing one: also the one that is selected already, which confirms a guess and is no change to the browser.
      cb.addEventListener(multi ? 'change' : 'click', () => {
        if (!multi) { sel.clear(); sel.add(s.id); onChange([...sel]); p.close(); return; }
        if (cb.checked) { if (sel.size >= max) { cb.checked = false; toast(`Up to ${max} sensors`, 'info'); return; } sel.add(s.id); }
        else sel.delete(s.id);
        count.textContent = `${sel.size} / ${max}`;
        onChange([...sel]);
      });
      list.append(row);
    }
    if (!items.length) list.append(h('div', { class: 'empty small' }, 'No matching sensors'));
  };
  search.addEventListener('input', render);
  // Arrow keys only move here. By themselves they would also choose, and that closes the list.
  if (!multi) list.addEventListener('keydown', e => {
    const dir = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 }[e.key];
    if (!dir && e.key !== 'Enter') return;
    e.preventDefault();
    if (!dir) { document.activeElement.click(); return; }
    const all = [...list.querySelectorAll('input')];
    all[(all.indexOf(document.activeElement) + dir + all.length) % all.length]?.focus();
  });
  render(); // first, because the place depends on the size
  count.textContent = multi ? `${sel.size} / ${max}` : '';
  const p = popover(anchor, h('div', { class: 'picker' },
    h('div', { class: 'row' }, h('b', { class: 'grow' }, title || 'Choose sensors'), count),
    h('div', { class: 'search' }, icon('search', 16), search), list), { onClose });
  search.focus();
  return p;
}

export function procCell(name, desc, instances = 1) {
  const img = h('img', { src: `/api/proc-icon/${encodeURIComponent(name)}`, alt: '', loading: 'lazy' });
  const avatar = h('span', { class: 'avatar', hidden: true }, (name || '?').slice(0, 1));
  img.addEventListener('error', () => { img.hidden = true; avatar.hidden = false; });
  return h('div', { class: 'proc' }, img, avatar, h('div', { class: 'pn' }, h('div', null, name, instances > 1 ? h('span', { class: 'faint' }, ` ×${instances}`) : null), desc ? h('div', { class: 'sub' }, desc) : null));
}

export function stateBadge(state) {
  const map = {
    bios: ['BIOS', ''], paused: ['Paused', ''], manual: ['Manual', 'accent'], curve: ['Curve', 'accent'], cool: ['Keep Cool', 'accent'],
    safety: ['Safety 100%', 'crit'], boost: ['Boost', 'warn'], calibrating: ['Calibrating', 'warn'], 'sensor-lost': ['Sensor lost', 'crit'],
  };
  const [label, cls] = map[state] || [state, ''];
  return h('span', { class: `badge ${cls}` }, h('span', { class: 'dot' }), label);
}

/** Why a fan output has no usable reading or control (ControlStatus.issue from the service). */
export const FAN_ISSUES = {
  'no-rpm': { label: 'No RPM signal', cls: '', text: "No fan speed comes back from this output, so FanPilot can't tell if it controls a fan. It may be empty, or its fans may run from a hub. To test it, set Manual to 100%, then 30%, and listen." },
  'no-reaction': { label: "Can't be controlled", cls: 'warn', text: "This fan spins, but its speed didn't change when Identify tested this output. Firmware, another app or a fixed power feed sets its speed." },
};
/** What a fan's badge shows: a stall first, then a running test, then an issue, then who controls it. */
export const fanState = c => (c.stalled ? 'stalled' : c.issue && c.state !== 'calibrating' ? c.issue : c.state);
export function fanBadge(state) {
  if (state === 'stalled') return h('span', { class: 'badge crit', title: 'This fan was spinning before, but now reports 0 RPM although it should run' }, icon('alert', 12), 'Stalled');
  const i = FAN_ISSUES[state];
  return i ? h('span', { class: `badge ${i.cls}`, title: i.text }, icon(i.cls ? 'alert' : 'info', 12), i.label) : stateBadge(state);
}
/** A slack cable ending in an arrowhead: from a fan to one that follows it. */
export function wire() {
  const t = document.createElement('template');
  t.innerHTML = '<svg class="wire" viewBox="0 0 44 24" width="44" height="24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="4" cy="10" r="2.4" fill="currentColor" stroke="none"/><path d="M4 10C12 10 13 18 21 18S30 10 39 10"/><path d="M34.5 5.5 39.5 10l-5 4.5"/></svg>';
  return t.content.firstChild;
}

// ------------------------------------------------------------------ temperature colours
const T_CLASSES = ['t-cool', 't-mod', 't-hot'];
/** Colour a temperature value (blue cool, amber moderate, red hot) and explain the band on hover. */
export function paintTemp(el, id, lvl) {
  el.classList.remove(...T_CLASSES);
  const c = tempClass(lvl);
  if (c) el.classList.add(c);
  el.title = tempTitle(id, lvl);
}
/** The "Hot" badge: red alone isn't enough for colour-blind readers, so hot also gets an icon and a word. */
export const hotBadge = lvl => (lvl === 2 ? h('span', { class: 'badge crit' }, icon('temp', 12), 'Hot') : null);
