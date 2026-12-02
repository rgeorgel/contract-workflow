import { api, ApiError } from '../api.js';
import { canEditContracts, requireUser } from '../auth.js';
import { clear, h, icon, ICONS } from '../ui/dom.js';
import { applyErrors, clearErrors, setBusy, showAlert } from '../ui/form.js';
import { confirmModal, openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';
import { formatCpf, formatPhone, formatRelative } from '../utils/format.js';
import { DELIVERY } from '../utils/status.js';

const me = await requireUser();
const canEdit = canEditContracts(me);
const form = document.querySelector('[data-filters]');
const listEl = document.querySelector('[data-list]');
const pagerEl = document.querySelector('[data-pager]');
const PAGE_SIZE = 20;
let page = 1;
let controller = null;
let timer = null;

if (canEdit) {
  document.querySelector('[data-new]').hidden = false;
  document.querySelector('[data-import]').hidden = false;
}

// Busca na URL: o link pode ser compartilhado e o "voltar" funciona.
function readUrl() {
  const p = new URLSearchParams(location.search);
  form.elements.q.value = p.get('q') ?? '';
  page = Number(p.get('page')) || 1;
}

function writeUrl() {
  const p = new URLSearchParams();
  const q = form.elements.q.value.trim();
  if (q) p.set('q', q);
  if (page > 1) p.set('page', String(page));
  const qs = p.toString();
  history.replaceState(null, '', qs ? `?${qs}` : location.pathname);
  return p;
}

const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

function actionsFor(c) {
  if (!canEdit) return null;
  return h('span', { class: 'row-actions' },
    h('button', { type: 'button', class: 'btn btn--link', onclick: () => openContact(c) }, 'Editar'),
    h('button', { type: 'button', class: 'btn btn--link is-danger', onclick: () => remove(c) }, 'Excluir'));
}

function render(result) {
  clear(listEl);
  if (result.total === 0) {
    const searching = form.elements.q.value.trim().length > 0;
    listEl.append(h('div', { class: 'empty' },
      h('span', { class: 'empty__icon' }, icon(ICONS.users)),
      h('h2', {}, searching ? 'Nenhum contato encontrado' : 'Sua agenda está vazia'),
      h('p', {}, searching
        ? 'Tente outro nome, e-mail, celular ou CPF.'
        : 'Os signatários que você salvar ao montar um contrato aparecem aqui. Também dá para trazer de uma vez quem já assinou os contratos da empresa.'),
      !searching && canEdit
        ? h('div', { class: 'toolbar' },
          h('button', { type: 'button', class: 'btn btn--primary', onclick: importFromContracts }, 'Importar dos contratos'),
          h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => openContact(null) }, 'Novo contato'))
        : null));
    pagerEl.hidden = true;
    return;
  }

  listEl.append(h('table', { class: 'table table--stack' },
    h('thead', {}, h('tr', {},
      h('th', {}, 'Pessoa'), h('th', {}, 'Celular'), h('th', {}, 'CPF'), h('th', {}, 'Contratos'), h('th', {}, 'Último contrato'),
      canEdit ? h('th', {}, h('span', { class: 'visually-hidden' }, 'Ações')) : null)),
    h('tbody', {}, result.items.map((c) => h('tr', {},
      h('td', { 'data-label': 'Pessoa' },
        h('span', { class: 'cell-main' }, c.name),
        h('span', { class: 'cell-sub' }, [c.email, `Recebe por ${DELIVERY[c.deliveryMethod]}`].filter(Boolean).join(' · '))),
      h('td', { class: 'cell-nowrap', 'data-label': 'Celular' }, c.phone ? formatPhone(c.phone) : h('span', { class: 'muted' }, '—')),
      h('td', { class: 'cell-nowrap', 'data-label': 'CPF' }, c.cpf ? formatCpf(c.cpf) : h('span', { class: 'muted' }, '—')),
      h('td', { 'data-label': 'Contratos' }, c.contractCount
        ? h('a', { href: `/contracts.html?contactId=${c.id}` }, plural(c.contractCount, 'contrato', 'contratos'))
        : h('span', { class: 'muted' }, 'Nenhum')),
      h('td', { class: 'cell-nowrap', 'data-label': 'Último contrato' }, c.lastUsedAt ? formatRelative(c.lastUsedAt) : h('span', { class: 'muted' }, '—')),
      canEdit ? h('td', { class: 'cell-actions' }, actionsFor(c)) : null)))));

  const start = (result.page - 1) * result.pageSize + 1;
  const end = Math.min(result.page * result.pageSize, result.total);
  document.querySelector('[data-range]').textContent = `${start}–${end} de ${result.total}`;
  document.querySelector('[data-prev]').disabled = result.page <= 1;
  document.querySelector('[data-next]').disabled = end >= result.total;
  pagerEl.hidden = false;
}

async function load() {
  const params = writeUrl();
  params.set('page', String(page));
  params.set('pageSize', String(PAGE_SIZE));
  controller?.abort();
  controller = new AbortController();
  try {
    render(await api(`/contacts?${params}`, { signal: controller.signal }));
  } catch (err) {
    if (err.name === 'AbortError') return;
    clear(listEl).append(h('div', { class: 'panel__body' }, h('div', { class: 'alert alert--error' }, err.message)));
  }
}

// ---------- Criar e editar ----------

function field(label, input, name, hint) {
  return h('div', { class: 'field' },
    h('label', { class: 'field__label', for: input.id }, label),
    input,
    hint ? h('p', { class: 'field__hint' }, hint) : null,
    h('p', { class: 'field__error', 'data-error-for': name }));
}

function openContact(existing) {
  const c = existing ?? { name: '', email: '', phone: '', cpf: '', deliveryMethod: 'Email' };
  const alertBox = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const channel = h('div', { class: 'channel-tabs', role: 'radiogroup', 'aria-label': 'Canal preferido' },
    Object.entries(DELIVERY).map(([value, label]) => h('label', { class: 'radio-card' },
      h('input', { type: 'radio', name: 'deliveryMethod', value, checked: value === c.deliveryMethod }),
      h('span', {}, h('strong', {}, label)))));

  const form = h('form', { class: 'form', id: 'contact-form', novalidate: true },
    alertBox,
    field('Nome completo', h('input', { class: 'input', id: 'ct-name', name: 'name', value: c.name, maxlength: 100, autocomplete: 'off' }), 'name'),
    h('fieldset', { class: 'fieldset field' },
      h('legend', { class: 'field__label' }, 'Como prefere receber o link'), channel,
      h('p', { class: 'field__error', 'data-error-for': 'deliveryMethod' })),
    field('E-mail', h('input', { class: 'input', id: 'ct-email', name: 'email', type: 'email', value: c.email ?? '', autocomplete: 'off' }), 'email'),
    field('Celular', h('input', { class: 'input', id: 'ct-phone', name: 'phone', type: 'tel', value: c.phone ? formatPhone(c.phone) : '', placeholder: '+55 11 98765-4321' }), 'phone',
      'Obrigatório para WhatsApp e SMS. Sem código do país, consideramos Brasil (+55).'),
    field('CPF (opcional)', h('input', { class: 'input', id: 'ct-cpf', name: 'cpf', inputmode: 'numeric', value: formatCpf(c.cpf), maxlength: 14 }), 'cpf'));

  const syncRequired = () => {
    const m = form.elements.deliveryMethod.value;
    form.querySelector('label[for="ct-email"]').textContent = m === 'Email' ? 'E-mail' : 'E-mail (opcional)';
    form.querySelector('label[for="ct-phone"]').textContent = m === 'Email' ? 'Celular (opcional)' : 'Celular';
  };
  form.addEventListener('change', syncRequired);
  syncRequired();

  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'contact-form' }, existing ? 'Salvar' : 'Adicionar');
  const { close } = openModal({
    title: existing ? `Editar ${existing.name}` : 'Novo contato',
    description: existing ? 'Vale para os próximos contratos. Os que já foram criados continuam com os dados de antes.' : null,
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
      deliveryMethod: form.elements.deliveryMethod.value,
      email: form.elements.email.value.trim() || null,
      phone: form.elements.phone.value.trim() || null,
      cpf: form.elements.cpf.value.trim() || null,
    };
    setBusy(submit, true);
    try {
      const saved = existing
        ? await api(`/contacts/${existing.id}`, { method: 'PUT', body })
        : await api('/contacts', { method: 'POST', body });
      close();
      toast(existing ? 'Contato atualizado.' : `${saved.name} entrou na agenda.`);
      load();
    } catch (err) {
      if (!(err instanceof ApiError && applyErrors(form, err.errors))) showAlert(alertBox, err.message);
    } finally {
      setBusy(submit, false);
    }
  });
}

async function remove(c) {
  const ok = await confirmModal({
    title: `Excluir ${c.name} da agenda?`,
    description: c.contractCount
      ? `${plural(c.contractCount, 'contrato continua', 'contratos continuam')} exatamente como ${c.contractCount === 1 ? 'está' : 'estão'}; só deixa de aparecer na agenda.`
      : 'A pessoa só deixa de aparecer na agenda.',
    confirmLabel: 'Excluir', danger: true,
  });
  if (!ok) return;
  try {
    await api(`/contacts/${c.id}`, { method: 'DELETE' });
    toast('Contato excluído.');
    load();
  } catch (err) { toast(err.message, 'error'); }
}

async function importFromContracts(e) {
  const btn = e.currentTarget;
  const ok = await confirmModal({
    title: 'Importar dos contratos?',
    description: 'Quem já foi signatário entra na agenda, uma vez por pessoa (pelo e-mail ou CPF), com os dados do contrato mais recente. Nada muda nos contratos.',
    confirmLabel: 'Importar',
  });
  if (!ok) return;
  setBusy(btn, true);
  try {
    const result = await api('/contacts/import', { method: 'POST' });
    toast(result.created
      ? `${plural(result.created, 'contato novo', 'contatos novos')} na agenda.`
      : 'Todos os signatários já estavam na agenda.');
    load();
  } catch (err) {
    toast(err.message, 'error');
  } finally {
    setBusy(btn, false);
  }
}

form.addEventListener('input', () => {
  page = 1;
  clearTimeout(timer);
  timer = setTimeout(load, 300);
});
form.addEventListener('submit', (e) => e.preventDefault());
document.querySelector('[data-prev]').addEventListener('click', () => { page -= 1; load(); });
document.querySelector('[data-next]').addEventListener('click', () => { page += 1; load(); });
document.querySelector('[data-new]').addEventListener('click', () => openContact(null));
document.querySelector('[data-import]').addEventListener('click', importFromContracts);

readUrl();
load();
