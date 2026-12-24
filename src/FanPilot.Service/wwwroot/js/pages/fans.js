import { S, api, value, maxOf, fmt, sensorName, sensorLabel, hwShort, toU, fromU, tUnit, deltaToU, deltaFromU, debounce, activeProfile, keepCoolOn, controlName, clamp, uid, go } from '../core.js';
import { h, icon, clear, seg, toggle, selectEl, numInput, range, field, menu, toast, guard, confirmDialog, promptDialog, sensorPicker, FAN_ISSUES, fanState, fanBadge, wire } from '../ui.js';
import { CurveEditor, xyMini } from '../charts.js';

const PRESETS = {
  Silent: [[30, 20], [50, 25], [65, 40], [75, 60], [85, 100]],
  Balanced: [[30, 25], [50, 35], [65, 55], [75, 75], [85, 100]],
  Performance: [[30, 35], [45, 50], [60, 70], [70, 85], [80, 100]],
  'Full speed': [[20, 100], [100, 100]],
};
const TYPES = [
  { value: 'graph', label: 'Graph', icon: 'graph', hint: 'Draw any shape: drag points, double-click to add, right-click to remove.' },
  { value: 'linear', label: 'Linear', icon: 'linear', hint: 'A straight ramp between two temperatures.' },
  { value: 'target', label: 'Target range', icon: 'target', hint: 'Keeps the temperature inside a range with the least fan speed — FanPilot finds the speed for you.' },
  { value: 'trigger', label: 'Trigger', icon: 'steps', hint: 'Two speeds: idle and load. Switches up at the load temperature and back down at the idle temperature.' },
  { value: 'flat', label: 'Fixed', icon: 'flat', hint: 'Always the same speed.' },
  { value: 'mix', label: 'Mix', icon: 'mix', hint: 'Combines other curves, e.g. the higher of CPU and GPU.' },
];
const MODE_OPTS = [
  { value: 'default', label: 'BIOS', title: 'The motherboard or graphics-card firmware controls this fan. FanPilot only reads it.' },
  { value: 'manual', label: 'Manual', title: 'A fixed speed you set' },
  { value: 'curve', label: 'Curve', title: 'Follows a temperature curve' },
];
const DEF = { mode: 'default', manualPercent: 50, curveId: null, minPercent: 0, maxPercent: 100, offset: 0, zeroRpmBelow: 0, startBoostPercent: 0, stepUpPerSec: 10, stepDownPerSec: 4 };

const clone = o => JSON.parse(JSON.stringify(o));
let root, prof = null, lastSaved = '', editSeq = 0, savedSeq = 0, selCurve = localStorage.getItem('fp.curve'), ctlKey = '';
let coolCard, switches = {}, ctlGrid, curvesCard, editor = null, curveLive = null, chipRefs = new Map();
const ctlRefs = new Map(), sensorRefs = new Map();

// ------------------------------------------------------------------ persistence
const save = debounce(async () => {
  if (!prof) return;
  const seq = editSeq;
  const body = clone(prof);
  lastSaved = JSON.stringify(body);
  try { await api.put(`/api/profiles/${encodeURIComponent(prof.id)}`, body); }
  catch (e) { toast(e.message, 'err', 5000); lastSaved = ''; savedSeq = editSeq; reload(true); return; }
  savedSeq = Math.max(savedSeq, seq);
}, 350);
function changed() { editSeq++; save(); }
function reload(force) {
  const server = activeProfile();
  if (!server) return;
  if (!force && prof && server.id === prof.id) {
    if (editSeq !== savedSeq) return;                 // local edits not yet saved
    if (JSON.stringify(server) === lastSaved) return;  // echo of our own save
  }
  prof = clone(server);
  lastSaved = JSON.stringify(server);
  render();
}

const def = id => prof.controls.find(c => c.controlId === id);
function ensureDef(id) {
  let d = def(id);
  if (!d) { d = { controlId: id, ...DEF }; prof.controls.push(d); }
  return d;
}
const curveById = id => prof.curves.find(c => c.id === id);
const usersOf = curveId => S.tick.controls.filter(c => def(c.id)?.mode === 'curve' && def(c.id)?.curveId === curveId);

// ------------------------------------------------------------------ header
function header() {
  const c = S.config;
  const profMenu = e => menu(e.currentTarget, [
    { title: 'Profiles' },
    ...c.profiles.map(p => ({ label: p.name, checked: p.id === c.activeProfileId, onClick: () => guard(api.post(`/api/profiles/${p.id}/activate`), `Switched to ${p.name}`) })),
    '-',
    { label: 'New profile…', icon: 'plus', onClick: newProfile },
    { label: 'Duplicate this profile…', icon: 'copy', onClick: dupProfile },
    { label: 'Rename…', icon: 'edit', onClick: renameProfile },
    { label: 'Delete this profile', icon: 'trash', danger: true, disabled: c.profiles.length < 2, onClick: deleteProfile },
  ]);
  return h('div', { class: 'card' },
    h('div', { class: 'row wrap', style: { gap: '18px' } },
      h('div', { class: 'grow', style: { minWidth: '240px' } },
        h('div', { class: 'label-sm' }, 'Active profile'),
        h('div', { class: 'row', style: { marginTop: '4px' } },
          h('b', { style: { fontSize: '18px' } }, prof.name),
          h('button', { class: 'btn sm', onclick: profMenu }, 'Profiles', icon('chevron', 14)))),
      h('div', { class: 'row', style: { gap: '10px' } },
        switches.cool = toggle(keepCoolOn(), v => guard(api.post('/api/control/keep-cool', { enabled: v }), v ? 'Keep Cool on' : 'Keep Cool off'), 'Keep Cool', 'FanPilot sets every fan it can control: as quiet as possible while parts stay just below moderate'),
        switches.control = toggle(c.controlEnabled, v => guard(api.post('/api/control/enabled', { enabled: v }), v ? 'Fan control on' : 'Fan control paused — all fans on BIOS'), 'Fan control', 'Pause hands every fan back to the BIOS'),
        h('button', { class: 'btn', title: 'Spin each fan up in turn to see which fan is which and pair it with its RPM sensor', onclick: () => runAll('identify') }, icon('search', 15), 'Identify all'),
        h('button', { class: 'btn', title: 'Measure where every fan stops and starts, one at a time', onclick: () => runAll('calibrate') }, icon('target', 15), 'Calibrate all'),
        h('button', { class: 'btn', title: 'Hand every fan in this profile back to the BIOS', onclick: allBios }, icon('refresh', 15), 'All to BIOS'))),
    h('div', { class: 'hint', style: { marginTop: '10px' } },
      'Fans you leave on ', h('b', null, 'BIOS'), ' are never touched unless Keep Cool is on — handy when another app (Armoury Crate, iCUE, FanControl) owns them. Safety: managed fans go to 100% if the CPU reaches ',
      `${Math.round(toU(c.safety.cpuCritical))}°${tUnit()} or the GPU ${Math.round(toU(c.safety.gpuCritical))}°${tUnit()}.`));
}
async function newProfile() {
  const name = await promptDialog({ title: 'New profile', label: 'Name', value: 'Quiet', confirm: 'Create' });
  if (!name) return;
  const r = await guard(api.post('/api/profiles', { name }));
  await guard(api.post(`/api/profiles/${r.id}/activate`), `Created ${name}`);
}
async function dupProfile() {
  const name = await promptDialog({ title: 'Duplicate profile', label: 'Name', value: prof.name + ' copy', confirm: 'Duplicate' });
  if (!name) return;
  const r = await guard(api.post('/api/profiles', { name, copyFrom: prof.id }));
  await guard(api.post(`/api/profiles/${r.id}/activate`), `Created ${name}`);
}
async function renameProfile() {
  const name = await promptDialog({ title: 'Rename profile', label: 'Name', value: prof.name });
  if (!name) return;
  prof.name = name.trim();
  changed();
  render();
}
async function deleteProfile() {
  if (!await confirmDialog({ title: `Delete “${prof.name}”?`, message: 'Its fan settings and curves are removed. Another profile becomes active.', confirm: 'Delete', danger: true })) return;
  const other = S.config.profiles.find(p => p.id !== prof.id);
  await guard(api.post(`/api/profiles/${other.id}/activate`));
  await guard(api.del(`/api/profiles/${prof.id}`), 'Profile deleted');
}
async function runAll(kind) {
  const n = S.tick?.controls?.length || 0;
  if (!n) { toast('No controllable fans were found.', 'err'); return; }
  if (S.tick?.job?.state === 'running') { toast('A fan test is already running. Cancel it from the banner first.', 'err'); return; }
  const mins = kind === 'identify' ? Math.max(1, Math.round(n * 17 / 60)) : Math.max(2, Math.round(n * 2.2));
  const conflicts = S.status?.conflicts || [];
  const message = h('div', { class: 'stack', style: { gap: '8px' } },
    h('div', null, kind === 'identify'
      ? `Each of the ${n} fan outputs runs at 100% and then 20%, one at a time, and is paired with the RPM sensor that follows it. Watch or listen to see which fan is which: the banner names the one being tested. Takes about ${mins} minute${mins === 1 ? '' : 's'}.`
      : `Each of the ${n} fan outputs steps from 100% down to 0% and back up, one at a time, to find where it stops and starts. Outputs without a confirmed RPM sensor are identified first, and empty headers are skipped after a few seconds. Takes up to ${mins} minutes.`),
    h('div', null, 'Other fans keep their current setting. The test stops by itself if the CPU or GPU gets hot, and you can cancel it from the banner at any time.'),
    conflicts.length ? h('div', { class: 'banner warn', style: { color: 'var(--text)' } }, icon('alert', 18),
      h('div', { class: 'grow' }, h('b', null, `${conflicts.join(', ')} ${conflicts.length > 1 ? 'are' : 'is'} running. `),
        'If it controls the same fans, it will fight the test and the readings will be off. Close it, or set those fans to default in it, first.')) : null);
  if (!await confirmDialog({ title: kind === 'identify' ? `Identify all ${n} fans?` : `Calibrate all ${n} fans?`, message, confirm: 'Start' })) return;
  guard(api.post(`/api/jobs/${kind}`, { all: true }), 'Started — progress is shown in the banner');
}
async function allBios() {
  if (!await confirmDialog({ title: 'Hand all fans back to the BIOS?', message: 'Every fan in this profile is set to BIOS mode. Your curves are kept.', confirm: 'All to BIOS' })) return;
  prof.controls.forEach(d => { d.mode = 'default'; });
  changed();
  render();
}

// ------------------------------------------------------------------ control cards
const ownedFans = () => new Set(S.tick.controls.map(c => c.pairedFanId).filter(Boolean));
/** Spinning fans that no output controls and that aren't linked to one. */
function loneFans() {
  const known = ownedFans();
  for (const c of S.tick.controls) for (const id of c.followerFanIds) known.add(id);
  return S.sensors.filter(s => s.type === 'Fan' && !known.has(s.id) && (maxOf(s.id) || 0) > 0).map(s => s.id);
}
/** Changes when the cards must be rebuilt: outputs, names, pairing, links or calibration. */
const gridKey = () => JSON.stringify([
  S.tick.controls.map(c => [c.id, controlName(c), c.pairedFanId, c.pairGuessed, c.followerFanIds.map(id => [id, sensorLabel(id)]), S.config.controlMeta?.[c.id]?.calibratedAt]),
  loneFans().map(id => [id, sensorLabel(id)]),
]);

/** A fan FanPilot can only read: one that follows `parent`, or one with no known output. */
function readOnlyCard(id, parent) {
  const r = { rpm: h('span'), glyph: h('div', { class: 'fan-glyph' }, icon('fan', 18)) };
  const more = e => menu(e.currentTarget, [
    { label: 'RPM history', icon: 'history', onClick: () => go('history', { ids: id, range: '6h' }) },
    parent ? { label: `Unlink from ${controlName(parent)}`, icon: 'x', onClick: () => guard(api.put('/api/config/control-meta', { id: parent.id, followerFanIds: parent.followerFanIds.filter(f => f !== id) }), 'Unlinked') } : null,
  ], { align: 'right' });
  sensorRefs.set(id, r);
  return h('div', { class: 'card ctl readonly' },
    h('div', { class: 'ctl-top' }, r.glyph,
      h('div', { class: 'grow', style: { minWidth: 0 } },
        h('div', { class: 'ellipsis', style: { fontWeight: 600 } }, sensorLabel(id)),
        h('div', { class: 'ctl-hw ellipsis' }, hwShort(S.byId.get(id)?.hardwareName))),
      h('span', { class: 'badge' }, parent ? 'Linked' : 'Read only'),
      h('button', { class: 'btn ghost sm icon', title: 'More', onclick: more }, icon('more', 16))),
    h('div', { class: 'ctl-big' }, h('div', null, h('div', { class: 'v' }, r.rpm, h('small', null, 'RPM')), h('div', { class: 'lbl' }, 'Speed'))),
    h('div', { class: 'hint' }, parent
      ? `Follows ${controlName(parent)}. It has no control of its own: change ${controlName(parent)} and both change.`
      : "FanPilot can read this fan but not control it. If it's wired to another fan, run Identify on that fan to link the two."));
}
function controlCard(c) {
  const d = def(c.id) || { controlId: c.id, ...DEF };
  const meta = S.config.controlMeta?.[c.id] || {};
  const r = {
    rpm: h('span'), duty: h('span'), target: h('span'), badge: h('span'), live: h('span', { class: 'hint' }), note: h('div', { class: 'ctl-note', hidden: true }),
    glyph: h('div', { class: 'fan-glyph' }, icon('fan', 18)),
  };
  const rename = async () => {
    const name = await promptDialog({ title: 'Rename fan', label: `${c.sensorName} · ${c.hardwareName}`, value: controlName(c), placeholder: c.sensorName });
    if (name == null) return;
    guard(api.put('/api/config/control-meta', { id: c.id, name }), 'Renamed');
  };
  const pair = e => sensorPicker(e.currentTarget, {
    multi: false, title: 'Which RPM sensor belongs to this fan?', selected: c.pairedFanId ? [c.pairedFanId] : [],
    filter: s => s.type === 'Fan',
    onChange: ids => guard(api.put('/api/config/control-meta', { id: c.id, pairedFanId: ids[0] }), 'Paired'),
  });
  const job = async kind => {
    const msg = kind === 'identify'
      ? 'FanPilot runs this output at 100%, then 20%, and watches which RPM sensor follows. Other fans that follow it are linked to it. Takes about 20 seconds.'
      : 'FanPilot steps this fan from 100% down to 0% and back up to find where it stops and starts. Takes about 2 minutes. The test stops if anything gets hot.';
    if (!await confirmDialog({ title: `${kind === 'identify' ? 'Identify' : 'Calibrate'} ${controlName(c)}?`, message: msg, confirm: 'Start' })) return;
    guard(api.post(`/api/jobs/${kind}`, { controlId: c.id }), 'Started');
  };
  const linkable = s => s.type === 'Fan' && !ownedFans().has(s.id);
  const link = () => {
    let ids = null;
    sensorPicker(card.querySelector('.ctl-name'), {
      title: 'Which fans follow this one?', selected: c.followerFanIds, filter: linkable,
      onChange: x => { ids = x; },
      onClose: () => { if (ids) guard(api.put('/api/config/control-meta', { id: c.id, followerFanIds: ids }), 'Links saved'); },
    });
  };
  const more = e => menu(e.currentTarget, [
    { label: 'Rename…', icon: 'edit', onClick: rename },
    { label: 'Identify RPM sensor', icon: 'search', onClick: () => job('identify') },
    { label: 'Choose RPM sensor…', icon: 'fan', onClick: () => pair({ currentTarget: card.querySelector('.ctl-name') }) },
    c.pairedFanId && !c.pairGuessed ? { label: 'Clear pairing', icon: 'x', onClick: () => guard(api.put('/api/config/control-meta', { id: c.id, clearPair: true }), 'Pairing cleared') } : null,
    keepCoolOn() || meta.coolExclude ? { label: 'Use in Keep Cool', icon: 'snow', checked: !meta.coolExclude, onClick: () => guard(api.put('/api/config/control-meta', { id: c.id, coolExclude: !meta.coolExclude }), meta.coolExclude ? 'Keep Cool can use this fan' : 'Left out of Keep Cool') } : null,
    S.sensors.some(linkable) ? { label: 'Choose linked fans…', icon: 'link', onClick: link } : null,
    { label: 'Calibrate (find stop/start speed)', icon: 'target', disabled: r.calibrate.disabled, onClick: () => job('calibrate') },
    '-',
    c.pairedFanId ? { label: 'RPM history', icon: 'history', onClick: () => go('history', { ids: [c.pairedFanId, c.id].join(','), range: '6h' }) } : null,
  ], { align: 'right' });

  // body by mode
  const body = h('div', { class: 'stack', style: { gap: '10px' } });
  const renderBody = () => {
    clear(body);
    const dd = def(c.id) || d;
    if (dd.mode === 'manual') {
      const lbl = h('b', { class: 'num', style: { minWidth: '44px', textAlign: 'right' } }, Math.round(dd.manualPercent) + '%');
      body.append(h('div', { class: 'row' },
        range({ value: dd.manualPercent, min: 0, max: 100, label: 'fan speed', onInput: v => { lbl.textContent = v + '%'; }, onChange: v => { ensureDef(c.id).manualPercent = v; changed(); } }), lbl));
      if (c.hwMin > 0) body.append(h('div', { class: 'hint' }, `This output cannot go below ${c.hwMin}% (hardware limit).`));
    } else if (dd.mode === 'curve') {
      const opts = prof.curves.map(cv => ({ value: cv.id, label: cv.name }));
      if (!opts.length) body.append(h('div', { class: 'hint' }, 'No curves yet — create one below.'));
      else {
        body.append(h('div', { class: 'row' },
          selectEl(opts, dd.curveId, v => { ensureDef(c.id).curveId = v; changed(); renderCurves(); }, 'grow'),
          h('button', { class: 'btn icon', title: 'Edit this curve', onclick: () => { selCurve = dd.curveId; renderCurves(); curvesCard.scrollIntoView({ behavior: 'smooth', block: 'start' }); } }, icon('edit', 16))),
          r.live);
      }
    } else {
      body.append(h('div', { class: 'hint' }, 'Controlled by the firmware. Switch to Manual or Curve to let FanPilot drive it.'));
    }
  };
  renderBody();

  const tuneField = (label, key, opts) => field(label, numInput({ value: d[key], suffix: opts.suffix, min: opts.min, max: opts.max, step: opts.step || 1, onChange: v => { ensureDef(c.id)[key] = v; changed(); } }), opts.hint);
  const tuning = h('details', null, h('summary', null, icon('chevron', 14), 'Tuning'),
    h('div', { class: 'fields' },
      tuneField('Minimum', 'minPercent', { suffix: '%', min: 0, max: 100 }),
      tuneField('Maximum', 'maxPercent', { suffix: '%', min: 0, max: 100 }),
      tuneField('Offset', 'offset', { suffix: '%', min: -50, max: 50 }),
      tuneField('Stop below', 'zeroRpmBelow', { suffix: '%', min: 0, max: 60, hint: '0 = never stop' }),
      tuneField('Start kick', 'startBoostPercent', { suffix: '%', min: 0, max: 100, hint: 'Brief burst to spin up' }),
      tuneField('Ramp up', 'stepUpPerSec', { suffix: '%/s', min: 0, max: 100, hint: '0 = instant' }),
      tuneField('Ramp down', 'stepDownPerSec', { suffix: '%/s', min: 0, max: 100 })));

  let calib = null;
  if (meta.calibration?.length) {
    const cv = h('canvas', { style: { width: '100%', height: '110px', display: 'block' } });
    calib = h('details', null, h('summary', null, icon('chevron', 14), 'Calibration'),
      h('div', { class: 'hint', style: { margin: '8px 0' } },
        `Stops below ${meta.stopPercent ?? '—'}% · starts at ${meta.startPercent ?? '—'}% · max ${Math.round(Math.max(...meta.calibration.map(p => p.rpm))).toLocaleString()} RPM`), cv);
    calib.addEventListener('toggle', () => xyMini(cv, meta.calibration.map(p => ({ x: p.percent, y: p.rpm })), { yFmt: v => Math.round(v) }));
  }

  const pairLabel = c.pairedFanId ? sensorName(c.pairedFanId) + (c.pairGuessed ? ' (guessed)' : '') : 'Not paired';
  const card = h('div', { class: `card ctl${d.mode !== 'default' ? ' managed' : ''}` },
    h('div', { class: 'ctl-top' }, r.glyph,
      h('div', { class: 'grow', style: { minWidth: 0 } },
        h('div', { class: 'ctl-name ellipsis', title: 'Click to rename', onclick: rename }, controlName(c)),
        h('div', { class: 'ctl-hw ellipsis' }, controlName(c) === c.sensorName ? hwShort(c.hardwareName) : `${c.sensorName} · ${hwShort(c.hardwareName)}`)),
      r.badge,
      h('button', { class: 'btn ghost sm icon', title: 'More', onclick: more }, icon('more', 16))),
    h('div', { class: 'ctl-big' },
      h('div', null, h('div', { class: 'v' }, r.rpm, h('small', null, 'RPM')), h('div', { class: 'lbl' }, 'Speed')),
      h('div', null, h('div', { class: 'v' }, r.duty, h('small', null, '%')), h('div', { class: 'lbl' }, 'Duty')),
      r.targetBox = h('div', null, h('div', { class: 'v' }, r.target, h('small', null, '%')), h('div', { class: 'lbl' }, 'Target'))),
    r.cool = h('div', { class: 'hint', hidden: true }, COOL_HINT),
    r.modes = h('div', { class: 'stack', style: { gap: '12px' } }, seg(MODE_OPTS, d.mode, m => {
      const dd = ensureDef(c.id);
      dd.mode = m;
      if (m === 'curve' && !curveById(dd.curveId)) dd.curveId = prof.curves[0]?.id ?? null;
      changed();
      card.classList.toggle('managed', m !== 'default');
      renderBody();
      renderCurves();
    }, 'accent'), r.note, body),
    tuning, calib,
    h('div', { class: 'ctl-foot' },
      h('span', { class: 'hint grow ellipsis', title: 'RPM sensor paired with this output' }, icon('fan', 12), ' ', pairLabel),
      !c.pairedFanId || c.pairGuessed ? h('button', { class: 'btn sm', onclick: () => job('identify') }, 'Identify') : null,
      r.calibrate = h('button', { class: 'btn sm', onclick: () => job('calibrate') }, 'Calibrate')));
  ctlRefs.set(c.id, r);
  return card;
}

function renderControls() {
  clear(ctlGrid);
  ctlRefs.clear();
  sensorRefs.clear();
  const controls = S.tick.controls;
  ctlKey = gridKey();
  if (!controls.length) {
    ctlGrid.append(h('div', { class: 'card empty', style: { gridColumn: '1 / -1' } }, icon('fan', 32), h('b', null, 'No controllable fans found'),
      h('div', { class: 'small' }, 'Motherboard fan headers need the service running as administrator with the PawnIO driver installed. GPU fans need a supported NVIDIA or AMD card.')));
  }
  for (const c of controls) {
    const card = controlCard(c);
    ctlGrid.append(!c.followerFanIds.length ? card : h('div', { class: 'ctl-link' }, card,
      h('div', { class: 'follows' }, c.followerFanIds.map(id => h('div', { class: 'follow' }, wire(), readOnlyCard(id, c))))));
  }
  for (const id of loneFans()) ctlGrid.append(readOnlyCard(id, null));
}
function spin(glyph, rpm) {
  const spinning = (rpm || 0) > 50;
  glyph.style.setProperty('--spin', (rpm ? clamp(900 / rpm, 0.18, 2.5) : 1.2) + 's');
  glyph.style.setProperty('--play', spinning ? 'running' : 'paused');
  glyph.closest('.ctl').classList.toggle('on', spinning);
}

function updateControls() {
  for (const c of S.tick.controls) {
    const r = ctlRefs.get(c.id);
    if (!r) continue;
    r.rpm.textContent = c.rpm == null || c.issue === 'no-rpm' ? '—' : Math.round(c.rpm).toLocaleString();
    r.duty.textContent = c.percent == null ? '—' : Math.round(c.percent);
    r.target.textContent = c.target == null ? '' : Math.round(c.target);
    if (r.targetBox) r.targetBox.hidden = c.target == null || c.state === 'bios';
    const st = fanState(c);
    if (r.badge.dataset.s !== st) {
      r.badge.dataset.s = st;
      clear(r.badge).append(fanBadge(st));
    }
    const issue = c.issue || '';
    if ((r.note.dataset.s || '') !== issue) {
      r.note.dataset.s = issue;
      r.note.textContent = FAN_ISSUES[issue]?.text || '';
      r.note.hidden = !issue;
      r.calibrate.disabled = issue === 'no-rpm';
      r.calibrate.title = issue === 'no-rpm' ? 'Calibration needs a speed reading. Run Identify to check this output again.' : '';
    }
    spin(r.glyph, c.rpm);
    // Boost, safety and tests take over for a while; keep the card as it is until a lasting state returns.
    if (['cool', 'bios', 'paused', 'manual', 'curve'].includes(c.state)) {
      r.cool.hidden = c.state !== 'cool';
      r.modes.hidden = c.state === 'cool';
      const text = c.target == null ? 'The graphics card is cool, so it runs this fan itself and can stop it. Keep Cool takes over when the card warms up.' : COOL_HINT;
      if (r.cool.textContent !== text) r.cool.textContent = text;
    }
    const d = def(c.id);
    if (d?.mode === 'curve') {
      const lv = S.tick.curves?.[d.curveId];
      r.live.textContent = !lv ? '' : lv.sensorLost ? 'Sensor lost — running at the fail-safe speed' : lv.temp != null
        ? `Curve says ${Math.round(lv.output)}% at ${Math.round(toU(lv.temp))}°${tUnit()}` : `Curve says ${Math.round(lv.output ?? 0)}%`;
    }
  }
  for (const [id, r] of sensorRefs) {
    const rpm = value(id);
    r.rpm.textContent = rpm == null ? '—' : Math.round(rpm).toLocaleString();
    spin(r.glyph, rpm);
  }
}

// ------------------------------------------------------------------ Keep Cool
const COOL_HINT = 'Keep Cool sets this fan. Turn it off to use BIOS, Manual or Curve again. The minimum and maximum under Tuning still apply.';
function updateCool() {
  const k = keepCoolOn() ? S.tick.keepCool : null;
  coolCard.hidden = !k;
  if (!k) return;
  const deg = v => `${Math.round(toU(v))}°`;
  const line = p => {
    const zone = `${deg(p.from)}–${deg(p.to)}`;
    if (p.temp < p.from) return `cooler than its ${zone} target, so its fans stay slow`;
    if (p.temp < p.to) return `inside its ${zone} target`;
    return p.atFullSpeed != null && p.temp - p.atFullSpeed < 3
      ? `above its ${zone} target, but even full speed would only reach about ${deg(p.atFullSpeed)}`
      : `above its ${zone} target, so its fans are speeding up`;
  };
  const rows = k.parts.map(p => [p.name, deg(p.temp), line(p)]);
  const foot = !k.fans ? 'No fan to control yet: Keep Cool only uses fans whose speed it can read. Run Identify all to find them.'
    : k.testing ? `Testing how much ${k.testing} matters by changing its speed for a few minutes.`
    : `Setting ${k.fans} fan${k.fans === 1 ? '' : 's'}. Now and then it changes one for a few minutes to learn how much that fan matters.`;
  const key = JSON.stringify([rows, foot, k.resting]);
  if (coolCard.dataset.key === key) return;
  coolCard.dataset.key = key;
  clear(coolCard).append(h('div', { class: 'card-h' }, icon('snow', 16), h('h2', null, 'Keep Cool'), h('span', { class: 'sub' }, 'As quiet as possible with each part in the top third of its cool range')),
    h('div', { class: 'cool-rows' }, rows.map(([name, temp, text]) => [h('b', null, name), h('b', { class: 'num' }, temp), h('span', { class: 'muted' }, text)])),
    h('div', { class: 'hint', style: { marginTop: '10px' } }, foot, k.resting ? ' The graphics card is cool, so it runs its own fans and can stop them.' : null));
}

// ------------------------------------------------------------------ curves
function newCurve(type) {
  const p = S.picks;
  const c = {
    id: uid(), name: { graph: 'New curve', linear: 'Linear', target: 'Target range', trigger: 'Trigger', flat: 'Fixed', mix: 'Mix' }[type],
    type, sensors: type === 'flat' || type === 'mix' ? [] : [p.cpuTemp].filter(Boolean), sensorAgg: 'max',
    hysteresis: 2, responseTimeSec: 2, points: PRESETS.Balanced.map(([t, pp]) => ({ t, p: pp })),
    minTemp: 40, maxTemp: 80, minPercent: 25, maxPercent: 100, percent: 50,
    idleTemp: 50, loadTemp: 70, idlePercent: 30, loadPercent: 80,
    targetLow: 60, targetHigh: 70, aggressiveness: 5,
    curveIds: type === 'mix' ? prof.curves.filter(x => x.type !== 'mix').map(x => x.id).slice(0, 2) : [], mixFunc: 'max',
  };
  prof.curves.push(c);
  selCurve = c.id;
  changed();
  renderCurves();
}

function sensorChips(c) {
  const wrap = h('div', { class: 'row wrap' });
  const draw = () => {
    clear(wrap);
    for (const id of c.sensors) {
      wrap.append(h('span', { class: 'chip on', title: S.byId.get(id)?.hardwareName || 'Missing sensor' },
        S.byId.has(id) ? sensorLabel(id) : 'Missing sensor', h('b', { class: 'num' }, fmt('Temperature', value(id))),
        h('span', { class: 'x', title: 'Remove', onclick: () => { c.sensors = c.sensors.filter(x => x !== id); changed(); draw(); } }, icon('x', 12))));
    }
    wrap.append(h('button', { class: 'chip', onclick: e => sensorPicker(e.currentTarget, {
      selected: c.sensors, max: 8, title: 'Temperature sources', filter: s => s.type === 'Temperature',
      onChange: ids => { c.sensors = ids; changed(); },
      onClose: draw,
    }) }, icon('plus', 12), c.sensors.length ? 'Add' : 'Choose sensor'));
    if (c.sensors.length > 1) {
      wrap.append(h('span', { class: 'faint small', style: { marginLeft: '6px' } }, 'use'),
        seg([{ value: 'max', label: 'Hottest' }, { value: 'avg', label: 'Average' }, { value: 'min', label: 'Coolest' }], c.sensorAgg, v => { c.sensorAgg = v; changed(); }));
    }
  };
  draw();
  return wrap;
}

function tempField(label, c, key, hint) {
  return field(label, numInput({ value: +toU(c[key]).toFixed(1), suffix: '°' + tUnit(), step: 1, onChange: v => { c[key] = fromU(v); changed(); preview(c); } }), hint);
}
function pctField(label, c, key, hint) {
  return field(label, numInput({ value: c[key], suffix: '%', min: 0, max: 100, onChange: v => { c[key] = v; changed(); preview(c); } }), hint);
}

function preview(c) {
  if (!editor) return;
  if (c.type === 'graph') editor.set(c.points);
  else if (c.type === 'linear') editor.set([{ t: c.minTemp, p: c.minPercent }, { t: c.maxTemp, p: c.maxPercent }], { readOnly: true });
  else if (c.type === 'flat') editor.set([{ t: 20, p: c.percent }, { t: 100, p: c.percent }], { readOnly: true });
  else if (c.type === 'trigger') editor.set([{ t: c.idleTemp, p: c.idlePercent }, { t: c.loadTemp, p: c.loadPercent }], { readOnly: true, step: true });
  else if (c.type === 'target') editor.set([], { readOnly: true, band: [c.targetLow, c.targetHigh] });
}

function curveBody(c) {
  const typeInfo = TYPES.find(t => t.value === c.type) || TYPES[0];
  const nameInput = h('input', { class: 'input', value: c.name, style: { fontWeight: 600, minWidth: '180px' } });
  nameInput.addEventListener('change', () => { c.name = nameInput.value.trim() || 'Curve'; changed(); const chip = chipRefs.get(c.id); if (chip) chip.name.textContent = c.name; });
  const users = usersOf(c.id);
  const assignMenu = e => menu(e.currentTarget, [
    { title: 'Fans that follow this curve' },
    ...S.tick.controls.map(ctl => {
      const d = def(ctl.id);
      const on = d?.mode === 'curve' && d.curveId === c.id;
      return {
        label: controlName(ctl), checked: on, icon: 'fan',
        onClick: () => { const dd = ensureDef(ctl.id); if (on) dd.mode = 'default'; else { dd.mode = 'curve'; dd.curveId = c.id; } changed(); renderControls(); renderCurves(); },
      };
    }),
  ]);
  const curveMenu = e => menu(e.currentTarget, [
    { label: 'Duplicate', icon: 'copy', onClick: () => { const n = { ...clone(c), id: uid(), name: c.name + ' copy' }; prof.curves.push(n); selCurve = n.id; changed(); renderCurves(); } },
    { label: 'Delete', icon: 'trash', danger: true, onClick: async () => {
      if (users.length && !await confirmDialog({ title: `Delete “${c.name}”?`, message: `${users.map(controlName).join(', ')} use${users.length === 1 ? 's' : ''} it and will go back to BIOS control.`, confirm: 'Delete', danger: true })) return;
      prof.curves = prof.curves.filter(x => x.id !== c.id);
      prof.curves.forEach(x => { if (x.type === 'mix') x.curveIds = x.curveIds.filter(i => i !== c.id); });
      prof.controls.forEach(d => { if (d.curveId === c.id) { d.curveId = null; if (d.mode === 'curve') d.mode = 'default'; } });
      selCurve = null;
      changed();
      render();
    } },
  ], { align: 'right' });

  const el = h('div', { class: 'stack', style: { gap: '14px' } });
  el.append(h('div', { class: 'row wrap' },
    nameInput,
    selectEl(TYPES.map(t => ({ value: t.value, label: t.label })), c.type, v => {
      c.type = v;
      if (v === 'graph' && (!c.points || c.points.length < 2)) c.points = PRESETS.Balanced.map(([t, p]) => ({ t, p }));
      if (v !== 'flat' && v !== 'mix' && !c.sensors.length && S.picks.cpuTemp) c.sensors = [S.picks.cpuTemp];
      changed();
      renderCurves();
    }),
    h('div', { class: 'spacer grow' }),
    h('button', { class: 'btn', onclick: assignMenu }, icon('fan', 15), users.length ? `Used by ${users.length} fan${users.length > 1 ? 's' : ''}` : 'Assign to fans'),
    h('button', { class: 'btn icon', title: 'More', onclick: curveMenu }, icon('more', 16))));
  el.append(h('div', { class: 'hint' }, typeInfo.hint));

  if (c.type !== 'flat' && c.type !== 'mix') el.append(field('Temperature source', sensorChips(c)));

  const editorHost = h('div');
  if (c.type !== 'mix') el.append(editorHost);

  if (c.type === 'graph') {
    el.append(h('div', { class: 'row wrap' }, h('span', { class: 'label-sm' }, 'Presets'),
      h('div', { class: 'presets' }, Object.entries(PRESETS).map(([name, pts]) => h('button', { class: 'btn sm', onclick: () => { c.points = pts.map(([t, p]) => ({ t, p })); changed(); preview(c); } }, name))),
      h('span', { class: 'hint grow', style: { textAlign: 'right', minWidth: '260px' } }, 'Double-click to add a point · right-click or Delete to remove · arrows to nudge')));
  } else if (c.type === 'linear') {
    el.append(h('div', { class: 'fields' }, tempField('From', c, 'minTemp'), pctField('Speed at start', c, 'minPercent'), tempField('To', c, 'maxTemp'), pctField('Speed at end', c, 'maxPercent')));
  } else if (c.type === 'flat') {
    const lbl = h('b', { class: 'num', style: { minWidth: '44px', textAlign: 'right' } }, Math.round(c.percent) + '%');
    el.append(h('div', { class: 'row' }, range({ value: c.percent, label: 'fan speed', onInput: v => { lbl.textContent = v + '%'; c.percent = v; preview(c); }, onChange: () => changed() }), lbl));
  } else if (c.type === 'trigger') {
    el.append(h('div', { class: 'fields' }, tempField('Load above', c, 'loadTemp'), pctField('Load speed', c, 'loadPercent'), tempField('Idle below', c, 'idleTemp'), pctField('Idle speed', c, 'idlePercent')));
  } else if (c.type === 'target') {
    const aggLbl = h('b', { class: 'num' }, c.aggressiveness);
    el.append(h('div', { class: 'fields' }, tempField('Keep above', c, 'targetLow', 'Fans slow down below this'), tempField('Keep below', c, 'targetHigh', 'Fans speed up above this'),
      field('Reaction', h('div', { class: 'row' }, h('span', { class: 'hint' }, 'Gentle'), range({ value: c.aggressiveness, min: 1, max: 10, label: 'reaction', onInput: v => { aggLbl.textContent = v; }, onChange: v => { c.aggressiveness = v; changed(); } }), h('span', { class: 'hint' }, 'Fast'), aggLbl))),
    h('div', { class: 'fields' }, pctField('Lowest speed', c, 'minPercent'), pctField('Highest speed', c, 'maxPercent')));
  } else if (c.type === 'mix') {
    const others = prof.curves.filter(x => x.id !== c.id && x.type !== 'mix');
    el.append(field('Combine', h('div', { class: 'row wrap' }, others.map(o => {
      const on = c.curveIds.includes(o.id);
      return h('button', { class: `chip${on ? ' on' : ''}`, onclick: () => { c.curveIds = on ? c.curveIds.filter(i => i !== o.id) : [...c.curveIds, o.id]; changed(); renderCurves(); } }, on ? icon('check', 12) : icon('plus', 12), o.name);
    }), others.length ? null : h('span', { class: 'hint' }, 'Create other curves first.'))),
    field('Using', seg([{ value: 'max', label: 'Highest' }, { value: 'avg', label: 'Average' }, { value: 'min', label: 'Lowest' }, { value: 'sum', label: 'Sum' }], c.mixFunc, v => { c.mixFunc = v; changed(); })));
  }

  if (c.type !== 'flat' && c.type !== 'mix') {
    el.append(h('details', null, h('summary', { class: 'hint', style: { cursor: 'pointer' } }, 'Smoothing'),
      h('div', { class: 'fields', style: { marginTop: '10px' } },
        field('Hysteresis', numInput({ value: +deltaToU(c.hysteresis).toFixed(1), suffix: '°', min: 0, max: 20, step: 0.5, onChange: v => { c.hysteresis = deltaFromU(v); changed(); } }), 'Wait this many degrees before slowing down'),
        field('Response time', numInput({ value: c.responseTimeSec, suffix: 's', min: 0, max: 60, step: 0.5, onChange: v => { c.responseTimeSec = v; changed(); } }), 'Averages out short spikes'))));
  }

  curveLive = h('div', { class: 'hint' });
  el.append(curveLive);
  if (c.type !== 'mix') {
    editor = new CurveEditor(editorHost, { onCommit: pts => { c.points = pts; changed(); } });
    preview(c);
  }
  return el;
}

function renderCurves() {
  if (!curvesCard) return;
  editor?.destroy();
  editor = null;
  curveLive = null;
  chipRefs.clear();
  clear(curvesCard);
  if (!curveById(selCurve)) selCurve = prof.curves[0]?.id ?? null;
  localStorage.setItem('fp.curve', selCurve || '');
  const addMenu = e => menu(e.currentTarget, [{ title: 'New curve' }, ...TYPES.map(t => ({ label: t.label, icon: t.icon, onClick: () => newCurve(t.value) }))], { align: 'right' });
  curvesCard.append(h('div', { class: 'card-h' }, h('h2', null, 'Curves'), h('span', { class: 'sub' }, 'Temperature → speed rules. Each fan follows the curve chosen on its card.'),
    h('div', { class: 'spacer' }), h('button', { class: 'btn primary', onclick: addMenu }, icon('plus', 15), 'New curve')));
  const list = h('div', { class: 'curve-list', style: { marginBottom: '14px' } });
  for (const c of prof.curves) {
    const out = h('b', { class: 'num' });
    const name = h('span', null, c.name);
    const chip = h('button', { class: `chip${c.id === selCurve ? ' on' : ''}`, onclick: () => { selCurve = c.id; renderCurves(); } }, icon(TYPES.find(t => t.value === c.type)?.icon || 'graph', 13), name, out);
    chipRefs.set(c.id, { out, name });
    list.append(chip);
  }
  curvesCard.append(list);
  const cur = curveById(selCurve);
  if (!cur) curvesCard.append(h('div', { class: 'empty' }, icon('graph', 30), 'No curves yet', h('button', { class: 'btn primary', onclick: () => newCurve('graph') }, 'Create a curve')));
  else curvesCard.append(curveBody(cur));
  updateCurves();
}

function updateCurves() {
  const live = S.tick?.curves || {};
  for (const [id, r] of chipRefs) {
    const lv = live[id];
    r.out.textContent = lv?.output != null ? Math.round(lv.output) + '%' : lv?.sensorLost ? '!' : '';
  }
  const cur = curveById(selCurve);
  if (cur && curveLive) {
    const lv = live[cur.id];
    if (!lv) curveLive.textContent = 'Saving…';
    else if (lv.sensorLost) curveLive.textContent = 'A source sensor is missing — fans using this curve run at the fail-safe speed.';
    else curveLive.textContent = lv.temp != null ? `Now ${Math.round(toU(lv.temp))}°${tUnit()} → ${Math.round(lv.output)}%` : `Now ${Math.round(lv.output ?? 0)}%`;
    editor?.setLive(cur.type === 'flat' ? null : lv?.temp ?? null, lv?.output ?? null);
  }
}

// ------------------------------------------------------------------ page
function render() {
  if (!root) return;
  clear(root);
  ctlGrid = h('div', { class: 'ctl-grid' });
  curvesCard = h('div', { class: 'card' });
  coolCard = h('div', { class: 'card', hidden: true });
  root.append(header(), coolCard, ctlGrid, curvesCard);
  renderControls();
  renderCurves();
  updateControls();
  updateCool();
}

export default {
  title: 'Fans & curves',
  mount(el) {
    root = el;
    prof = null;
    reload(true);
  },
  unmount() { if (editSeq !== savedSeq) save.flush(); editor?.destroy(); editor = null; root = null; curvesCard = null; },
  tick() {
    if (gridKey() !== ctlKey) renderControls();
    updateControls();
    updateCool();
    updateCurves();
  },
  config() {
    reload(false);
    switches.cool.querySelector('input').checked = keepCoolOn();
    switches.control.querySelector('input').checked = S.config.controlEnabled;
    updateCool();
  },
  meta() { render(); },
};
