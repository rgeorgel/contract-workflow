import { api, ApiError } from '../api.js';
import { requireUser } from '../auth.js';
import { clear, h } from '../ui/dom.js';
import { applyErrors, clearErrors, setBusy, showAlert } from '../ui/form.js';
import { attachContactPicker } from '../ui/contact-picker.js';
import { docPreview } from '../ui/doc-preview.js';
import { placesEditor } from '../ui/signature-places.js';
import { labelsSummary, loadFields, openLabelsEditor } from '../ui/labels.js';
import { confirmModal, openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';
import { contractNumber, formatCpf, formatDate, formatPhone } from '../utils/format.js';
import { ACTIONS, DELIVERY } from '../utils/status.js';
import { cheapestWith, renewsLabel } from '../utils/billing.js';
import { activeKeys, conditionKeys, parseYesNo, visibleQuestions } from '../utils/questionnaire.js';

await requireUser({ roles: ['Admin', 'Editor'] });

const params = new URLSearchParams(location.search);
let contractId = params.get('id');
let step = Number(params.get('step')) || (contractId ? 2 : 1);
let contract = null;
/** Templates escolhidos na etapa 1, na ordem do PDF (o primeiro é o principal). */
let selected = [];
/** Templates publicados (etapa 1 e "Adicionar documento" no rascunho). */
let publishedTemplates = null;
const MAX_DOCUMENTS = 10;
/** Departamentos que dá para escolher (GET /departments/options); sem nenhum, o campo nem aparece. */
let departmentOptions = null;
/** A pessoa mexeu no departamento: trocar o template não muda mais a escolha. */
let departmentTouched = false;
const sendKey = crypto.randomUUID(); // Idempotency-Key: duplo clique não envia duas vezes
/** Plano e cota; sem ele a tela funciona igual e o servidor decide no envio. */
let billing = null;
const billingReady = api('/organization/billing').then((b) => { billing = b; }).catch(() => {});

/** Respostas da etapa Dados, inclusive as de perguntas escondidas (voltam se a pergunta voltar a aparecer). */
let answers = {};
/** Pergunta da vez no questionário guiado, entre as que aparecem. */
let questionIndex = 0;
/** Questionário: uma pergunta por vez ("guided") ou tudo numa tela ("form"). Lembrado neste navegador. */
const FILL_VIEW_KEY = 'contratos.fillView';
let fillView = 'guided';
try { fillView = localStorage.getItem(FILL_VIEW_KEY) === 'form' ? 'form' : 'guided'; } catch { /* sem storage */ }

const alertEl = document.querySelector('[data-alert]');
const valuesForm = document.querySelector('[data-values]');
const reviewForm = document.getElementById('review-form');

// ---------- Navegação entre etapas ----------

/** Contrato de um PDF pronto: não tem etapa Dados e ganha a do lugar da assinatura. */
const isPdf = () => Boolean(contract?.pdf);
/** Etapas na ordem da tela, pelo número de cada painel. */
const stepOrder = () => (isPdf() ? [1, 3, 5, 4] : [1, 2, 3, 4]);

function show(n) {
  step = n;
  const order = stepOrder();
  for (const el of document.querySelectorAll('[data-step]')) el.hidden = Number(el.dataset.step) !== n;
  for (const li of document.querySelectorAll('[data-step-label]')) {
    const i = order.indexOf(Number(li.dataset.stepLabel));
    li.hidden = i < 0;
    li.querySelector('span').textContent = String(i + 1);
    li.classList.toggle('is-current', i === order.indexOf(n));
    li.classList.toggle('is-done', i < order.indexOf(n));
    li.toggleAttribute('aria-current', i === order.indexOf(n));
  }
  if (contractId) history.replaceState(null, '', `?id=${contractId}&step=${n}`);
  hideError();
  if (n === 2) { questionIndex = firstPendingQuestion(); renderValues(); }
  if (n === 3) renderSigners();
  if (n === 4) renderReview();
  if (n === 5) renderPlaces();
  window.scrollTo({ top: 0, behavior: 'smooth' });
}

function showError(err, extra = []) {
  const items = [...extra];
  if (err instanceof ApiError) {
    for (const [key, msgs] of Object.entries(err.errors ?? {})) {
      if (!document.querySelector(`[data-step="${step}"] [data-error-for="${key}"]`)) items.push(msgs[0]);
    }
  }
  alertEl.replaceChildren(h('div', { class: 'alert__body' },
    h('strong', {}, err.message || 'Algo deu errado.'),
    items.length ? h('ul', { class: 'error-list' }, items.map((m) => h('li', {}, m))) : null));
  alertEl.hidden = false;
  alertEl.scrollIntoView({ behavior: 'smooth', block: 'center' });
}
const hideError = () => { alertEl.hidden = true; };

/** "Contrato v2" ou, no envelope, "Envelope com 3 documentos". */
const documentsLabel = (c) => (c.pdf ? `PDF ${c.pdf.fileName}` : c.documents?.length > 1
  ? `Envelope com ${c.documents.length} documentos`
  : `${c.template.name} v${c.template.version}`);

function setHeader() {
  if (!contract) return;
  document.querySelector('[data-title]').textContent = contract.title;
  document.querySelector('[data-subtitle]').textContent = `Contrato nº ${contractNumber(contract.number)} · rascunho · ${documentsLabel(contract)}`;
  document.title = `${contract.title} · Contratos`;
}

async function loadPublishedTemplates() {
  publishedTemplates ??= (await api('/templates')).filter((t) => t.currentVersion);
  return publishedTemplates;
}

/** PUT do rascunho: manda sempre o estado completo, com o que mudou por cima. */
async function saveDraft(patch = {}) {
  const body = {
    title: contract.title,
    variableValues: contract.variableValues,
    expiresAt: contract.expiresAt ? contract.expiresAt.slice(0, 10) : null,
    signingMode: contract.signingMode,
    message: contract.message,
    ...patch,
  };
  contract = await api(`/contracts/${contractId}`, { method: 'PUT', body });
  // O servidor devolve as respostas no formato padrão ("sim" → "Sim"); as de perguntas escondidas ficam só aqui.
  answers = { ...answers, ...contract.variableValues };
  setHeader();
  return contract;
}

// ---------- 1. Template ----------

async function renderTemplates() {
  const grid = document.querySelector('[data-templates]');
  const templates = await loadPublishedTemplates();
  if (templates.length === 0) {
    grid.replaceChildren(h('div', { class: 'empty' },
      h('h2', {}, 'Nenhum template publicado'),
      h('p', {}, 'Um Admin precisa criar e publicar um modelo de contrato antes.'),
      h('a', { class: 'btn btn--secondary', href: '/templates.html' }, 'Ir para templates')));
    return;
  }
  grid.replaceChildren(...templates.map((t) => {
    const card = h('button', { type: 'button', class: 'template-card', role: 'checkbox', 'aria-checked': 'false', dataset: { templateId: t.id } },
      h('span', { class: 'template-card__order', 'aria-hidden': 'true' }),
      h('strong', {}, t.name),
      h('span', {}, t.description || `${t.variableCount} variáveis`),
      h('span', {}, `Versão ${t.currentVersion}`, t.departmentName ? ` · ${t.departmentName}` : ''));
    card.addEventListener('click', () => toggleTemplate(t));
    return card;
  }));
  renderSelection();
}

function toggleTemplate(t) {
  const titleInput = document.getElementById('title');
  const before = selected[0]?.name;
  if (selected.some((x) => x.id === t.id)) {
    selected = selected.filter((x) => x.id !== t.id);
  } else if (selected.length >= MAX_DOCUMENTS) {
    showError(new Error(`Um envelope tem no máximo ${MAX_DOCUMENTS} documentos.`));
    return;
  } else {
    selected = [...selected, t];
  }
  // O título acompanha o documento principal enquanto ninguém digitou outro.
  if (!titleInput.value || titleInput.value === before) titleInput.value = selected[0]?.name ?? '';
  hideError();
  renderSelection();
  suggestDepartment();
}

// ---------- PDF pronto ----------

const MAX_PDF_BYTES = 20 * 1024 * 1024;
/** 'template' ou 'pdf': o que a etapa 1 está pedindo. */
let source = 'template';
let pdfFile = null;
const TEMPLATE_HINT = document.querySelector('[data-source-hint]').textContent;

const titleFromFile = (name) => name.replace(/\.pdf$/i, '').replaceAll('_', ' ').trim();
const syncCreate = () => { document.querySelector('[data-create]').disabled = source === 'pdf' ? !pdfFile : selected.length === 0; };

/** O arquivo serve? O servidor confere de novo, por dentro; aqui é para avisar antes de esperar o envio. */
function checkPdf(file) {
  if (file.type !== 'application/pdf' && !/\.pdf$/i.test(file.name)) return 'Escolha um arquivo PDF.';
  if (file.size > MAX_PDF_BYTES) return 'O arquivo passou do limite de 20 MB.';
  return null;
}

function pickPdf(file) {
  if (!file) return;
  const problem = checkPdf(file);
  if (problem) { showError(new Error(problem)); return; }
  hideError();
  const titleInput = document.getElementById('title');
  // O título acompanha o arquivo enquanto ninguém digitou outro.
  if (!titleInput.value || titleInput.value === (pdfFile && titleFromFile(pdfFile.name))) titleInput.value = titleFromFile(file.name).slice(0, 200);
  pdfFile = file;
  document.querySelector('[data-pdf-name]').textContent = file.name;
  document.querySelector('[data-dropzone]').classList.add('has-file');
  syncCreate();
}

for (const btn of document.querySelectorAll('[data-source]')) {
  btn.addEventListener('click', () => {
    const titleInput = document.getElementById('title');
    const automatic = source === 'pdf' ? pdfFile && titleFromFile(pdfFile.name) : selected[0]?.name;
    source = btn.dataset.source;
    if (titleInput.value === automatic) titleInput.value = (source === 'pdf' ? pdfFile && titleFromFile(pdfFile.name) : selected[0]?.name) ?? '';
    for (const b of document.querySelectorAll('[data-source]')) b.setAttribute('aria-pressed', String(b === btn));
    document.querySelector('[data-source-hint]').textContent = source === 'pdf'
      ? 'Envie o contrato que já está pronto (o que o fornecedor mandou, por exemplo).'
      : TEMPLATE_HINT;
    document.querySelector('[data-source-pdf]').hidden = source !== 'pdf';
    document.querySelector('[data-templates]').hidden = source === 'pdf';
    document.querySelector('[data-envelope]').hidden = source === 'pdf' || selected.length < 2;
    hideError();
    syncCreate();
    suggestDepartment();
  });
}

const dropzone = document.querySelector('[data-dropzone]');
document.querySelector('[data-pdf-input]').addEventListener('change', (e) => pickPdf(e.currentTarget.files[0]));
for (const type of ['dragenter', 'dragover']) dropzone.addEventListener(type, (e) => { e.preventDefault(); dropzone.classList.add('is-over'); });
for (const type of ['dragleave', 'drop']) dropzone.addEventListener(type, (e) => { e.preventDefault(); dropzone.classList.remove('is-over'); });
dropzone.addEventListener('drop', (e) => pickPdf(e.dataTransfer.files[0]));

function createFromPdf() {
  const form = new FormData();
  form.append('file', pdfFile);
  form.append('title', document.getElementById('title').value.trim());
  if (departmentOptions) form.append('departmentId', document.getElementById('department').value);
  return api('/contracts/pdf', { method: 'POST', body: form });
}

/** Barra da etapa Signatários: o arquivo, com trocar, e o aviso de assinatura digital. */
function renderPdfBar() {
  const bar = document.querySelector('[data-pdf-bar]');
  bar.hidden = !isPdf();
  if (!isPdf()) return;
  const { fileName, pages, hasDigitalSignature } = contract.pdf;
  const input = h('input', { type: 'file', accept: 'application/pdf,.pdf', hidden: true, 'aria-label': 'Novo arquivo PDF' });
  const change = h('button', { type: 'button', class: 'chip', onclick: () => input.click() }, 'Trocar arquivo');
  input.addEventListener('change', () => replacePdf(input.files[0], change));
  bar.replaceChildren(h('span', { class: 'muted' }, 'PDF:'),
    h('span', { class: 'doc-chip' }, h('a', { href: `/api/v1/contracts/${contractId}/pdf`, target: '_blank', rel: 'noopener' }, fileName),
      h('span', { class: 'muted' }, ` · ${pages} ${pages === 1 ? 'página' : 'páginas'}`)), change, input,
    ...(hasDigitalSignature ? [h('p', { class: 'alert alert--warning doc-bar__warning' },
      'Este PDF já tem uma assinatura digital, que pode deixar de valer com a nova. Se precisar das duas, peça uma cópia sem assinatura.')] : []));
}

async function replacePdf(file, btn) {
  if (!file) return;
  const problem = checkPdf(file);
  if (problem) { showError(new Error(problem)); return; }
  if (contract.pdf.signaturePlaces.length && !(await confirmModal({
    title: 'Trocar o arquivo?',
    description: 'Os lugares de assinatura marcados no arquivo atual saem.',
    confirmLabel: 'Trocar',
  }))) return;
  const form = new FormData();
  form.append('file', file);
  hideError();
  setBusy(btn, true);
  try {
    contract = await api(`/contracts/${contractId}/pdf`, { method: 'PUT', body: form });
    setHeader();
    toast('Arquivo trocado.');
  } catch (err) {
    showError(err);
  } finally {
    setBusy(btn, false);
    renderPdfBar();
  }
}

const places = placesEditor();
document.querySelector('[data-places]').append(places.el);

function renderPlaces() {
  places.load(`/api/v1/contracts/${contractId}/pdf`, {
    signers: contract.signers, places: contract.pdf.signaturePlaces, initials: contract.pdf.initialsOnEveryPage,
  });
}

for (const btn of document.querySelectorAll('[data-save-places]')) {
  btn.addEventListener('click', async () => {
    setBusy(btn, true);
    try {
      if (places.changed()) contract = await api(`/contracts/${contractId}/signature-places`, { method: 'PUT', body: places.value() });
      show(Number(btn.dataset.savePlaces));
    } catch (err) {
      showError(err);
    } finally {
      setBusy(btn, false);
    }
  });
}

// ---------- Departamento ----------

async function renderDepartment() {
  try {
    departmentOptions = await api('/departments/options');
  } catch {
    return; // sem a lista, o contrato nasce para toda a empresa, como antes
  }
  const choices = departmentOptions.departments.filter((d) => departmentOptions.canChooseAny || d.mine);
  if (!choices.length) return;
  const select = document.getElementById('department');
  select.replaceChildren(
    h('option', { value: '' }, 'Toda a empresa'),
    ...choices.map((d) => h('option', { value: d.id }, d.name)));
  document.getElementById('department-hint').textContent = departmentOptions.visibility
    ? 'Só quem é do departamento (mais os Admins, quem assina e quem aprova) vê o contrato. Em "Toda a empresa", todos veem.'
    : 'Ajuda a organizar e filtrar a lista de contratos.';
  select.addEventListener('change', () => { departmentTouched = true; });
  document.querySelector('[data-department-field]').hidden = false;
  suggestDepartment();
}

/** O padrão: o departamento do template principal; senão, o seu, se você for de um só. */
function suggestDepartment() {
  const select = document.getElementById('department');
  if (!departmentOptions || departmentTouched || !select.options.length) return;
  const allowed = new Set([...select.options].map((o) => o.value));
  const mine = departmentOptions.departments.filter((d) => d.mine);
  const fromTemplate = source === 'pdf' ? null : selected[0]?.departmentId;
  const pick = fromTemplate && allowed.has(fromTemplate) ? fromTemplate : mine.length === 1 && allowed.has(mine[0].id) ? mine[0].id : '';
  select.value = pick;
}

function moveSelected(index, delta) {
  const titleInput = document.getElementById('title');
  const before = selected[0]?.name;
  const next = [...selected];
  [next[index], next[index + delta]] = [next[index + delta], next[index]];
  selected = next;
  if (titleInput.value === before) titleInput.value = selected[0].name;
  renderSelection();
}

/** Marca os cards (com o número da ordem) e mostra a lista do envelope quando há mais de um. */
function renderSelection() {
  for (const card of document.querySelectorAll('[data-templates] .template-card')) {
    const i = selected.findIndex((x) => x.id === card.dataset.templateId);
    card.setAttribute('aria-checked', String(i >= 0));
    card.querySelector('.template-card__order').textContent = i >= 0 && selected.length > 1 ? String(i + 1) : '';
  }
  syncCreate();

  const box = document.querySelector('[data-envelope]');
  box.hidden = source === 'pdf' || selected.length < 2;
  if (selected.length < 2) return;
  box.replaceChildren(
    h('div', { class: 'envelope__head' },
      h('strong', {}, `Envelope com ${selected.length} documentos`),
      h('span', { class: 'muted' }, 'Vão num PDF só, na ordem abaixo, e cada pessoa recebe um link para assinar tudo de uma vez. Dados em comum são preenchidos uma vez. Conta como 1 contrato.')),
    h('ol', { class: 'envelope__list' }, selected.map((t, i) => h('li', { class: 'envelope__item' },
      h('span', { class: 'envelope__order' }, String(i + 1)),
      h('span', { class: 'envelope__name' }, t.name, i === 0 ? h('small', { class: 'muted' }, ' · principal') : null),
      h('span', { class: 'signer-card__actions' },
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Subir ${t.name}`, disabled: i === 0, onclick: () => moveSelected(i, -1) }, '↑'),
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Descer ${t.name}`, disabled: i === selected.length - 1, onclick: () => moveSelected(i, 1) }, '↓'),
        h('button', { type: 'button', class: 'icon-btn icon-btn--danger', 'aria-label': `Tirar ${t.name}`, onclick: () => toggleTemplate(t) }, '×'))))));
}

document.querySelector('[data-create]').addEventListener('click', async (e) => {
  const btn = e.currentTarget;
  setBusy(btn, true);
  try {
    contract = source === 'pdf' ? await createFromPdf() : await api('/contracts', {
      method: 'POST',
      body: {
        templateId: selected[0].id,
        additionalTemplateIds: selected.slice(1).map((t) => t.id),
        title: document.getElementById('title').value.trim() || null,
        departmentId: departmentOptions ? document.getElementById('department').value || null : selected[0].departmentId ?? null,
      },
    });
    contractId = contract.id;
    answers = { ...contract.variableValues };
    setHeader();
    show(isPdf() ? 3 : 2);
  } catch (err) {
    showError(err);
  } finally {
    setBusy(btn, false);
  }
});

// ---------- Documentos do rascunho (envelope) ----------

/** Barra da etapa 2: os documentos do rascunho, com tirar e adicionar. */
function renderDocuments() {
  const bar = document.querySelector('[data-documents]');
  const docs = contract.documents ?? [];
  bar.replaceChildren(
    h('span', { class: 'muted' }, docs.length > 1 ? `Envelope (${docs.length}):` : 'Documento:'),
    ...docs.map((d, i) => h('span', { class: 'doc-chip' },
      h('span', {}, `${docs.length > 1 ? `${i + 1}. ` : ''}${d.name}`),
      docs.length > 1 ? h('button', { type: 'button', class: 'doc-chip__remove', 'aria-label': `Tirar ${d.name} do envelope`, onclick: () => removeDocument(d) }, '×') : null)),
    docs.length < MAX_DOCUMENTS
      ? h('button', { type: 'button', class: 'chip', onclick: () => addDocument() }, docs.length > 1 ? '+ Documento' : '+ Outro documento (envelope)')
      : null);
}

/** Troca os documentos e mantém o que já foi digitado na etapa Dados (sem salvar ainda). */
async function setDocuments(templateIds) {
  try {
    contract = await api(`/contracts/${contractId}/documents`, { method: 'PUT', body: { templateIds } });
  } catch (err) {
    showError(err);
    return;
  }
  // O que já foi digitado continua em "answers" e vale para os documentos novos que usam as mesmas chaves.
  setHeader();
  if (step === 2) { questionIndex = Math.min(questionIndex, Math.max(0, visible().length - 1)); renderValues(); }
}

async function removeDocument(d) {
  const ok = await confirmModal({
    title: `Tirar “${d.name}” do envelope?`,
    description: 'Os dados que só ele usa saem junto. Dá para adicionar de novo depois.',
    confirmLabel: 'Tirar',
    danger: true,
  });
  if (!ok) return;
  await setDocuments(contract.documents.filter((x) => x.templateId !== d.templateId).map((x) => x.templateId));
}

async function addDocument() {
  let templates;
  try { templates = await loadPublishedTemplates(); } catch (err) { showError(err); return; }
  const used = new Set(contract.documents.map((d) => d.templateId));
  const options = templates.filter((t) => !used.has(t.id));
  const { close } = openModal({
    title: 'Adicionar documento ao envelope',
    description: 'Ele entra no fim do PDF, e quem assina recebe tudo num link só. Dados com o mesmo nome são preenchidos uma vez.',
    body: options.length
      ? h('div', { class: 'template-grid template-grid--modal' }, options.map((t) => h('button', {
        type: 'button',
        class: 'template-card',
        onclick: async () => { close(); await setDocuments([...contract.documents.map((d) => d.templateId), t.id]); },
      }, h('strong', {}, t.name), h('span', {}, t.description || `${t.variableCount} variáveis`))))
      : h('p', { class: 'muted' }, 'Todos os templates publicados já estão neste contrato.'),
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar')],
  });
}

// ---------- 2. Dados ----------

const TYPE_HINT = { CpfCnpj: 'Só números ou com pontuação.', Money: 'Ex.: 1.500,00', Number: 'Ex.: 12 ou 12,5' };
/** Lista de opções com até este número de opções aparece como botões; mais que isso, como lista. */
const MAX_OPTION_PILLS = 5;

const questionnaire = () => contract.template.questionnaire ?? null;
const guided = () => Boolean(questionnaire()) && fillView === 'guided';
const variablesByKey = () => new Map(contract.template.variables.map((v) => [v.key, v]));
/** Perguntas que aparecem com as respostas atuais. */
const visible = () => (questionnaire() ? visibleQuestions(questionnaire().questions, contract.template.variables, answers) : []);
const isMissing = (key) => !String(answers[key] ?? '').trim();

/** Primeira pergunta com algo obrigatório sem resposta (ou a primeira, se está tudo respondido). */
function firstPendingQuestion() {
  if (!questionnaire()) return 0;
  const vars = variablesByKey();
  const i = visible().findIndex((q) => q.keys.some((k) => vars.get(k)?.required && isMissing(k)));
  return Math.max(0, i);
}

function valueInput(v) {
  const id = `var-${v.key}`;
  const value = answers[v.key] ?? '';
  const common = { class: 'input', id, name: v.key, 'aria-describedby': `${id}-error` };
  switch (v.type) {
    case 'Date': return h('input', { ...common, type: 'date', value });
    case 'Money': return h('div', { class: 'input-prefix' }, h('span', { 'aria-hidden': 'true' }, 'R$'), h('input', { ...common, inputmode: 'decimal', value }));
    case 'Number': return h('input', { ...common, inputmode: 'decimal', value });
    case 'CpfCnpj': return h('input', { ...common, inputmode: 'numeric', value, maxlength: 18 });
    case 'YesNo': {
      const yes = parseYesNo(value);
      return pills(v, [['Sim', yes === true], ['Não', yes === false]]);
    }
    case 'Choice': {
      const options = v.options ?? [];
      const folded = String(value).trim().toLowerCase();
      if (options.length <= MAX_OPTION_PILLS) return pills(v, options.map((o) => [o, o.toLowerCase() === folded]));
      return h('select', { ...common, class: 'select select--block' },
        h('option', { value: '' }, 'Escolha…'),
        options.map((o) => h('option', { value: o, selected: o.toLowerCase() === folded }, o)));
    }
    default: return h('input', { ...common, value, maxlength: 2000 });
  }
}

/** Respostas fechadas (Sim/Não, poucas opções) como botões de rádio lado a lado. */
function pills(v, options) {
  return h('div', { class: 'choice-pills', role: 'radiogroup', 'aria-labelledby': `var-${v.key}-label`, 'aria-describedby': `var-${v.key}-error` },
    options.map(([value, checked], i) => h('label', { class: 'choice-pill' },
      h('input', { type: 'radio', name: v.key, value, checked, id: i === 0 ? `var-${v.key}` : null }),
      h('span', {}, value))));
}

/** @param {boolean} [titled] A pergunta já diz o que é (dado único): o rótulo fica só para leitores de tela. */
function valueField(v, titled = false) {
  const closed = v.type === 'YesNo' || (v.type === 'Choice' && (v.options ?? []).length <= MAX_OPTION_PILLS);
  const label = [v.label, v.required ? h('span', { class: 'required', 'aria-hidden': 'true' }, '*') : null];
  const labelClass = titled ? 'field__label visually-hidden' : 'field__label';
  return h('div', { class: `field${closed ? ' field--choice' : ''}` },
    closed
      ? h('span', { class: labelClass, id: `var-${v.key}-label` }, ...label)
      : h('label', { class: labelClass, for: `var-${v.key}`, id: `var-${v.key}-label` }, ...label),
    valueInput(v),
    TYPE_HINT[v.type] ? h('p', { class: 'field__hint' }, TYPE_HINT[v.type]) : null,
    h('p', { class: 'field__error', id: `var-${v.key}-error`, 'data-error-for': `variableValues.${v.key}` }));
}

function renderValues() {
  renderDocuments();
  const vars = contract.template.variables;
  const q = questionnaire();
  document.querySelector('[data-fill-view]').hidden = !q || vars.length === 0;
  for (const tab of document.querySelectorAll('[data-view]')) tab.setAttribute('aria-selected', String(tab.dataset.view === fillView));
  document.querySelector('[data-goto="1"]').hidden = guided();
  document.querySelector('[data-guided-back]').hidden = !guided();
  document.querySelector('[data-guided-progress]').hidden = !guided();

  if (vars.length === 0) {
    valuesForm.replaceChildren(h('p', { class: 'muted span-2' }, contract.documents?.length > 1
      ? 'Estes documentos não têm variáveis. Siga para os signatários.'
      : 'Este template não tem variáveis. Siga para os signatários.'));
    syncNextButton();
    return;
  }
  const byKey = variablesByKey();
  if (!q) {
    valuesForm.replaceChildren(...vars.map(valueField));
  } else if (!guided()) {
    // Formulário completo: as perguntas que aparecem, uma embaixo da outra, com as mesmas regras.
    valuesForm.replaceChildren(...visible().map((question) => {
      const fields = question.keys.map((k) => byKey.get(k)).filter(Boolean);
      return h('fieldset', { class: 'question-group span-2' },
        h('legend', { class: 'question-group__title' }, question.title, requiredMark(fields)),
        question.help ? h('p', { class: 'muted question-group__help' }, question.help) : null,
        h('div', { class: 'form-grid form-grid--2' }, fields.map((v) => valueField(v, fields.length === 1))));
    }));
  } else {
    const list = visible();
    questionIndex = Math.min(questionIndex, list.length - 1);
    const question = list[questionIndex];
    document.querySelector('[data-guided-count]').textContent = `Pergunta ${questionIndex + 1} de ${list.length}`;
    document.querySelector('[data-guided-bar]').style.width = `${Math.round(((questionIndex + 1) / list.length) * 100)}%`;
    document.querySelector('[data-guided-back]').disabled = questionIndex === 0;
    const fields = question.keys.map((k) => byKey.get(k)).filter(Boolean);
    valuesForm.replaceChildren(
      h('div', { class: 'guided-question span-2' },
        h('h3', { class: 'guided-question__title' }, question.title, requiredMark(fields)),
        question.help ? h('p', { class: 'muted guided-question__help' }, question.help) : null),
      ...fields.map((v) => valueField(v, fields.length === 1)));
  }
  syncNextButton();
}

/** Asterisco no título da pergunta de um dado só (o rótulo do campo fica escondido). */
const requiredMark = (fields) => (fields.length === 1 && fields[0].required
  ? h('span', { class: 'required', 'aria-hidden': 'true' }, '*') : null);

/** No guiado, o botão principal avança de pergunta até a última. */
function syncNextButton() {
  const btn = document.querySelector('[data-save-values]');
  btn.textContent = guided() && questionIndex < visible().length - 1 ? 'Próxima pergunta' : 'Salvar e continuar';
}

// Cada resposta vai para "answers"; mudar uma resposta que é condição mostra ou esconde perguntas.
valuesForm.addEventListener('input', (e) => {
  if (e.target.name) answers[e.target.name] = e.target.value;
});
valuesForm.addEventListener('change', (e) => {
  if (!e.target.name) return;
  answers[e.target.name] = e.target.value;
  if (!conditionKeys(questionnaire()).has(e.target.name)) return;
  if (guided()) {
    // Na mesma pergunta: só o total e o botão mudam (o foco fica onde está).
    const list = visible();
    document.querySelector('[data-guided-count]').textContent = `Pergunta ${questionIndex + 1} de ${list.length}`;
    document.querySelector('[data-guided-bar]').style.width = `${Math.round(((questionIndex + 1) / list.length) * 100)}%`;
    syncNextButton();
  } else {
    renderValues();
    document.getElementById(`var-${e.target.name}`)?.focus();
  }
});

for (const tab of document.querySelectorAll('[data-view]')) {
  tab.addEventListener('click', () => {
    if (fillView === tab.dataset.view) return;
    fillView = tab.dataset.view;
    try { localStorage.setItem(FILL_VIEW_KEY, fillView); } catch { /* sem storage: só não lembra */ }
    questionIndex = firstPendingQuestion();
    clearErrors(valuesForm);
    renderValues();
  });
}

/** Os valores que vão para o servidor: só os que fazem parte do contrato com as respostas atuais. */
function readValues() {
  const active = activeKeys(questionnaire(), contract.template.variables, answers);
  const values = {};
  for (const v of contract.template.variables) {
    const value = String(answers[v.key] ?? '').trim();
    if (value && active.has(v.key)) values[v.key] = value;
  }
  return values;
}

function applyValueErrors(err) {
  const keys = Object.keys(err.errors ?? {}).filter((k) => k.startsWith('variableValues.')).map((k) => k.slice('variableValues.'.length));
  // No guiado, o erro pode ser de outra pergunta: vai até ela.
  if (guided() && keys.length) {
    const at = visible().findIndex((q) => q.keys.some((k) => keys.includes(k)));
    if (at >= 0 && at !== questionIndex) { questionIndex = at; renderValues(); }
  }
  let first = null;
  for (const [key, msgs] of Object.entries(err.errors ?? {})) {
    const slot = valuesForm.querySelector(`[data-error-for="${CSS.escape(key)}"]`);
    if (!slot) continue;
    slot.textContent = msgs[0];
    const named = valuesForm.elements.namedItem(key.replace(/^variableValues\./, ''));
    const input = named instanceof RadioNodeList ? named[0] : named;
    input?.setAttribute('aria-invalid', 'true');
    first ??= input;
  }
  first?.focus();
  return first !== null;
}

/** Obrigatórias da pergunta da vez sem resposta: marca e devolve se faltou algo. */
function missingInQuestion(question) {
  const byKey = variablesByKey();
  const missing = question.keys.filter((k) => byKey.get(k)?.required && isMissing(k));
  if (missing.length === 0) return false;
  applyValueErrors({ errors: Object.fromEntries(missing.map((k) => [`variableValues.${k}`, ['Responda para continuar.']])) });
  return true;
}

document.querySelector('[data-save-values]').addEventListener('click', async (e) => {
  const btn = e.currentTarget;
  clearErrors(valuesForm);
  hideError();
  const list = visible();
  if (guided() && missingInQuestion(list[questionIndex])) return;
  setBusy(btn, true);
  try {
    // Salva a cada pergunta: dá para sair e continuar depois de onde parou.
    await saveDraft({ variableValues: readValues() });
    if (guided() && questionIndex < visible().length - 1) {
      questionIndex += 1;
      renderValues();
      valuesForm.querySelector('input, select')?.focus();
      window.scrollTo({ top: 0, behavior: 'smooth' });
    } else {
      show(3);
    }
  } catch (err) {
    if (!(err instanceof ApiError && applyValueErrors(err))) showError(err);
  } finally {
    setBusy(btn, false);
    syncNextButton();
  }
});

document.querySelector('[data-guided-back]').addEventListener('click', () => {
  if (questionIndex === 0) return;
  clearErrors(valuesForm);
  hideError();
  questionIndex -= 1;
  renderValues();
});

// ---------- 3. Signatários ----------

function contactOf(s) {
  return s.deliveryMethod === 'Email' ? s.email : s.phone;
}

function renderSigners() {
  const list = document.querySelector('[data-signers]');
  const sequential = contract.signingMode === 'Sequential';
  for (const r of document.querySelectorAll('input[name="signingMode"]')) r.checked = r.value === contract.signingMode;

  const suggestions = document.querySelector('[data-suggestions]');
  const used = new Set(contract.signers.map((s) => s.role));
  renderPdfBar();
  document.querySelector('[data-back-to-values]').hidden = isPdf();
  document.querySelector('[data-to-review]').textContent = isPdf() ? 'Continuar' : 'Revisar';
  const missing = (contract.template?.suggestedRoles ?? []).filter((r) => !used.has(r.role));
  suggestions.hidden = missing.length === 0;
  suggestions.replaceChildren(h('span', { class: 'muted' }, 'Papéis do template:'),
    ...missing.map((r) => h('button', { type: 'button', class: 'chip', onclick: () => openSigner(null, r) }, `+ ${r.role}`)));

  clear(list).append(...contract.signers.map((s, i) => h('li', { class: 'signer-card' },
    h('span', { class: 'signer-card__order', title: sequential ? 'Ordem de assinatura' : null }, sequential ? String(i + 1) : '•'),
    h('span', { class: 'signer-card__info' },
      h('strong', {}, s.name),
      h('span', {}, [s.role, ACTIONS[s.action] !== 'Assinar' ? ACTIONS[s.action] : null].filter(Boolean).join(' · ') || 'Signatário'),
      h('span', {}, `${DELIVERY[s.deliveryMethod]}: ${contactOf(s)}`, s.contactId ? h('span', { class: 'signer-card__tag' }, 'Na agenda') : null)),
    h('span', { class: 'signer-card__actions' },
      sequential ? h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Subir ${s.name}`, disabled: i === 0, onclick: () => move(i, -1) }, '↑') : null,
      sequential ? h('button', { type: 'button', class: 'icon-btn', 'aria-label': `Descer ${s.name}`, disabled: i === contract.signers.length - 1, onclick: () => move(i, 1) }, '↓') : null,
      h('button', { type: 'button', class: 'icon-btn', onclick: () => openSigner(s) }, 'Editar'),
      h('button', { type: 'button', class: 'icon-btn icon-btn--danger', 'aria-label': `Remover ${s.name}`, onclick: () => removeSigner(s) }, '×')))));
  document.querySelector('[data-signers-empty]').hidden = contract.signers.length > 0;
}

function signerBody(s) {
  return {
    name: s.name, email: s.email, phone: s.phone, cpf: s.cpf, deliveryMethod: s.deliveryMethod,
    role: s.role, action: s.action, signOrder: s.signOrder,
  };
}

async function move(index, delta) {
  const a = contract.signers[index];
  const b = contract.signers[index + delta];
  try {
    // Troca as ordens; se forem iguais, abre espaço.
    const orderA = b.signOrder === a.signOrder ? a.signOrder + delta : b.signOrder;
    await api(`/contracts/${contractId}/signers/${a.id}`, { method: 'PUT', body: { ...signerBody(a), signOrder: orderA } });
    contract = await api(`/contracts/${contractId}/signers/${b.id}`, { method: 'PUT', body: { ...signerBody(b), signOrder: a.signOrder } });
    renderSigners();
  } catch (err) { showError(err); }
}

async function removeSigner(s) {
  const ok = await confirmModal({ title: `Remover ${s.name}?`, confirmLabel: 'Remover', danger: true });
  if (!ok) return;
  try {
    contract = await api(`/contracts/${contractId}/signers/${s.id}`, { method: 'DELETE' });
    renderSigners();
  } catch (err) { showError(err); }
}

function field(label, input, name, hint) {
  return h('div', { class: 'field' },
    h('label', { class: 'field__label', for: input.id || input.querySelector?.('input')?.id }, label),
    input,
    hint ? h('p', { class: 'field__hint' }, hint) : null,
    h('p', { class: 'field__error', 'data-error-for': name }));
}

function openSigner(existing, suggestion) {
  const s = existing ?? { name: '', email: '', phone: '', cpf: '', deliveryMethod: 'Email', role: suggestion?.role ?? '', action: suggestion?.action ?? 'Sign' };
  let contactId = existing?.contactId ?? null;
  let contactName = existing?.name ?? '';
  const nameInput = h('input', { class: 'input', id: 'sg-name', name: 'name', value: s.name, maxlength: 100, autocomplete: 'off' });
  const saveBox = h('input', { type: 'checkbox', name: 'saveContact', checked: true });
  const saveLabel = h('span');
  const alertBox = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  // Canal fora do plano fica desabilitado (a não ser que o signatário já use, para não sumir com o dado).
  const allowed = (value) => !billing || billing.plan.channels.includes(value) || value === existing?.deliveryMethod;
  const channel = h('div', { class: 'channel-tabs', role: 'radiogroup', 'aria-label': 'Canal de entrega' },
    Object.entries(DELIVERY).map(([value, label]) => h('label', { class: `radio-card${allowed(value) ? '' : ' is-disabled'}` },
      h('input', { type: 'radio', name: 'deliveryMethod', value, checked: value === s.deliveryMethod, disabled: !allowed(value) }),
      h('span', {}, h('strong', {}, label),
        allowed(value) ? null : h('small', { class: 'radio-card__hint' }, `No plano ${cheapestWith(billing.plans, value)?.name ?? 'superior'}`)))));

  const form = h('form', { class: 'form', id: 'signer-form', novalidate: true },
    alertBox,
    field('Nome completo', h('div', { class: 'combo' }, nameInput), 'name', 'Digite para buscar na agenda ou preencha uma pessoa nova.'),
    h('div', { class: 'form-grid form-grid--2' },
      field('Papel', h('input', { class: 'input', id: 'sg-role', name: 'role', value: s.role ?? '', maxlength: 60, placeholder: 'Contratante' }), 'role'),
      field('Ação', h('select', { class: 'select select--block', id: 'sg-action', name: 'action' },
        Object.entries({ Sign: 'Assinar', SignAsWitness: 'Assinar como testemunha', Approve: 'Aprovar', Recognize: 'Reconhecer' })
          .map(([v, l]) => h('option', { value: v, selected: v === s.action }, l))), 'action')),
    h('fieldset', { class: 'fieldset field' }, h('legend', { class: 'field__label' }, 'Como o link chega'), channel, h('p', { class: 'field__error', 'data-error-for': 'deliveryMethod' })),
    field('E-mail', h('input', { class: 'input', id: 'sg-email', name: 'email', type: 'email', value: s.email ?? '', autocomplete: 'off' }), 'email'),
    field('Celular', h('input', { class: 'input', id: 'sg-phone', name: 'phone', type: 'tel', value: s.phone ?? '', placeholder: '+55 11 98765-4321' }), 'phone', 'Obrigatório para WhatsApp e SMS. Sem código do país, consideramos Brasil (+55).'),
    field('CPF (opcional)', h('input', { class: 'input', id: 'sg-cpf', name: 'cpf', inputmode: 'numeric', value: s.cpf ?? '', maxlength: 14 }), 'cpf', 'Se preenchido, só este CPF consegue assinar.'),
    h('label', { class: 'checkbox' }, saveBox, saveLabel));

  // Agenda: escolher alguém preenche tudo; "Salvar" guarda (ou atualiza) a pessoa para os próximos contratos.
  const syncSaveLabel = () => {
    saveLabel.replaceChildren(contactId
      ? h('span', {}, 'Atualizar o contato na agenda com estes dados')
      : h('span', {}, 'Salvar nos contatos', h('br'), h('small', { class: 'muted' }, 'Fica disponível para os próximos contratos.')));
  };
  syncSaveLabel();
  attachContactPicker(nameInput, {
    onPick: (c) => {
      contactId = c.id;
      contactName = c.name;
      form.elements.name.value = c.name;
      form.elements.email.value = c.email ?? '';
      form.elements.phone.value = c.phone ? formatPhone(c.phone) : '';
      form.elements.cpf.value = formatCpf(c.cpf);
      const radio = [...form.elements.deliveryMethod].find((r) => r.value === c.deliveryMethod);
      if (radio && !radio.disabled) radio.checked = true;
      syncRequired();
      syncSaveLabel();
    },
  });
  // Trocou o nome por outra pessoa: deixa de ser o contato escolhido (o servidor ainda reconhece pelo e-mail).
  nameInput.addEventListener('input', () => {
    if (contactId && nameInput.value.trim() !== contactName) {
      contactId = null;
      syncSaveLabel();
    }
  });

  const syncRequired = () => {
    const m = form.elements.deliveryMethod.value;
    form.querySelector('label[for="sg-email"]').textContent = m === 'Email' ? 'E-mail' : 'E-mail (opcional)';
    form.querySelector('label[for="sg-phone"]').textContent = m === 'Email' ? 'Celular (opcional)' : 'Celular';
  };
  form.addEventListener('change', syncRequired);
  syncRequired();

  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'signer-form' }, existing ? 'Salvar' : 'Adicionar');
  const { close } = openModal({
    title: existing ? `Editar ${existing.name}` : 'Adicionar signatário',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  form.elements.name.focus();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    clearErrors(form);
    alertBox.hidden = true;
    const body = {
      name: form.elements.name.value.trim(),
      role: form.elements.role.value.trim() || null,
      action: form.elements.action.value,
      deliveryMethod: form.elements.deliveryMethod.value,
      email: form.elements.email.value.trim() || null,
      phone: form.elements.phone.value.trim() || null,
      cpf: form.elements.cpf.value.trim() || null,
      signOrder: existing?.signOrder,
      contactId,
      saveContact: form.elements.saveContact.checked,
    };
    setBusy(submit, true);
    try {
      contract = existing
        ? await api(`/contracts/${contractId}/signers/${existing.id}`, { method: 'PUT', body })
        : await api(`/contracts/${contractId}/signers`, { method: 'POST', body });
      close();
      renderSigners();
    } catch (err) {
      if (!(err instanceof ApiError && applyErrors(form, err.errors))) showAlert(alertBox, err.message);
    } finally {
      setBusy(submit, false);
    }
  });
}

for (const radio of document.querySelectorAll('input[name="signingMode"]')) {
  radio.addEventListener('change', async () => {
    try { await saveDraft({ signingMode: radio.value }); renderSigners(); }
    catch (err) { showError(err); }
  });
}

document.querySelector('[data-add-signer]').addEventListener('click', () => openSigner(null));
document.querySelector('[data-to-review]').addEventListener('click', () => {
  if (contract.signers.length === 0) showError(new Error('Adicione ao menos um signatário.'));
  else show(isPdf() ? 5 : 4);
});

// ---------- 4. Revisar ----------

function displayValue(v, raw) {
  if (!raw) return null;
  if (v.type === 'Date') return formatDate(`${raw}T12:00:00`);
  if (v.type === 'Money') return `R$ ${raw}`;
  return raw;
}

const reviewPreview = docPreview();
document.querySelector('[data-review-document]').append(reviewPreview.el);

function renderReviewValues() {
  const values = document.querySelector('[data-review-values]');
  clear(values);
  // Do questionário, só o que as respostas fazem entrar no contrato.
  const active = activeKeys(questionnaire(), contract.template.variables, contract.variableValues);
  for (const v of contract.template.variables.filter((x) => active.has(x.key))) {
    const shown = displayValue(v, contract.variableValues[v.key]);
    values.append(h('dt', {}, v.label), h('dd', { class: shown ? null : 'is-missing' }, shown ?? (v.required ? 'Faltando' : '—')));
  }
  if (contract.template.variables.length === 0) values.append(h('dd', { class: 'muted' }, 'Sem variáveis.'));
}

function renderReview() {
  reviewForm.elements.title.value = contract.title;
  reviewForm.elements.expiresAt.value = contract.expiresAt ? contract.expiresAt.slice(0, 10) : '';
  reviewForm.elements.expiresAt.min = new Date(Date.now() + 86_400_000).toISOString().slice(0, 10);
  reviewForm.elements.message.value = contract.message ?? '';
  const docs = contract.documents ?? [];
  document.querySelector('[data-review-template-label]').textContent = isPdf() ? 'PDF enviado' : docs.length > 1 ? `Documentos (${docs.length})` : 'Template';
  document.querySelector('[data-review-template]').replaceChildren(isPdf() ? contract.pdf.fileName : docs.length > 1
    ? h('ol', { class: 'review__docs' }, docs.map((d) => h('li', {}, `${d.name} · v${d.version}`)))
    : `${contract.template.name} · v${contract.template.version}`);
  document.querySelector('[data-preview-link]').href = `/api/v1/contracts/${contractId}/${isPdf() ? 'pdf' : 'preview'}`;
  document.querySelector('[data-review-doc-hint]').textContent = isPdf()
    ? 'O PDF que vai para assinatura (e para quem aprova), com o lugar de cada pessoa.'
    : 'Como vai para assinatura (e para quem aprova), com os dados preenchidos.';
  reviewPreview.load(contractId, contract);

  document.querySelector('[data-review-values-section]').hidden = isPdf();
  if (!isPdf()) renderReviewValues();

  renderUsageNote();
  renderApprovalNote();
  renderReviewLabels();
  document.querySelector('[data-review-mode]').textContent = contract.signingMode === 'Sequential' ? '(em ordem)' : '(todos ao mesmo tempo)';
  document.querySelector('[data-review-signers]').replaceChildren(...contract.signers.map((s) =>
    h('li', {}, h('strong', {}, s.name), ' ', h('span', {}, `${s.role ? `${s.role} · ` : ''}${DELIVERY[s.deliveryMethod]}: ${contactOf(s)}`))));
}

async function renderReviewLabels() {
  const fields = await loadFields();
  document.querySelector('[data-review-labels]').replaceChildren(labelsSummary(contract, fields, {
    emptyText: 'Nenhuma. Etiquetas e campos (ex.: VIP, centro de custo) ajudam a achar o contrato depois e podem ser postos a qualquer momento.',
  }));
}

document.querySelector('[data-review-labels-edit]').addEventListener('click', () => openLabelsEditor({
  contract,
  onSaved: (saved) => {
    // Só etiquetas e campos mudaram: o resto do rascunho (e o que está digitado na revisão) fica como está.
    contract = { ...contract, tags: saved.tags, customFields: saved.customFields, rowVersion: saved.rowVersion };
    renderReviewLabels();
  },
}));

/** De onde sai este envio: cota do plano, crédito avulso ou nenhum dos dois. */
function renderUsageNote() {
  const el = document.querySelector('[data-usage-note]');
  if (!billing) { el.hidden = true; return; }
  const left = Math.max(0, billing.contractsLimit - billing.contractsUsed);
  const settings = h('a', { href: '/settings.html' }, 'Ver plano e uso');
  let tone = 'alert--info';
  let text;
  if (billing.contractsLimit === 0 && billing.creditsAvailable > 0) {
    text = `Este envio usa 1 crédito de contrato (você tem ${billing.creditsAvailable}).`;
  } else if (billing.contractsLimit === 0) {
    tone = 'alert--error';
    text = 'Sua conta não tem créditos de contrato. Compre um pacote (a partir de R$ 2,40 por contrato) ou assine um plano para enviar.';
    if (billing.onlineCheckout) {
      settings.textContent = 'Comprar contratos';
      settings.href = '/settings.html#pacotes';
    }
  } else if (left > 0) {
    text = `Este envio usa 1 dos ${left} ${left === 1 ? 'contrato restante' : 'contratos restantes'} do plano ${billing.plan.name} neste ciclo.`;
    if (left > 1 && billing.contractsUsed + 1 < billing.contractsLimit * 0.8) { el.hidden = true; return; }
  } else if (billing.creditsAvailable > 0) {
    text = `Os contratos do plano acabaram neste ciclo. Este envio usa 1 crédito avulso (você tem ${billing.creditsAvailable}).`;
  } else {
    tone = 'alert--error';
    text = `Os contratos do plano ${billing.plan.name} acabaram neste ciclo (renova em ${renewsLabel(billing.periodEnd)}) e não há créditos avulsos. Compre um pacote ou mude de plano para enviar.`;
    if (billing.onlineCheckout) {
      settings.textContent = 'Comprar pacote de contratos';
      settings.href = '/settings.html#pacotes';
    }
  }
  el.className = `alert usage-note ${tone}`;
  el.replaceChildren(h('div', { class: 'alert__body' }, h('span', {}, text), settings));
  el.hidden = false;
}

// ---------- Aprovação ----------

/** Ação que tira o rascunho do lugar quando não dá para enviar direto (ex.: "Enviar para aprovação"). */
const askAction = () => (contract.permissions.canSend ? null
  : contract.approval?.actions.find((a) => a.to.kind !== 'Start') ?? null);

/** O botão final depende do fluxo: enviar direto, pedir aprovação ou nenhum dos dois. */
function renderApprovalNote() {
  const btn = document.querySelector('[data-send]');
  const note = document.querySelector('[data-approval-note]');
  const a = contract.approval;
  const ask = askAction();
  btn.textContent = ask ? ask.name : 'Enviar para assinatura';
  btn.disabled = !contract.permissions.canSend && !ask;

  const parts = [];
  if (a?.lastComment) {
    parts.push(h('strong', {}, `${a.lastComment.action}${a.lastComment.authorName ? ` por ${a.lastComment.authorName}` : ''}:`),
      h('span', { class: 'approval-note__comment' }, `“${a.lastComment.text}”`));
  }
  if (ask) {
    parts.push(h('span', {}, `Este contrato passa por aprovação antes de ir para assinatura. Depois de “${ask.name}”, ele fica travado até ser aprovado ou devolvido.`));
  } else if (!contract.permissions.canSend) {
    parts.push(h('span', {}, 'Seu perfil não pode enviar nem pedir a aprovação deste contrato. Fale com um Admin.'));
  } else if (a && a.stage.kind === 'Start') {
    parts.push(h('span', {}, 'Você pode aprovar este contrato: o envio já registra a aprovação na linha do tempo.'));
  }
  note.className = `alert approval-note ${a?.lastComment ? 'alert--warning' : 'alert--info'}`;
  note.replaceChildren(h('div', { class: 'alert__body' }, parts));
  note.hidden = parts.length === 0;
}

/** Pede a aprovação: salva o que está na tela e faz a ação do fluxo (com comentário, se ela exigir). */
async function askApproval(btn, ask) {
  const comment = h('textarea', { class: 'input', id: 'ask-comment', maxlength: 500, rows: 3 });
  const error = h('p', { class: 'field__error' });
  const ok = await new Promise((resolve) => {
    let answer = false;
    const submit = h('button', { type: 'button', class: 'btn btn--primary' }, ask.name);
    const { close } = openModal({
      title: `${ask.name}?`,
      description: `O contrato vai para “${ask.to.name}” e fica travado para edição até ser aprovado ou devolvido.`,
      body: h('div', { class: 'field' },
        h('label', { class: 'field__label', for: 'ask-comment' }, 'Comentário para quem aprova ', ask.requiresComment ? null : h('span', { class: 'muted' }, '(opcional)')),
        comment, error),
      actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
      onClose: () => resolve(answer),
    });
    submit.addEventListener('click', () => {
      if (ask.requiresComment && !comment.value.trim()) { error.textContent = 'Escreva um comentário: esta ação exige.'; comment.focus(); return; }
      answer = true;
      close();
    });
    comment.focus();
  });
  if (!ok) return;

  setBusy(btn, true);
  try {
    await saveDraft({
      title: reviewForm.elements.title.value.trim(),
      expiresAt: reviewForm.elements.expiresAt.value || null,
      message: reviewForm.elements.message.value.trim() || null,
    });
    await api(`/contracts/${contractId}/approval`, { method: 'POST', body: { transitionId: ask.id, comment: comment.value.trim() || null } });
    toast(`Pronto: o contrato está em “${ask.to.name}”. Avisamos quem aprova.`);
    location.assign(`/contract.html?id=${contractId}`);
  } catch (err) {
    setBusy(btn, false);
    if (err instanceof ApiError && applyErrors(reviewForm, err.errors)) return;
    const missing = err instanceof ApiError
      ? Object.keys(err.errors ?? {}).filter((k) => k.startsWith('variableValues.')).length
      : 0;
    showError(err, missing ? [`Há ${missing} ${missing === 1 ? 'campo' : 'campos'} para completar na etapa Dados.`] : []);
  }
}

document.querySelector('[data-send]').addEventListener('click', async (e) => {
  const btn = e.currentTarget;
  clearErrors(reviewForm);
  hideError();
  const ask = askAction();
  if (ask) { await askApproval(btn, ask); return; }
  const ok = await confirmModal({
    title: 'Enviar para assinatura?',
    description: `${contract.signers.length} ${contract.signers.length === 1 ? 'pessoa vai receber' : 'pessoas vão receber'} o link${contract.documents?.length > 1 ? `, com os ${contract.documents.length} documentos num só` : ''}. Depois do envio o contrato não pode mais ser editado.`,
    confirmLabel: 'Enviar',
  });
  if (!ok) return;

  setBusy(btn, true);
  try {
    await saveDraft({
      title: reviewForm.elements.title.value.trim(),
      expiresAt: reviewForm.elements.expiresAt.value || null,
      message: reviewForm.elements.message.value.trim() || null,
    });
    await sendWithKey();
    toast('Contrato enviado. Os links estão a caminho.');
    location.assign(`/contract.html?id=${contractId}`);
  } catch (err) {
    setBusy(btn, false);
    if (err instanceof ApiError && applyErrors(reviewForm, err.errors)) return;
    const missing = err instanceof ApiError
      ? Object.keys(err.errors ?? {}).filter((k) => k.startsWith('variableValues.')).length
      : 0;
    showError(err, missing ? [`Há ${missing} ${missing === 1 ? 'campo' : 'campos'} para completar na etapa Dados.`] : []);
  }
});

async function sendWithKey() {
  const csrf = (await api('/auth/csrf')).token;
  const res = await fetch(`/api/v1/contracts/${contractId}/send`, {
    method: 'POST',
    credentials: 'same-origin',
    headers: { Accept: 'application/json', 'X-CSRF-TOKEN': csrf, 'Idempotency-Key': sendKey },
  });
  if (!res.ok) throw new ApiError(res.status, await res.json().catch(() => null));
}

for (const btn of document.querySelectorAll('[data-goto]')) {
  btn.addEventListener('click', () => show(Number(btn.dataset.goto)));
}

document.querySelector('[data-back-from-review]').addEventListener('click', () => show(isPdf() ? 5 : 3));

// ---------- Carga ----------

await billingReady;
if (contractId) {
  try {
    contract = await api(`/contracts/${contractId}`);
    answers = { ...contract.variableValues };
  } catch (err) {
    document.querySelector('[data-main]').hidden = false;
    showError(err);
    throw err;
  }
  // Enviado, ou em aprovação (travado para edição): o lugar dele é o detalhe.
  if (contract.status !== 'Draft' || !contract.permissions.canEdit) location.replace(`/contract.html?id=${contractId}`);
  setHeader();
  // No PDF enviado não há etapa Dados (é para onde "Continuar edição" leva).
  show(isPdf() ? (stepOrder().includes(step) && step > 1 ? step : 3) : Math.min(Math.max(step, 2), 4));
} else {
  await Promise.all([renderTemplates(), renderDepartment()]);
  show(1);
}
document.querySelector('[data-main]').hidden = false;
