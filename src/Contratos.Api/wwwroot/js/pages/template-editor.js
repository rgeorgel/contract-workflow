import { api, ApiError } from '../api.js';
import { requireUser } from '../auth.js';
import { can, EMBED, href, notify } from '../embed.js';
import { clear, h } from '../ui/dom.js';
import { setBusy } from '../ui/form.js';
import { confirmModal } from '../ui/modal.js';
import { normalizeRole, RichEditor } from '../ui/rich-editor.js';
import { toast } from '../ui/toast.js';
import { formatDateTime, humanize } from '../utils/format.js';
import { fold, NO, parseYesNo, YES } from '../utils/questionnaire.js';

const TYPES = { Text: 'Texto', Number: 'Número', Date: 'Data', Money: 'Moeda', CpfCnpj: 'CPF/CNPJ', YesNo: 'Sim/Não', Choice: 'Lista de opções' };
const ACTIONS = { Sign: 'Assinar', SignAsWitness: 'Assinar como testemunha', Approve: 'Aprovar', Recognize: 'Reconhecer' };
const KEY = '[a-zA-Z][a-zA-Z0-9_]*(?:\\.[a-zA-Z][a-zA-Z0-9_]*)*';
// {{chave}}, {{chave | extenso}} e também a chave de um trecho condicional {{#se chave}} ou {{#se chave = valor}}.
const PLACEHOLDER = new RegExp(`\\{\\{\\s*(?:#se\\s+)?(${KEY})\\s*(?:=\\s*[^{}<>]*?)?\\s*(?:\\|\\s*[a-zA-Z_]+\\s*)?\\}\\}`, 'gi');
// Para montar perguntas pelo texto: abertura {{#se chave = valor}} (1, 2), fechamento {{/se}} (3) ou variável (4).
const TOKEN = new RegExp(`\\{\\{\\s*(?:#se\\s+(${KEY})(?:\\s*=\\s*([^{}<>]*?))?|(\\/se)|(${KEY})\\s*(?:\\|\\s*[a-zA-Z_]+\\s*)?)\\s*\\}\\}`, 'gi');
/** Variáveis com resposta fechada: servem de condição para perguntas e trechos. */
const ANSWER_TYPES = new Set(['YesNo', 'Choice']);
/** Separador das opções de uma Lista de opções no campo de texto. */
const OPTION_SEPARATOR = ';';
// Tipos que podem aparecer por extenso no texto: {{valor | extenso}} → "mil e quinhentos reais".
const EXTENSO_TYPES = new Set(['Money', 'Number', 'Date']);

const me = await requireUser();
// Na tela, Admin pode tudo; no embed, vale o que a sessão permite (publicar e arquivar exigem editar).
const canEdit = can(me, 'edit');
const canPublish = canEdit && can(me, 'publish');
const canArchive = canEdit && can(me, 'archive');
const id = new URLSearchParams(location.search).get('id');
if (!id) location.replace(href('/templates.html'));
document.querySelector('.back-link').href = href('/templates.html');

const form = document.getElementById('editor-form');
const alertEl = document.querySelector('[data-alert]');
const variablesEl = document.querySelector('[data-variables]');
const rolesEl = document.querySelector('[data-roles]');
const insertEl = document.querySelector('[data-insert]');
const questionsEl = document.querySelector('[data-questions]');
const frame = document.querySelector('[data-frame]');
const actions = Object.fromEntries([...document.querySelectorAll('[data-action]')].map((b) => [b.dataset.action, b]));

const bodyEl = form.elements.bodyHtml;
const MODE_KEY = 'contratos.templateEditorMode';
let mode = 'visual';

// O textarea continua sendo o campo do formulário; o editor visual escreve nele a cada edição.
const visual = new RichEditor(document.querySelector('[data-visual]'), {
  label: 'Texto do contrato',
  placeholder: 'Escreva o contrato aqui, ou cole do Word ou do Google Docs.',
  onChange: (html) => { bodyEl.value = html; markDirty(); },
});

let template = null;
let etag = null;
let dirty = false;
let previewSource = 'draft';
/** Perguntas do questionário guiado em edição: { id, title, help, keys, showIf: { key, answer } | null }. */
let questions = [];

// ---------- Estado ↔ formulário ----------

/** Conteúdo em edição: o rascunho, ou a versão publicada se não houver rascunho. */
const working = () => template.draft ?? template.current ?? { bodyHtml: '', variables: [], defaultSignerRoles: [], initialsOnEveryPage: false };

function select(options, value, attrs = {}) {
  return h('select', { class: 'select', ...attrs },
    Object.entries(options).map(([v, label]) => h('option', { value: v, selected: v === value }, label)));
}

function removeButton(label, onclick) {
  return h('button', { type: 'button', class: 'icon-btn', 'aria-label': label, title: label, onclick, 'data-edit-only': true }, '×');
}

function variableRow(v = { key: '', label: '', type: 'Text', required: true }) {
  const key = h('input', { class: 'input input--key', value: v.key, 'aria-label': 'Chave', placeholder: 'contratante.nome', 'data-field': 'key' });
  const label = h('input', { class: 'input', value: v.label, 'aria-label': 'Rótulo', placeholder: 'Nome do contratante', 'data-field': 'label' });
  key.addEventListener('blur', () => { if (!label.value.trim() && key.value.trim()) { label.value = humanize(key.value.trim()); markDirty(); } });
  const type = select(TYPES, v.type, { 'aria-label': 'Tipo', 'data-field': 'type' });
  // Lista de opções: as respostas, separadas por ";" (vírgula pode fazer parte de uma opção).
  const options = h('input', {
    class: 'input input--options', value: (v.options ?? []).join(`${OPTION_SEPARATOR} `), 'data-field': 'options',
    'aria-label': 'Opções, separadas por ponto e vírgula', placeholder: 'À vista; Parcelado', hidden: v.type !== 'Choice',
  });
  type.addEventListener('change', () => { options.hidden = type.value !== 'Choice'; if (!options.hidden) options.focus(); });
  const row = h('tr', {},
    h('td', {}, key),
    h('td', {}, label),
    h('td', { class: 'cell-type' }, type, options),
    h('td', { class: 'cell-check' }, h('input', { type: 'checkbox', checked: v.required, 'aria-label': 'Obrigatória', 'data-field': 'required' })),
    h('td', {}, removeButton('Remover variável', () => { row.remove(); afterRowsChange(); })));
  return row;
}

function roleRow(r = { role: '', action: 'Sign', order: rolesEl.children.length + 1 }) {
  const row = h('tr', {},
    h('td', {}, h('input', { class: 'input', value: r.role, 'aria-label': 'Papel', placeholder: 'Contratante', 'data-field': 'role' })),
    h('td', {}, select(ACTIONS, r.action, { 'aria-label': 'Ação', 'data-field': 'action' })),
    h('td', {}, h('input', { class: 'input input--order', type: 'number', min: 1, max: 100, value: r.order, 'aria-label': 'Ordem', 'data-field': 'order' })),
    h('td', {}, removeButton('Remover papel', () => { row.remove(); afterRowsChange(); })));
  return row;
}

function readVariables() {
  return [...variablesEl.rows].map((row) => {
    const type = row.querySelector('[data-field="type"]').value;
    return {
      key: row.querySelector('[data-field="key"]').value.trim(),
      label: row.querySelector('[data-field="label"]').value.trim(),
      type,
      required: row.querySelector('[data-field="required"]').checked,
      options: type === 'Choice'
        ? row.querySelector('[data-field="options"]').value.split(OPTION_SEPARATOR).map((o) => o.trim()).filter(Boolean)
        : null,
    };
  });
}

function readRoles() {
  return [...rolesEl.rows].map((row) => ({
    role: row.querySelector('[data-field="role"]').value.trim(),
    action: row.querySelector('[data-field="action"]').value,
    order: Number(row.querySelector('[data-field="order"]').value) || 1,
  }));
}

function afterRowsChange() {
  document.querySelector('[data-variables-empty]').hidden = variablesEl.rows.length > 0;
  document.querySelector('[data-roles-empty]').hidden = rolesEl.rows.length > 0;
  refreshInsertOptions();
  renderQuestions();
  markDirty();
}

function refreshInsertOptions() {
  const variables = readVariables();
  visual.setVariables(variables);
  const roles = [...new Map(readRoles().filter((r) => r.role).map((r) => [normalizeRole(r.role), r.role])).values()];
  visual.setRoles(roles);
  const keyed = variables.filter((v) => v.key);
  insertEl.replaceChildren(
    h('option', { value: '' }, keyed.length || roles.length ? 'Inserir…' : 'Cadastre variáveis primeiro'),
    keyed.length ? h('optgroup', { label: 'Variáveis' }, ...keyed.flatMap((v) => [
      h('option', { value: v.key }, v.key),
      EXTENSO_TYPES.has(v.type) ? h('option', { value: `${v.key}|extenso` }, `${v.key} (por extenso)`) : null,
    ].filter(Boolean))) : null,
    // Trecho que só entra no contrato com uma resposta: envolve o que estiver selecionado com {{#se}} … {{/se}}.
    keyed.length ? h('optgroup', { label: 'Trecho só se…' }, ...keyed.flatMap(conditionOptions)) : null,
    // Lugar onde cada papel assina: vira espaço em branco no PDF, e a assinatura entra ali. Chave de variável
    // não tem ":", então "sign:" e "if:" não se confundem com uma.
    roles.length ? h('optgroup', { label: 'Lugar da assinatura' },
      ...roles.map((role) => h('option', { value: `sign:${role}` }, `Assinatura: ${role}`))) : null,
  );
}

/** Opções de "Trecho só se…" de uma variável: valor "if:chave=resposta" (resposta vazia = preenchida). */
function conditionOptions(v) {
  const label = v.label || v.key;
  const option = (answer, text) => h('option', { value: `if:${v.key}=${answer}` }, `Só se ${text}`);
  if (v.type === 'YesNo') return [option(YES, `${label} = Sim`), option(NO, `${label} = Não`)];
  if (v.type === 'Choice' && v.options?.length) return v.options.map((o) => option(o, `${label} = ${o}`));
  return [option('', `${label} preenchido`)];
}

function fillForm() {
  const content = working();
  form.elements.name.value = template.name;
  form.elements.description.value = template.description ?? '';
  bodyEl.value = content.bodyHtml;
  visual.setHtml(content.bodyHtml);
  variablesEl.replaceChildren(...content.variables.map(variableRow));
  rolesEl.replaceChildren(...content.defaultSignerRoles.map(roleRow));
  form.elements.initialsOnEveryPage.checked = Boolean(content.initialsOnEveryPage);
  questions = structuredClone(content.questions ?? []);
  setFillMode(content.fillMode ?? 'Form');
  afterRowsChange();
  setDirty(false);
  cancelLivePreview();
}

function payload() {
  return {
    name: form.elements.name.value.trim(),
    description: form.elements.description.value.trim() || null,
    bodyHtml: form.elements.bodyHtml.value,
    variables: readVariables(),
    defaultSignerRoles: readRoles(),
    initialsOnEveryPage: form.elements.initialsOnEveryPage.checked,
    fillMode: form.elements.fillMode.value || 'Form',
    questions: questions.map((q) => ({
      id: q.id,
      title: q.title.trim(),
      help: q.help?.trim() || null,
      keys: q.keys,
      showIf: q.showIf?.key ? { key: q.showIf.key, answer: q.showIf.answer || null } : null,
    })),
  };
}

// ---------- Questionário guiado ----------

const newQuestionId = () => `q-${crypto.randomUUID().slice(0, 8)}`;
/** Texto de uma condição vinda do HTML: entidades (&amp;, &nbsp;) viram o caractere. */
const decode = (html) => new DOMParser().parseFromString(html, 'text/html').documentElement.textContent.replace(/\u00a0/g, ' ');

function setFillMode(value) {
  for (const r of form.elements.fillMode) r.checked = r.value === value;
  document.querySelector('[data-questions-area]').hidden = value !== 'Guided';
}

/** Respostas possíveis numa condição sobre a variável: [valor gravado, texto]. Vazio = "preenchido". */
function answerChoices(v) {
  if (v?.type === 'YesNo') return [[YES, 'Sim'], [NO, 'Não']];
  if (v?.type === 'Choice' && v.options?.length) return v.options.map((o) => [o, o]);
  return [['', 'preenchido']];
}

function renderQuestions() {
  const variables = readVariables().filter((v) => v.key);
  const byKey = new Map(variables.map((v) => [v.key, v]));
  const owner = new Map(); // chave → índice da pergunta que já a pede
  questions.forEach((q, i) => { for (const k of q.keys) if (!owner.has(k)) owner.set(k, i); });

  questionsEl.replaceChildren(...questions.map((q, i) => questionCard(q, i, variables, byKey, owner)));
  document.querySelector('[data-questions-empty]').hidden = questions.length > 0;

  // Variáveis que ainda não estão em pergunta nenhuma: o servidor recusa publicar assim.
  const loose = variables.filter((v) => !owner.has(v.key));
  const slot = document.querySelector('[data-error-for="questions"]');
  slot.classList.toggle('is-hint', loose.length > 0);
  slot.textContent = questions.length && loose.length
    ? `Fora das perguntas: ${loose.map((v) => v.label || v.key).join(', ')}. Marque cada uma em alguma pergunta.`
    : '';
  if (!canEdit) for (const el of questionsEl.querySelectorAll('input, select, button')) el.disabled = true;
}

function questionCard(q, index, variables, byKey, owner) {
  const update = (patch, rerender = false) => {
    Object.assign(q, patch);
    markDirty();
    if (rerender) renderQuestions();
  };
  const title = h('input', {
    class: 'input question-card__title', value: q.title, maxlength: 200, 'data-q-field': 'title',
    'aria-label': `Pergunta ${index + 1}`, placeholder: 'Ex.: O contrato tem fiador?',
    oninput: (e) => update({ title: e.target.value }),
  });
  const help = h('input', {
    class: 'input', value: q.help ?? '', maxlength: 500, 'data-q-field': 'help',
    'aria-label': `Ajuda da pergunta ${index + 1}`, placeholder: 'Ajuda para quem responde (opcional)',
    oninput: (e) => update({ help: e.target.value }),
  });

  const keys = h('div', { class: 'question-card__keys', role: 'group', 'aria-label': `Dados da pergunta ${index + 1}`, 'data-q-field': 'keys' },
    variables.length === 0 ? h('span', { class: 'muted' }, 'Cadastre as variáveis primeiro.') : null,
    ...variables.map((v) => {
      const mine = q.keys.includes(v.key);
      const elsewhere = !mine && owner.has(v.key) ? owner.get(v.key) : null;
      return h('label', { class: `key-chip${mine ? ' is-on' : ''}${elsewhere !== null ? ' is-taken' : ''}`, title: elsewhere !== null ? `Já está na pergunta ${elsewhere + 1}` : v.key },
        h('input', {
          type: 'checkbox', checked: mine, disabled: elsewhere !== null,
          onchange: (e) => update({ keys: e.target.checked ? [...q.keys, v.key] : q.keys.filter((k) => k !== v.key) }, true),
        }),
        h('span', {}, v.label || v.key),
        elsewhere !== null ? h('small', {}, ` · P${elsewhere + 1}`) : null);
    }));

  // Condição: sobre um dado de uma pergunta anterior.
  const earlier = [...new Set(questions.slice(0, index).flatMap((x) => x.keys))].map((k) => byKey.get(k)).filter(Boolean);
  const condVar = q.showIf ? byKey.get(q.showIf.key) : null;
  const condSelect = h('select', {
    class: 'select', 'aria-label': `Quando mostrar a pergunta ${index + 1}`, 'data-q-field': 'showIf',
    onchange: (e) => {
      const v = byKey.get(e.target.value);
      update({ showIf: v ? { key: v.key, answer: answerChoices(v)[0][0] } : null }, true);
    },
  },
  h('option', { value: '' }, 'Sempre mostrar'),
  ...earlier.map((v) => h('option', { value: v.key, selected: q.showIf?.key === v.key }, `Só se “${v.label || v.key}”`)),
  // Condição que aponta para um dado que não vem antes (a pergunta mudou de lugar): fica visível para corrigir.
  q.showIf && !earlier.some((v) => v.key === q.showIf.key)
    ? h('option', { value: q.showIf.key, selected: true }, `Só se “${condVar?.label ?? q.showIf.key}” (vem depois!)`) : null);
  const answers = answerChoices(condVar);
  const answerSelect = q.showIf ? h('select', {
    class: 'select', 'aria-label': 'Resposta que mostra a pergunta',
    onchange: (e) => update({ showIf: { ...q.showIf, answer: e.target.value } }),
  }, answers.map(([value, text]) => h('option', { value, selected: fold(value) === fold(q.showIf.answer ?? '') },
    value === '' ? 'estiver preenchido' : `for “${text}”`))) : null;

  const move = (delta) => {
    const next = [...questions];
    [next[index], next[index + delta]] = [next[index + delta], next[index]];
    questions = next;
    markDirty();
    renderQuestions();
  };
  return h('li', { class: 'question-card', dataset: { questionId: q.id } },
    h('div', { class: 'question-card__head' },
      h('span', { class: 'question-card__num', 'aria-hidden': 'true' }, String(index + 1)),
      title,
      h('span', { class: 'question-card__actions', 'data-edit-only': true },
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Subir pergunta ${index + 1}`, disabled: index === 0, onclick: () => move(-1) }, '↑'),
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Descer pergunta ${index + 1}`, disabled: index === questions.length - 1, onclick: () => move(1) }, '↓'),
        h('button', {
          type: 'button', class: 'icon-btn icon-btn--danger', 'aria-label': `Remover pergunta ${index + 1}`,
          onclick: () => { questions = questions.filter((x) => x !== q); markDirty(); renderQuestions(); },
        }, '×'))),
    help,
    h('div', { class: 'question-card__row' }, h('span', { class: 'question-card__label' }, 'Pede'), keys),
    h('div', { class: 'question-card__row' }, h('span', { class: 'question-card__label' }, 'Mostrar'),
      h('div', { class: 'question-card__cond' }, condSelect, answerSelect)),
    h('p', { class: 'field__error', 'data-q-error': true }));
}

/**
 * Condição de cada variável pelo texto: se todas as vezes em que ela aparece estão dentro do mesmo
 * {{#se chave = resposta}}, a pergunta dela só aparece com essa resposta.
 */
function inferConditions(html) {
  const seen = new Map(); // chave → condições (a mais interna de cada aparição; null fora de trecho)
  const stack = [];
  const note = (key) => seen.set(key, [...(seen.get(key) ?? []), stack.at(-1) ?? null]);
  for (const m of html.matchAll(TOKEN)) {
    if (m[1]) { note(m[1]); stack.push({ key: m[1], answer: m[2] ? decode(m[2]).trim() : '' }); }
    else if (m[3]) stack.pop();
    else if (m[4]) note(m[4]);
  }
  const result = new Map();
  for (const [key, conds] of seen) {
    const [first] = conds;
    if (first && first.key !== key && conds.every((c) => c && c.key === first.key && fold(c.answer) === fold(first.answer))) result.set(key, first);
  }
  return result;
}

/** Monta perguntas para as variáveis que ainda não estão em nenhuma: uma por grupo (prefixo da chave) e condição. */
function generateQuestions() {
  const variables = readVariables().filter((v) => v.key);
  const used = new Set(questions.flatMap((q) => q.keys));
  const pending = variables.filter((v) => !used.has(v.key));
  if (pending.length === 0) {
    toast(variables.length ? 'Todas as variáveis já estão em alguma pergunta.' : 'Cadastre as variáveis primeiro.');
    return;
  }
  const byKey = new Map(variables.map((v) => [v.key, v]));
  const conditions = inferConditions(form.elements.bodyHtml.value);
  const groups = new Map();
  for (const v of pending) {
    const c = conditions.get(v.key) ?? null;
    const showIf = c && byKey.has(c.key) ? { key: c.key, answer: c.answer || (byKey.get(c.key).type === 'YesNo' ? YES : '') } : null;
    // Sim/Não e Lista de opções viram perguntas próprias: são as que decidem o resto.
    const prefix = v.key.includes('.') ? v.key.slice(0, v.key.indexOf('.')) : v.key;
    const id = ANSWER_TYPES.has(v.type) ? `own:${v.key}` : `${prefix}|${showIf?.key ?? ''}|${showIf?.answer ?? ''}`;
    if (!groups.has(id)) groups.set(id, { prefix, showIf, vars: [] });
    groups.get(id).vars.push(v);
  }
  const created = [...groups.values()].map((g) => ({
    id: newQuestionId(),
    title: g.vars.length === 1
      ? (g.vars[0].type === 'YesNo' && !g.vars[0].label.endsWith('?') ? `${g.vars[0].label}?` : g.vars[0].label || humanize(g.vars[0].key))
      : humanize(g.prefix),
    help: null,
    keys: g.vars.map((v) => v.key),
    showIf: g.showIf,
  }));

  // Pergunta com condição entra logo depois da que pede o dado da condição (ou das que já dependem dele).
  const result = [...questions];
  let waiting = created;
  while (waiting.length) {
    const left = [];
    for (const q of waiting) {
      if (!q.showIf) { result.push(q); continue; }
      const at = result.findLastIndex((x) => x.keys.includes(q.showIf.key) || x.showIf?.key === q.showIf.key);
      if (at >= 0) result.splice(at + 1, 0, q); else left.push(q);
    }
    if (left.length === waiting.length) { for (const q of left) result.push({ ...q, showIf: null }); break; }
    waiting = left;
  }
  questions = result;
  markDirty();
  renderQuestions();
  toast(`${created.length} ${created.length === 1 ? 'pergunta criada' : 'perguntas criadas'}. Revise os textos e as condições.`);
}

/** Envolve a seleção (ou o cursor) com {{#se …}} e {{/se}}, no visual ou no HTML. */
function insertConditional(before, after) {
  if (mode === 'visual') { visual.wrapSelection(before, after); return; }
  const ta = form.elements.bodyHtml;
  const { selectionStart: start, selectionEnd: end, value } = ta;
  const inner = value.slice(start, end) || '\n<p></p>\n';
  ta.value = value.slice(0, start) + before + inner + after + value.slice(end);
  ta.focus();
  ta.setSelectionRange(start + before.length, start + before.length + inner.length);
  markDirty();
}

for (const radio of form.elements.fillMode) {
  radio.addEventListener('change', () => {
    setFillMode(radio.value);
    if (radio.value === 'Guided' && questions.length === 0 && readVariables().some((v) => v.key)) generateQuestions();
  });
}
document.querySelector('[data-generate-questions]').addEventListener('click', generateQuestions);
document.querySelector('[data-add-question]').addEventListener('click', () => {
  questions = [...questions, { id: newQuestionId(), title: '', help: null, keys: [], showIf: null }];
  markDirty();
  renderQuestions();
  questionsEl.lastElementChild?.querySelector('input')?.focus();
});

// ---------- Cabeçalho e estado ----------

function setDirty(value) {
  dirty = value;
  renderStatus();
}
/** Toda edição: marca como não salvo e atualiza a pré-visualização. */
const markDirty = () => {
  if (!template) return;
  if (!dirty) setDirty(true);
  scheduleLivePreview();
};

function renderStatus() {
  document.querySelector('[data-title]').textContent = template.name;
  document.title = `${template.name} · Contratos`;
  const badges = [];
  if (template.archivedAt) badges.push(h('span', { class: 'badge badge--neutral' }, 'Arquivado'));
  if (template.current) badges.push(h('span', { class: 'badge badge--success' }, `Publicado · v${template.current.version}`));
  if (template.draft) badges.push(h('span', { class: 'badge badge--warning' }, `Rascunho da v${template.draft.version}`));
  if (dirty) badges.push(h('span', { class: 'dirty-dot' }, 'Alterações não salvas'));
  document.querySelector('[data-status]').replaceChildren(...badges);

  if (!canEdit) return;
  const archived = Boolean(template.archivedAt);
  actions.archive.hidden = !canArchive;
  actions.archive.textContent = archived ? 'Desarquivar' : 'Arquivar';
  actions.discard.hidden = !(template.draft && template.current);
  actions.save.hidden = archived;
  actions.publish.hidden = archived || !canPublish;
  actions.publish.textContent = `Publicar v${template.draft?.version ?? (template.current?.version ?? 0) + 1}`;
  actions.publish.disabled = !template.draft && !dirty;
}

function renderVersions() {
  const list = document.querySelector('[data-versions]');
  clear(list);
  for (const v of template.versions) {
    list.append(h('li', {},
      h('strong', {}, `v${v.version}`),
      v.publishedAt
        ? h('span', {}, `Publicada em ${formatDateTime(v.publishedAt)}`, v.createdByName ? ` · ${v.createdByName}` : '')
        : h('span', { class: 'badge badge--warning' }, 'Rascunho'),
      v.id === template.current?.id ? h('span', { class: 'badge badge--success' }, 'Em uso') : null));
  }
}

function apply(detail, newEtag) {
  template = detail;
  if (newEtag) etag = newEtag;
  fillForm();
  renderVersions();
  reloadPreview();
}

async function reloadPreview() {
  frameReady = false;
  if (!EMBED) {
    frame.src = `/api/v1/templates/${id}/preview?source=${previewSource}&t=${Date.now()}`;
    return;
  }
  // O iframe não manda o token da sessão: o embed pede um link com ticket curto.
  try {
    const link = await api(`/templates/${id}/preview-link?source=${previewSource}`, { method: 'POST' });
    frame.src = link.url;
  } catch {
    previewNote.textContent = 'Não foi possível carregar a pré-visualização agora.';
  }
}

// ---------- Pré-visualização ao vivo ----------
// O iframe carrega a página salva (com a CSP própria da pré-visualização). A cada edição, o servidor
// renderiza o conteúdo do formulário e só o <body> do iframe é trocado: a rolagem fica onde estava.

const LIVE_DELAY_MS = 500;
let frameReady = false;
let liveTimer = null;
let liveAbort = null;
let livePending = false;

function cancelLivePreview() {
  clearTimeout(liveTimer);
  liveAbort?.abort();
  livePending = false;
}

function scheduleLivePreview() {
  if (!canEdit || previewSource !== 'draft') return;
  clearTimeout(liveTimer);
  liveTimer = setTimeout(renderLivePreview, LIVE_DELAY_MS);
}

async function renderLivePreview() {
  if (!frameReady) { livePending = true; return; }
  liveAbort?.abort();
  const controller = new AbortController();
  liveAbort = controller;
  const { name, bodyHtml, variables } = payload();
  try {
    const html = await api('/templates/preview', { method: 'POST', body: { name, bodyHtml, variables }, signal: controller.signal, as: 'text' });
    if (controller.signal.aborted || previewSource !== 'draft') return;
    const doc = frame.contentDocument;
    if (!doc?.body) return;
    // O parser do próprio iframe: o HTML fica sob a CSP da pré-visualização, não a da página.
    const rendered = new frame.contentWindow.DOMParser().parseFromString(html, 'text/html');
    doc.body.replaceChildren(...[...rendered.body.childNodes].map((n) => doc.importNode(n, true)));
    previewNote.textContent = NOTE_LIVE;
  } catch (err) {
    if (err.name === 'AbortError') return;
    // Falhou (ex.: limite de requisições): fica a última versão boa e o aviso.
    previewNote.textContent = 'Não foi possível atualizar a pré-visualização agora. Ela volta na próxima edição.';
  }
}

const previewNote = document.querySelector('[data-preview-note]');
const NOTE_LIVE = 'Com dados de exemplo. Atualiza enquanto você edita.';

frame.addEventListener('load', () => {
  frameReady = true;
  // Voltando para "Rascunho" com alterações não salvas, ou edição feita enquanto carregava.
  if (livePending || (dirty && previewSource === 'draft' && canEdit)) {
    livePending = false;
    renderLivePreview();
  }
});

// ---------- Erros ----------

function showErrors(err) {
  for (const el of form.querySelectorAll('[aria-invalid]')) el.removeAttribute('aria-invalid');
  for (const slot of form.querySelectorAll('[data-error-for], [data-q-error]')) slot.textContent = '';
  for (const card of questionsEl.children) card.classList.remove('is-invalid');

  const fieldErrors = err instanceof ApiError ? err.errors : {};
  const messages = [];
  for (const [key, msgs] of Object.entries(fieldErrors)) {
    const msg = msgs[0];
    const questionMatch = key.match(/^questions\[(\d+)\](?:\.(\w+))?$/);
    if (questionMatch) {
      const index = Number(questionMatch[1]);
      const card = questionsEl.children[index];
      card?.classList.add('is-invalid');
      card?.querySelector(`[data-q-field="${questionMatch[2]}"]`)?.setAttribute('aria-invalid', 'true');
      const slot = card?.querySelector('[data-q-error]');
      if (slot) slot.textContent = msg;
      messages.push(msg.startsWith('Pergunta') ? msg : `Pergunta ${index + 1}: ${msg}`);
      continue;
    }
    const rowMatch = key.match(/^(variables|defaultSignerRoles)\[(\d+)\]\.(\w+)$/);
    if (rowMatch) {
      const [, list, index, field] = rowMatch;
      const tbody = list === 'variables' ? variablesEl : rolesEl;
      tbody.rows[Number(index)]?.querySelector(`[data-field="${field}"]`)?.setAttribute('aria-invalid', 'true');
      messages.push(`${list === 'variables' ? 'Variável' : 'Papel'} ${Number(index) + 1}: ${msg}`);
      continue;
    }
    const slot = form.querySelector(`[data-error-for="${key}"]`);
    if (slot) {
      slot.textContent = msg;
      form.elements.namedItem(key)?.setAttribute?.('aria-invalid', 'true');
    } else {
      messages.push(msg);
    }
  }

  if (bodyEl.getAttribute('aria-invalid')) visual.area.setAttribute('aria-invalid', 'true');

  const title = err.message || 'Não foi possível salvar.';
  alertEl.replaceChildren(h('div', { class: 'alert__body' },
    h('strong', {}, title),
    messages.length ? h('ul', { class: 'error-list' }, messages.map((m) => h('li', {}, m))) : null));
  alertEl.hidden = false;
  alertEl.scrollIntoView({ behavior: 'smooth', block: 'center' });
}

function clearAlert() {
  alertEl.hidden = true;
  for (const card of questionsEl.children) card.classList.remove('is-invalid');
  for (const slot of questionsEl.querySelectorAll('[data-q-error]')) slot.textContent = '';
  for (const el of form.querySelectorAll('[aria-invalid]')) el.removeAttribute('aria-invalid');
  for (const slot of form.querySelectorAll('[data-error-for]')) slot.textContent = '';
}

// ---------- Ações ----------

async function save({ quiet = false } = {}) {
  clearAlert();
  try {
    const res = await api(`/templates/${id}`, { method: 'PUT', body: payload(), ifMatch: etag, withEtag: true });
    apply(res.body, res.etag);
    notify('template.saved', { template: summary() });
    if (!quiet) toast('Rascunho salvo.');
    return true;
  } catch (err) {
    if (err instanceof ApiError && err.status === 412) {
      showErrors(new ApiError(412, { title: 'Outra pessoa alterou este template enquanto você editava. Copie o que precisar e recarregue a página.' }));
    } else {
      showErrors(err);
    }
    return false;
  }
}

/** O que vai nos avisos ao sistema do cliente (embed). */
function summary() {
  return {
    id: template.id,
    name: template.name,
    publishedVersion: template.current?.version ?? null,
    draftVersion: template.draft?.version ?? null,
    archived: Boolean(template.archivedAt),
  };
}

async function run(button, fn) {
  setBusy(button, true);
  try { await fn(); } finally { setBusy(button, false); renderStatus(); }
}

actions.save.addEventListener('click', () => run(actions.save, () => save()));

actions.publish.addEventListener('click', () => run(actions.publish, async () => {
  if (dirty && !(await save({ quiet: true }))) return;
  const next = template.draft?.version;
  const ok = await confirmModal({
    title: `Publicar a versão ${next}?`,
    description: 'Contratos novos passam a usar esta versão. Os contratos já criados continuam com a versão que usaram.',
    confirmLabel: 'Publicar',
  });
  if (!ok) return;
  try {
    apply(await api(`/templates/${id}/publish`, { method: 'POST' }));
    notify('template.published', { template: summary() });
    toast(`Versão ${next} publicada.`);
  } catch (err) {
    showErrors(err);
  }
}));

actions.discard.addEventListener('click', () => run(actions.discard, async () => {
  const ok = await confirmModal({
    title: 'Descartar o rascunho?',
    description: `As alterações feitas desde a v${template.current.version} serão perdidas.`,
    confirmLabel: 'Descartar', danger: true,
  });
  if (!ok) return;
  try { apply(await api(`/templates/${id}/draft`, { method: 'DELETE' })); toast('Rascunho descartado.'); }
  catch (err) { showErrors(err); }
}));

actions.duplicate.addEventListener('click', () => run(actions.duplicate, async () => {
  try {
    const copy = await api(`/templates/${id}/duplicate`, { method: 'POST' });
    notify('template.created', { template: { id: copy.id, name: copy.name } });
    location.assign(href(`/template-editor.html?id=${copy.id}`));
  } catch (err) { showErrors(err); }
}));

actions.archive.addEventListener('click', () => run(actions.archive, async () => {
  const archived = Boolean(template.archivedAt);
  try {
    apply(await api(`/templates/${id}/${archived ? 'unarchive' : 'archive'}`, { method: 'POST' }));
    notify(archived ? 'template.unarchived' : 'template.archived', { template: summary() });
    toast(archived ? 'Template desarquivado.' : 'Template arquivado. Ele some da lista de novos contratos.');
  } catch (err) { showErrors(err); }
}));

document.querySelector('[data-add-variable]').addEventListener('click', () => {
  const row = variableRow();
  variablesEl.append(row);
  afterRowsChange();
  row.querySelector('input').focus();
});

document.querySelector('[data-add-role]').addEventListener('click', () => {
  const row = roleRow();
  rolesEl.append(row);
  afterRowsChange();
  row.querySelector('input').focus();
});

document.querySelector('[data-detect]').addEventListener('click', () => {
  const declared = new Set(readVariables().map((v) => v.key));
  const found = [...new Set([...form.elements.bodyHtml.value.matchAll(PLACEHOLDER)].map((m) => m[1]))];
  const missing = found.filter((k) => !declared.has(k));
  // Chave testada com "= resposta" no texto: Sim/Não se as respostas forem essas, senão Lista de opções com elas.
  const answers = new Map();
  for (const m of form.elements.bodyHtml.value.matchAll(TOKEN)) {
    if (m[1] && m[2]?.trim()) answers.set(m[1], [...(answers.get(m[1]) ?? []), decode(m[2]).trim()]);
  }
  for (const key of missing) {
    const said = [...new Map((answers.get(key) ?? []).map((a) => [fold(a), a])).values()];
    const yesNo = said.length > 0 && said.every((a) => parseYesNo(a) !== null);
    const type = yesNo ? 'YesNo' : said.length ? 'Choice' : 'Text';
    variablesEl.append(variableRow({ key, label: humanize(key), type, required: true, options: type === 'Choice' ? said : null }));
  }
  if (missing.length) afterRowsChange();
  toast(missing.length
    ? `${missing.length} ${missing.length === 1 ? 'variável cadastrada' : 'variáveis cadastradas'}. Confira os tipos.`
    : found.length ? 'Todas as variáveis do texto já estão cadastradas.' : 'Nenhuma {{variável}} encontrada no texto.');
});

insertEl.addEventListener('change', () => {
  if (!insertEl.value) return;
  if (insertEl.value.startsWith('if:')) {
    const [key, ...rest] = insertEl.value.slice('if:'.length).split('=');
    const answer = rest.join('=');
    insertConditional(`{{#se ${key}${answer ? ` = ${answer}` : ''}}}`, '{{/se}}');
    insertEl.value = '';
    return;
  }
  const role = insertEl.value.startsWith('sign:') ? insertEl.value.slice('sign:'.length) : null;
  const [key, filter] = role ? [] : insertEl.value.split('|');
  if (mode === 'visual') {
    if (role) visual.insertSignature(role); else visual.insertVariable(key, filter);
    insertEl.value = '';
    return;
  }
  const ta = form.elements.bodyHtml;
  const { selectionStart: start, selectionEnd: end, value } = ta;
  const snippet = role ? `{{assinatura ${role}}}` : filter ? `{{${key} | ${filter}}}` : `{{${key}}}`;
  ta.value = value.slice(0, start) + snippet + value.slice(end);
  ta.focus();
  ta.setSelectionRange(start + snippet.length, start + snippet.length);
  insertEl.value = '';
  markDirty();
});

for (const tab of document.querySelectorAll('[data-preview]')) {
  tab.addEventListener('click', () => {
    previewSource = tab.dataset.preview;
    for (const t of document.querySelectorAll('[data-preview]')) t.setAttribute('aria-selected', String(t === tab));
    cancelLivePreview();
    previewNote.textContent = previewSource === 'draft' && canEdit ? NOTE_LIVE : 'Versão publicada, com dados de exemplo.';
    reloadPreview();
  });
}

form.addEventListener('input', (e) => {
  if (e.target.dataset?.field === 'label' || e.target.dataset?.field === 'key') visual.setVariables(readVariables());
  markDirty();
});
form.addEventListener('change', (e) => {
  if (['key', 'type', 'role', 'options'].includes(e.target.dataset.field)) refreshInsertOptions();
  if (['key', 'label', 'type', 'options'].includes(e.target.dataset.field)) renderQuestions();
  markDirty();
});
form.addEventListener('submit', (e) => e.preventDefault());
document.addEventListener('keydown', (e) => {
  if ((e.metaKey || e.ctrlKey) && e.key === 's' && canEdit) { e.preventDefault(); actions.save.click(); }
});
window.addEventListener('beforeunload', (e) => { if (dirty) e.preventDefault(); });

// ---------- Modo visual / HTML ----------

function setMode(next, { remember = true } = {}) {
  mode = next === 'html' ? 'html' : 'visual';
  // O textarea é a fonte: ao voltar para o visual, mostra o que foi escrito em HTML.
  if (mode === 'visual') visual.setHtml(bodyEl.value);
  document.querySelector('[data-visual]').hidden = mode !== 'visual';
  document.querySelector('[data-visual-hint]').hidden = mode !== 'visual';
  document.querySelector('[data-html-field]').hidden = mode !== 'html';
  for (const tab of document.querySelectorAll('[data-mode]')) tab.setAttribute('aria-selected', String(tab.dataset.mode === mode));
  if (remember) { try { localStorage.setItem(MODE_KEY, mode); } catch { /* sem storage: só não lembra */ } }
}

for (const tab of document.querySelectorAll('[data-mode]')) {
  tab.addEventListener('click', () => { if (tab.dataset.mode !== mode) setMode(tab.dataset.mode); });
}

// ---------- Carga ----------

try {
  const res = await api(`/templates/${id}`, { withEtag: true });
  etag = res.etag;
  template = res.body;
} catch (err) {
  document.querySelector('[data-main]').hidden = false;
  showErrors(err.status === 404 ? new ApiError(404, { title: 'Template não encontrado.' }) : err);
  throw err;
}

// Departamento do template: só o Admin, na tela (no embed, o departamento é assunto da organização).
if (!EMBED && me.role === 'Admin') setUpDepartment();

async function setUpDepartment() {
  let options;
  try { options = await api('/departments/options'); } catch { return; }
  if (!options.departments.length && !template.departmentId) return;
  const select = document.getElementById('template-department');
  select.replaceChildren(
    h('option', { value: '' }, 'Toda a empresa'),
    ...options.departments.map((d) => h('option', { value: d.id }, d.name)));
  select.value = template.departmentId ?? '';
  if (options.visibility) {
    document.getElementById('template-department-hint').textContent =
      'Editores e Leitores de outros departamentos não veem este template. Contratos novos com ele já nascem no departamento.';
  }
  document.querySelector('[data-department-field]').hidden = false;
  select.addEventListener('change', async () => {
    select.disabled = true;
    const before = template.departmentId ?? '';
    try {
      const res = await api(`/templates/${id}/department`, { method: 'PUT', body: { departmentId: select.value || null }, withEtag: true });
      // Só o cabeçalho mudou: o que está sendo editado no formulário fica como está.
      etag = res.etag ?? etag;
      template = { ...template, departmentId: res.body.departmentId, departmentName: res.body.departmentName, rowVersion: res.body.rowVersion };
      toast(`Template agora é de ${res.body.departmentName ?? 'toda a empresa'}.`);
    } catch (err) {
      select.value = before;
      toast(err.message, 'error', 7000);
    } finally {
      select.disabled = false;
    }
  });
}

if (!canEdit) {
  // Leitores e editores veem a versão publicada, sem edição.
  previewSource = 'current';
  template = { ...template, draft: null };
  document.querySelector('[data-actions]').hidden = true;
  const note = document.querySelector('[data-readonly-note]');
  if (EMBED) note.textContent = 'Você está vendo a versão publicada. Este acesso é só de leitura.';
  note.hidden = false;
  document.querySelector('[data-preview="draft"]').hidden = true;
  document.querySelector('[data-preview="current"]').setAttribute('aria-selected', 'true');
  previewNote.textContent = 'Versão publicada, com dados de exemplo.';
}

let savedMode = 'visual';
try { savedMode = localStorage.getItem(MODE_KEY) ?? 'visual'; } catch { /* sem storage */ }

apply(template);
setMode(canEdit ? savedMode : 'visual', { remember: false });

if (!canEdit) {
  for (const el of form.elements) el.disabled = true;
  visual.setEditable(false);
  for (const el of document.querySelectorAll('[data-edit-only]')) el.hidden = true;
}

document.querySelector('[data-main]').hidden = false;
notify('ready', { page: 'template-editor', template: summary() });
