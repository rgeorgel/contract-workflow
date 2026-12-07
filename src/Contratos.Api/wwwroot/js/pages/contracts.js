import { api, ApiError } from '../api.js';
import { canEditContracts, requireUser } from '../auth.js';
import { clear, h, icon, ICONS } from '../ui/dom.js';
import { setBusy } from '../ui/form.js';
import { openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';
import { download } from '../utils/csv.js';
import { contractNumber, formatDate } from '../utils/format.js';
import { approvalBadge, CONTRACT_STATUS, contractBadge, contractHref, progress, STALE_DAYS } from '../utils/status.js';
import { foldTag, loadFields, loadTags, tagChip, TAG_MAX_LENGTH } from '../ui/labels.js';

const me = await requireUser();
const form = document.querySelector('[data-filters]');
const listEl = document.querySelector('[data-list]');
const pagerEl = document.querySelector('[data-pager]');
const PAGE_SIZE = 20;
const FILTERS = ['q', 'status', 'approval', 'templateId', 'tag', 'department', 'createdBy', 'dateField', 'from', 'to', 'contactId'];
/** Filtros dos campos personalizados de lista de opções: na URL como f.chave=valor, na API como field=chave:valor. */
let fieldFilters = [];
/**
 * Valores da URL para selects cujas opções ainda não chegaram (templates, pessoas, etiquetas): sem isto, a primeira
 * busca sairia sem o filtro e apagaria ele da URL.
 */
const pending = new Map();
/** Aplica o valor guardado assim que as opções do select chegam. */
function settle(name) {
  if (pending.has(name)) form.elements[name].value = pending.get(name);
  pending.delete(name);
}
let page = 1;
let controller = null;
let timer = null;
/** Últimos itens mostrados (a página atual). */
let shown = [];
/** Selecionados, de qualquer página; a seleção some quando o filtro muda. */
const selected = new Set();
/** Total do filtro atual, para o "selecionar todos". */
let filterTotal = 0;
const MAX_BULK = 200;

if (canEditContracts(me)) {
  document.querySelector('[data-new]').hidden = false;
  document.querySelector('[data-bulk]').hidden = false;
}

for (const [value, s] of Object.entries(CONTRACT_STATUS)) form.elements.status.append(h('option', { value }, s.label));
api('/templates').then((templates) => {
  for (const t of templates) form.elements.templateId.append(h('option', { value: t.id }, t.name));
  settle('templateId');
}).catch(() => {});
/** Departamentos (GET /departments/options): filtro e ação em massa, só quando a empresa usa departamentos. */
let departmentOptions = null;
const departmentsReady = api('/departments/options').then((o) => {
  departmentOptions = o;
  if (!o.departments.length) return;
  for (const d of o.departments) form.elements.department.append(h('option', { value: d.id }, d.name));
  settle('department');
  document.querySelector('[data-department-filter]').hidden = false;
}).catch(() => {});
api('/organization/members').then((members) => {
  for (const m of members) form.elements.createdBy.append(h('option', { value: m.id }, m.name));
  settle('createdBy');
}).catch(() => {});

// Etiquetas e campos de lista de opções viram filtros (só aparecem se a organização usa).
const tagSelect = form.elements.tag;
loadTags().then((tags) => {
  const wanted = pending.get('tag') ?? tagSelect.value;
  // Uma etiqueta vinda de um link pode não estar mais em uso: continua como opção enquanto estiver no filtro.
  const names = tags.map((t) => t.name);
  if (wanted && !names.some((n) => foldTag(n) === foldTag(wanted))) names.push(wanted);
  for (const name of names) tagSelect.append(h('option', { value: name }, name));
  pending.set('tag', names.find((n) => foldTag(n) === foldTag(wanted)) ?? '');
  settle('tag');
  document.querySelector('[data-tag-filter]').hidden = names.length === 0;
});
loadFields().then((fields) => {
  const params = new URLSearchParams(location.search);
  fieldFilters = fields.filter((f) => f.type === 'Choice').map((f) => `f.${f.key}`);
  document.querySelector('[data-field-filters]').replaceChildren(...fields.filter((f) => f.type === 'Choice').map((f) => h('label', {},
    h('span', { class: 'visually-hidden' }, f.label),
    h('select', { class: 'select', name: `f.${f.key}` },
      h('option', { value: '' }, `${f.label}: todos`),
      f.options.map((o) => h('option', { value: o, selected: params.get(`f.${f.key}`) === o }, o))))));
});

/** Parâmetros da API a partir dos da URL (f.chave=valor vira field=chave:valor). */
function apiParams(source) {
  const params = new URLSearchParams(source);
  for (const [key, value] of [...params]) {
    if (!key.startsWith('f.')) continue;
    params.delete(key);
    params.append('field', `${key.slice(2)}:${value}`);
  }
  return params;
}

// Vindo da agenda (?contactId=): só os contratos em que a pessoa é signatária, com um botão para tirar o filtro.
async function renderContactFilter() {
  const el = document.querySelector('[data-contact-filter]');
  const id = form.elements.contactId.value;
  if (!id) { el.hidden = true; return; }
  let name = 'um contato';
  try { name = (await api(`/contacts/${id}`)).name; } catch { /* excluído da agenda: o filtro ainda vale */ }
  el.replaceChildren(
    h('span', { class: 'filter-chip' },
      h('span', {}, 'Com ', h('strong', {}, name)),
      h('button', {
        type: 'button', class: 'filter-chip__clear', 'aria-label': `Tirar o filtro de ${name}`,
        onclick: () => { form.elements.contactId.value = ''; page = 1; selected.clear(); el.hidden = true; load(); },
      }, '×')),
    h('a', { class: 'btn btn--link', href: '/contacts.html' }, 'Ver a agenda'));
  el.hidden = false;
}

// Filtros vivem na URL: o link pode ser compartilhado e o "voltar" funciona.
function readUrl() {
  const p = new URLSearchParams(location.search);
  for (const name of FILTERS) {
    const value = p.get(name) ?? '';
    form.elements[name].value = value;
    if (value && form.elements[name].value !== value) pending.set(name, value);
  }
  page = Number(p.get('page')) || 1;
}

function writeUrl() {
  const p = new URLSearchParams();
  for (const name of FILTERS) {
    const v = (pending.get(name) ?? form.elements[name].value).trim();
    if (v) p.set(name, v);
  }
  // Os selects dos campos chegam depois da primeira busca: até lá, o que veio na URL continua valendo.
  const url = new URLSearchParams(location.search);
  for (const name of fieldFilters.length ? fieldFilters : [...url.keys()].filter((k) => k.startsWith('f.'))) {
    const v = (form.elements[name]?.value ?? url.get(name) ?? '').trim();
    if (v) p.set(name, v);
  }
  if (page > 1) p.set('page', String(page));
  const qs = p.toString();
  history.replaceState(null, '', qs ? `?${qs}` : location.pathname);
  return p;
}

function flags(c) {
  if (c.sendError) return h('span', { class: 'flag flag--danger' }, 'Erro no envio');
  if (c.pendingDays !== null && c.pendingDays >= STALE_DAYS) return h('span', { class: 'flag' }, `Pendente há ${c.pendingDays} dias`);
  return null;
}

function render(result) {
  clear(listEl);
  if (result.total === 0) {
    const filtered = [...new URLSearchParams(location.search).keys()].length > 0;
    listEl.append(h('div', { class: 'empty' },
      h('span', { class: 'empty__icon' }, icon(ICONS.doc)),
      h('h2', {}, filtered ? 'Nenhum contrato encontrado' : 'Nenhum contrato ainda'),
      h('p', {}, filtered ? 'Tente outros termos ou limpe os filtros.' : 'Crie um contrato a partir de um template publicado.'),
      !filtered && canEditContracts(me) ? h('a', { class: 'btn btn--primary', href: '/contract-new.html' }, 'Novo contrato') : null));
    pagerEl.hidden = true;
    shown = [];
    filterTotal = 0;
    syncSelection();
    return;
  }

  shown = result.items;
  filterTotal = result.total;
  const pageBox = h('input', {
    type: 'checkbox', 'aria-label': 'Selecionar os contratos desta página', 'data-select-page': '',
    onchange: (e) => { for (const c of shown) toggle(c.id, e.target.checked); syncSelection(); },
  });
  listEl.append(h('table', { class: 'table table--stack table--selectable' },
    h('thead', {}, h('tr', {}, h('th', { class: 'cell-select' }, pageBox), h('th', {}, 'Nº'), h('th', {}, 'Contrato'), h('th', {}, 'Status'), h('th', {}, 'Assinaturas'), h('th', {}, 'Criado em'))),
    h('tbody', {}, result.items.map((c) => h('tr', { dataset: { id: c.id } },
      h('td', { class: 'cell-select' },
        h('input', {
          type: 'checkbox', 'aria-label': `Selecionar o contrato nº ${contractNumber(c.number)}`, value: c.id,
          checked: selected.has(c.id), onchange: (e) => { toggle(c.id, e.target.checked); syncSelection(); },
        })),
      h('td', { class: 'cell-number', 'data-label': 'Nº' }, contractNumber(c.number)),
      h('td', { 'data-label': 'Contrato' },
        h('a', { class: 'row-link', href: contractHref(c) }, c.title),
        h('span', { class: 'cell-sub' }, c.templateName, c.departmentName ? ` · ${c.departmentName}` : ''),
        c.tags?.length ? h('span', { class: 'tag-list tag-list--row' }, c.tags.map((t) => tagChip(t, { onClick: () => filterByTag(t) }))) : null),
      h('td', { 'data-label': 'Status' },
        c.approvalKind && c.approvalKind !== 'Start' ? approvalBadge(c.approvalKind, c.approvalStage) : contractBadge(c.status),
        h('br'), flags(c)),
      h('td', { 'data-label': 'Assinaturas' }, c.signersTotal ? progress(c.signersSigned, c.signersTotal) : h('span', { class: 'muted' }, '—')),
      h('td', { 'data-label': 'Criado em' }, formatDate(c.createdAt)))))));

  const start = (result.page - 1) * result.pageSize + 1;
  const end = Math.min(result.page * result.pageSize, result.total);
  document.querySelector('[data-range]').textContent = `${start}–${end} de ${result.total}`;
  document.querySelector('[data-prev]').disabled = result.page <= 1;
  document.querySelector('[data-next]').disabled = end >= result.total;
  pagerEl.hidden = false;
  syncSelection();
}

function filterByTag(tag) {
  if (![...tagSelect.options].some((o) => o.value === tag)) tagSelect.append(h('option', { value: tag }, tag));
  tagSelect.value = tag;
  document.querySelector('[data-tag-filter]').hidden = false;
  page = 1;
  selected.clear();
  load();
}

async function load() {
  const params = apiParams(writeUrl());
  params.set('page', String(page));
  params.set('pageSize', String(PAGE_SIZE));
  controller?.abort();
  controller = new AbortController();
  try {
    render(await api(`/contracts?${params}`, { signal: controller.signal }));
  } catch (err) {
    if (err.name === 'AbortError') return;
    clear(listEl).append(h('div', { class: 'panel__body' }, h('div', { class: 'alert alert--error' }, err.message)));
  }
}

form.addEventListener('input', (e) => {
  pending.delete(e.target.name);
  page = 1;
  // Outro filtro, outra lista: a seleção antiga confundiria (contratos que nem aparecem mais).
  selected.clear();
  clearTimeout(timer);
  timer = setTimeout(load, e.target.name === 'q' ? 300 : 0);
});
form.addEventListener('submit', (e) => e.preventDefault());
document.querySelector('[data-prev]').addEventListener('click', () => { page -= 1; load(); });
document.querySelector('[data-next]').addEventListener('click', () => { page += 1; load(); });

// ---------- Seleção e ações em massa ----------

const bar = document.querySelector('[data-bulk-bar]');
const countEl = bar.querySelector('[data-selected-count]');
const selectAllBtn = bar.querySelector('[data-select-all]');
const actionBtns = Object.fromEntries([...bar.querySelectorAll('[data-bulk-action]')].map((b) => [b.dataset.bulkAction, b]));
const editor = canEditContracts(me);
for (const name of ['resend', 'cancel', 'trash']) actionBtns[name].hidden = !editor;
const tagBtn = bar.querySelector('[data-bulk-tag]');
tagBtn.hidden = !editor;
const departmentBtn = bar.querySelector('[data-bulk-department]');
departmentsReady.then(() => {
  departmentBtn.hidden = !editor || !departmentChoices().length;
});

/** Departamentos que quem está vendo pode escolher: todos para o Admin, os seus para os outros. */
function departmentChoices() {
  if (!departmentOptions) return [];
  return departmentOptions.departments.filter((d) => departmentOptions.canChooseAny || d.mine);
}

function toggle(id, on) {
  if (on) selected.add(id); else selected.delete(id);
}

const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

function syncSelection() {
  for (const box of listEl.querySelectorAll('tbody input[type=checkbox]')) {
    box.checked = selected.has(box.value);
    box.closest('tr').classList.toggle('is-selected', box.checked);
  }
  const pageBox = listEl.querySelector('[data-select-page]');
  if (pageBox) {
    const onPage = shown.filter((c) => selected.has(c.id)).length;
    pageBox.checked = shown.length > 0 && onPage === shown.length;
    pageBox.indeterminate = onPage > 0 && onPage < shown.length;
  }
  bar.hidden = selected.size === 0;
  countEl.textContent = plural(selected.size, 'contrato selecionado', 'contratos selecionados');
  // Toda a página marcada e há mais no filtro: oferece pegar o resto (até o limite de uma ação).
  const allPage = shown.length > 0 && shown.every((c) => selected.has(c.id));
  const more = filterTotal > selected.size;
  selectAllBtn.hidden = !(allPage && more);
  selectAllBtn.textContent = filterTotal > MAX_BULK
    ? `Selecionar os ${MAX_BULK} primeiros de ${filterTotal}`
    : `Selecionar todos os ${filterTotal} do filtro`;
}

selectAllBtn.addEventListener('click', async () => {
  setBusy(selectAllBtn, true);
  try {
    const params = apiParams(location.search);
    params.delete('page');
    const res = await api(`/contracts/ids?${params}`);
    for (const id of res.ids) selected.add(id);
    if (res.truncated) toast(`Foram selecionados os ${res.ids.length} primeiros: é o máximo de uma vez.`);
  } catch (err) {
    toast(err.message, 'error');
  } finally {
    setBusy(selectAllBtn, false);
    syncSelection();
  }
});

bar.querySelector('[data-clear-selection]').addEventListener('click', () => { selected.clear(); syncSelection(); });

/** Limite de uma ação: avisa em vez de mandar e receber um erro. */
function withinLimit() {
  if (selected.size <= MAX_BULK) return true;
  toast(`Escolha até ${MAX_BULK} contratos por vez.`, 'error');
  return false;
}

const today = () => new Date().toLocaleDateString('sv-SE');

async function fileAction(btn, path, filename) {
  if (!withinLimit()) return;
  setBusy(btn, true);
  try {
    const blob = await api(path, { method: 'POST', body: { ids: [...selected] }, as: 'blob' });
    download(filename, blob, blob.type);
  } catch (err) {
    toast(err instanceof ApiError ? err.message : 'Não foi possível baixar.', 'error');
  } finally {
    setBusy(btn, false);
  }
}

actionBtns.export.addEventListener('click', () => fileAction(actionBtns.export, '/contracts/export', `contratos-${today()}.csv`));
actionBtns.download.addEventListener('click', () => fileAction(actionBtns.download, '/contracts/download', `contratos-${today()}.zip`));

const BULK = {
  resend: {
    title: (n) => `Reenviar o link em ${plural(n, 'contrato', 'contratos')}?`,
    text: 'Quem ainda não assinou recebe o link de novo, pelo mesmo canal. Contratos que não estão esperando assinatura ficam de fora. A Autentique não reenvia um link enviado há pouco.',
    confirm: 'Reenviar link', danger: false,
    done: (r) => `Link reenviado em ${plural(r.succeeded, 'contrato', 'contratos')}, para ${plural(r.items.reduce((s, i) => s + i.signers, 0), 'pessoa', 'pessoas')}.`,
  },
  cancel: {
    title: (n) => `Cancelar ${plural(n, 'contrato', 'contratos')}?`,
    text: 'Os links param de funcionar e os documentos são removidos no provedor de assinatura. O histórico continua aqui. Contratos já finalizados ficam como estão.',
    confirm: 'Cancelar contratos', danger: true,
    done: (r) => `${plural(r.succeeded, 'contrato cancelado', 'contratos cancelados')}.`,
  },
  trash: {
    title: (n) => `Mover ${plural(n, 'contrato', 'contratos')} para a lixeira?`,
    text: 'Eles saem das listas e ficam na lixeira por 30 dias; nesse tempo dá para restaurar. Contratos esperando assinatura precisam ser cancelados antes, e só um Admin ou quem criou pode excluir.',
    confirm: 'Mover para a lixeira', danger: true,
    done: (r) => `${plural(r.succeeded, 'contrato foi', 'contratos foram')} para a lixeira.`,
  },
};

function runAction(action) {
  if (!withinLimit()) return;
  const cfg = BULK[action];
  const ids = [...selected];
  const also = h('input', { type: 'checkbox', checked: true });
  const submit = h('button', { type: 'button', class: `btn ${cfg.danger ? 'btn--danger' : 'btn--primary'}` }, cfg.confirm);
  const alert = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const { close } = openModal({
    title: cfg.title(ids.length),
    body: h('div', { class: 'form' },
      h('p', {}, cfg.text),
      action === 'trash' ? h('label', { class: 'check' }, also, ' Quando forem apagados de vez, excluir também no provedor de assinatura') : null,
      alert),
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
  });
  submit.focus();
  submit.addEventListener('click', async () => {
    setBusy(submit, true);
    alert.hidden = true;
    try {
      const result = await api('/contracts/bulk-actions', {
        method: 'POST', body: { action, ids, alsoInProvider: action === 'trash' && also.checked },
      });
      close();
      // Os que deram certo saem da seleção; os outros ficam, para a pessoa ver e decidir.
      for (const item of result.items) if (item.ok) selected.delete(item.id);
      showResult(cfg, result);
      load();
    } catch (err) {
      setBusy(submit, false);
      alert.textContent = err instanceof ApiError ? err.message : 'Não foi possível concluir.';
      alert.hidden = false;
    }
  });
}

/** Tudo certo: só um aviso. Com falhas: a lista do que ficou de fora e por quê. */
function showResult(cfg, result) {
  const failed = result.items.filter((i) => !i.ok);
  if (failed.length === 0) {
    toast(cfg.done(result));
    return;
  }
  const { close } = openModal({
    title: result.succeeded > 0 ? cfg.done(result) : 'Nada foi feito',
    description: `${plural(failed.length, 'contrato ficou', 'contratos ficaram')} de fora:`,
    body: h('ul', { class: 'bulk-result' }, failed.map((i) => h('li', {},
      i.number ? h('a', { href: `/contract.html?id=${encodeURIComponent(i.id)}` }, `Nº ${contractNumber(i.number)} · ${i.title}`) : h('span', {}, 'Contrato não encontrado'),
      h('span', { class: 'cell-sub' }, i.message)))),
    actions: [h('button', { type: 'button', class: 'btn btn--primary', onclick: () => close() }, 'Entendi')],
  });
}

for (const action of Object.keys(BULK)) actionBtns[action].addEventListener('click', () => runAction(action));

// ---------- Etiquetar em massa ----------

tagBtn.addEventListener('click', async () => {
  if (!withinLimit()) return;
  const ids = [...selected];
  const known = (await loadTags()).map((t) => t.name);
  const input = h('input', { class: 'input', id: 'bulk-tag', name: 'tag', list: 'bulk-tag-list', maxlength: TAG_MAX_LENGTH, autocomplete: 'off', required: true, placeholder: 'Ex.: Renovação 2027', 'aria-describedby': 'bulk-tag-error' });
  const mode = (value, label, checked) => h('label', { class: 'check' }, h('input', { type: 'radio', name: 'mode', value, checked }), ' ', label);
  const error = h('p', { class: 'field__error', id: 'bulk-tag-error' });
  const form = h('form', { class: 'form', id: 'bulk-tag-form', novalidate: true },
    h('div', { class: 'segmented-radios', role: 'radiogroup', 'aria-label': 'O que fazer' },
      mode('tag', 'Pôr a etiqueta', true), mode('untag', 'Tirar a etiqueta', false)),
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'bulk-tag' }, 'Etiqueta'),
      input,
      h('datalist', { id: 'bulk-tag-list' }, known.map((t) => h('option', { value: t }))),
      error));
  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'bulk-tag-form' }, 'Aplicar');
  const { close } = openModal({
    title: `Etiquetar ${plural(ids.length, 'contrato', 'contratos')}`,
    description: 'Vale em qualquer status, inclusive em contratos já enviados ou concluídos.',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
  });
  input.focus();
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const tag = input.value.replace(/\s+/g, ' ').trim();
    if (!tag) { error.textContent = 'Escreva a etiqueta.'; input.focus(); return; }
    const action = form.elements.mode.value;
    setBusy(submit, true);
    try {
      const result = await api('/contracts/bulk-actions', { method: 'POST', body: { action, ids, tag } });
      close();
      for (const item of result.items) if (item.ok) selected.delete(item.id);
      const verb = action === 'tag' ? 'Etiqueta posta em' : 'Etiqueta tirada de';
      showResult({ done: (r) => `${verb} ${plural(r.succeeded, 'contrato', 'contratos')}.` }, result);
      load();
    } catch (err) {
      setBusy(submit, false);
      error.textContent = err.errors?.tag?.[0] ?? err.message ?? 'Não foi possível concluir.';
    }
  });
});

// ---------- Departamento em massa ----------

departmentBtn.addEventListener('click', () => {
  if (!withinLimit()) return;
  const ids = [...selected];
  const select = h('select', { class: 'select', id: 'bulk-department' },
    h('option', { value: '' }, 'Toda a empresa'),
    departmentChoices().map((d) => h('option', { value: d.id }, d.name)));
  const error = h('p', { class: 'field__error', role: 'alert' });
  const submit = h('button', { type: 'button', class: 'btn btn--primary' }, 'Aplicar');
  const { close } = openModal({
    title: `Departamento de ${plural(ids.length, 'contrato', 'contratos')}`,
    description: departmentOptions.visibility
      ? 'Vale em qualquer status. Só quem é do departamento (mais os Admins, quem criou, quem assina e quem aprova) vê o contrato; em "Toda a empresa", todos veem.'
      : 'Vale em qualquer status, inclusive em contratos já enviados ou concluídos.',
    body: h('div', { class: 'form' },
      h('div', { class: 'field' }, h('label', { class: 'field__label', for: 'bulk-department' }, 'Departamento'), select, error)),
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
  });
  select.focus();
  submit.addEventListener('click', async () => {
    setBusy(submit, true);
    try {
      const departmentId = select.value || null;
      const result = await api('/contracts/bulk-actions', { method: 'POST', body: { action: 'department', ids, departmentId } });
      close();
      for (const item of result.items) if (item.ok) selected.delete(item.id);
      const name = select.selectedOptions[0].textContent;
      showResult({ done: (r) => `${plural(r.succeeded, 'contrato passou', 'contratos passaram')} para ${departmentId ? name : 'toda a empresa'}.` }, result);
      load();
    } catch (err) {
      setBusy(submit, false);
      error.textContent = err.errors?.departmentId?.[0] ?? err.message ?? 'Não foi possível concluir.';
    }
  });
});

readUrl();
renderContactFilter();
load();
