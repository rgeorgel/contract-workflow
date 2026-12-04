import { api, ApiError } from '../api.js';
import { isAdmin, requireUser } from '../auth.js';
import { clear, h, icon, ICONS } from '../ui/dom.js';
import { setBusy } from '../ui/form.js';
import { openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';
import { contractNumber, formatDate, formatDateTime, formatRelative } from '../utils/format.js';
import { contractBadge } from '../utils/status.js';

const me = await requireUser();
const listEl = document.querySelector('[data-list]');
if (!isAdmin(me)) {
  document.querySelector('[data-intro]').textContent =
    'Os contratos que você criou ou excluiu ficam aqui por 30 dias e podem ser restaurados. Depois disso, são apagados de vez.';
}

/** "em 12 dias", "amanhã", "hoje": quanto falta para ser apagado de vez. */
function remaining(iso) {
  const days = Math.ceil((new Date(iso) - Date.now()) / 86_400_000);
  if (days <= 0) return 'hoje';
  if (days === 1) return 'amanhã';
  return `em ${days} dias`;
}

function render(items) {
  clear(listEl);
  if (!items.length) {
    listEl.append(h('div', { class: 'empty' },
      h('span', { class: 'empty__icon' }, icon(ICONS.trash)),
      h('h2', {}, 'A lixeira está vazia'),
      h('p', {}, 'Quando um contrato for excluído, ele fica aqui por 30 dias antes de ser apagado de vez.'),
      h('a', { class: 'btn btn--secondary', href: '/contracts.html' }, 'Ver os contratos')));
    return;
  }
  listEl.append(h('table', { class: 'table table--stack' },
    h('thead', {}, h('tr', {},
      h('th', {}, 'Nº'), h('th', {}, 'Contrato'), h('th', {}, 'Status'), h('th', {}, 'Excluído'),
      h('th', {}, 'Apagado de vez'), h('th', {}, h('span', { class: 'visually-hidden' }, 'Ações')))),
    h('tbody', {}, items.map((c) => h('tr', { 'data-trash-row': c.id },
      h('td', { class: 'cell-number', 'data-label': 'Nº' }, contractNumber(c.number)),
      h('td', { 'data-label': 'Contrato' },
        h('strong', {}, c.title),
        c.createdByName ? h('span', { class: 'cell-sub' }, `Criado por ${c.createdByName}`) : null),
      h('td', { 'data-label': 'Status' }, contractBadge(c.status)),
      h('td', { 'data-label': 'Excluído' },
        h('time', { datetime: c.deletedAt, title: formatDateTime(c.deletedAt) }, formatRelative(c.deletedAt)),
        c.deletedByName ? h('span', { class: 'cell-sub' }, `por ${c.deletedByName}`) : null),
      h('td', { 'data-label': 'Apagado de vez' },
        h('span', { title: formatDate(c.purgeAt) }, remaining(c.purgeAt)),
        c.deleteInProvider ? h('span', { class: 'cell-sub' }, 'e também no provedor de assinatura') : null),
      h('td', { class: 'cell-actions' }, c.canManage
        ? h('span', { class: 'row-actions' },
          h('button', { type: 'button', class: 'btn btn--secondary btn--sm', onclick: (e) => restore(c, e.currentTarget) }, 'Restaurar'),
          h('button', { type: 'button', class: 'btn btn--ghost btn--sm is-danger-text', onclick: () => purge(c) }, 'Apagar de vez'))
        : h('span', { class: 'muted' }, 'Só o Admin ou quem criou')))))));
}

async function load() {
  try {
    render(await api('/contracts/trash'));
  } catch (err) {
    clear(listEl).append(h('div', { class: 'panel__body' }, h('div', { class: 'alert alert--error' }, err.message)));
  }
}

async function restore(c, btn) {
  setBusy(btn, true);
  try {
    await api(`/contracts/trash/${c.id}/restore`, { method: 'POST' });
    toast(`Contrato nº ${contractNumber(c.number)} restaurado. Ele voltou para a lista de contratos.`);
    await load();
  } catch (err) {
    setBusy(btn, false);
    toast(err.message, 'error');
  }
}

function purge(c) {
  const input = h('input', { class: 'input', id: 'confirm-number', inputmode: 'numeric', autocomplete: 'off' });
  const submit = h('button', { type: 'button', class: 'btn btn--danger', disabled: true }, 'Apagar de vez');
  const body = h('div', { class: 'form' },
    h('p', {}, 'Remove o contrato, os signatários, a linha do tempo, as notas internas e os PDFs. Fica só um registro de que ele existiu. Não dá para desfazer.'),
    c.deleteInProvider ? h('p', { class: 'muted' }, 'O documento também será excluído no provedor de assinatura.') : null,
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'confirm-number' }, `Digite ${c.number} para confirmar`),
      input));
  input.addEventListener('input', () => { submit.disabled = Number(input.value.replace(/^0+/, '')) !== c.number; });

  const { close } = openModal({
    title: `Apagar de vez o contrato nº ${contractNumber(c.number)}?`,
    body,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Voltar'), submit],
  });
  input.focus();
  submit.addEventListener('click', async () => {
    setBusy(submit, true);
    try {
      await api(`/contracts/trash/${c.id}?confirmNumber=${c.number}`, { method: 'DELETE' });
      close();
      toast('Contrato apagado de vez.');
      await load();
    } catch (err) {
      setBusy(submit, false);
      toast(err instanceof ApiError ? err.message : 'Não foi possível apagar.', 'error');
    }
  });
}

load();
