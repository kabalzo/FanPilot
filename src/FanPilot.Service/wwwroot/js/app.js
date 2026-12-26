import { S, on, api, connect, loadConfig, loadStatus, host, activeProfile, keepCoolOn, dur, go, now, browserStore, tabStore } from './core.js';
import { h, icon, clear, menu, guard, selectEl, closePopover, closeDialog } from './ui.js';
import { updateInfo, runUpdate } from './update.js';
import overview from './pages/overview.js';
import fans from './pages/fans.js';
import sensors from './pages/sensors.js';
import history from './pages/history.js';
import alerts from './pages/alerts.js';
import settings from './pages/settings.js';
import compact from './pages/compact.js';

const PAGES = { overview, fans, sensors, history, alerts, settings, compact };
const NAV = [
  ['overview', 'Overview', 'overview'],
  ['fans', 'Fans & curves', 'fan'],
  ['sensors', 'Sensors', 'sensors'],
  ['history', 'History', 'history'],
  ['alerts', 'Alerts & log', 'bell'],
  ['settings', 'Settings', 'settings'],
];

const rail = document.getElementById('rail');
const topbar = document.getElementById('topbar');
const banners = document.getElementById('banners');
const pageEl = document.getElementById('page');
let current = null;
let currentName = null;
const dismissed = new Set(JSON.parse(tabStore.get('fp.dismissed') || '[]'));

function route() {
  const raw = location.hash.replace(/^#\/?/, '');
  const [name, query] = raw.split('?');
  return { name: Object.hasOwn(PAGES, name) ? name : 'overview', params: new URLSearchParams(query || '') };
}

// ------------------------------------------------------------------ rail
function buildRail() {
  clear(rail);
  rail.append(h('div', { class: 'brand' }, h('img', { src: 'favicon.svg', alt: '' }), h('span', null, 'FanPilot', h('span', { class: 'ver num', id: 'railVer' }), h('small', null, 'Thermals & fan control'))));
  for (const [id, label, ic] of NAV) {
    rail.append(h('a', { class: 'nav-item', href: `#/${id}`, 'data-page': id, title: label }, icon(ic, 20), h('span', { class: 'label' }, label), id === 'alerts' ? h('span', { class: 'count', hidden: true }) : null));
  }
  rail.append(h('div', { class: 'rail-spacer' }));
  rail.append(h('div', { class: 'rail-foot', id: 'railFoot' }));
}
function updateRail() {
  document.getElementById('railVer').textContent = S.status?.version ? `v${S.status.version}` : '';
  rail.querySelectorAll('.nav-item').forEach(a => a.classList.toggle('active', a.dataset.page === currentName));
  const n = S.tick?.alerts?.length || 0;
  const c = rail.querySelector('.nav-item[data-page="alerts"] .count');
  if (c) { c.hidden = !n; c.textContent = n; }
  const foot = document.getElementById('railFoot');
  if (foot && S.tick) {
    const managed = S.tick.controls.filter(x => !['bios', 'paused'].includes(x.state)).length;
    clear(foot).append(
      h('div', { class: 'row' }, h('span', { class: `status-dot ${S.connected && !S.stale ? '' : 'off'}` }), h('b', null, !S.connected ? 'Offline' : S.stale ? 'No new readings' : 'Live'), h('span', { class: 'faint' }, `· ${S.sensors.length} sensors`)),
      h('div', null, 'Profile ', h('b', null, activeProfile()?.name || '—')),
      h('div', null, managed ? `${managed} fan${managed === 1 ? '' : 's'} managed` : 'All fans on BIOS control'));
  }
}

// ------------------------------------------------------------------ topbar
let boostBtn, coolBtn, profileSel, title, updateEl;
function buildTopbar() {
  clear(topbar);
  title = h('h1');
  updateEl = h('div', { class: 'update-slot', role: 'status' });
  profileSel = h('span', { class: 'profile-sel' });
  coolBtn = h('button', { class: 'btn cool-btn', 'aria-label': 'Keep Cool', title: 'Let FanPilot set every fan it can control: as quiet as possible while parts stay just below moderate', onclick: () => {
    const on = !keepCoolOn();
    guard(api.post('/api/control/keep-cool', { enabled: on }), on ? 'Keep Cool on' : 'Keep Cool off');
  } }, icon('snow', 16), h('span', null, 'Keep Cool'));
  boostBtn = h('button', { class: 'btn boost-btn', 'aria-label': 'Boost', title: 'Run every fan at 100% for a while', onclick: e => boostMenu(e.currentTarget) }, icon('wind', 16), h('span', null, 'Boost'));
  const winBtns = h('div', { class: 'win-btns' });
  const wb = (ic, tip, cmd) => h('button', { class: 'btn ghost icon', title: tip, onclick: () => layout(cmd) }, icon(ic, 18));
  if (host.available) {
    winBtns.append(
      wb('snapL', 'Snap to left half', 'left'),
      wb('snapR', 'Snap to right half', 'right'),
      wb('full', 'Full screen (F11)', 'full'),
      wb('compact', 'Compact widget', 'compact'),
      h('button', { class: 'btn ghost icon', title: 'More layouts', onclick: e => layoutMenu(e.currentTarget) }, icon('layout', 18)));
  } else {
    winBtns.append(h('button', { class: 'btn ghost icon', title: 'Full screen (F11)', onclick: () => layout('full') }, icon('full', 18)));
  }
  topbar.append(title, updateEl, profileSel, coolBtn, boostBtn, winBtns);
}
/** Runs every second, so the dropdown is only touched when something changed: replacing it would close its open list. */
let profileKey = '', profileActive = null;
function updateProfileSel() {
  const c = S.config;
  if (!c) return;
  const options = c.profiles.map(p => ({ value: p.id, label: p.name }));
  const key = JSON.stringify(options);
  if (key !== profileKey) {
    profileKey = key;
    const sel = selectEl(options, c.activeProfileId, id => guard(api.post(`/api/profiles/${id}/activate`), 'Profile switched')
      .catch(() => { sel.value = S.config.activeProfileId; }));
    sel.title = 'Active fan profile';
    sel.style.maxWidth = '200px';
    clear(profileSel).append(sel);
  } else if (c.activeProfileId !== profileActive) {
    profileSel.firstChild.value = c.activeProfileId;
  }
  profileActive = c.activeProfileId;
}
function updateTopbar() {
  title.textContent = current?.title || '';
  updateProfileSel();
  coolBtn.classList.toggle('on', keepCoolOn());
  coolBtn.setAttribute('aria-pressed', String(keepCoolOn()));
  const until = S.tick?.boostUntil;
  boostBtn.classList.toggle('on', !!until);
  boostBtn.querySelector('span').textContent = until ? `Boost · ${dur(Math.max(0, (until - now()) / 1000))}` : 'Boost';
}
/** Newer release on GitHub. Dismissing hides it until the release after that one. */
const UPDATE_KEY = 'fp.updateDismissed';
function updateUpdate() {
  const u = updateInfo();
  const loading = u?.phase === 'downloading', isReady = u?.phase === 'ready';
  const show = u && (loading || isReady || (S.config?.checkForUpdates && browserStore.get(UPDATE_KEY) !== u.available));
  const v = u?.available;
  const key = show ? `${v}|${u.phase}|${u.percent}` : '';
  if ((updateEl.dataset.v || '') === key) return;
  updateEl.dataset.v = key;
  clear(updateEl);
  if (!show) return;
  if (loading) {
    updateEl.append(h('div', { class: 'update-bar' }, icon('download', 16),
      h('span', { class: 'txt' }, 'Downloading ', h('b', null, `FanPilot ${v}`)),
      h('progress', { max: 100, value: u.percent, 'aria-label': 'Download progress' }),
      h('span', { class: 'num pct', 'aria-hidden': 'true' }, `${u.percent}%`)));
    return;
  }
  updateEl.append(h('div', { class: 'update-bar' }, icon('download', 16),
    h('span', { class: 'txt', title: `FanPilot ${v} is available. You have ${S.status.version}.` }, h('b', null, `FanPilot ${v}`), isReady ? ' is ready to install' : ' is available'),
    h('button', { class: 'btn primary sm', title: isReady ? 'Start setup' : 'Download the update and start setup', onclick: runUpdate }, isReady ? 'Install' : 'Update'),
    isReady ? null : h('button', { class: 'btn ghost sm icon', title: 'Dismiss', 'aria-label': 'Dismiss', onclick: () => { browserStore.set(UPDATE_KEY, v); updateUpdate(); } }, icon('x', 14))));
}
function boostMenu(anchor) {
  const active = !!S.tick?.boostUntil;
  const set = m => guard(api.post('/api/boost', { minutes: m }), m ? `Boost on for ${m} min` : 'Boost off');
  menu(anchor, [
    { title: 'All fans to 100%' },
    { label: '5 minutes', icon: 'wind', onClick: () => set(5) },
    { label: '15 minutes', icon: 'wind', onClick: () => set(15) },
    { label: '1 hour', icon: 'wind', onClick: () => set(60) },
    active && '-',
    active && { label: 'Stop boost', icon: 'x', onClick: () => set(0) },
  ], { align: 'right' });
}
function layout(cmd) {
  if (host.available) { host.send('layout', cmd); return; }
  if (cmd === 'full') {
    if (document.fullscreenElement) document.exitFullscreen(); else document.documentElement.requestFullscreen?.();
  }
}
function layoutMenu(anchor) {
  const L = (label, ic, cmd) => ({ label, icon: ic, onClick: () => layout(cmd), checked: host.layout === cmd });
  menu(anchor, [
    { title: 'Window layout' },
    L('Full screen', 'full', 'full'),
    L('Maximized', 'window', 'max'),
    L('Centered', 'window', 'center'),
    '-',
    L('Left half', 'snapL', 'left'),
    L('Right half', 'snapR', 'right'),
    L('Top half', 'layout', 'top'),
    L('Bottom half', 'layout', 'bottom'),
    '-',
    L('Top-left quarter', 'layout', 'tl'),
    L('Top-right quarter', 'layout', 'tr'),
    L('Bottom-left quarter', 'layout', 'bl'),
    L('Bottom-right quarter', 'layout', 'br'),
    '-',
    L('Compact widget', 'compact', 'compact'),
    { label: 'Always on top', icon: 'pin', checked: host.topmost, onClick: () => host.send('topmost', !host.topmost) },
    { label: 'Open in browser', icon: 'external', onClick: () => host.send('openExternal', location.origin + '/' + location.hash) },
  ], { align: 'right' });
}

// ------------------------------------------------------------------ banners
function banner(kind, ic, content, actions = [], key) {
  return h('div', { class: `banner ${kind}` }, icon(ic, 20), h('div', { class: 'grow' }, content), ...actions,
    key ? h('button', { class: 'btn ghost sm icon', title: 'Dismiss', onclick: () => { dismissed.add(key); tabStore.set('fp.dismissed', JSON.stringify([...dismissed])); updateBanners(); } }, icon('x', 14)) : null);
}
let lastBannerKey = '';
function updateBanners() {
  const t = S.tick, st = S.status;
  const list = [];
  if (!S.connected) {
    list.push(banner('crit', 'alert', [h('b', null, 'Service not reachable. '), 'Reconnecting… If it does not come back, start the FanPilot service.'],
      host.available ? [h('button', { class: 'btn sm', onclick: () => host.send('startService') }, 'Start service')] : []));
  }
  if (S.connected && S.stale) list.push(banner('warn', 'alert', [h('b', null, 'No new readings. '), `The values shown are from ${new Date(S.heardAt).toLocaleTimeString()}. FanPilot may be waiting for a device that doesn't answer.`]));
  if (S.connected && t && !t.ready && !current?.pending) list.push(banner(/^Error/.test(t.status) ? 'crit' : 'info', 'info', [h('b', null, 'No readings right now. '), t.status]));
  if (t?.safety?.active) list.push(banner('crit', 'shield', [h('b', null, 'Safety override. '), t.safety.reason + ' — managed fans are at 100%.']));
  for (const a of t?.alerts || []) list.push(banner(a.level === 'critical' ? 'crit' : 'warn', 'temp', [h('b', null, a.name + ': '), a.message]));
  if (t?.job?.state === 'running') {
    const j = t.job;
    const which = j.batchTotal ? ` — fan ${j.batchIndex} of ${j.batchTotal}` : '';
    list.push(banner('info', 'fan', [h('b', null, `${j.kind === 'identify' ? 'Identifying' : 'Calibrating'} ${j.controlName}${which}. `), `${j.message || ''} (step ${j.step + 1} of ${j.totalSteps}, ${Math.round(j.percent)}%${j.rpm != null ? `, ${Math.round(j.rpm)} RPM` : ''})`],
      [h('button', { class: 'btn sm', onclick: () => guard(api.post('/api/jobs/cancel'), 'Cancelled') }, j.batchTotal ? 'Cancel all' : 'Cancel')]));
  }
  if (t?.boostUntil) list.push(banner('warn', 'wind', [h('b', null, 'Boost. '), `All fans at 100% until ${new Date(t.boostUntil).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}.`],
    [h('button', { class: 'btn sm', onclick: () => guard(api.post('/api/boost', { minutes: 0 }), 'Boost off') }, 'Stop')]));
  if (S.config && !S.config.controlEnabled) list.push(banner('info', 'pause', [h('b', null, 'Fan control paused. '), t?.boostUntil ? 'Fans return to BIOS control when Boost ends.' : 'Every fan is on BIOS control.'],
    [h('button', { class: 'btn sm', onclick: () => guard(api.post('/api/control/enabled', { enabled: true }), 'Fan control resumed') }, 'Resume')]));
  const managed = t?.controls?.some(c => !['bios', 'paused'].includes(c.state));
  if (st?.conflicts?.length && managed && S.config?.warnOtherFanApps && !dismissed.has('conflict')) {
    list.push(banner('warn', 'alert', [h('b', null, `${st.conflicts.join(', ')} ${st.conflicts.length > 1 ? 'are' : 'is'} also running. `),
      `If two apps write to the same fan they fight over it. ${keepCoolOn() ? 'Leave shared fans out of Keep Cool (⋯ on the fan)' : 'Keep shared fans on BIOS mode here'}, or close the other app. `,
      h('span', { class: 'hint' }, 'You can turn this warning off in ', h('a', { href: '#/settings?show=fan-apps' }, 'Settings'), '.')], [], 'conflict'));
  }
  if (st?.readOnly && !dismissed.has('readonly')) list.push(banner('info', 'info', [h('b', null, 'View only. '), 'Fans and settings can only be changed on the PC that FanPilot runs on.'], [], 'readonly'));
  if (st && !st.elevated && !dismissed.has('elev')) list.push(banner('warn', 'shield', [h('b', null, 'Limited access. '), 'The service is not running as administrator, so motherboard sensors and fan control are unavailable. Install it with FanPilot-Setup.exe.'], [], 'elev'));
  if (st && st.elevated && !st.pawnIO && !dismissed.has('pawn')) list.push(banner('warn', 'info', [h('b', null, 'PawnIO driver not found. '), 'The CPU temperature, motherboard sensors and fan headers need it. Run FanPilot-Setup.exe or install PawnIO from pawnio.eu.'], [], 'pawn'));

  // Values change every second. Only their text is replaced then, so that a click on a button is never lost.
  const key = list.map(b => b.className + b.querySelector('svg').innerHTML + [...b.querySelectorAll('button')].map(x => x.textContent || x.title).join()).join('|');
  if (key === lastBannerKey) {
    list.forEach((b, i) => {
      const was = banners.children[i].querySelector('.grow'), now = b.querySelector('.grow');
      if (was.textContent !== now.textContent) was.replaceWith(now);
    });
    return;
  }
  lastBannerKey = key;
  clear(banners).append(...list);
}

// ------------------------------------------------------------------ page lifecycle
function mountPage() {
  const { name, params } = route();
  if (current && currentName === name && current.params?.(params)) return; // page handles param change in place
  closePopover();
  closeDialog();
  current?.unmount?.();
  currentName = name;
  current = PAGES[name];
  document.documentElement.classList.remove('compact-boot'); // only for the first paint
  document.body.classList.toggle('compact', name === 'compact');
  clear(pageEl);
  pageEl.scrollTop = 0;
  const inner = h('div', { class: 'page-inner' });
  pageEl.append(inner);
  if (!ready()) {
    inner.append(h('div', { class: 'card empty', style: { marginTop: '10vh' } }, icon('fan', 36, 'spin-slow'), h('b', null, 'Connecting to FanPilot…'), h('div', { id: 'bootStatus' }, S.tick?.status || 'Waiting for the service')));
    current = { title: PAGES[name].title, pending: true };
  } else {
    current.mount(inner, params);
  }
  updateTopbar();
  updateRail();
}

/** Settings and the event log work without readings: when a device can't be opened, that is where to turn it off and to see why. */
function ready() { return S.config && S.meta && (S.tick?.ready || (S.tick && ['settings', 'alerts'].includes(currentName))); }

on('tick', t => {
  if (current?.pending) {
    const bs = document.getElementById('bootStatus');
    if (bs) bs.textContent = t.status;
    if (ready()) mountPage();
    return;
  }
  current?.tick?.(t);
  updateRail();
  updateTopbar();
  updateBanners();
});
on('config', () => {
  if (current?.pending && ready()) { mountPage(); return; }
  current?.config?.();
  updateTopbar();
  updateUpdate();
  updateRail();
  updateBanners();
});
on('meta', () => { if (!current?.pending) current?.meta?.(); });
on('conn', ok => { updateBanners(); updateRail(); if (ok) loadStatus(); });
on('status', () => { updateBanners(); updateUpdate(); updateRail(); });
on('update', updateUpdate);
on('host', () => current?.host?.());

addEventListener('hashchange', () => {
  document.activeElement?.blur?.(); // saves what was typed, as a click elsewhere does
  mountPage();
});
// Escape closes one thing at a time. Dialogs and menus are gone by the time the handler below runs, so look first.
let overlay = false;
addEventListener('keydown', () => { overlay = !!document.querySelector('.dialog,.popover'); }, true);
addEventListener('keydown', e => {
  if (e.key === 'F11') { e.preventDefault(); layout('full'); }
  else if (e.key === 'Escape' && !overlay && host.available && host.layout === 'full') layout('restore');
  else if (e.altKey && /^Digit[1-6]$/.test(e.code) && !document.querySelector('.dialog')) { e.preventDefault(); go(NAV[+e.code[5] - 1][0]); } // not the number pad: Alt+0176 types a °
});

// ------------------------------------------------------------------ boot
buildRail();
buildTopbar();
mountPage();
connect();
loadConfig().catch(() => {});
loadStatus();
setInterval(loadStatus, 30000);
setInterval(() => { updateTopbar(); }, 1000);
