// Compact widget: a small always-on-top window with the essentials.
import { S, api, value, maxOf, parts, fmt, severity, controlName, host, go } from '../core.js';
import { h, icon, clear, selectEl, guard, paintTemp, hotBadge, afterPress } from '../ui.js';

let root, refs = {}, fanBox, fanKey = '', profSel, profKey;

function big(label, id) {
  const n = h('span'), u = h('small'), sev = h('span');
  const el = h('div', { class: 'card' }, h('div', { class: 'lbl row' }, label, h('span', { class: 'grow' }), sev), h('div', { class: 'v num' }, n, u));
  return { el, update() {
    const s = S.byId.get(id);
    const v = value(id);
    const [a, b] = parts(s?.type, v);
    n.textContent = a; u.textContent = ' ' + b;
    const sv = severity(id, v);
    paintTemp(n, id, sv);
    if (sev.dataset.s !== String(sv === 2)) { sev.dataset.s = sv === 2; clear(sev).append(hotBadge(sv) || ''); }
  } };
}

/** The list of profiles, changed in place: drawn again, it would lose the focus and could show an old choice while it has it. */
function profiles() {
  const c = S.config;
  const options = c.profiles.map(x => ({ value: x.id, label: x.name }));
  const key = JSON.stringify(options);
  if (key === profKey && profSel?.isConnected) { profSel.value = c.activeProfileId; return profSel; }
  profKey = key;
  const had = profSel?.isConnected && document.activeElement === profSel;
  const sel = selectEl(options, c.activeProfileId, id => guard(api.post(`/api/profiles/${id}/activate`), 'Profile switched')
    .catch(() => { sel.value = S.config.activeProfileId; }), 'sm grow');
  if (profSel?.isConnected) profSel.replaceWith(sel);
  profSel = sel;
  if (had) sel.focus();
  return sel;
}

function build() {
  clear(root);
  profKey = null;
  const p = S.picks;
  refs = { tiles: [], rows: [] };
  const bigs = h('div', { class: 'big' });
  if (p.cpuTemp) { const t = big('CPU', p.cpuTemp); refs.tiles.push(t); bigs.append(t.el); }
  if (p.gpuTemp) { const t = big('GPU', p.gpuTemp); refs.tiles.push(t); bigs.append(t.el); }
  const rows = h('div', { class: 'rows' });
  for (const [label, id] of [['CPU load', p.cpuLoad], ['GPU load', p.gpuLoad], ['CPU power', p.cpuPower], ['GPU power', p.gpuPower], ['Memory', p.memLoad]]) {
    if (!id) continue;
    const b = h('b');
    rows.append(h('div', { class: 'r' }, h('span', { class: 'muted' }, label), b));
    refs.rows.push({ id, b });
  }
  fanBox = h('div', { class: 'rows' });
  fanKey = null;
  const c = S.config;
  root.append(h('div', { class: 'cw' },
    h('div', { class: 'row' },
      profiles(),
      h('button', { class: 'btn sm icon', title: 'Full window', onclick: () => (host.available ? host.send('layout', 'restore') : go('overview')) }, icon('full', 14))),
    bigs,
    h('div', { class: 'card' }, rows),
    h('div', { class: 'card' }, h('div', { class: 'lbl', style: { marginBottom: '6px' } }, 'Fans'), fanBox)));
  update();
}

function update() {
  refs.tiles.forEach(t => t.update());
  for (const r of refs.rows) r.b.textContent = fmt(S.byId.get(r.id)?.type, value(r.id));
  const ctls = (S.tick?.controls || []).filter(c => c.state !== 'bios' || (c.pairedFanId && (maxOf(c.pairedFanId) || 0) > 50)).slice(0, 8);
  const key = ctls.map(c => c.id + '=' + controlName(c)).join('|');
  if (key !== fanKey) {
    fanKey = key;
    clear(fanBox);
    for (const c of ctls) fanBox.append(h('div', { class: 'r', 'data-id': c.id }, h('span', { class: 'muted ellipsis' }, controlName(c)), h('b')));
    if (!ctls.length) fanBox.append(h('div', { class: 'faint small' }, 'No fans'));
  }
  for (const c of ctls) {
    const b = fanBox.querySelector(`[data-id="${CSS.escape(c.id)}"] b`);
    if (b) b.textContent = `${c.rpm == null || c.issue === 'no-rpm' ? '—' : Math.round(c.rpm).toLocaleString() + ' RPM'}${c.percent != null && c.state !== 'bios' ? ` · ${Math.round(c.percent)}%` : ''}`;
  }
}

export default {
  title: 'Compact',
  mount(el) { root = el; build(); },
  tick: update,
  config() { profiles(); },
  meta() { afterPress(build); },
};
