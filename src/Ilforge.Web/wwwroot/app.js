'use strict';
const $ = id => document.getElementById(id);
const hex = t => '0x' + t.toString(16).toUpperCase().padStart(8, '0');
const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

const modules = new Map();   // id -> {id, info, types, byToken, byName, patched}
const expanded = new Set();  // tree keys that are open
let cur = null;              // {mod, token, line}
let view = 'csharp';
let past = [], future = [];
let loadNo = 0;

// ---------- server ----------
async function api(path, options = {}) {
  let res;
  try { res = await fetch('/api' + path, { ...options, headers: { 'X-Ilforge': '1', ...options.headers } }); }
  catch { throw new Error('ilforge is not running. Start it again and reload.'); }
  if (!res.ok) {
    const body = await res.json().catch(() => ({}));
    throw Object.assign(new Error(body.error || `Request failed (${res.status})`), { status: res.status });
  }
  return res;
}
const getJson = path => api(path).then(r => r.json());
const postJson = (path, body) => api(path, { method: 'POST', body: JSON.stringify(body), headers: { 'Content-Type': 'application/json' } });

function status(text, isError) { $('status').textContent = text; $('status').className = isError ? 'error' : ''; }
const guard = fn => async (...a) => { try { await fn(...a); } catch (e) { status(e.message, true); } };

// ---------- modules ----------
function addModule(m) {
  m.byToken = new Map(); m.byName = new Map();
  const add = (node, type) => {
    m.byToken.set(node.token, { ...node, type });
    m.byName.set(node.name, [...(m.byName.get(node.name) || []), node.token]);
  };
  const walk = (t, parent) => {
    t.full = parent ? parent.full + '.' + t.name : (t.namespace ? t.namespace + '.' : '') + t.name;
    add(t, null);
    t.members.forEach(x => add(x, t));
    t.nested.forEach(n => walk(n, t));
  };
  m.types.forEach(t => walk(t, null));
  modules.set(m.id, m);
  expanded.add('m' + m.id);
  if (m.info.entryPoint && m.byToken.has(m.info.entryPoint)) go(m.id, m.info.entryPoint); else renderTree();
}

const openFiles = guard(async files => {
  for (const f of files) {
    status(`Opening ${f.name}...`);
    const r = await api('/open?name=' + encodeURIComponent(f.name), { method: 'POST', body: f });
    const m = await r.json();
    addModule(m);
    status(`Opened ${m.info.name}, ${m.info.runtime}, ${m.info.architecture}`);
  }
});

const save = guard(async () => {
  if (!cur) return;
  const m = modules.get(cur.mod);
  const blob = await (await api(`/modules/${m.id}/save`)).blob();
  const a = el('a');
  a.href = URL.createObjectURL(blob);
  a.download = m.info.name.replace(/ \(demo\)$/, '').replace(/(\.\w+)?$/, x => '.patched' + (x || '.dll'));
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 10000);
  m.patched = false; renderTree();
  status(`Saved ${a.download} to your downloads`);
});

// ---------- tree ----------
const ICON = { module: '▣', ns: '{}', class: 'C', struct: 'S', interface: 'I', enum: 'E', delegate: 'D', method: 'M', field: 'F', property: 'P', event: 'V' };

function renderTree() {
  const tree = $('tree'), scroll = tree.scrollTop;
  tree.replaceChildren();
  const row = (depth, key, icon, text, hasKids, token, mod) => {
    const r = el('div', 'row');
    r.style.paddingLeft = depth * 14 + 4 + 'px';
    r.setAttribute('role', 'treeitem');
    r.setAttribute('aria-level', depth + 1);
    const open = expanded.has(key);
    if (hasKids) r.setAttribute('aria-expanded', open);
    const tw = el('span', 'tw', hasKids ? (open ? '▼' : '▶') : '');
    r.append(tw, el('span', 'ic ' + icon, ICON[icon]), el('span', '', text));
    const toggle = () => { open ? expanded.delete(key) : expanded.add(key); renderTree(); };
    const selected = token && cur && cur.mod === mod && cur.token === token;
    if (selected) r.classList.add('sel');
    r.setAttribute('aria-selected', !!selected);
    r.onclick = e => (e.target === tw || !token) ? hasKids && toggle() : go(mod, token);
    r.ondblclick = e => { if (hasKids && token && e.target !== tw) toggle(); };
    tree.append(r);
    return r;
  };
  const type = (m, t, depth) => {
    const key = m.id + ':' + t.token, kids = t.nested.length + t.members.length > 0;
    row(depth, key, t.kind, t.name, kids, t.token, m.id);
    if (!kids || !expanded.has(key)) return;
    t.nested.forEach(n => type(m, n, depth + 1));
    t.members.forEach(x => row(depth + 1, '', x.kind, x.display, false, x.token, m.id));
  };
  for (const m of modules.values()) {
    const r = row(0, 'm' + m.id, 'module', m.info.name + (m.patched ? ' *' : ''), true);
    const x = el('button', 'close', '×');
    x.setAttribute('aria-label', 'Close ' + m.info.name);
    x.onclick = guard(async e => { e.stopPropagation(); await closeModule(m); });
    r.append(x);
    if (!expanded.has('m' + m.id)) continue;
    const spaces = new Map();
    m.types.forEach(t => spaces.set(t.namespace, [...(spaces.get(t.namespace) || []), t]));
    for (const [ns, types] of [...spaces].sort((a, b) => a[0].localeCompare(b[0]))) {
      const key = m.id + '#' + ns;
      row(1, key, 'ns', ns || '-', true);
      if (expanded.has(key)) types.forEach(t => type(m, t, 2));
    }
  }
  tree.scrollTop = scroll;
}

async function closeModule(m) {
  if (m.patched && !confirm(`${m.info.name} has unsaved patches. Close it anyway?`)) return;
  await api('/modules/' + m.id, { method: 'DELETE' });
  modules.delete(m.id);
  past = past.filter(p => p.mod !== m.id); future = future.filter(p => p.mod !== m.id);
  if (cur?.mod === m.id) cur = null;
  $('results').hidden = true;
  renderTree(); renderCode();
}

function reveal(mod, token) {
  const m = modules.get(mod);
  let node = m.byToken.get(token), top = node.type || node;
  expanded.add('m' + mod);
  const path = (t, list) => t.token === top.token ? list : t.nested.reduce((f, n) => f || path(n, [...list, t]), null);
  for (const t of m.types) {
    const p = path(t, []);
    if (!p) continue;
    expanded.add(mod + '#' + t.namespace);
    p.forEach(x => expanded.add(mod + ':' + x.token));
    if (node.type) expanded.add(mod + ':' + top.token);
  }
}

// ---------- navigation ----------
function show(target) {
  cur = target;
  reveal(cur.mod, cur.token);
  renderTree();
  document.querySelector('#tree .sel')?.scrollIntoView({ block: 'nearest' });
  return renderCode();
}
function go(mod, token, line = null) {
  if (!modules.get(mod)?.byToken.has(token)) return;
  if (cur) past.push(cur);
  future = [];
  if (line != null) view = 'il';
  return show({ mod, token, line });
}
function step(from, to) { if (!from.length) return; if (cur) to.push(cur); show(from.pop()); }
const back = () => step(past, future), forward = () => step(future, past);

// ---------- code ----------
const node = () => cur && modules.get(cur.mod).byToken.get(cur.token);

async function renderCode() {
  const n = node(), code = $('code'), isMethod = n?.kind === 'method', no = ++loadNo;
  document.querySelectorAll('#tabs [data-view]').forEach(b => b.setAttribute('aria-selected', b.dataset.view === view));
  $('back').disabled = !past.length; $('forward').disabled = !future.length;
  $('save').disabled = $('refs').disabled = !cur; $('edit').disabled = !isMethod;
  $('title').textContent = n ? `${n.type ? n.type.full + '.' : ''}${n.full || n.name}  ${hex(n.token)}` : '';
  if (!n) return message('Open a .NET assembly', 'Drop a .dll or .exe here, or press Ctrl+O.');
  if (view === 'il' && !isMethod) return message('No IL here', 'Select a method to see its IL.');
  try {
    const base = `/modules/${cur.mod}`;
    const data = await getJson(`${base}/${view}/${cur.token}`);
    if (no !== loadNo) return;
    code.replaceChildren(...(view === 'il' ? ilLines(data) : csLines(data.text)));
    code.scrollTop = 0;
    if (view === 'il' && !data.length) message('No body', 'This method is abstract or external.');
    code.querySelector('.hit')?.scrollIntoView({ block: 'center' });
  } catch (e) {
    if (no === loadNo) message(e.status === 501 ? 'Not built yet' : 'Could not show this', e.message);
  }
}
function message(title, text) { const d = el('div', 'msg'); d.append(el('b', '', title), el('div', '', text)); $('code').replaceChildren(d); }

function ilLines(lines) {
  return lines.map(l => {
    const r = el('div', 'ln il');
    r.dataset.n = l.index;
    r.dataset.off = l.offset;
    r.title = 'Double-click to edit';
    if (cur.line === l.index) r.classList.add('hit');
    const op = el('span', l.operand.startsWith('"') ? 'str' : '', l.operand);
    const branch = /^IL_([0-9A-F]+)$/i.exec(l.operand);
    if (l.operandToken) link(op, l.operandToken);
    else if (branch) {
      op.classList.add('link');
      op.onclick = () => {
        document.querySelectorAll('.hit').forEach(x => x.classList.remove('hit'));
        const t = document.querySelector(`.il[data-off="${parseInt(branch[1], 16)}"]`);
        t?.classList.add('hit'); t?.scrollIntoView({ block: 'nearest' });
      };
    }
    r.append(el('span', 'off', 'IL_' + l.offset.toString(16).toUpperCase().padStart(4, '0')), el('span', 'op', l.opCode), op);
    r.ondblclick = () => editIL(l);
    return r;
  });
}
function link(e, token) { const mod = cur.mod; e.classList.add('link'); e.onclick = () => go(mod, token); }

const KEYWORDS = new Set(('abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get goto if implicit in init int interface internal is lock long namespace new null object operator out override params private protected public readonly record ref return sbyte sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while yield async await').split(' '));
const TOKEN = /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|(\$?@"(?:[^"]|"")*"|@\$"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+')|(\b\d[\w.]*)|([A-Za-z_]\w*)/g;

function csLines(text) {
  const byName = modules.get(cur.mod).byName, byToken = modules.get(cur.mod).byToken;
  const out = [];
  let line;
  const next = () => { line = el('div', 'ln'); line.dataset.n = out.length + 1; out.push(line); };
  const put = (s, make) => s.split('\n').forEach((part, i) => { if (i) next(); if (part) line.append(make ? make(part) : part); });
  next();
  let at = 0;
  text = text.replace(/\r/g, '');
  for (const m of text.matchAll(TOKEN)) {
    put(text.slice(at, m.index));
    at = m.index + m[0].length;
    const [s, com, str, num, id] = m;
    if (com || str || num) put(s, p => el('span', com ? 'com' : str ? 'str' : 'num', p));
    else if (KEYWORDS.has(id)) put(s, p => el('span', 'kw', p));
    else {
      // Name based, so only link when exactly one thing in the module has this name.
      const found = byName.get(id), target = found?.length === 1 ? byToken.get(found[0]) : null;
      const cls = target ? (target.type ? (target.kind === 'method' ? 'method' : '') : 'type') : (/^\s*\(/.test(text.slice(at, at + 9)) ? 'method' : '');
      const sp = el('span', cls, s);
      if (target && target.token !== cur.token) link(sp, target.token);
      line.append(sp);
    }
  }
  put(text.slice(at));
  return out;
}

// ---------- search and references ----------
function results(title, rows) {
  $('results').hidden = false;
  $('resultsTitle').textContent = `${title} (${rows.length})`;
  $('resultList').replaceChildren(...rows.slice(0, 1000).map(r => {
    const d = el('div', 'row');
    d.tabIndex = 0;
    d.append(el('span', '', r.name), el('span', 'txt', r.text));
    d.onclick = () => go(r.mod, r.token, r.line);
    d.onkeydown = e => { if (e.key === 'Enter') d.onclick(); };
    return d;
  }));
  if (!rows.length) $('resultList').replaceChildren(el('div', 'msg', 'Nothing found.'));
}

const search = guard(async () => {
  const q = $('search').value.trim();
  if (!q) return;
  const rows = [], low = q.toLowerCase();
  let warn = '';
  for (const m of modules.values()) {
    for (const n of m.byToken.values())
      if (n.name.toLowerCase().includes(low) || hex(n.token).toLowerCase() === low)
        rows.push({ mod: m.id, token: n.token, name: (n.type ? n.type.full + '.' : '') + (n.full || n.name), text: n.kind });
    try {
      for (const r of await getJson(`/modules/${m.id}/strings?q=${encodeURIComponent(q)}`))
        rows.push({ mod: m.id, token: r.methodToken, line: r.index, name: r.method, text: r.text });
    } catch (e) { warn = e.message; }
  }
  results(`Search: ${q}`, rows);
  status(warn || 'Ready', !!warn);
});

const findRefs = guard(async () => {
  const n = node();
  if (!n) return;
  const mod = cur.mod;
  const list = await getJson(`/modules/${mod}/refs/${cur.token}`);
  results(`References to ${n.name}`, list.map(r => ({ mod, token: r.methodToken, line: r.index, name: r.method, text: r.text })));
});

// ---------- editing ----------
function patched(text) { modules.get(cur.mod).patched = true; renderTree(); renderCode(); status(text); }

function dialog(id, errorId, submit) {
  const d = $(id);
  $(errorId).textContent = '';
  d.querySelector('[data-close]').onclick = () => d.close();
  d.querySelector('form').onsubmit = async e => {
    e.preventDefault();
    try { await submit(); d.close(); } catch (err) { $(errorId).textContent = err.message; }
  };
  d.showModal();
}

function editIL(l) {
  $('opcode').value = l.opCode; $('operand').value = l.operandToken ? hex(l.operandToken) : l.operand;
  dialog('ilDialog', 'ilError', async () => {
    await postJson(`/modules/${cur.mod}/patch/${cur.token}`, { index: l.index, opCode: $('opcode').value.trim(), operand: $('operand').value.trim() });
    patched(`Patched instruction ${l.index}`);
  });
  $('opcode').select();
}

// Pulls the statements out of a decompiled method so they can be edited.
function bodyOf(text) {
  const open = text.indexOf('{'), close = text.lastIndexOf('}');
  if (open < 0) { const arrow = text.indexOf('=>'); return arrow < 0 ? '' : 'return ' + text.slice(arrow + 2).trim(); }
  const lines = text.slice(open + 1, close).replace(/^\s*\n|\s+$/g, '').split('\n');
  const pad = Math.min(...lines.filter(x => x.trim()).map(x => /^\s*/.exec(x)[0].length), 99);
  return lines.map(x => x.slice(pad)).join('\n');
}

const editBody = guard(async () => {
  const n = node();
  if (n?.kind !== 'method') return;
  let text = '', note = '';
  try { text = bodyOf((await getJson(`/modules/${cur.mod}/csharp/${cur.token}`)).text); } catch (e) { note = e.message; }
  $('bodySig').textContent = n.display;
  $('bodyText').value = text;
  dialog('bodyDialog', 'bodyError', async () => {
    const r = await (await postJson(`/modules/${cur.mod}/body/${cur.token}`, { text: $('bodyText').value })).json();
    if (!r.ok) throw new Error(r.errors.join('\n'));
    patched(`Compiled ${n.name}`);
  });
  $('bodyError').textContent = note;
});

// ---------- wiring ----------
$('open').onclick = () => $('file').click();
$('file').onchange = e => { openFiles([...e.target.files]); e.target.value = ''; };
$('save').onclick = save; $('back').onclick = back; $('forward').onclick = forward;
$('edit').onclick = editBody; $('refs').onclick = findRefs;
$('closeResults').onclick = () => { $('results').hidden = true; };
$('search').onkeydown = e => { if (e.key === 'Enter') search(); };
document.querySelectorAll('#tabs [data-view]').forEach(b => { b.onclick = () => { view = b.dataset.view; renderCode(); }; });

document.addEventListener('keydown', e => {
  if (document.querySelector('dialog[open]')) return;
  const k = e.key.toLowerCase(), ctrl = e.ctrlKey || e.metaKey;
  const act = ctrl && k === 'o' ? () => $('file').click() : ctrl && k === 's' ? save : ctrl && k === 'k' ? () => $('search').select()
    : e.altKey && k === 'arrowleft' ? back : e.altKey && k === 'arrowright' ? forward
    : k === 'x' && !ctrl && !e.altKey && e.target.tagName !== 'INPUT' ? findRefs : null;
  if (act) { e.preventDefault(); act(); }
});
$('tree').addEventListener('keydown', e => {
  const rows = [...$('tree').querySelectorAll('.row')], i = rows.findIndex(r => r.classList.contains('sel'));
  const move = { ArrowDown: 1, ArrowUp: -1 }[e.key];
  if (move) {
    e.preventDefault();
    for (let j = i + move; rows[j]; j += move) if (rows[j].querySelector('.ic').className !== 'ic ns' && !rows[j].querySelector('.ic.module')) { rows[j].click(); break; }
  } else if ((e.key === 'ArrowRight' || e.key === 'ArrowLeft') && !e.altKey && rows[i]?.getAttribute('aria-expanded') === String(e.key === 'ArrowLeft')) rows[i].querySelector('.tw').click();
});
addEventListener('dragover', e => { e.preventDefault(); document.body.classList.add('drop'); });
addEventListener('dragleave', e => { if (!e.relatedTarget) document.body.classList.remove('drop'); });
addEventListener('drop', e => { e.preventDefault(); document.body.classList.remove('drop'); openFiles([...e.dataTransfer.files]); });
addEventListener('beforeunload', e => { if ([...modules.values()].some(m => m.patched)) e.preventDefault(); });
$('split').onpointerdown = e => {
  $('split').setPointerCapture(e.pointerId);
  $('split').onpointermove = m => { $('tree').style.width = Math.max(140, m.clientX) + 'px'; };
  $('split').onpointerup = () => { $('split').onpointermove = null; };
};

guard(async () => {
  renderCode();
  const s = await getJson('/modules');
  s.modules.forEach(addModule);
  if (s.errors.length) status(s.errors.join('; '), true);
  else if (s.demo) status('Demo data. Start without --demo to use the real engine.');
})();
