import { api, ApiError } from '../api.js';
import { requireUser } from '../auth.js';
import { clear, h } from '../ui/dom.js';
import { setBusy } from '../ui/form.js';
import { docPreview } from '../ui/doc-preview.js';
import { confirmModal, openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';
import { contractNumber, formatDate, formatDateTime, formatRelative } from '../utils/format.js';
import { ACTIONS, approvalBadge, contractBadge, DELIVERY, signerBadge } from '../utils/status.js';
import { activeKeys } from '../utils/questionnaire.js';
import { labelsSummary, loadFields, openLabelsEditor } from '../ui/labels.js';

await requireUser();
const id = new URLSearchParams(location.search).get('id');
if (!id) location.replace('/contracts.html');

const POLL_MS = 15_000;
const alertEl = document.querySelector('[data-alert]');
let contract = null;
let pollTimer = null;

// ---------- Linha do tempo ----------

const EVENT_TEXT = {
  Created: (e) => ['Rascunho criado', e.payload.file ? `com o PDF ${e.payload.file}` : e.payload.documents
    ? `envelope: ${e.payload.documents}`
    : `a partir do template ${e.payload.template ?? ''}`.trim(), 'neutral'],
  DocumentsChanged: (e) => (e.payload.file ? ['PDF trocado', e.payload.file, 'neutral'] : ['Documentos alterados', e.payload.documents, 'neutral']),
  SignerAdded: (e) => [`${e.signerName ?? 'Signatário'} adicionado`, null, 'neutral'],
  SignerRemoved: (e) => [`${e.payload.signerName ?? 'Signatário'} removido`, null, 'neutral'],
  ContractSent: () => ['Enviado para assinatura', contract.pdf ? 'PDF congelado' : 'PDF gerado e congelado', 'info'],
  SentToProvider: () => ['Links entregues ao provedor de assinatura', null, 'info'],
  SendFailed: (e) => ['Erro no envio', e.payload.error, 'danger'],
  SendRetried: () => ['Envio repetido', null, 'info'],
  ReturnedToDraft: () => ['Voltou para rascunho para correção', null, 'info'],
  SignerViewed: (e) => [`${e.signerName} abriu o documento`, null, 'warning'],
  SignerSigned: (e) => [`${e.signerName} assinou`, null, 'success'],
  SignerDeclined: (e) => [`${e.signerName} recusou`, e.payload.reason, 'danger'],
  DeliveryFailed: (e) => [`Falha ao entregar o link a ${e.signerName}`, e.payload.channel ? `Canal: ${DELIVERY[e.payload.channel] ?? e.payload.channel}` : null, 'danger'],
  LinkResent: (e) => [e.payload?.auto === 'true'
    ? `Lembrete automático: link reenviado a ${e.signerName}, com o prazo perto`
    : `Link reenviado a ${e.signerName}`, null, 'info'],
  Completed: () => ['Todos assinaram', 'Contrato concluído', 'success'],
  SignedDocumentStored: () => ['PDF assinado arquivado', null, 'success'],
  Cancelled: () => ['Contrato cancelado', null, 'danger'],
  Expired: () => ['Prazo encerrado', 'O contrato expirou sem todas as assinaturas', 'neutral'],
  ProviderDocumentDeleted: () => ['Documento removido no provedor', 'A exclusão não partiu deste sistema', 'danger'],
  ApprovalMoved: (e) => [
    e.payload.transition || 'Etapa da aprovação',
    [`${e.payload.from} → ${e.payload.to}`, e.payload.comment ? `“${e.payload.comment}”` : null].filter(Boolean).join(' · '),
    { Approved: 'success', Review: 'warning', Start: 'info' }[e.payload.toKind] ?? 'info'],
  MovedToTrash: () => ['Enviado para a lixeira', null, 'danger'],
  RestoredFromTrash: () => ['Restaurado da lixeira', null, 'info'],
  ApprovalReset: (e) => ['Aprovação desligada', `Saiu de “${e.payload.from ?? 'em aprovação'}” e voltou para o rascunho`, 'neutral'],
  DepartmentChanged: (e) => ['Departamento alterado', `${e.payload.from || 'Toda a empresa'} → ${e.payload.to || 'Toda a empresa'}`, 'neutral'],
  LabelsChanged: (e) => [e.payload.bulk === 'true' ? 'Etiqueta alterada em massa' : 'Etiquetas e campos alterados', [
    e.payload.added ? `+ ${e.payload.added}` : null,
    e.payload.removed ? `− ${e.payload.removed}` : null,
    e.payload.fields ? `Campos: ${e.payload.fields}` : null,
  ].filter(Boolean).join(' · '), 'neutral'],
};

async function renderTimeline() {
  const events = await api(`/contracts/${id}/events`);
  document.querySelector('[data-timeline]').replaceChildren(...events.map((e) => {
    const [title, detail, tone] = (EVENT_TEXT[e.type] ?? (() => [e.type, null, 'neutral']))(e);
    return h('li', { 'data-tone': tone },
      h('strong', {}, title),
      detail ? h('div', { class: 'muted' }, detail) : null,
      h('time', { datetime: e.occurredAt, title: formatDateTime(e.occurredAt) },
        formatRelative(e.occurredAt), e.actorName ? ` · ${e.actorName}` : '',
        e.payload?.apiKey ? ` · pela API (chave “${e.payload.apiKey}”)` : ''));
  }));
}

// ---------- Contrato ----------

function signerMeta(s) {
  const parts = [s.role, s.action !== 'Sign' ? ACTIONS[s.action] : null].filter(Boolean);
  return `${parts.length ? `${parts.join(' · ')} · ` : ''}${DELIVERY[s.deliveryMethod]}: ${s.deliveryMethod === 'Email' ? s.email : s.phone}`;
}

function signerWhen(s) {
  if (s.signedAt) return `Assinou ${formatRelative(s.signedAt)}`;
  if (s.declinedAt) return `Recusou ${formatRelative(s.declinedAt)}`;
  if (s.viewedAt) return `Abriu ${formatRelative(s.viewedAt)}`;
  return null;
}

function renderSigners() {
  const sequential = contract.signingMode === 'Sequential';
  const list = document.querySelector('[data-signers]');
  clear(list).append(...contract.signers.map((s, i) => h('li', { class: 'signer-row' },
    h('span', { class: 'signer-card__order' }, sequential ? String(i + 1) : '•'),
    h('div', { class: 'signer-row__main' },
      h('strong', {}, s.name),
      h('span', {}, signerMeta(s)),
      s.declineReason ? h('span', {}, `Motivo: ${s.declineReason}`) : null,
      (s.canResend && contract.permissions.canResend) || s.contactId
        ? h('span', { class: 'signer-row__actions' },
          s.canResend && contract.permissions.canResend
            ? h('button', { type: 'button', class: 'btn btn--link', onclick: (e) => resend(s, e.currentTarget) }, 'Reenviar link')
            : null,
          s.contactId ? h('a', { class: 'btn btn--link', href: `/contracts.html?contactId=${s.contactId}` }, 'Outros contratos com esta pessoa') : null)
        : null),
    h('div', { class: 'signer-row__side' },
      signerBadge(s.status),
      signerWhen(s) ? h('small', { title: formatDateTime(s.signedAt ?? s.declinedAt ?? s.viewedAt) }, signerWhen(s)) : null),
    contract.permissions.canSimulate && ['Pending', 'Viewed', 'DeliveryFailed'].includes(s.status)
      ? h('div', { class: 'simulate' },
        h('strong', {}, 'Simular (provedor fake):'),
        ['view', 'sign', 'decline', 'fail']
          .filter((a) => !(a === 'view' && s.status === 'Viewed') && !(a === 'fail' && s.status !== 'Pending'))
          .map((a) => h('button', { type: 'button', onclick: (e) => simulate(s, a, e.currentTarget) },
            { view: 'Abrir', sign: 'Assinar', decline: 'Recusar', fail: 'Falha na entrega' }[a])))
      : null)));

  const total = contract.signers.length;
  const signed = contract.signers.filter((s) => s.status === 'Signed').length;
  const pct = total ? Math.round((signed / total) * 100) : 0;
  document.querySelector('[data-progress]').replaceChildren(h('div', { class: 'progress-lg' },
    h('div', { class: 'progress-lg__label' },
      h('span', {}, `${signed} de ${total} ${total === 1 ? 'assinou' : 'assinaram'}`),
      h('span', { class: 'muted' }, sequential ? 'Assinatura em ordem' : 'Todos ao mesmo tempo')),
    h('div', { class: 'progress-lg__track', 'aria-hidden': 'true' }, h('span', { class: 'progress-lg__bar', dataset: { pct } }))));
}

function displayValue(v, raw) {
  if (!raw) return '—';
  if (v.type === 'Date') return formatDate(`${raw}T12:00:00`);
  if (v.type === 'Money') return `R$ ${raw}`;
  return raw;
}

const pagesLabel = (n) => `${n} ${n === 1 ? 'página' : 'páginas'}`;

function renderFacts() {
  const c = contract;
  const row = (label, value) => (value ? [h('dt', {}, label), h('dd', {}, value)] : []);
  document.querySelector('[data-facts]').replaceChildren(
    ...(c.pdf ? row('PDF enviado', h('a', { href: `/api/v1/contracts/${c.id}/pdf`, target: '_blank', rel: 'noopener' }, `${c.pdf.fileName} · ${pagesLabel(c.pdf.pages)}`))
      : c.documents?.length > 1 ? row(`Documentos (${c.documents.length})`, h('ol', { class: 'facts__docs' }, c.documents.map((d) => h('li', {}, `${d.name} · v${d.version}`))))
      : row('Template', `${c.template.name} · v${c.template.version}`)),
    ...departmentRow(row),
    ...row('Criado', `${formatDateTime(c.createdAt)}${c.createdByName ? ` por ${c.createdByName}` : ''}`),
    ...row('Enviado', c.sentAt && formatDateTime(c.sentAt)),
    ...row('Concluído', c.completedAt && formatDateTime(c.completedAt)),
    ...row('Cancelado', c.cancelledAt && formatDateTime(c.cancelledAt)),
    ...row('Prazo', c.expiresAt && formatDate(c.expiresAt)),
    ...row('Mensagem', c.message),
    ...row('Referência externa', c.externalReference && h('code', { title: 'Identificador no sistema que criou o contrato pela API' }, c.externalReference)),
    ...row('SHA-256 do PDF', c.documentSha256 && h('code', { title: 'Impressão digital do PDF enviado' }, c.documentSha256)));

  const values = document.querySelector('[data-values]');
  clear(values);
  // PDF pronto não tem dados para preencher.
  values.closest('.panel').hidden = Boolean(c.pdf);
  if (c.pdf) return;
  // Questionário guiado: só os dados que as respostas fizeram entrar no contrato.
  const active = activeKeys(c.template.questionnaire, c.template.variables, c.variableValues);
  for (const v of c.template.variables.filter((x) => active.has(x.key))) {
    values.append(h('dt', {}, v.label), h('dd', {}, displayValue(v, c.variableValues[v.key])));
  }
  if (!c.template.variables.length) values.append(h('dd', { class: 'muted' }, 'Sem variáveis.'));
}

// ---------- Departamento ----------

/** Departamentos para escolher (GET /departments/options); null até carregar ou se falhar. */
let departmentOptions = null;
const departmentsReady = api('/departments/options').then((o) => { departmentOptions = o; }).catch(() => {});

function departmentChoices() {
  if (!departmentOptions) return [];
  return departmentOptions.departments.filter((d) => departmentOptions.canChooseAny || d.mine);
}

/** "Departamento" no resumo: só quando a empresa usa departamentos (ou o contrato tem um). */
function departmentRow(row) {
  const c = contract;
  const choices = departmentChoices();
  if (!c.department && !departmentOptions?.departments.length) return [];
  const canChange = c.permissions.canChangeDepartment && choices.length > 0;
  return row('Departamento', h('span', {},
    c.department?.name ?? 'Toda a empresa',
    canChange ? ' ' : null,
    canChange ? h('button', { type: 'button', class: 'btn btn--link', onclick: changeDepartment, 'aria-label': 'Mudar o departamento' }, 'Mudar') : null));
}

function changeDepartment() {
  const choices = departmentChoices();
  const select = h('select', { class: 'select', id: 'department-choice' },
    h('option', { value: '' }, 'Toda a empresa'),
    choices.map((d) => h('option', { value: d.id, selected: d.id === contract.department?.id }, d.name)));
  const alertEl = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const save = h('button', { type: 'button', class: 'btn btn--primary' }, 'Salvar');
  const { close } = openModal({
    title: 'Departamento do contrato',
    description: departmentOptions.visibility
      ? 'Só quem é do departamento (mais os Admins, quem criou, quem assina e quem aprova) vê o contrato. Em "Toda a empresa", todos veem.'
      : 'Ajuda a organizar e filtrar a lista de contratos.',
    body: h('div', { class: 'form' }, alertEl,
      h('div', { class: 'field' }, h('label', { class: 'field__label', for: 'department-choice' }, 'Departamento'), select)),
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), save],
  });
  select.focus();
  save.addEventListener('click', async () => {
    setBusy(save, true);
    try {
      contract = await api(`/contracts/${id}/department`, { method: 'PUT', body: { departmentId: select.value || null } });
      close();
      render();
      renderTimeline();
      toast(`Contrato agora é de ${contract.department?.name ?? 'toda a empresa'}.`);
    } catch (err) {
      setBusy(save, false);
      alertEl.hidden = false;
      alertEl.textContent = err.message;
    }
  });
}

// ---------- Etiquetas e campos ----------

const labelsEdit = document.querySelector('[data-labels-edit]');
labelsEdit.addEventListener('click', () => openLabelsEditor({
  contract,
  onSaved: (saved) => {
    contract = saved;
    render();
    renderTimeline();
    toast('Etiquetas e campos salvos.');
  },
}));

async function renderLabels() {
  const fields = await loadFields();
  const panel = document.querySelector('[data-labels-panel]');
  const canEdit = contract.permissions.canEditLabels;
  const has = (contract.tags?.length ?? 0) > 0 || Object.keys(contract.customFields ?? {}).length > 0;
  // Leitor sem nada para ver: o painel nem aparece.
  panel.hidden = !canEdit && !has;
  labelsEdit.hidden = !canEdit;
  labelsEdit.textContent = has ? 'Editar' : 'Adicionar';
  document.querySelector('[data-labels]').replaceChildren(labelsSummary(contract, fields, {
    emptyText: canEdit ? 'Organize este contrato com etiquetas (ex.: VIP, Renovação) e campos da sua empresa.' : 'Nenhuma etiqueta.',
  }));
}

function renderBanner() {
  const banner = document.querySelector('[data-banner]');
  clear(banner);
  if (contract.sendError) {
    const p = contract.permissions;
    banner.append(h('div', { class: 'alert alert--error banner' }, h('div', { class: 'alert__body' },
      h('strong', {}, 'Erro no envio'),
      h('span', {}, contract.sendError),
      p.canResend || p.canReturnToDraft
        ? h('div', { class: 'banner__actions' },
          p.canReturnToDraft
            ? h('button', { type: 'button', class: 'btn btn--primary btn--sm', onclick: (e) => returnToDraft(e.currentTarget) }, 'Voltar para rascunho e corrigir')
            : null,
          p.canResend
            ? h('button', { type: 'button', class: 'btn btn--secondary btn--sm', onclick: (e) => retrySend(e.currentTarget) }, 'Tentar de novo')
            : null)
        : null)));
  } else if (contract.mySignerId) {
    banner.append(h('div', { class: 'alert alert--info banner', 'data-my-signature': '' }, h('div', { class: 'alert__body' },
      h('strong', {}, 'Você é signatário deste contrato e já pode assinar.'),
      h('div', { class: 'banner__actions' },
        h('a', { class: 'btn btn--primary btn--sm', href: `/to-sign.html?contract=${id}` }, 'Assinar agora')))));
  } else if (contract.status === 'Sent' && !contract.signers.some((s) => s.status !== 'Pending' || s.canResend) && contract.permissions.canSimulate === false && contract.permissions.canResend) {
    banner.append(h('div', { class: 'alert alert--info banner' }, 'Entregando os links ao provedor de assinatura…'));
  }
}

// ---------- Aprovação ----------

const KIND_EFFECT = {
  Start: 'O contrato volta para o rascunho e pode ser editado de novo.',
  Review: 'O contrato fica travado, esperando a próxima etapa.',
  Approved: 'O contrato fica liberado para ser enviado para assinatura.',
};

function renderApproval() {
  const section = document.querySelector('[data-approval]');
  const a = contract.approval;
  // Só faz sentido mostrar quando o contrato já saiu do rascunho ou quando há algo a fazer aqui.
  if (!a || (a.stage.kind === 'Start' && !a.actions.length && !a.lastComment)) { section.hidden = true; return; }
  const body = document.querySelector('[data-approval-body]');
  const steps = h('ol', { class: 'approval-steps', 'aria-label': 'Etapas do fluxo' }, a.stages.map((s) =>
    h('li', { class: s.id === a.stage.id ? 'is-current' : null, 'aria-current': s.id === a.stage.id ? 'step' : null }, h('span', {}, s.name))));

  let status;
  if (a.stage.kind === 'Review') {
    status = h('p', {}, h('strong', {}, `Em “${a.stage.name}”.`), ' ',
      a.waitingOn.length ? `Aguardando: ${a.waitingOn.join(', ')}.` : 'Aguardando a próxima etapa.');
  } else if (a.stage.kind === 'Approved') {
    status = h('p', {}, h('strong', {}, 'Aprovado.'), ' ', contract.permissions.canSend
      ? 'Já pode ser enviado para assinatura.'
      : 'Quem cria contratos (Admin ou Editor) já pode enviá-lo para assinatura.');
  } else {
    status = h('p', {}, 'Ainda é um rascunho: ', contract.permissions.canSend ? 'pode ser enviado direto.' : 'precisa ser aprovado antes do envio.');
  }

  const comment = a.lastComment
    ? h('div', { class: 'approval-comment' }, a.lastComment.text,
      h('small', {}, `${a.lastComment.action}${a.lastComment.authorName ? ` · ${a.lastComment.authorName}` : ''} · ${formatRelative(a.lastComment.at)}`))
    : null;

  const buttons = a.actions.map((act, i) => h('button', {
    type: 'button',
    class: `btn btn--sm ${act.to.kind === 'Start' ? 'btn--secondary' : i === 0 ? 'btn--primary' : 'btn--secondary'}`,
    onclick: () => moveApproval(act),
  }, act.name));
  if (a.stage.kind === 'Approved' && contract.permissions.canSend) {
    buttons.unshift(h('button', { type: 'button', class: 'btn btn--primary btn--sm', onclick: (e) => sendApproved(e.currentTarget) }, 'Enviar para assinatura'));
  }

  body.replaceChildren(steps, status, comment ?? '', buttons.length ? h('div', { class: 'approval-box__actions' }, buttons) : '');
  section.hidden = false;
}

/** Confirma a ação do fluxo, com comentário (obrigatório quando o fluxo pede). */
function moveApproval(act) {
  const textarea = h('textarea', { class: 'input', id: 'approval-comment', maxlength: 500, rows: 3, required: act.requiresComment });
  const error = h('p', { class: 'field__error', id: 'approval-comment-error' });
  const submit = h('button', { type: 'button', class: `btn ${act.to.kind === 'Start' ? 'btn--secondary' : 'btn--primary'}` }, act.name);
  const { close } = openModal({
    title: `${act.name}?`,
    description: `Nº ${contractNumber(contract.number)} · ${contract.title}. ${KIND_EFFECT[act.to.kind] ?? ''}`,
    body: h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'approval-comment' }, 'Comentário ', act.requiresComment ? null : h('span', { class: 'muted' }, '(opcional)')),
      textarea,
      h('p', { class: 'field__hint' }, 'Fica na linha do tempo e vai no aviso por e-mail.'),
      error),
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
  });
  textarea.focus();
  submit.addEventListener('click', async () => {
    const text = textarea.value.trim();
    if (act.requiresComment && !text) {
      error.textContent = 'Escreva um comentário: esta ação exige.';
      textarea.setAttribute('aria-invalid', 'true');
      textarea.focus();
      return;
    }
    setBusy(submit, true);
    try {
      contract = await api(`/contracts/${id}/approval`, { method: 'POST', body: { transitionId: act.id, comment: text || null } });
      close();
      toast(act.to.kind === 'Start' ? 'O contrato voltou para o rascunho.' : `Contrato em “${act.to.name}”.`);
      render();
      await renderTimeline();
    } catch (err) {
      setBusy(submit, false);
      error.textContent = err.errors?.comment?.[0] ?? err.message;
    }
  });
}

function sendApproved(btn) {
  confirmModal({
    title: 'Enviar para assinatura?',
    description: `${contract.signers.length} ${contract.signers.length === 1 ? 'pessoa vai receber' : 'pessoas vão receber'} o link.`,
    confirmLabel: 'Enviar',
  }).then((ok) => ok && act(btn, () => api(`/contracts/${id}/send`, { method: 'POST' }), 'Contrato enviado. Os links estão a caminho.'));
}

function renderActions() {
  const c = contract;
  const actions = document.querySelector('[data-actions]');
  clear(actions);
  if (c.status === 'Draft' && c.permissions.canEdit)
    actions.append(h('a', { class: 'btn btn--primary', href: `/contract-new.html?id=${c.id}&step=2` }, 'Continuar edição'));
  if (c.hasDocument) actions.append(h('a', { class: 'btn btn--secondary', href: `/api/v1/contracts/${c.id}/document` }, 'PDF original'));
  if (c.hasSignedDocument) actions.append(h('a', { class: 'btn btn--primary', href: `/api/v1/contracts/${c.id}/signed-document` }, 'PDF assinado'));
  if (c.permissions.canCancel) actions.append(h('button', { type: 'button', class: 'btn btn--ghost', onclick: cancel }, 'Cancelar contrato'));
  if (c.permissions.canDelete) actions.append(h('button', { type: 'button', class: 'btn btn--ghost is-danger-text', onclick: remove }, 'Excluir'));
}

// ---------- Documento ----------

/** Rascunho (inclusive em aprovação): o documento como vai sair, para quem revisa ler sem baixar nada. */
const preview = docPreview();
document.querySelector('[data-document-body]').append(preview.el);
let previewVersion = null;

function renderDocument() {
  const section = document.querySelector('[data-document]');
  if (contract.status !== 'Draft') { section.hidden = true; return; }
  section.hidden = false;
  // Só recarrega quando o contrato mudou (a página redesenha a cada ação).
  if (previewVersion === contract.updatedAt) return;
  previewVersion = contract.updatedAt;
  section.querySelector('.panel__sub').textContent = contract.pdf
    ? 'O PDF que vai para assinatura, com o lugar de cada pessoa.'
    : 'Como vai para assinatura, com os dados preenchidos.';
  preview.load(contract.id, contract);
}

function render() {
  const c = contract;
  document.title = `${c.title} · Contratos`;
  document.querySelector('[data-number]').textContent = `Nº ${contractNumber(c.number)}`;
  document.querySelector('[data-title]').textContent = c.title;
  const stage = c.approval?.stage;
  document.querySelector('[data-status]').replaceChildren(stage && stage.kind !== 'Start' ? approvalBadge(stage.kind, stage.name) : contractBadge(c.status));
  document.querySelector('[data-subtitle]').textContent = c.sentAt
    ? `Enviado ${formatRelative(c.sentAt)}${c.expiresAt ? ` · prazo até ${formatDate(c.expiresAt)}` : ''}`
    : stage?.kind === 'Review' ? 'Em aprovação: ainda não foi enviado.'
      : stage?.kind === 'Approved' ? 'Aprovado: pronto para enviar.'
        : 'Rascunho: ainda não foi enviado.';
  renderActions();
  renderApproval();
  renderDocument();
  renderBanner();
  renderSigners();
  renderFacts();
  renderLabels();
}

async function load() {
  try {
    [contract] = await Promise.all([api(`/contracts/${id}`), departmentsReady]);
    render();
    await Promise.all([renderTimeline(), renderNotes()]);
    document.querySelector('[data-main]').hidden = false;
  } catch (err) {
    document.querySelector('[data-main]').hidden = false;
    showError(err.status === 404 ? new Error('Contrato não encontrado. Ele pode ter sido excluído (veja na Lixeira) ou ser de um departamento que você não acompanha.') : err);
  }
  schedulePoll();
}

/** Atualiza a cada 15 s enquanto o contrato espera assinaturas (e só com a aba visível). */
function schedulePoll() {
  clearTimeout(pollTimer);
  if (!contract || !['Sent', 'PartiallySigned'].includes(contract.status)) return;
  pollTimer = setTimeout(() => { if (!document.hidden) load(); else schedulePoll(); }, POLL_MS);
}
document.addEventListener('visibilitychange', () => { if (!document.hidden && contract) load(); });

function showError(err) {
  alertEl.textContent = err.message || 'Algo deu errado.';
  alertEl.hidden = false;
}

// ---------- Notas internas ----------

const notesEl = document.querySelector('[data-notes]');
const noteForm = document.querySelector('[data-note-form]');
const noteText = noteForm.elements.text;
const noteError = document.querySelector('[data-note-error]');
const mentionList = document.querySelector('#mention-list');
let mentionable = [];
let notesKey = null;
let scrolledToNote = false;

const escapeRe = (t) => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

/** Texto da nota com as menções (@Nome) destacadas; o resto vai como texto puro. */
function noteBody(note) {
  const names = note.mentions.map((m) => m.name).sort((a, b) => b.length - a.length);
  const p = h('p', { class: 'note__text' });
  if (!names.length) { p.textContent = note.text; return p; }
  const re = new RegExp(`@(${names.map(escapeRe).join('|')})(?![\\p{L}\\p{N}])`, 'giu');
  let last = 0;
  for (const m of note.text.matchAll(re)) {
    p.append(note.text.slice(last, m.index), h('span', { class: 'mention' }, m[0]));
    last = m.index + m[0].length;
  }
  p.append(note.text.slice(last));
  return p;
}

function renderNoteList(notes) {
  notesEl.replaceChildren(...notes.map((n) => h('li', { class: 'note', id: `nota-${n.id}` },
    h('div', { class: 'note__head' },
      h('strong', {}, n.authorName ?? 'Alguém da equipe'),
      h('time', { datetime: n.createdAt, title: formatDateTime(n.createdAt) }, formatRelative(n.createdAt)),
      n.canDelete
        ? h('button', { type: 'button', class: 'btn btn--ghost btn--sm note__delete is-danger-text', 'aria-label': 'Apagar nota', onclick: (e) => deleteNote(n, e.currentTarget) }, 'Apagar')
        : null),
    noteBody(n))));
  // Vindo do e-mail da menção (#nota-…): leva até a nota uma vez.
  if (!scrolledToNote && location.hash.startsWith('#nota-')) {
    const target = document.getElementById(location.hash.slice(1));
    if (target) { scrolledToNote = true; target.classList.add('is-target'); target.scrollIntoView({ block: 'center' }); }
  }
}

async function renderNotes() {
  const data = await api(`/contracts/${id}/notes`);
  mentionable = data.mentionable;
  // A página recarrega a cada 15 s enquanto espera assinaturas: só redesenha quando algo mudou.
  const key = data.notes.map((n) => n.id).join();
  if (key === notesKey) return;
  notesKey = key;
  renderNoteList(data.notes);
}

async function deleteNote(note, btn) {
  const ok = await confirmModal({ title: 'Apagar esta nota?', description: 'Ela some para toda a equipe.', confirmLabel: 'Apagar', danger: true });
  if (!ok) return;
  setBusy(btn, true);
  try {
    await api(`/contracts/${id}/notes/${note.id}`, { method: 'DELETE' });
    notesKey = null;
    await renderNotes();
    toast('Nota apagada.');
  } catch (err) {
    if (btn.isConnected) setBusy(btn, false);
    toast(err.message, 'error');
  }
}

noteForm.addEventListener('submit', async (e) => {
  e.preventDefault();
  const text = noteText.value.trim();
  noteError.textContent = '';
  noteText.removeAttribute('aria-invalid');
  if (!text) {
    noteError.textContent = 'Escreva a nota.';
    noteText.setAttribute('aria-invalid', 'true');
    noteText.focus();
    return;
  }
  const btn = noteForm.querySelector('[type=submit]');
  setBusy(btn, true);
  try {
    const note = await api(`/contracts/${id}/notes`, { method: 'POST', body: { text } });
    noteText.value = '';
    closeMentions();
    notesKey = null;
    await renderNotes();
    const others = note.mentions.filter((m) => m.id !== note.authorId);
    toast(others.length
      ? `Nota adicionada. ${others.map((m) => m.name).join(', ')} ${others.length === 1 ? 'vai receber' : 'vão receber'} um e-mail.`
      : 'Nota adicionada.');
  } catch (err) {
    noteError.textContent = err.errors?.text?.[0] ?? err.message;
    noteText.setAttribute('aria-invalid', 'true');
  } finally {
    setBusy(btn, false);
  }
});

// Autocompletar das menções: "@" + começo do nome abre a lista; Enter ou Tab escolhe.
const fold = (t) => t.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();
let mentionMatches = [];
let mentionActive = 0;
let mentionStart = -1;

function closeMentions() {
  mentionList.hidden = true;
  mentionMatches = [];
  mentionStart = -1;
  noteText.setAttribute('aria-expanded', 'false');
  noteText.removeAttribute('aria-activedescendant');
}

function highlightMention() {
  [...mentionList.children].forEach((li, i) => li.setAttribute('aria-selected', String(i === mentionActive)));
  if (mentionMatches.length) noteText.setAttribute('aria-activedescendant', `mention-${mentionActive}`);
}

function updateMentions() {
  const before = noteText.value.slice(0, noteText.selectionStart);
  const m = before.match(/(^|[^\p{L}\p{N}])@([\p{L}\p{N}][\p{L}\p{N} .'-]{0,40})?$/u);
  if (!m) { closeMentions(); return; }
  const query = fold(m[2] ?? '');
  mentionMatches = mentionable.filter((p) => {
    const name = fold(p.name);
    return !query || name.startsWith(query) || name.split(/\s+/).some((w) => w.startsWith(query));
  }).slice(0, 8);
  if (!mentionMatches.length) { closeMentions(); return; }
  mentionStart = before.length - (m[2]?.length ?? 0) - 1;
  mentionActive = 0;
  mentionList.replaceChildren(...mentionMatches.map((p, i) => h('li', {
    id: `mention-${i}`, role: 'option',
    onmousedown: (e) => { e.preventDefault(); pickMention(i); },
  }, p.name)));
  mentionList.hidden = false;
  noteText.setAttribute('aria-expanded', 'true');
  highlightMention();
}

function pickMention(i) {
  const person = mentionMatches[i];
  if (!person || mentionStart < 0) return;
  const caret = noteText.selectionStart;
  const value = noteText.value;
  const insert = `@${person.name} `;
  noteText.value = value.slice(0, mentionStart) + insert + value.slice(caret).replace(/^ /, '');
  const pos = mentionStart + insert.length;
  noteText.setSelectionRange(pos, pos);
  closeMentions();
  noteText.focus();
}

noteText.addEventListener('input', updateMentions);
noteText.addEventListener('click', updateMentions);
noteText.addEventListener('blur', () => setTimeout(closeMentions, 100));
noteText.addEventListener('keydown', (e) => {
  if (mentionList.hidden) {
    // Ctrl/Cmd + Enter envia a nota.
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); noteForm.requestSubmit(); }
    return;
  }
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    const n = mentionMatches.length;
    mentionActive = (mentionActive + (e.key === 'ArrowDown' ? 1 : n - 1)) % n;
    highlightMention();
  } else if (e.key === 'Enter' || e.key === 'Tab') {
    e.preventDefault();
    pickMention(mentionActive);
  } else if (e.key === 'Escape') {
    e.preventDefault();
    closeMentions();
  }
});


// ---------- Ações ----------

async function act(button, fn, success) {
  if (button) setBusy(button, true);
  try {
    await fn();
    if (success) toast(success);
    await load();
  } catch (err) {
    toast(err.message, 'error');
  } finally {
    if (button?.isConnected) setBusy(button, false);
  }
}

const resend = (s, btn) => act(btn, () => api(`/contracts/${id}/signers/${s.id}/resend`, { method: 'POST' }), `Link reenviado para ${s.name}.`);
async function returnToDraft(btn) {
  setBusy(btn, true);
  try {
    await api(`/contracts/${id}/return-to-draft`, { method: 'POST' });
    // Os erros do provedor costumam ser de signatário: abre direto nessa etapa.
    location.assign(`/contract-new.html?id=${id}&step=3`);
  } catch (err) {
    setBusy(btn, false);
    toast(err.message, 'error');
  }
}

const retrySend = (btn) => act(btn, () => api(`/contracts/${id}/retry-send`, { method: 'POST' }), 'Envio repetido.');
const simulate = (s, action, btn) => act(btn, () => api(`/dev/fake-provider/contracts/${id}/signers/${s.id}/${action}`, { method: 'POST' }));

async function cancel() {
  const sent = contract.status !== 'Draft';
  const ok = await confirmModal({
    title: 'Cancelar este contrato?',
    description: sent
      ? 'Os links param de funcionar e o documento é removido no provedor de assinatura. O histórico continua aqui, e depois o contrato pode ir para a lixeira.'
      : 'O rascunho fica guardado como cancelado.',
    confirmLabel: 'Cancelar contrato', danger: true,
  });
  if (ok) act(null, () => api(`/contracts/${id}/cancel`, { method: 'POST' }), 'Contrato cancelado.');
}

function remove() {
  // Cancelado já saiu do provedor; rascunho nunca chegou lá.
  const inProvider = Boolean(contract.sentAt) && contract.status !== 'Cancelled';
  const also = h('input', { type: 'checkbox', id: 'also-provider', checked: true });
  const submit = h('button', { type: 'button', class: 'btn btn--danger' }, 'Mover para a lixeira');
  const body = h('div', { class: 'form' },
    h('p', {}, 'O contrato sai das listas e fica na lixeira por 30 dias. Nesse tempo dá para restaurá-lo; depois, ele é apagado de vez, com os PDFs, a linha do tempo e as notas.'),
    inProvider ? h('label', { class: 'check' }, also, ' Quando for apagado de vez, excluir também no provedor de assinatura') : null);

  const { close } = openModal({
    title: `Mover o contrato nº ${contractNumber(contract.number)} para a lixeira?`,
    body,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
  });
  submit.focus();
  submit.addEventListener('click', async () => {
    setBusy(submit, true);
    try {
      await api(`/contracts/${id}?alsoInAutentique=${inProvider && also.checked}`, { method: 'DELETE' });
      close();
      toast('Contrato na lixeira. Dá para restaurá-lo em até 30 dias.');
      location.assign('/contracts.html');
    } catch (err) {
      setBusy(submit, false);
      toast(err instanceof ApiError ? err.message : 'Não foi possível excluir.', 'error');
    }
  });
}

load();
