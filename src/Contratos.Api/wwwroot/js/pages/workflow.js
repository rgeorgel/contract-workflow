import { api, ApiError } from '../api.js';
import { requireUser } from '../auth.js';
import { h, icon } from '../ui/dom.js';
import { setBusy } from '../ui/form.js';
import { confirmModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';
import { formatDateTime } from '../utils/format.js';

await requireUser();

// ---------- Constantes ----------

const NODE_W = 200;
const NODE_H = 64;
const GRID = 10;
const SVG_NS = 'http://www.w3.org/2000/svg';
const MAX_NAME = 40;

const KINDS = {
  Start: { label: 'Rascunho', caption: 'Início · editável', cls: 'start', help: 'Onde o contrato nasce. Dá para editar. Só existe um.' },
  Review: { label: 'Em análise', caption: 'Em análise', cls: 'review', help: 'O contrato fica travado, esperando alguém agir.' },
  Approved: { label: 'Aprovado', caption: 'Aprovado · pode enviar', cls: 'approved', help: 'Travado para edição e liberado para enviar para assinatura.' },
};
const ROLES = [
  { id: 'Admin', label: 'Admins', short: 'Admin' },
  { id: 'Editor', label: 'Editores', short: 'Editor' },
  { id: 'Leitor', label: 'Leitores', short: 'Leitor' },
];
const ROLE_LABEL = { Admin: 'Admin', Editor: 'Editor', Leitor: 'Leitor' };
const NORMAL = { top: [0, -1], right: [1, 0], bottom: [0, 1], left: [-1, 0] };
const ICON_UNDO = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 14 4 9l5-5"/><path d="M4 9h11a5 5 0 0 1 0 10h-3"/></svg>';
const ICON_REDO = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m15 14 5-5-5-5"/><path d="M20 9H9a5 5 0 0 0 0 10h3"/></svg>';

// ---------- Estado ----------

/** O que veio do servidor (membros, padrão, quem salvou). */
let wf = null;
let etag = null;
/** O que está sendo editado: { active, flow: { stages, transitions } }. */
let model = null;
let savedJson = '';
/** { type: 'stage' | 'transition', id } */
let selected = null;
let serverErrors = [];
let readOnly = true;
const past = [];
const future = [];
const view = { x: 0, y: 0, k: 1 };
/** Snapshot guardado ao focar um campo de texto; vira um passo do "desfazer" na primeira tecla. */
let pendingEdit = null;

const $ = (sel) => document.querySelector(sel);
const els = {
  main: $('[data-main]'), canvas: $('[data-canvas]'), viewport: $('[data-viewport]'),
  edges: $('[data-edges]'), labels: $('[data-labels]'), nodes: $('[data-nodes]'), panel: $('[data-panel]'),
  stats: $('[data-stats]'), state: $('[data-state]'), dirty: $('[data-dirty]'), tools: $('[data-tools]'),
  undo: $('[data-undo]'), redo: $('[data-redo]'), save: $('[data-save]'), alert: $('[data-alert]'),
};
els.undo.append(icon(ICON_UNDO));
els.redo.append(icon(ICON_REDO));

const stages = () => model.flow.stages;
const transitions = () => model.flow.transitions;
const stageById = (id) => stages().find((s) => s.id === id);
const transitionById = (id) => transitions().find((t) => t.id === id);
const isSelected = (type, id) => selected?.type === type && selected.id === id;
const snapshot = () => JSON.stringify(model);
const dirty = () => snapshot() !== savedJson;
const memberName = (id) => wf.members.find((m) => m.id === id)?.name ?? 'Pessoa que saiu';
const departmentsOf = (t) => t.departmentIds ?? [];
const departmentName = (id) => (wf.departments ?? []).find((d) => d.id === id)?.name ?? 'Departamento excluído';

// ---------- Histórico ----------

function record(json = snapshot()) {
  past.push(json);
  if (past.length > 100) past.shift();
  future.length = 0;
}

/** Uma mudança no desenho: entra no histórico e redesenha. */
function change(fn, { panel = true } = {}) {
  record();
  fn();
  serverErrors = [];
  renderAll({ panel });
}

function undo() {
  if (!past.length) return;
  future.push(snapshot());
  model = JSON.parse(past.pop());
  if (selected && !(selected.type === 'stage' ? stageById(selected.id) : transitionById(selected.id))) selected = null;
  renderAll();
}

function redo() {
  if (!future.length) return;
  past.push(snapshot());
  model = JSON.parse(future.pop());
  if (selected && !(selected.type === 'stage' ? stageById(selected.id) : transitionById(selected.id))) selected = null;
  renderAll();
}

function newId(prefix, taken) {
  let id;
  do id = `${prefix}-${Math.random().toString(36).slice(2, 8)}`; while (taken.some((x) => x.id === id));
  return id;
}

function uniqueName(base) {
  const names = new Set(stages().map((s) => s.name.trim().toLowerCase()));
  if (!names.has(base.toLowerCase())) return base;
  for (let i = 2; ; i++) if (!names.has(`${base} ${i}`.toLowerCase())) return `${base} ${i}`;
}

// ---------- Conferência (espelha a validação do servidor) ----------

function actorsOf(t) {
  return [
    ...t.roles.map((r) => ROLE_LABEL[r] ?? r),
    ...departmentsOf(t).map(departmentName),
    ...t.userIds.map(memberName),
    ...(t.creator ? ['quem criou'] : []),
  ];
}

const hasActor = (t) => t.roles.length > 0 || t.userIds.length > 0 || departmentsOf(t).length > 0 || t.creator;
const onlyBlockedCreator = (t) => t.blockCreator && t.creator && !t.roles.length && !t.userIds.length && !departmentsOf(t).length;

function validate(flow) {
  const issues = [];
  const name = (id) => flow.stages.find((s) => s.id === id)?.name ?? '?';
  const seen = new Map();
  for (const s of flow.stages) {
    const n = s.name.trim();
    if (!n) issues.push('Todo status precisa de um nome.');
    else if (seen.has(n.toLowerCase())) issues.push(`Há mais de um status chamado “${n}”.`);
    seen.set(n.toLowerCase(), s);
  }
  const starts = flow.stages.filter((s) => s.kind === 'Start').length;
  if (starts !== 1) issues.push(starts === 0 ? 'Marque um status como Rascunho (onde o contrato começa).' : 'Só um status pode ser o Rascunho.');
  if (!flow.stages.some((s) => s.kind === 'Approved')) issues.push('Marque pelo menos um status como Aprovado (de onde o contrato pode ser enviado).');

  const pairs = new Set();
  for (const t of flow.transitions) {
    const label = t.name.trim() || `${name(t.from)} → ${name(t.to)}`;
    if (!t.name.trim()) issues.push(`Dê um nome à ação de “${name(t.from)}” para “${name(t.to)}”.`);
    if (!hasActor(t)) issues.push(`Escolha quem pode fazer a ação “${label}”.`);
    else if (onlyBlockedCreator(t)) issues.push(`Na ação “${label}”, só quem criou poderia agir, mas quem criou está bloqueado.`);
    const key = `${t.from}>${t.to}`;
    if (pairs.has(key)) issues.push(`Há mais de uma ação de “${name(t.from)}” para “${name(t.to)}”.`);
    pairs.add(key);
  }
  if (issues.length || starts !== 1) return issues;

  // Caminho: do rascunho até um aprovado, todo status alcançável, ninguém preso em análise.
  const start = flow.stages.find((s) => s.kind === 'Start');
  const reach = new Set([start.id]);
  const stack = [start.id];
  while (stack.length) {
    const id = stack.pop();
    for (const t of flow.transitions.filter((x) => x.from === id)) if (!reach.has(t.to)) { reach.add(t.to); stack.push(t.to); }
  }
  if (!flow.stages.some((s) => s.kind === 'Approved' && reach.has(s.id))) issues.push('Não há caminho do Rascunho até um status Aprovado.');
  for (const s of flow.stages) if (s.kind !== 'Start' && !reach.has(s.id)) issues.push(`Nenhuma ação leva o contrato até “${s.name}”.`);
  for (const s of flow.stages) {
    if (s.kind === 'Review' && !flow.transitions.some((t) => t.from === s.id)) issues.push(`O contrato ficaria preso em “${s.name}”: adicione uma ação que saia dele.`);
  }
  return issues;
}

// ---------- Geometria das setas ----------

const center = (s) => ({ x: s.x + NODE_W / 2, y: s.y + NODE_H / 2 });

function port(s, side) {
  switch (side) {
    case 'top': return { x: s.x + NODE_W / 2, y: s.y };
    case 'right': return { x: s.x + NODE_W, y: s.y + NODE_H / 2 };
    case 'bottom': return { x: s.x + NODE_W / 2, y: s.y + NODE_H };
    default: return { x: s.x, y: s.y + NODE_H / 2 };
  }
}

/** Algum outro status fica no caminho reto entre os dois? Então a seta faz um arco por cima ou por baixo. */
function obstructed(from, to) {
  const a = center(from);
  const b = center(to);
  const m = 12;
  return stages().some((s) => {
    if (s === from || s === to) return false;
    for (let i = 1; i < 20; i++) {
      const x = a.x + ((b.x - a.x) * i) / 20;
      const y = a.y + ((b.y - a.y) * i) / 20;
      if (x > s.x - m && x < s.x + NODE_W + m && y > s.y - m && y < s.y + NODE_H + m) return true;
    }
    return false;
  });
}

function bezier(p1, c1, c2, p2, t) {
  const u = 1 - t;
  return {
    x: u * u * u * p1.x + 3 * u * u * t * c1.x + 3 * u * t * t * c2.x + t * t * t * p2.x,
    y: u * u * u * p1.y + 3 * u * u * t * c1.y + 3 * u * t * t * c2.y + t * t * t * p2.y,
  };
}

function geometry(t) {
  const from = stageById(t.from);
  const to = stageById(t.to);
  const a = center(from);
  const b = center(to);
  const dx = b.x - a.x;
  const dy = b.y - a.y;
  const horizontal = Math.abs(dx) >= Math.abs(dy) * 0.9;
  const blocked = obstructed(from, to);
  let s1;
  let s2;
  if (horizontal) {
    if (blocked) s1 = s2 = dx >= 0 ? 'top' : 'bottom';
    else { s1 = dx >= 0 ? 'right' : 'left'; s2 = dx >= 0 ? 'left' : 'right'; }
  } else if (blocked) s1 = s2 = dy >= 0 ? 'right' : 'left';
  else { s1 = dy >= 0 ? 'bottom' : 'top'; s2 = dy >= 0 ? 'top' : 'bottom'; }

  const p1 = port(from, s1);
  const p2 = port(to, s2);
  let k;
  if (s1 === s2) k = 60 + Math.abs(horizontal ? dx : dy) * 0.15;
  else k = Math.max(40, Math.hypot(p2.x - p1.x, p2.y - p1.y) * 0.35);
  const c1 = { x: p1.x + NORMAL[s1][0] * k, y: p1.y + NORMAL[s1][1] * k };
  const c2 = { x: p2.x + NORMAL[s2][0] * k, y: p2.y + NORMAL[s2][1] * k };

  // Ida e volta entre os mesmos status: cada seta de um lado, para as duas (e os nomes) aparecerem.
  const reverse = s1 !== s2 && transitions().some((o) => o.from === t.to && o.to === t.from);
  if (reverse) {
    const off = t.from < t.to ? -1 : 1;
    const axis = s1 === 'left' || s1 === 'right' ? 'y' : 'x';
    p1[axis] += off * 12; p2[axis] += off * 12;
    c1[axis] += off * 40; c2[axis] += off * 40;
  }
  return { d: `M${p1.x},${p1.y} C${c1.x},${c1.y} ${c2.x},${c2.y} ${p2.x},${p2.y}`, mid: bezier(p1, c1, c2, p2, 0.5) };
}

// ---------- Desenho ----------

function svg(tag, attrs = {}) {
  const el = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
  return el;
}

function marker(id, cls) {
  const m = svg('marker', { id, class: cls, viewBox: '0 0 10 10', refX: 9, refY: 5, markerWidth: 9, markerHeight: 9, markerUnits: 'userSpaceOnUse', orient: 'auto' });
  m.append(svg('path', { d: 'M0,0 L10,5 L0,10 z' }));
  return m;
}

function nodeEl(s) {
  const kind = KINDS[s.kind] ?? KINDS.Review;
  const el = h('div', {
    class: `wf-node wf-node--${kind.cls}${isSelected('stage', s.id) ? ' is-selected' : ''}`,
    dataset: { stage: s.id }, tabindex: '0', role: 'button',
    'aria-label': `Status ${s.name || 'sem nome'}, ${kind.label}`,
  },
  h('span', { class: 'wf-node__name' }, s.name.trim() || 'Sem nome'),
  h('span', { class: 'wf-node__kind' }, kind.caption),
  readOnly ? null : ['top', 'right', 'bottom', 'left'].map((side) =>
    h('span', { class: `wf-handle wf-handle--${side}`, dataset: { side }, title: 'Arraste até outro status para criar uma ação' })));
  el.style.left = `${s.x}px`;
  el.style.top = `${s.y}px`;
  return el;
}

function renderCanvas() {
  const relatedToStage = selected?.type === 'stage' ? selected.id : null;
  const defs = svg('defs');
  defs.append(marker('wf-arrow', 'wf-arrow'), marker('wf-arrow-active', 'wf-arrow wf-arrow--active'));
  const paths = [];
  const labels = [];
  for (const t of transitions()) {
    if (!stageById(t.from) || !stageById(t.to)) continue;
    const g = geometry(t);
    const active = isSelected('transition', t.id) || t.from === relatedToStage || t.to === relatedToStage;
    paths.push(svg('path', { d: g.d, class: `wf-edge${isSelected('transition', t.id) ? ' is-selected' : active ? ' is-related' : ''}`, 'marker-end': `url(#${active ? 'wf-arrow-active' : 'wf-arrow'})` }));
    paths.push(svg('path', { d: g.d, class: 'wf-edge-hit', 'data-transition': t.id }));

    const who = actorsOf(t);
    const whoText = who.length > 2 ? `${who.slice(0, 2).join(' · ')} +${who.length - 2}` : who.join(' · ');
    const invalid = !t.name.trim() || !hasActor(t) || onlyBlockedCreator(t);
    const label = h('button', {
      type: 'button', class: `wf-label${isSelected('transition', t.id) ? ' is-selected' : ''}${invalid ? ' is-invalid' : ''}`,
      dataset: { transition: t.id },
      title: `${t.name || 'Ação sem nome'}: ${who.join(', ') || 'ninguém escolhido'}${t.requiresComment ? ' · exige comentário' : ''}`,
    },
    h('strong', {}, t.name.trim() || 'Sem nome'),
    h('small', {}, `${whoText || 'Quem pode?'}${t.requiresComment ? ' · 💬' : ''}`));
    label.style.left = `${g.mid.x}px`;
    label.style.top = `${g.mid.y}px`;
    labels.push(label);
  }
  els.edges.replaceChildren(defs, ...paths);
  els.labels.replaceChildren(...labels);
  els.nodes.replaceChildren(...stages().map(nodeEl));
  separateLabels(labels);
}

/** Nomes de ações que caíram um em cima do outro (ou de um status) descem até ficarem livres. */
function separateLabels(labels) {
  const boxes = stages().map((s) => ({ x: s.x, y: s.y, w: NODE_W, h: NODE_H }));
  for (const el of labels) {
    const w = el.offsetWidth;
    const hgt = el.offsetHeight;
    let x = parseFloat(el.style.left) - w / 2;
    let y = parseFloat(el.style.top) - hgt / 2;
    for (let tries = 0; tries < 12; tries++) {
      const hit = boxes.find((b) => x < b.x + b.w + 4 && x + w + 4 > b.x && y < b.y + b.h + 4 && y + hgt + 4 > b.y);
      if (!hit) break;
      y = hit.y + hit.h + 6;
    }
    boxes.push({ x, y, w, h: hgt });
    el.style.top = `${y + hgt / 2}px`;
  }
}

function applyView() {
  els.viewport.style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.k})`;
  els.canvas.style.backgroundPosition = `${view.x}px ${view.y}px`;
  els.canvas.style.backgroundSize = `${20 * view.k}px ${20 * view.k}px`;
}

function renderToolbar() {
  const n = stages().length;
  const m = transitions().length;
  els.stats.textContent = `${n} ${n === 1 ? 'status' : 'status'} · ${m} ${m === 1 ? 'ação' : 'ações'}`;
  els.state.replaceChildren(model.active
    ? h('span', { class: 'badge badge--success' }, 'Ligado')
    : h('span', { class: 'badge badge--neutral' }, 'Desligado'));
  const isDirty = dirty();
  els.dirty.hidden = !isDirty;
  els.save.disabled = !isDirty;
  els.undo.disabled = !past.length;
  els.redo.disabled = !future.length;
}

function renderAll({ panel = true } = {}) {
  renderCanvas();
  renderToolbar();
  if (panel) renderPanel();
}

// ---------- Painel ----------

/** Campo de texto ligado ao modelo: a primeira tecla depois de focar vira um passo do "desfazer". */
function textInput(value, onInput, attrs = {}) {
  const input = h('input', { class: 'input', value, maxlength: MAX_NAME, disabled: readOnly, ...attrs });
  input.addEventListener('focus', () => { pendingEdit = snapshot(); });
  input.addEventListener('input', () => {
    if (pendingEdit) { record(pendingEdit); pendingEdit = null; }
    onInput(input.value);
    serverErrors = [];
    renderCanvas();
    renderToolbar();
  });
  input.addEventListener('blur', () => { pendingEdit = null; });
  return input;
}

function check(label, checked, onChange, hint) {
  const input = h('input', { type: 'checkbox', checked, disabled: readOnly });
  input.addEventListener('change', () => change(() => onChange(input.checked)));
  return h('label', { class: 'check' }, input, h('span', {}, label, hint ? h('small', {}, hint) : null));
}

function panelHead(title) {
  return h('div', { class: 'wf-panel__head' },
    h('h2', {}, title),
    h('button', { type: 'button', class: 'btn btn--ghost btn--sm', onclick: () => select(null) }, 'Fechar'));
}

function kindBadge(s) {
  const cls = { Start: 'info', Review: 'warning', Approved: 'success' }[s.kind] ?? 'neutral';
  return h('span', { class: `badge badge--${cls}` }, s.name.trim() || 'Sem nome');
}

function flowPanel() {
  const issues = [...new Set([...validate(model.flow), ...serverErrors])];
  const toggle = h('input', { type: 'checkbox', role: 'switch', checked: model.active, disabled: readOnly, id: 'wf-active' });
  toggle.addEventListener('change', () => change(() => { model.active = toggle.checked; }));
  const turningOff = wf.active && !model.active && wf.contractsInApproval > 0;

  return [
    h('div', { class: 'wf-panel__section' },
      h('h2', {}, 'Fluxo'),
      h('label', { class: 'switch', for: 'wf-active' }, toggle, model.active ? 'Aprovação ligada' : 'Aprovação desligada'),
      h('p', { class: 'muted' }, model.active
        ? 'Os contratos passam por este fluxo antes de irem para assinatura. Sem o status Aprovado, o botão Enviar não aparece.'
        : 'Admins e Editores enviam os contratos direto para assinatura, sem aprovação.'),
      turningOff
        ? h('div', { class: 'alert alert--warning' }, `Ao salvar, ${wf.contractsInApproval === 1 ? 'o contrato em aprovação volta' : `os ${wf.contractsInApproval} contratos em aprovação voltam`} para o rascunho.`)
        : null),
    h('div', { class: 'wf-panel__section' },
      h('h3', {}, 'Conferência'),
      issues.length
        ? h('ul', { class: 'wf-issues' }, issues.map((i) => h('li', {}, i)))
        : h('p', { class: 'wf-ok' }, '✓ O fluxo está completo.')),
    readOnly ? null : h('div', { class: 'wf-panel__section' },
      h('h3', {}, 'Como editar'),
      h('ul', { class: 'wf-legend' },
        h('li', {}, h('span', { class: 'wf-swatch wf-swatch--start' }), h('span', {}, 'Passe o mouse num status e arraste um dos pontos azuis até outro status para criar uma ação.')),
        h('li', {}, h('span', { class: 'wf-swatch wf-swatch--review' }), h('span', {}, 'Solte num espaço vazio para criar um status novo, já ligado.')),
        h('li', {}, h('span', { class: 'wf-swatch wf-swatch--approved' }), h('span', {}, 'Clique num status ou numa ação para editar. Delete apaga o que está selecionado.')))),
    h('div', { class: 'wf-panel__section' },
      h('h3', {}, 'Tipos de status'),
      h('ul', { class: 'wf-legend' }, Object.entries(KINDS).map(([, k]) =>
        h('li', {}, h('span', { class: `wf-swatch wf-swatch--${k.cls}` }), h('span', {}, h('strong', {}, k.label), ': ', k.help))))),
    h('div', { class: 'wf-panel__section' },
      h('p', { class: 'muted' }, 'O envio pela API pública não passa pelo fluxo: a chave de API é criada por um Admin e envia direto.'),
      h('p', { class: 'muted' }, wf.isDefault
        ? 'Este é o fluxo padrão: ainda não foi personalizado.'
        : `Salvo ${wf.updatedByName ? `por ${wf.updatedByName} ` : ''}em ${formatDateTime(wf.updatedAt)}.`)),
  ];
}

function stagePanel(s) {
  const otherStart = stages().some((x) => x.kind === 'Start' && x.id !== s.id);
  const kinds = h('div', { class: 'wf-kinds', role: 'radiogroup', 'aria-label': 'Tipo do status' }, Object.entries(KINDS).map(([kind, k]) => {
    const input = h('input', {
      type: 'radio', name: 'wf-kind', value: kind, checked: s.kind === kind,
      // O rascunho só deixa de ser rascunho quando outro status vira o rascunho.
      disabled: readOnly || (s.kind === 'Start' && kind !== 'Start'),
    });
    input.addEventListener('change', () => change(() => {
      if (kind === 'Start') for (const x of stages()) if (x.kind === 'Start') x.kind = 'Review';
      s.kind = kind;
    }));
    return h('label', { class: 'wf-kind' }, input, h('strong', {}, k.label), h('small', {}, k.help));
  }));

  const outgoing = transitions().filter((t) => t.from === s.id);
  const incoming = transitions().filter((t) => t.to === s.id);
  const linkList = (list, other) => (list.length
    ? h('ul', { class: 'wf-links' }, list.map((t) => h('li', {},
      h('button', { type: 'button', onclick: () => select({ type: 'transition', id: t.id }) }, t.name.trim() || 'Sem nome'),
      h('span', {}, ` ${other(t)}`))))
    : h('p', { class: 'muted' }, 'Nenhuma.'));

  return [
    panelHead('Status'),
    h('div', { class: 'wf-panel__section' },
      h('div', { class: 'field' },
        h('label', { class: 'field__label', for: 'wf-stage-name' }, 'Nome'),
        textInput(s.name, (v) => { s.name = v; }, { id: 'wf-stage-name', 'data-focus': '' }),
        h('p', { class: 'field__hint' }, 'Aparece no contrato e na lista, ex.: “Jurídico”, “Diretoria”.')),
      h('div', { class: 'field' }, h('span', { class: 'field__label' }, 'Tipo'), kinds,
        s.kind === 'Start' && !otherStart ? h('p', { class: 'field__hint' }, 'Para trocar o rascunho, marque outro status como Rascunho.') : null)),
    h('div', { class: 'wf-panel__section' },
      h('h3', {}, 'Ações que saem daqui'), linkList(outgoing, (t) => `→ ${stageById(t.to)?.name ?? ''}`),
      h('h3', {}, 'Ações que chegam aqui'), linkList(incoming, (t) => `← ${stageById(t.from)?.name ?? ''}`)),
    readOnly ? null : h('div', { class: 'wf-panel__section' },
      h('button', {
        type: 'button', class: 'btn btn--ghost btn--sm is-danger-text wf-danger', disabled: s.kind === 'Start' && !otherStart,
        title: s.kind === 'Start' ? 'O rascunho não pode ser excluído' : null, onclick: () => removeSelected(),
      }, 'Excluir status')),
  ];
}

function transitionPanel(t) {
  const from = stageById(t.from);
  const to = stageById(t.to);
  const canFlip = !transitions().some((o) => o.from === t.to && o.to === t.from);
  const people = wf.members.length
    ? h('div', { class: 'wf-people' }, [...wf.members, ...t.userIds.filter((id) => !wf.members.some((m) => m.id === id)).map((id) => ({ id, name: 'Pessoa que saiu', role: null }))]
      .map((m) => check(`${m.name}${m.role ? ` (${ROLE_LABEL[m.role]})` : ''}`, t.userIds.includes(m.id), (on) => {
        t.userIds = on ? [...t.userIds, m.id] : t.userIds.filter((x) => x !== m.id);
      })))
    : null;

  return [
    panelHead('Ação'),
    h('div', { class: 'wf-panel__section' },
      h('div', { class: 'wf-route' }, kindBadge(from), h('span', { 'aria-hidden': 'true' }, '→'), kindBadge(to),
        readOnly ? null : h('button', {
          type: 'button', class: 'btn btn--link', disabled: !canFlip,
          title: canFlip ? null : 'Já existe a ação no sentido contrário',
          onclick: () => change(() => { [t.from, t.to] = [t.to, t.from]; }),
        }, 'Inverter')),
      h('div', { class: 'field' },
        h('label', { class: 'field__label', for: 'wf-transition-name' }, 'Nome do botão'),
        textInput(t.name, (v) => { t.name = v; }, { id: 'wf-transition-name', 'data-focus': '' }),
        h('p', { class: 'field__hint' }, 'É o botão que aparece no contrato, ex.: “Aprovar”, “Devolver para ajustes”.'))),
    h('div', { class: 'wf-panel__section' },
      h('h3', {}, 'Quem pode fazer'),
      h('div', { class: 'wf-checks' },
        ROLES.map((r) => check(r.label, t.roles.includes(r.id), (on) => {
          t.roles = on ? [...t.roles, r.id] : t.roles.filter((x) => x !== r.id);
        })),
        check('Quem criou o contrato', t.creator, (on) => { t.creator = on; }, 'Mesmo que o perfil não esteja marcado.')),
      h('div', { class: 'field' }, h('span', { class: 'field__label' }, 'Departamentos'),
        (wf.departments ?? []).length
          ? h('div', { class: 'wf-checks' }, wf.departments.map((d) => check(d.name, departmentsOf(t).includes(d.id), (on) => {
            t.departmentIds = on ? [...departmentsOf(t), d.id] : departmentsOf(t).filter((x) => x !== d.id);
          }, d.memberCount ? `${d.memberCount} ${d.memberCount === 1 ? 'pessoa' : 'pessoas'}` : 'Ninguém neste departamento ainda.')))
          : h('p', { class: 'field__hint' }, 'Nenhum ainda. ', h('a', { href: '/users.html#departamentos' }, 'Crie departamentos'), ' como Jurídico ou Contabilidade em Usuários.')),
      people ? h('div', { class: 'field' }, h('span', { class: 'field__label' }, 'Pessoas específicas'), people) : null),
    h('div', { class: 'wf-panel__section' },
      h('h3', {}, 'Regras'),
      h('div', { class: 'wf-checks' },
        check('Quem criou o contrato não pode fazer esta ação', t.blockCreator, (on) => { t.blockCreator = on; },
          'Ex.: ninguém aprova o próprio contrato, mesmo sendo Admin.'),
        check('Exige comentário', t.requiresComment, (on) => { t.requiresComment = on; },
          'Ex.: dizer o que ajustar ao devolver. O comentário vai no e-mail para quem criou.'))),
    readOnly ? null : h('div', { class: 'wf-panel__section' },
      h('button', { type: 'button', class: 'btn btn--ghost btn--sm is-danger-text wf-danger', onclick: () => removeSelected() }, 'Excluir ação')),
  ];
}

function renderPanel() {
  const s = selected?.type === 'stage' ? stageById(selected.id) : null;
  const t = selected?.type === 'transition' ? transitionById(selected.id) : null;
  els.panel.replaceChildren(...[s ? stagePanel(s) : t ? transitionPanel(t) : flowPanel()].flat().filter(Boolean));
}

function select(next, { focusName = false } = {}) {
  selected = next;
  renderAll();
  if (focusName && !readOnly) els.panel.querySelector('[data-focus]')?.select();
}

// ---------- Edição ----------

function addStageAt(x, y, { from } = {}) {
  const id = newId('st', stages());
  change(() => {
    stages().push({ id, name: uniqueName('Novo status'), kind: 'Review', x: snap(x - NODE_W / 2), y: snap(y - NODE_H / 2) });
    if (from) transitions().push(newTransition(from, id));
  }, { panel: false });
  select({ type: 'stage', id }, { focusName: true });
}

function newTransition(from, to) {
  return {
    id: newId('ac', transitions()), from, to, name: stageById(to)?.kind === 'Approved' ? 'Aprovar' : 'Avançar',
    roles: ['Admin'], userIds: [], departmentIds: [], creator: false, blockCreator: false, requiresComment: false,
  };
}

function connect(from, to) {
  const existing = transitions().find((t) => t.from === from && t.to === to);
  if (existing) { select({ type: 'transition', id: existing.id }); return; }
  const t = newTransition(from, to);
  change(() => transitions().push(t), { panel: false });
  select({ type: 'transition', id: t.id }, { focusName: true });
}

function removeSelected() {
  if (!selected || readOnly) return;
  if (selected.type === 'stage') {
    const s = stageById(selected.id);
    if (!s || (s.kind === 'Start' && !stages().some((x) => x.kind === 'Start' && x.id !== s.id))) {
      toast('O rascunho não pode ser excluído.', 'error');
      return;
    }
    change(() => {
      model.flow.stages = stages().filter((x) => x.id !== s.id);
      model.flow.transitions = transitions().filter((t) => t.from !== s.id && t.to !== s.id);
    }, { panel: false });
  } else {
    const id = selected.id;
    change(() => { model.flow.transitions = transitions().filter((t) => t.id !== id); }, { panel: false });
  }
  select(null);
}

const snap = (v) => Math.round(v / GRID) * GRID;

/**
 * Da esquerda para a direita na ordem do fluxo, cada coluna centrada. A coluna é o caminho mais longo desde o
 * rascunho, sem contar as setas de volta (devolver, reabrir): assim "Aprovar direto" não puxa o Aprovado para perto.
 */
function autoLayout() {
  const start = stages().find((s) => s.kind === 'Start') ?? stages()[0];
  if (!start) return;
  const out = (id) => transitions().filter((t) => t.from === id && stageById(t.to));
  const state = new Map();
  const back = new Set();
  const order = [];
  const visit = (id) => {
    state.set(id, 'open');
    for (const t of out(id)) {
      if (state.get(t.to) === 'open') back.add(t.id);
      else if (!state.has(t.to)) visit(t.to);
    }
    state.set(id, 'done');
    order.push(id);
  };
  visit(start.id);
  const reached = new Set(state.keys());
  for (const s of stages()) if (!state.has(s.id)) visit(s.id);

  const layer = new Map(stages().map((s) => [s.id, 0]));
  for (const id of order.reverse()) {
    for (const t of out(id)) if (!back.has(t.id) && t.to !== start.id) layer.set(t.to, Math.max(layer.get(t.to), layer.get(id) + 1));
  }
  // Status soltos (nenhuma ação chega neles) vão para o fim, onde chamam atenção.
  const last = Math.max(...[...reached].map((id) => layer.get(id)));
  for (const s of stages()) if (!reached.has(s.id)) layer.set(s.id, last + 1);
  const columns = new Map();
  for (const s of stages()) {
    const l = layer.get(s.id);
    if (!columns.has(l)) columns.set(l, []);
    columns.get(l).push(s);
  }
  change(() => {
    for (const [l, list] of columns) {
      list.forEach((s, i) => {
        s.x = 80 + l * 440;
        s.y = snap(220 + (i - (list.length - 1) / 2) * 160);
      });
    }
  });
  fitView();
}

// ---------- Visão (zoom e arrastar o fundo) ----------

function toWorld(clientX, clientY) {
  const r = els.canvas.getBoundingClientRect();
  return { x: (clientX - r.left - view.x) / view.k, y: (clientY - r.top - view.y) / view.k };
}

function zoomAt(factor, clientX, clientY) {
  const r = els.canvas.getBoundingClientRect();
  const cx = clientX ?? r.left + r.width / 2;
  const cy = clientY ?? r.top + r.height / 2;
  const before = toWorld(cx, cy);
  view.k = Math.min(2, Math.max(0.3, view.k * factor));
  view.x = cx - r.left - before.x * view.k;
  view.y = cy - r.top - before.y * view.k;
  applyView();
}

function fitView() {
  const r = els.canvas.getBoundingClientRect();
  if (!stages().length || !r.width) return;
  // Margem extra em cima e embaixo para os arcos das setas que passam por fora.
  const minX = Math.min(...stages().map((s) => s.x)) - 40;
  const maxX = Math.max(...stages().map((s) => s.x + NODE_W)) + 40;
  const minY = Math.min(...stages().map((s) => s.y)) - 170;
  const maxY = Math.max(...stages().map((s) => s.y + NODE_H)) + 170;
  view.k = Math.min(1.1, Math.max(0.3, Math.min(r.width / (maxX - minX), r.height / (maxY - minY))));
  view.x = (r.width - (maxX - minX) * view.k) / 2 - minX * view.k;
  view.y = (r.height - (maxY - minY) * view.k) / 2 - minY * view.k;
  applyView();
}

// ---------- Ponteiro ----------

let gesture = null;
let draft = null;

els.canvas.addEventListener('pointerdown', (e) => {
  if (e.button !== 0) return;
  const handle = e.target.closest('.wf-handle');
  const node = e.target.closest('.wf-node');
  const edge = e.target.closest('[data-transition]');
  els.canvas.focus({ preventScroll: true });

  if (handle && node && !readOnly) {
    const from = stageById(node.dataset.stage);
    gesture = { mode: 'connect', from: from.id, start: port(from, handle.dataset.side) };
    els.canvas.classList.add('is-connecting');
    draft = svg('path', { class: 'wf-edge wf-edge--draft', 'marker-end': 'url(#wf-arrow-active)' });
    els.edges.append(draft);
  } else if (node) {
    const s = stageById(node.dataset.stage);
    if (!isSelected('stage', s.id)) select({ type: 'stage', id: s.id });
    if (readOnly) return;
    const p = toWorld(e.clientX, e.clientY);
    gesture = { mode: 'drag', id: s.id, dx: p.x - s.x, dy: p.y - s.y, before: snapshot(), moved: false, x0: e.clientX, y0: e.clientY };
  } else if (edge) {
    select({ type: 'transition', id: edge.dataset.transition });
    return;
  } else {
    gesture = { mode: 'pan', x0: e.clientX, y0: e.clientY, vx: view.x, vy: view.y, moved: false };
    els.canvas.classList.add('is-panning');
  }
  els.canvas.setPointerCapture(e.pointerId);
  e.preventDefault();
});

function nodeUnder(clientX, clientY, exceptId) {
  const el = document.elementsFromPoint(clientX, clientY).find((x) => x.classList?.contains('wf-node'));
  return el && el.dataset.stage !== exceptId ? el : null;
}

els.canvas.addEventListener('pointermove', (e) => {
  if (!gesture) return;
  if (gesture.mode === 'pan') {
    gesture.moved ||= Math.hypot(e.clientX - gesture.x0, e.clientY - gesture.y0) > 3;
    view.x = gesture.vx + (e.clientX - gesture.x0);
    view.y = gesture.vy + (e.clientY - gesture.y0);
    applyView();
  } else if (gesture.mode === 'drag') {
    if (!gesture.moved && Math.hypot(e.clientX - gesture.x0, e.clientY - gesture.y0) < 4) return;
    if (!gesture.moved) { record(gesture.before); gesture.moved = true; }
    const p = toWorld(e.clientX, e.clientY);
    const s = stageById(gesture.id);
    s.x = snap(p.x - gesture.dx);
    s.y = snap(p.y - gesture.dy);
    renderCanvas();
    renderToolbar();
  } else if (gesture.mode === 'connect') {
    const p = toWorld(e.clientX, e.clientY);
    const a = gesture.start;
    draft.setAttribute('d', `M${a.x},${a.y} L${p.x},${p.y}`);
    for (const n of els.nodes.querySelectorAll('.is-target')) n.classList.remove('is-target');
    nodeUnder(e.clientX, e.clientY, gesture.from)?.classList.add('is-target');
  }
});

function endGesture(e) {
  if (!gesture) return;
  const g = gesture;
  gesture = null;
  els.canvas.classList.remove('is-panning', 'is-connecting');
  if (g.mode === 'pan' && !g.moved && selected) select(null);
  if (g.mode === 'connect') {
    draft?.remove();
    draft = null;
    if (e.type === 'pointercancel') { renderCanvas(); return; }
    const target = nodeUnder(e.clientX, e.clientY, g.from);
    if (target) connect(g.from, target.dataset.stage);
    else if (!e.target.closest?.('.wf-node')) {
      const p = toWorld(e.clientX, e.clientY);
      if (Math.hypot(p.x - g.start.x, p.y - g.start.y) > 40) addStageAt(p.x, p.y, { from: g.from });
      else renderCanvas();
    } else renderCanvas();
  }
  if (g.mode === 'drag' && g.moved) renderPanel();
}
els.canvas.addEventListener('pointerup', endGesture);
els.canvas.addEventListener('pointercancel', endGesture);

// Teclado: Enter ou espaço num nome de ação (é um botão) abre a ação no painel.
els.labels.addEventListener('click', (e) => {
  const label = e.target.closest('.wf-label');
  if (label && e.detail === 0) select({ type: 'transition', id: label.dataset.transition });
});

els.canvas.addEventListener('wheel', (e) => {
  e.preventDefault();
  zoomAt(Math.exp(-e.deltaY * 0.0015), e.clientX, e.clientY);
}, { passive: false });

els.canvas.addEventListener('keydown', (e) => {
  const node = e.target.closest?.('.wf-node');
  if (node && (e.key === 'Enter' || e.key === ' ')) {
    e.preventDefault();
    select({ type: 'stage', id: node.dataset.stage });
    return;
  }
  // Setas movem o status selecionado (10 px; com Shift, 50 px).
  const arrows = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] };
  if (arrows[e.key] && selected?.type === 'stage' && !readOnly) {
    e.preventDefault();
    const step = e.shiftKey ? 50 : GRID;
    const s = stageById(selected.id);
    change(() => { s.x += arrows[e.key][0] * step; s.y += arrows[e.key][1] * step; }, { panel: false });
    els.nodes.querySelector(`[data-stage="${CSS.escape(s.id)}"]`)?.focus();
  }
});

document.addEventListener('keydown', (e) => {
  const typing = e.target.closest?.('input, textarea, select, [contenteditable]');
  const mod = e.metaKey || e.ctrlKey;
  if (mod && e.key.toLowerCase() === 'z' && !typing && !readOnly) {
    e.preventDefault();
    if (e.shiftKey) redo(); else undo();
  } else if (mod && e.key.toLowerCase() === 'y' && !typing && !readOnly) {
    e.preventDefault();
    redo();
  } else if (mod && e.key.toLowerCase() === 's' && !readOnly) {
    e.preventDefault();
    if (dirty()) save();
  } else if ((e.key === 'Delete' || e.key === 'Backspace') && !typing && selected && !document.querySelector('dialog[open]')) {
    e.preventDefault();
    removeSelected();
  } else if (e.key === 'Escape' && !typing && selected && !document.querySelector('dialog[open]')) {
    select(null);
  }
});

// ---------- Barra de ferramentas ----------

els.undo.addEventListener('click', undo);
els.redo.addEventListener('click', redo);
$('[data-add-stage]').addEventListener('click', () => {
  const r = els.canvas.getBoundingClientRect();
  const c = toWorld(r.left + r.width / 2, r.top + r.height / 2);
  addStageAt(c.x + (Math.random() - 0.5) * 60, c.y + (Math.random() - 0.5) * 60);
});
$('[data-layout]').addEventListener('click', autoLayout);
$('[data-reset]').addEventListener('click', async () => {
  const ok = await confirmModal({
    title: 'Restaurar o fluxo padrão?',
    description: 'O desenho atual é trocado pelo padrão: Editor pede aprovação, Admin aprova ou devolve. Nada muda até você salvar, e dá para desfazer.',
    confirmLabel: 'Restaurar',
  });
  if (!ok) return;
  change(() => { model.flow = structuredClone(wf.defaultFlow); });
  selected = null;
  renderAll();
  fitView();
});
$('[data-zoom-in]').addEventListener('click', () => zoomAt(1.2));
$('[data-zoom-out]').addEventListener('click', () => zoomAt(1 / 1.2));
$('[data-zoom-fit]').addEventListener('click', fitView);
els.save.addEventListener('click', () => save());

async function save() {
  const issues = validate(model.flow);
  if (issues.length) {
    select(null);
    toast('O fluxo ainda tem pendências: veja “Conferência”.', 'error');
    return;
  }
  if (wf.active && !model.active && wf.contractsInApproval > 0) {
    const ok = await confirmModal({
      title: 'Desligar a aprovação?',
      description: `${wf.contractsInApproval === 1 ? 'O contrato que está em aprovação volta' : `Os ${wf.contractsInApproval} contratos que estão em aprovação voltam`} para o rascunho, e quem cria contratos passa a enviar direto.`,
      confirmLabel: 'Desligar e salvar', danger: true,
    });
    if (!ok) return;
  }
  setBusy(els.save, true);
  els.alert.hidden = true;
  try {
    const res = await api('/approval-workflow', { method: 'PUT', body: { active: model.active, flow: model.flow }, ifMatch: etag, withEtag: true });
    load(res.body, res.etag, { keepView: true });
    toast('Fluxo salvo. Os próximos contratos já seguem este desenho.');
  } catch (err) {
    if (err instanceof ApiError && err.status === 412) {
      els.alert.replaceChildren(h('div', { class: 'alert__body' },
        h('strong', {}, 'Outra pessoa salvou o fluxo enquanto você editava.'),
        h('span', {}, 'Recarregue para ver a versão atual. As suas mudanças não salvas serão perdidas.'),
        h('button', { type: 'button', class: 'btn btn--secondary btn--sm', onclick: () => { savedJson = snapshot(); location.reload(); } }, 'Recarregar')));
      els.alert.hidden = false;
    } else {
      serverErrors = err.errors?.flow ?? [];
      select(null);
      toast(err.message, 'error');
    }
  } finally {
    setBusy(els.save, false);
    renderToolbar();
  }
}

window.addEventListener('beforeunload', (e) => {
  if (model && dirty()) e.preventDefault();
});

// ---------- Carga ----------

function load(body, newEtag, { keepView = false } = {}) {
  wf = body;
  etag = newEtag;
  readOnly = !wf.canEdit;
  model = { active: wf.active, flow: structuredClone(wf.flow) };
  savedJson = snapshot();
  serverErrors = [];
  els.tools.hidden = readOnly;
  els.canvas.classList.toggle('is-readonly', readOnly);
  renderAll();
  if (!keepView) fitView();
}

try {
  const res = await api('/approval-workflow', { withEtag: true });
  els.main.hidden = false;
  load(res.body, res.etag);
  if (readOnly) toast('Só um Admin muda o fluxo. Aqui você vê como os contratos são aprovados.');
} catch (err) {
  els.main.hidden = false;
  els.alert.textContent = err.message || 'Não foi possível carregar o fluxo.';
  els.alert.hidden = false;
}
window.addEventListener('resize', () => { if (!gesture) fitView(); });
