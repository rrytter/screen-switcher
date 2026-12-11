// Scene editor UI
const $ = (s) => document.querySelector(s);
// UI language: set by the main process (setting, or Windows language) at startup
const t = I18n.t;
const INPUTS = [
  [0x0f, 'DisplayPort 1'], [0x10, 'DisplayPort 2'], [0x11, 'HDMI 1'], [0x12, 'HDMI 2'],
  [0x13, 'HDMI 3'], [0x1b, 'USB-C'], [0x03, 'DVI 1'], [0x01, 'VGA 1'],
];
// MODEL_PROFILES comes from src/profiles.js (loaded before this script)
const toHex = (v) => `0x${v.toString(16).toUpperCase().padStart(2, '0')}`;
// profile found by the wizard (state.inputProfiles), else built-in profile (src/profiles.js)
const profileOf = (m) => (m && profileFor(m.model, state && state.inputProfiles)) || null;
const inputsFor = (m) => (profileOf(m) ? profileOf(m).inputs : INPUTS);
const inputName = (v, m) => (inputsFor(m).find(([c]) => c === v) || [, toHex(v)])[1];
const STATUS_TEXT = {
  conflict: () => [t('status.conflict'), 'bad'],
  duplicate: () => [t('status.duplicate'), 'bad'],
  invalid: () => [t('status.invalid'), 'bad'],
};
const statusText = (st) => (STATUS_TEXT[st] ? STATUS_TEXT[st]() : null);

let state = null;      // main process state
let hw = { monitors: [], audio: [] };
let selId = null;
let draft = null;      // edited copy of the selected scene
let capturing = false;

// ------------------------------------------------------------ helpers
// static texts of index.html (data-i18n, data-i18n-title, data-i18n-placeholder)
function applyI18n(root = document) {
  for (const el of root.querySelectorAll('[data-i18n]')) el.textContent = t(el.dataset.i18n);
  for (const el of root.querySelectorAll('[data-i18n-title]')) el.title = t(el.dataset.i18nTitle);
  for (const el of root.querySelectorAll('[data-i18n-placeholder]')) el.placeholder = t(el.dataset.i18nPlaceholder);
}
function toast(msg, err = false) {
  const el = $('#toast');
  el.textContent = msg; el.className = 'toast' + (err ? ' err' : '');
  clearTimeout(toast.h); toast.h = setTimeout(() => el.classList.add('hidden'), err ? 6000 : 2500);
}
const prettyKeys = (acc) => (acc || '').replace(/Control/g, 'Ctrl').replace(/\+/g, ' + ');
const monName = (m) => (m.hwId && state.monitorNames[m.hwId]) || (m.devicePath && state.monitorNames[m.devicePath]) || m.name || m.model;
const clone = (o) => JSON.parse(JSON.stringify(o));
const uid = () => Math.random().toString(36).slice(2, 10);

// ------------------------------------------------------------ list
const norm = (x) => String(x || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase();
function renderList() {
  const ul = $('#scene-list');
  ul.innerHTML = '';
  const q = norm($('#scene-search').value.trim());
  const shown = state.scenes.filter((s) => !q || norm(s.name).includes(q));
  $('#search-none').classList.toggle('hidden', shown.length > 0 || !q);
  for (const s of shown) {
    const li = document.createElement('li');
    li.className = (s.id === selId ? 'sel ' : '') + (s.id === state.lastSceneId ? 'active' : '');
    const tile = document.createElement('span'); tile.className = 'tile';
    tile.innerHTML = SceneIcons.tileSvg(SceneIcons.lookOf(s), { size: 30 });
    const nm = document.createElement('span'); nm.className = 'nm'; nm.textContent = s.name || t('unnamed');
    li.append(tile, nm);
    if (s.shortcut) {
      const k = document.createElement('span');
      k.className = 'kbd ' + (state.shortcutStatus[s.id] || '');
      k.textContent = prettyKeys(s.shortcut).replace(/ \+ /g, ' ');
      li.append(k);
    }
    // reorder by drag and drop
    li.draggable = true;
    li.ondragstart = (e) => { e.dataTransfer.setData('text/plain', s.id); e.dataTransfer.effectAllowed = 'move'; li.classList.add('dragging'); };
    li.ondragend = () => li.classList.remove('dragging');
    li.ondragover = (e) => {
      e.preventDefault();
      const after = e.offsetY > li.clientHeight / 2;
      li.classList.toggle('drop-before', !after); li.classList.toggle('drop-after', after);
    };
    li.ondragleave = () => li.classList.remove('drop-before', 'drop-after');
    li.ondrop = (e) => {
      e.preventDefault();
      const after = li.classList.contains('drop-after');
      li.classList.remove('drop-before', 'drop-after');
      moveScene(e.dataTransfer.getData('text/plain'), s.id, after);
    };
    li.onclick = () => select(s.id);
    li.ondblclick = () => applySaved(s.id);
    ul.append(li);
  }
}

async function moveScene(fromId, toId, after) {
  if (!fromId || fromId === toId) return;
  const scenes = state.scenes.slice();
  const from = scenes.findIndex((x) => x.id === fromId);
  if (from < 0) return;
  const [moved] = scenes.splice(from, 1);
  let to = scenes.findIndex((x) => x.id === toId);
  if (after) to += 1;
  scenes.splice(to, 0, moved);
  state = await window.api.save({ scenes });
  renderList();
}

function select(id) {
  if (capturing) stopCapture();
  closePops();
  selId = id;
  const s = state.scenes.find((x) => x.id === id);
  draft = s ? clone(s) : null;
  render();
}

// ------------------------------------------------------------ editor
function render() {
  renderList();
  $('#empty').classList.toggle('hidden', !!draft);
  $('#form').classList.toggle('hidden', !draft);
  $('#opt-autostart').checked = state.autostart;
  $('#opt-notify').checked = state.settings.notify;
  for (const b of document.querySelectorAll('#opt-theme button')) b.classList.toggle('sel', b.dataset.value === (state.settings.theme || 'system'));
  if (!draft) return;

  if (document.activeElement !== $('#f-name')) $('#f-name').value = draft.name || '';
  renderLook();
  renderShortcut();
  const saved = state.scenes.find((x) => x.id === draft.id);
  renderStatus();

  renderLaunch(saved);
  renderLayout();
  renderMonitors();
  renderAudio();
}

// under the name: new / unsaved changes / active scene
function renderStatus() {
  const el = $('#f-status');
  const saved = state.scenes.find((x) => x.id === draft.id);
  // comparable form: sorted keys, no empty values (an emptied list = no list)
  const canon = (v) => (Array.isArray(v) ? v.map(canon)
    : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort()
      .filter((k) => v[k] != null && v[k] !== '' && !(Array.isArray(v[k]) && !v[k].length)).map((k) => [k, canon(v[k])]))
      : v);
  const strip = (o) => JSON.stringify(canon({ ...o, audio: o.audio ? o.audio.id : null, name: (o.name || '').trim() }));
  el.textContent = '';
  if (!saved) { el.textContent = t('status.new'); return; }
  const parts = [];
  if (state.lastSceneId === draft.id) { const s = document.createElement('span'); s.className = 'on'; s.textContent = t('status.active'); parts.push(s); }
  if (strip(saved) !== strip({ ...draft, name: $('#f-name').value })) parts.push(t('status.unsaved'));
  parts.forEach((p, i) => { if (i) el.append(' · '); el.append(p); });
}
// shortcut as key caps; the line under the title shows problems or an unsaved change
function renderShortcut() {
  const btn = $('#f-shortcut');
  btn.classList.toggle('capturing', capturing);
  btn.innerHTML = '';
  if (capturing) btn.textContent = t('shortcut.capturing');
  else if (!draft.shortcut) { const n = document.createElement('span'); n.className = 'none'; n.textContent = t('shortcut.none'); btn.append(n); }
  else for (const k of prettyKeys(draft.shortcut).split(' + ')) { const c = document.createElement('span'); c.className = 'cap'; c.textContent = k; btn.append(c); }
  $('#btn-clear-shortcut').classList.toggle('hidden', !draft.shortcut || capturing);
  const saved = state.scenes.find((x) => x.id === draft.id);
  const st = $('#shortcut-status');
  const status = saved && saved.shortcut === draft.shortcut ? statusText(state.shortcutStatus[draft.id]) : null;
  if (status) { st.textContent = status[0]; st.className = status[1]; }
  else if (draft.shortcut && (!saved || saved.shortcut !== draft.shortcut)) { st.textContent = t('shortcut.saveToActivate'); st.className = 'pending'; }
  else if (draft.shortcut) { st.textContent = t('card.shortcut.desc'); st.className = 'ok'; }
  else { st.textContent = t('card.shortcut.desc'); st.className = ''; }
}

// scene icon and colors
/** A drawing alone (no tile), in the current text color. */
const glyphSvg = (g, size) => `<svg viewBox="0 10 144 104" width="${size}" height="${size}"><g fill="none" stroke="currentColor" stroke-width="8" stroke-linecap="round" stroke-linejoin="round">${SceneIcons.GLYPHS[g].replace(/#fff/g, 'currentColor')}</g></svg>`;
function renderLook() {
  const guess = SceneIcons.lookOf({ name: draft.name }).glyph;
  const btn = $('#f-icon');
  btn.querySelector('.gl').innerHTML = glyphSvg(draft.icon || guess, 22);
  btn.querySelector('.lbl').textContent = draft.icon ? t(`glyph.${draft.icon}`) : t('look.autoWith', { name: t(`glyph.${guess}`) });
  const pop = $('#icon-pop');
  if (!pop.classList.contains('hidden')) {
    for (const b of pop.querySelectorAll('.ip-grid button')) b.classList.toggle('sel', b.dataset.glyph === draft.icon);
    $('#ip-auto').textContent = t('look.autoWith', { name: t(`glyph.${guess}`) });
    $('#ip-auto').classList.toggle('sel', !draft.icon);
  }
  renderColor();
  $('#f-tile').innerHTML = SceneIcons.tileSvg(SceneIcons.lookOf(draft), { size: 56 });
  renderSwatches();
  if (draft) renderStatus();
}

// --- scene colors, edited in one popover with three targets:
// top = draft.color (preset key, custom "#rrggbb" or automatic), bottom = draft.color2, fg = draft.fg (icon and text)
const colorName = (c) => (SceneIcons.isHexColor(c) ? c.toUpperCase() : t(`color.${c}`));
const autoColor = () => SceneIcons.lookOf({ name: draft.name, icon: draft.icon }).color;
const SWATCHES = [...Object.keys(SceneIcons.COLOR_NAMES), ...SceneIcons.EXTRA_SWATCHES];
let colorTarget = 'top';
let hsv = { h: 0, s: 0, v: 0 }; // picker position (kept while dragging: a hex loses the hue of grays)

function hexToHsv(hex) {
  const n = parseInt(hex.slice(1), 16);
  const r = (n >> 16) / 255, g = ((n >> 8) & 255) / 255, b = (n & 255) / 255;
  const max = Math.max(r, g, b), d = max - Math.min(r, g, b);
  let h = 0;
  if (d) h = max === r ? ((g - b) / d + 6) % 6 : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return { h: h * 60, s: max ? d / max : 0, v: max };
}
function hsvToHex({ h, s, v }) {
  const f = (n) => { const k = (n + h / 60) % 6; return v - v * s * Math.max(0, Math.min(k, 4 - k, 1)); };
  return '#' + [f(5), f(3), f(1)].map((x) => Math.round(x * 255).toString(16).padStart(2, '0')).join('');
}
/** Effective "#rrggbb" of each target (what the tile shows). */
function targetHex(target) {
  const look = SceneIcons.lookOf(draft);
  const [top, bottom] = SceneIcons.gradientOf(look.color);
  if (target === 'top') return top;
  if (target === 'bottom') return look.color2 || bottom;
  return look.fg || '#ffffff';
}
const FIELD = { top: 'color', bottom: 'color2', fg: 'fg' };

function renderColor() {
  // "…" button: shows the tile when the colors are not a preset (custom color, gradient or icon color)
  const btn = $('#f-color');
  const custom = !!(draft.color2 || draft.fg || SceneIcons.isHexColor(draft.color));
  btn.classList.toggle('sel', custom);
  btn.style.background = custom ? `linear-gradient(${targetHex('top')}, ${targetHex('bottom')})` : '';
  btn.querySelector('.sw').textContent = custom ? '' : '…';
  if ($('#color-pop').classList.contains('hidden')) return;
  const pop = $('#color-pop');
  for (const b of pop.querySelectorAll('.cp-targets button')) {
    b.classList.toggle('sel', b.dataset.target === colorTarget);
    b.querySelector('.dot').style.background = targetHex(b.dataset.target);
  }
  pop.querySelector('.cp-sv').style.setProperty('--hue', `hsl(${hsv.h} 100% 50%)`);
  const [svKnob, hueKnob] = pop.querySelectorAll('.cp-knob');
  svKnob.style.left = `${hsv.s * 100}%`; svKnob.style.top = `${(1 - hsv.v) * 100}%`;
  svKnob.style.background = hsvToHex(hsv);
  hueKnob.style.left = `${(hsv.h / 360) * 100}%`;
  hueKnob.style.background = `hsl(${hsv.h} 100% 50%)`;
  const hex = $('#cp-hex');
  if (document.activeElement !== hex) hex.value = targetHex(colorTarget).toUpperCase();
  const cur = (draft[FIELD[colorTarget]] || '').toLowerCase();
  for (const b of pop.querySelectorAll('.cp-swatches button')) {
    // bottom / icon: a preset swatch gives its main color as a custom color
    const v = colorTarget === 'top' ? b.dataset.color : SceneIcons.gradientOf(b.dataset.color)[0];
    b.classList.toggle('sel', v.toLowerCase() === cur);
  }
  const auto = $('#cp-auto');
  auto.textContent = colorTarget === 'top' ? t('look.autoWith', { name: colorName(autoColor()) })
    : colorTarget === 'bottom' ? t('look.bottomAuto') : t('look.fgAuto');
  auto.classList.toggle('sel', !draft[FIELD[colorTarget]]);
}
/** Sets the current target (undefined = automatic). */
function setColor(c, keepPicker) {
  if (c && colorTarget !== 'top' && !SceneIcons.isHexColor(c)) c = SceneIcons.gradientOf(c)[0];
  if (colorTarget === 'fg' && c === '#ffffff') c = undefined; // white = the default
  draft[FIELD[colorTarget]] = c || undefined;
  if (!keepPicker) hsv = hexToHsv(targetHex(colorTarget));
  renderLook();
}
function selectTarget(target) {
  colorTarget = target;
  hsv = hexToHsv(targetHex(target));
  renderColor();
}
function openColorPop() {
  const pop = $('#color-pop');
  if (!pop.querySelector('.cp-swatches button')) {
    for (const c of SWATCHES) {
      const b = document.createElement('button');
      const [a, z] = SceneIcons.gradientOf(c);
      b.type = 'button'; b.dataset.color = c; b.title = colorName(c); b.style.background = `linear-gradient(${a}, ${z})`;
      b.onclick = () => setColor(c);
      pop.querySelector('.cp-swatches').append(b);
    }
    for (const b of pop.querySelectorAll('.cp-targets button')) b.onclick = () => selectTarget(b.dataset.target);
  }
  pop.classList.remove('hidden');
  selectTarget('top');
}
// preset strip of the Appearance card: a preset sets the whole look (drops a custom gradient bottom / icon color);
// the selected one = explicit preset, or the automatic color (dimmer ring)
function renderSwatches() {
  const box = $('#look-swatches');
  if (!box.firstChild) {
    for (const c of Object.keys(SceneIcons.COLOR_NAMES)) {
      const b = document.createElement('button');
      const [a, z] = SceneIcons.gradientOf(c);
      b.type = 'button'; b.dataset.color = c; b.title = t(`color.${c}`); b.style.background = `linear-gradient(${a}, ${z})`;
      b.onclick = () => { draft.color = draft.color === c ? undefined : c; draft.color2 = undefined; draft.fg = undefined; renderLook(); };
      box.append(b);
    }
  }
  const custom = draft.color2 || draft.fg || SceneIcons.isHexColor(draft.color);
  const cur = custom ? null : draft.color || null;
  for (const b of box.children) {
    b.classList.toggle('sel', b.dataset.color === cur);
    b.title = t(`color.${b.dataset.color}`) + (!cur && !custom && b.dataset.color === autoColor() ? ` · ${t('look.auto')}` : '');
  }
}
function closeColorPop() { $('#color-pop').classList.add('hidden'); }
function closePops() { closeColorPop(); $('#icon-pop').classList.add('hidden'); }
function openIconPop() {
  const pop = $('#icon-pop');
  if (!pop.querySelector('.ip-grid button')) {
    for (const g of Object.keys(SceneIcons.GLYPH_NAMES)) {
      const b = document.createElement('button');
      b.type = 'button'; b.dataset.glyph = g; b.title = t(`glyph.${g}`); b.innerHTML = glyphSvg(g, 30);
      b.onclick = () => { draft.icon = g; renderLook(); closePops(); };
      pop.querySelector('.ip-grid').append(b);
    }
  }
  closeColorPop();
  pop.classList.remove('hidden');
  renderLook();
}

// drag on the saturation/value area or the hue bar
function dragArea(el, onMove) {
  el.addEventListener('pointerdown', (e) => {
    el.setPointerCapture(e.pointerId);
    const move = (ev) => {
      const r = el.getBoundingClientRect();
      const clamp = (x) => Math.min(1, Math.max(0, x));
      onMove(clamp((ev.clientX - r.left) / r.width), clamp((ev.clientY - r.top) / r.height));
      setColor(hsvToHex(hsv), true);
    };
    move(e);
    el.onpointermove = move;
    el.onpointerup = el.onpointercancel = () => { el.onpointermove = null; };
  });
}
dragArea(document.querySelector('.cp-sv'), (x, y) => { hsv.s = x; hsv.v = 1 - y; });
dragArea(document.querySelector('.cp-hue'), (x) => { hsv.h = Math.min(x * 360, 359.9); });
$('#f-color').onclick = () => { $('#icon-pop').classList.add('hidden'); $('#color-pop').classList.contains('hidden') ? openColorPop() : closeColorPop(); };
$('#f-icon').onclick = () => ($('#icon-pop').classList.contains('hidden') ? openIconPop() : closePops());
$('#ip-auto').onclick = () => { draft.icon = undefined; renderLook(); closePops(); };
$('#cp-auto').onclick = () => setColor(undefined);
$('#cp-hex').oninput = (e) => {
  let v = e.target.value.trim().replace(/^#?/, '#');
  if (/^#[0-9a-f]{3}$/i.test(v)) v = '#' + [...v.slice(1)].map((c) => c + c).join('');
  if (SceneIcons.isHexColor(v)) setColor(v.toLowerCase());
};
$('#cp-hex').onblur = () => renderColor();
$('#cp-hex').onkeydown = (e) => { if (e.key === 'Enter') closeColorPop(); };
document.addEventListener('pointerdown', (e) => { if (!e.target.closest('.color-field, .icon-field')) closePops(); });
window.addEventListener('keydown', (e) => { if (e.key === 'Escape') closePops(); });

// link / command to trigger the scene from an external launcher (based on the saved name)
async function renderLaunch(saved) {
  const show = !!saved;
  document.querySelector('.launch').classList.toggle('hidden', !show);
  if (!show) return;
  const { url } = await window.api.sceneCommand(saved.name);
  $('#scene-url').textContent = url;
}
async function copyLaunch(kind) {
  const saved = state.scenes.find((x) => x.id === draft.id);
  if (!saved) return;
  const r = await window.api.sceneCommand(saved.name);
  await window.api.copy(kind === 'url' ? r.url : r.command);
  toast(kind === 'url' ? t('copied.url') : t('copied.cmd'));
}

// Active displays + connected but disabled displays (no position nor \\.\DISPLAYn)
function allScreens() {
  const byPath = {};
  for (const [hwId, p] of Object.entries(state.devicePaths || {})) byPath[p] = hwId;
  const inactive = (hw.targets || []).filter((x) => !x.active)
    .map((x) => ({ inactive: true, devicePath: x.devicePath, name: x.name, hwId: byPath[x.devicePath] || null, model: (x.devicePath.split('#')[1] || '') }));
  return [...hw.monitors, ...inactive];
}
const sameScreen = (ref, m) => !!ref && ((ref.hwId && ref.hwId === m.hwId) || (ref.devicePath && ref.devicePath === m.devicePath));
const displayState = (m) => { const d = (draft.displays || []).find((x) => x.devicePath && x.devicePath === m.devicePath); return d ? d.enabled : undefined; };

// state of a display in the scene: '' (unchanged) / 'on' / 'primary' (on + primary) / 'off'
function displayMode(m) {
  const ds = displayState(m);
  if (sameScreen(draft.primary, m) && ds !== false) return 'primary';
  return ds === true ? 'on' : ds === false ? 'off' : '';
}
const refOf = (m) => ({ hwId: m.hwId || undefined, device: m.device || undefined, devicePath: m.devicePath || undefined });

function renderLayout() {
  const box = $('#layout');
  box.innerHTML = '';
  const active = hw.monitors;
  if (!active.length) {
    const e = document.createElement('div'); e.className = 'empty detecting'; e.textContent = t('layout.detecting');
    box.append(e); return;
  }
  // disabled displays are drawn dashed, to the right of the others
  let maxRight = Math.max(...active.map((m) => m.x + m.width));
  const minY0 = Math.min(...active.map((m) => m.y));
  const boxes = active.map((m) => ({ m, x: m.x, y: m.y, w: m.width, h: m.height }));
  for (const m of allScreens().filter((s) => s.inactive)) { boxes.push({ m, x: maxRight + 200, y: minY0, w: 1920, h: 1080 }); maxRight += 2120; }
  const minX = Math.min(...boxes.map((b) => b.x)), minY = Math.min(...boxes.map((b) => b.y));
  const maxX = Math.max(...boxes.map((b) => b.x + b.w)), maxY = Math.max(...boxes.map((b) => b.y + b.h));
  const W = box.clientWidth - 32, H = box.clientHeight - 28;
  const k = Math.min(W / (maxX - minX), H / (maxY - minY));
  const offX = 16 + (W - (maxX - minX) * k) / 2, offY = 14 + (H - (maxY - minY) * k) / 2;
  for (const { m, x, y, w, h } of boxes) {
    const d = document.createElement('div');
    const mode = displayMode(m);
    const off = m.inactive ? mode === '' || mode === 'off' : mode === 'off';
    const inp = off ? null : (draft.inputs || []).find((i) => i.hwId && i.hwId === m.hwId);
    d.className = 'mon' + (off ? ' off' : '') + (mode === 'primary' ? ' primary' : '');
    Object.assign(d.style, { left: offX + (x - minX) * k + 'px', top: offY + (y - minY) * k + 'px', width: w * k - 6 + 'px', height: h * k - 6 + 'px' });
    const tt = document.createElement('div'); tt.className = 't'; tt.textContent = monName(m);
    d.append(tt);
    const tag = (txt, cls) => { const b = document.createElement('div'); b.className = cls; b.textContent = txt; d.append(b); };
    if (mode === 'primary') tag(t('disp.primary'), 'tag');
    else if (mode === 'on') tag(t('disp.on'), 'tag');
    else if (mode === 'off') tag(t('disp.off'), 's');
    else if (m.inactive) tag(t('tag.offUnchanged'), 's');
    if (inp) tag(t('tag.source', { name: inputName(inp.value, m) }), 's');
    // click = primary display (turns a disabled display on)
    if (!off || m.devicePath) d.onclick = () => setMode(m, mode === 'primary' ? (displayState(m) === true ? 'on' : '') : 'primary');
    box.append(d);
  }
}

function setMode(m, mode) {
  const ds = displayState(m);
  draft.displays = (draft.displays || []).filter((d) => d.devicePath !== m.devicePath);
  const keep = (on) => { if (m.devicePath) draft.displays.push({ devicePath: m.devicePath, name: monName(m), enabled: on }); };
  if (mode === 'on' || mode === 'off') keep(mode === 'on');
  if (mode === 'primary') {
    // primary = on + primary: a disabled display is turned on; an active one keeps its setting
    if (m.inactive || ds !== undefined) keep(true);
    draft.primary = refOf(m);
  } else if (sameScreen(draft.primary, m)) draft.primary = null;
  renderLayout(); renderMonitors(); renderStatus();
}

function renderMonitors() {
  const tb = $('#monitor-rows');
  tb.innerHTML = '';
  for (const m of allScreens()) {
    const tr = document.createElement('div'); tr.className = 'mrow';
    const mode = displayMode(m);

    // editable name (stored by hwId and by devicePath, to find it again while disabled)
    const c1 = document.createElement('div'); c1.className = 'mname';
    const alias = document.createElement('input');
    alias.className = 'alias'; alias.value = monName(m); alias.title = m.devicePath || m.hwId;
    alias.onchange = async () => {
      const v = alias.value.trim() || undefined;
      const names = { ...state.monitorNames };
      if (m.hwId) names[m.hwId] = v;
      if (m.devicePath) names[m.devicePath] = v;
      state = await window.api.save({ monitorNames: names });
      renderLayout();
    };
    const sub = document.createElement('div'); sub.className = 'sub';
    sub.textContent = m.inactive ? t('mon.offNow', { name: m.name || m.model })
      : `${m.name || m.model} · ${m.width}×${m.height} · ${m.hz} Hz` + (m.primary ? ` · ${t('mon.current')}` : '');
    c1.append(alias, sub);

    // state: unchanged / on / primary / off
    const seg = document.createElement('div'); seg.className = 'seg';
    for (const [v, key] of [['', 'disp.unchanged'], ['on', 'disp.on'], ['primary', 'disp.primary'], ['off', 'disp.off']]) {
      const b = document.createElement('button');
      b.type = 'button'; b.dataset.value = v || 'unchanged'; b.textContent = t(key);
      b.classList.toggle('sel', mode === v);
      // without a CCD identifier, a display can't be turned on or off (it can still be made primary while active)
      if ((v === 'on' || v === 'off') && !m.devicePath) { b.disabled = true; b.title = t('disp.noId'); }
      if (v === 'primary') { b.title = t('disp.primary.title'); if (m.inactive && !m.devicePath) b.disabled = true; }
      b.onclick = () => setMode(m, v);
      seg.append(b);
    }

    // input source
    const c3 = document.createElement('div');
    const cell = document.createElement('div'); cell.className = 'input-cell';
    const sel = document.createElement('select');
    const cur = (draft.inputs || []).find((i) => i.hwId && i.hwId === m.hwId);
    if (m.inactive) {
      sel.append(new Option(t('input.displayOff'), '')); sel.disabled = true;
    } else if (!m.ddc && !profileOf(m) && !cur) {
      // no DDC answer during detection (monitor on another input, DDC/CI off in its menu, dock not passing it through…)
      sel.append(new Option(t('input.noDdc'), ''));
      for (const [c, n] of INPUTS) sel.append(new Option(n, c));
      sel.append(new Option(t('input.custom'), 'custom'));
      sel.value = '';
      sel.title = t('input.noDdc.title');
    } else if (profileOf(m)) {
      sel.append(new Option(t('noChange'), ''));
      for (const [c, n] of profileOf(m).inputs) sel.append(new Option(`${n} (${toHex(c)})`, c));
      if (cur && !profileOf(m).inputs.some(([c]) => c === cur.value)) sel.append(new Option(t('input.saved', { code: toHex(cur.value) }), cur.value));
      sel.append(new Option(t('input.custom'), 'custom'));
      sel.value = cur ? String(cur.value) : '';
      sel.title = t('input.profile.title', { model: m.model, note: I18n.pick(profileOf(m).note) || '' });
    } else {
      sel.append(new Option(t('noChange'), ''));
      const announced = new Set(m.ddcInputs || []);
      const values = new Set(INPUTS.map(([c]) => c));
      for (const [c, n] of INPUTS) sel.append(new Option(n + (announced.has(c) ? ' ✓' : ''), c));
      for (const c of announced) if (!values.has(c)) sel.append(new Option(inputName(c, m) + ' ✓', c));
      if (cur && !values.has(cur.value) && !announced.has(cur.value)) sel.append(new Option(inputName(cur.value, m), cur.value));
      sel.append(new Option(t('input.custom'), 'custom'));
      sel.value = cur ? String(cur.value) : '';
      sel.title = t('input.announced.title');
    }
    const hex = document.createElement('input');
    hex.className = 'hex hidden'; hex.placeholder = '0x12';
    // "Test": sends the code right away, to find a monitor's right codes
    const test = document.createElement('button');
    test.className = 'btn ghost small'; test.innerHTML = uiIcon('zap');
    test.append(t('btn.test'));
    test.title = t('btn.test.title');
    const refreshTest = () => { test.disabled = !!m.inactive || !(draft.inputs || []).some((i) => i.hwId === m.hwId); };
    test.onclick = async () => {
      const i = (draft.inputs || []).find((x) => x.hwId === m.hwId);
      if (!i) return;
      test.disabled = true;
      try { await window.api.testInput({ hwId: m.hwId, device: m.device, devicePath: m.devicePath }, i.value); toast(t('test.sent', { code: toHex(i.value), name: monName(m) })); }
      catch (e) { toast(e.message.replace(/^Error invoking remote method '[\w-]+': (Error: )?/, ''), true); }
      finally { test.disabled = false; }
    };
    sel.onchange = () => {
      hex.classList.toggle('hidden', sel.value !== 'custom');
      if (sel.value === 'custom') { hex.focus(); return; }
      setInput(m, sel.value === '' ? null : Number(sel.value));
      test.disabled = sel.value === '';
    };
    hex.onchange = () => {
      const v = parseInt(hex.value.replace(/^0x/i, ''), 16);
      if (Number.isFinite(v) && v > 0 && v < 256) { setInput(m, v); test.disabled = false; } else toast(t('input.invalid'), true);
    };
    refreshTest();
    // wizard: checks the standard codes / searches this model's codes
    const wiz = document.createElement('button');
    wiz.className = 'btn ghost small icon-only'; wiz.innerHTML = uiIcon('wand');
    wiz.title = t('btn.wizard.title');
    wiz.disabled = !!m.inactive;
    wiz.onclick = () => Wizard.open(m);
    cell.append(sel, hex, test, wiz);
    c3.append(cell);

    tr.append(c1, seg, c3);
    tb.append(tr);
  }
}

function setInput(m, value) {
  draft.inputs = (draft.inputs || []).filter((i) => i.hwId !== m.hwId);
  if (value != null) draft.inputs.push({ hwId: m.hwId, device: m.device, value });
  renderLayout(); renderStatus();
}

function renderAudio() {
  const sel = $('#f-audio');
  sel.innerHTML = '';
  sel.append(new Option(t('noChange'), ''));
  for (const a of hw.audio) sel.append(new Option(a.name + (a.isDefault ? t('audio.current') : ''), a.id));
  if (draft.audio && !hw.audio.some((a) => a.id === draft.audio.id)) sel.append(new Option(t('audio.unplugged', { name: draft.audio.name }), draft.audio.id));
  sel.value = draft.audio ? draft.audio.id : '';
}

// ------------------------------------------------------------ shortcut capture
function keyFromCode(e) {
  const c = e.code;
  let m;
  if ((m = c.match(/^Key([A-Z])$/))) return m[1];
  if ((m = c.match(/^Digit(\d)$/))) return m[1];
  if ((m = c.match(/^F(\d{1,2})$/))) return 'F' + m[1];
  if ((m = c.match(/^Numpad(\d)$/))) return 'num' + m[1];
  const map = {
    ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right', Space: 'Space', Enter: 'Enter',
    Tab: 'Tab', Backspace: 'Backspace', Delete: 'Delete', Insert: 'Insert', Home: 'Home', End: 'End',
    PageUp: 'PageUp', PageDown: 'PageDown', NumpadAdd: 'numadd', NumpadSubtract: 'numsub',
    NumpadMultiply: 'nummult', NumpadDivide: 'numdiv', NumpadDecimal: 'numdec', Pause: 'MediaPlayPause',
    ScrollLock: 'Scrolllock', PrintScreen: 'PrintScreen',
  };
  return map[c] || null;
}

async function startCapture() { capturing = true; await window.api.capture(true); render(); }
async function stopCapture() { capturing = false; state = await window.api.capture(false); render(); }

window.addEventListener('keydown', (e) => {
  if (!capturing) return;
  e.preventDefault(); e.stopPropagation();
  if (e.code === 'Escape') { stopCapture(); return; }
  const key = keyFromCode(e);
  if (!key) return;                                   // modifier key alone
  const mods = [];
  if (e.ctrlKey) mods.push('Control');
  if (e.altKey) mods.push('Alt');
  if (e.shiftKey) mods.push('Shift');
  if (e.metaKey) mods.push('Super');
  if (!mods.length && !/^F\d+$/.test(key)) { toast(t('shortcut.needMod'), true); return; }
  draft.shortcut = [...mods, key].join('+');
  stopCapture();
}, true);

// ------------------------------------------------------------ actions
async function saveDraft() {
  draft.name = $('#f-name').value.trim() || t('untitled');
  const aid = $('#f-audio').value;
  draft.audio = aid ? { id: aid, name: (hw.audio.find((a) => a.id === aid) || draft.audio || {}).name } : null;
  const scenes = state.scenes.map((s) => (s.id === draft.id ? clone(draft) : s));
  if (!scenes.some((s) => s.id === draft.id)) scenes.push(clone(draft));
  state = await window.api.save({ scenes });
  const st = state.shortcutStatus[draft.id];
  if (st && st !== 'ok') toast(t('saved.inactive', { reason: statusText(st)[0].toLowerCase() }), true);
  else toast(t('saved'));
  render();
}

async function applySaved(id) {
  try { await window.api.apply(id); toast(t('applied')); }
  catch (e) { toast(e.message.replace(/^Error invoking remote method '\w+': (Error: )?/, ''), true); }
  state = await window.api.state();
  hw = await window.api.hardware().catch(() => hw);
  render();
}

$('#btn-new').onclick = () => {
  draft = { id: uid(), name: t('new.scene'), shortcut: '', inputs: [], primary: null, audio: null, displays: [] };
  selId = draft.id;
  render();
  $('#f-name').select();
};
$('#btn-save').onclick = saveDraft;
$('#btn-copy-url').onclick = () => copyLaunch('url');
$('#btn-copy-cmd').onclick = () => copyLaunch('cmd');
$('#btn-apply').onclick = async () => { await saveDraft(); await applySaved(draft.id); };
$('#btn-delete').onclick = async () => {
  if (!confirm(t('confirm.delete', { name: draft.name }))) return;
  const scenes = state.scenes.filter((s) => s.id !== draft.id);
  state = await window.api.save({ scenes });
  select(null);
};
$('#f-shortcut').onclick = () => (capturing ? stopCapture() : startCapture());
$('#btn-clear-shortcut').onclick = () => { draft.shortcut = ''; render(); };
$('#f-name').oninput = (e) => { draft.name = e.target.value; renderLook(); };
$('#f-audio').onchange = (e) => {
  const a = hw.audio.find((x) => x.id === e.target.value);
  draft.audio = a ? { id: a.id, name: a.name } : null;
  renderStatus();
};
$('#scene-search').oninput = renderList;
$('#scene-search').onkeydown = (e) => {
  if (e.key === 'Escape') { e.target.value = ''; renderList(); }
  if (e.key === 'Enter') { const first = $('#scene-list li'); if (first) first.click(); }
};
// theme: setting in config (shared by both apps), mirrored by theme.js in localStorage for the first paint
for (const b of document.querySelectorAll('#opt-theme button')) {
  b.onclick = async () => {
    Theme.set(b.dataset.value);
    state = await window.api.save({ settings: { theme: b.dataset.value } });
    render();
  };
}
$('#btn-refresh').onclick = async () => {
  $('#btn-refresh').disabled = true;
  try { hw = await window.api.hardware(); render(); } finally { $('#btn-refresh').disabled = false; }
};
$('#opt-autostart').onchange = async (e) => { state.autostart = await window.api.autostart(e.target.checked); render(); };
$('#opt-notify').onchange = async (e) => { state = await window.api.save({ settings: { notify: e.target.checked } }); };
// settings: modal window (language, autostart, notifications)
function openSettings() {
  const sel = $('#opt-lang');
  sel.innerHTML = '';
  sel.append(new Option(t('settings.system', { name: I18n.LANG_NAMES[state.systemLang] }), 'system'));
  for (const [k, v] of Object.entries(I18n.LANG_NAMES)) sel.append(new Option(v, k));
  sel.value = state.settings.language || 'system';
  $('#settings').classList.remove('hidden');
}
const closeSettings = () => $('#settings').classList.add('hidden');
$('#btn-settings').onclick = openSettings;
$('#settings-close').onclick = closeSettings;
$('#settings').onclick = (e) => { if (e.target.id === 'settings') closeSettings(); };
window.addEventListener('keydown', (e) => { if (e.key === 'Escape' && !$('#settings').classList.contains('hidden')) closeSettings(); });
// language change: the main process switches (menu, notifications), the UI reloads
$('#opt-lang').onchange = async (e) => {
  state = await window.api.save({ settings: { language: e.target.value } });
  try { sessionStorage.setItem('reopenSettings', '1'); } catch { /* no storage: the window stays closed */ }
  location.reload();
};
window.addEventListener('resize', () => draft && renderLayout());
window.api.onState((s) => { state = s; Theme.setAccent(s.accent); render(); });
// quick detection sent after each scene (without the costly DDC info): keep the DDC info we had
window.api.onHardware((h) => {
  if (!h) return;
  const prev = Object.fromEntries(hw.monitors.map((m) => [m.hwId, m]));
  const keep = (m) => (prev[m.hwId] ? { ...m, ddc: prev[m.hwId].ddc, ddcInputs: prev[m.hwId].ddcInputs, ddcCaps: prev[m.hwId].ddcCaps } : m);
  hw = { ...h, monitors: h.monitors.map(keep) };
  const missingDdc = h.monitors.some((m) => !prev[m.hwId]);
  render();
  if (missingDdc) window.api.hardware().then((full) => { hw = full; render(); }).catch(() => {});
});

// ------------------------------------------------------------ init
(async () => {
  state = await window.api.state();
  if ((state.settings.theme || 'system') !== Theme.pref) Theme.set(state.settings.theme);
  Theme.setAccent(state.accent);
  I18n.setLang(state.lang);
  document.documentElement.lang = state.lang;
  applyI18n();     // before the icons: textContent replaces the content
  applyUiIcons();
  let reopen = false;
  try { reopen = sessionStorage.getItem('reopenSettings') === '1'; sessionStorage.removeItem('reopenSettings'); } catch { /* ignored */ }
  if (reopen) openSettings();
  selId = state.scenes[0] ? state.scenes[0].id : null;
  draft = selId ? clone(state.scenes[0]) : null;
  render();
  try { hw = await window.api.hardware(); } catch (e) { toast(t('detect.failed', { msg: e.message }), true); }
  render();
})();
