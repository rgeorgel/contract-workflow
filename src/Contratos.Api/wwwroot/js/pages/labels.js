import { api, ApiError } from '../api.js';
import { requireUser } from '../auth.js';
import { clear, h } from '../ui/dom.js';
import { applyErrors, clearErrors, setBusy } from '../ui/form.js';
import { FIELD_TYPES, tagChip, tagListHref, TAG_MAX_LENGTH } from '../ui/labels.js';
import { confirmModal, openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';

await requireUser({ roles: ['Admin'] });

const fieldsEl = document.querySelector('[data-fields]');
const tagsEl = document.querySelector('[data-tags]');
let fields = [];
let tags = [];

const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;
const contractsLink = (n, href) => (n
  ? (href ? h('a', { href }, plural(n, 'contrato', 'contratos')) : plural(n, 'contrato', 'contratos'))
  : h('span', { class: 'muted' }, 'Nenhum ainda'));

async function load() {
  try {
    [fields, tags] = await Promise.all([api('/contract-fields'), api('/contract-tags')]);
    renderFields();
    renderTags();
  } catch (err) {
    clear(fieldsEl).append(h('div', { class: 'panel__body' }, h('div', { class: 'alert alert--error' }, err.message)));
  }
}

// ---------- Campos ----------

function renderFields() {
  if (!fields.length) {
    clear(fieldsEl).append(h('p', { class: 'dash-empty' },
      'Nenhum campo ainda. Crie um (ex.: Centro de custo, com as opções Vendas e Jurídico) para preencher nos contratos e filtrar a lista por ele.'));
    return;
  }
  clear(fieldsEl).append(h('table', { class: 'table table--stack' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Campo'), h('th', {}, 'Tipo'), h('th', {}, 'Preenchido em'), h('th', {}, h('span', { class: 'visually-hidden' }, 'Ações')))),
    h('tbody', {}, fields.map((f, i) => h('tr', {},
      h('td', { 'data-label': 'Campo' },
        h('span', { class: 'cell-main' }, f.label),
        h('span', { class: 'cell-sub' }, 'Chave na API: ', h('code', {}, f.key))),
      h('td', { 'data-label': 'Tipo' },
        FIELD_TYPES[f.type] ?? f.type,
        f.type === 'Choice' ? h('span', { class: 'cell-sub field-options' }, f.options.join(', ')) : null),
      h('td', { 'data-label': 'Preenchido em' }, contractsLink(f.contractCount)),
      h('td', { class: 'cell-actions' }, h('span', { class: 'row-actions' },
        fields.length > 1 ? h('span', { class: 'field-order' },
          h('button', { type: 'button', class: 'btn btn--ghost btn--sm', disabled: i === 0, 'aria-label': `Subir ${f.label}`, title: 'Subir', onclick: () => move(i, -1) }, '↑'),
          h('button', { type: 'button', class: 'btn btn--ghost btn--sm', disabled: i === fields.length - 1, 'aria-label': `Descer ${f.label}`, title: 'Descer', onclick: () => move(i, 1) }, '↓')) : null,
        h('button', { type: 'button', class: 'btn btn--link', onclick: () => openField(f) }, 'Editar'),
        h('button', { type: 'button', class: 'btn btn--link is-danger', onclick: () => removeField(f) }, 'Excluir'))))))));
}

async function move(index, delta) {
  const ids = fields.map((f) => f.id);
  [ids[index], ids[index + delta]] = [ids[index + delta], ids[index]];
  try {
    fields = await api('/contract-fields/order', { method: 'PUT', body: { ids } });
    renderFields();
    fieldsEl.querySelectorAll('tbody tr')[index + delta]?.querySelector(`[aria-label^="${delta < 0 ? 'Subir' : 'Descer'}"]:not([disabled])`)?.focus();
  } catch (err) {
    toast(err.message, 'error');
    load();
  }
}

function openField(existing) {
  const alertEl = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const type = h('select', { class: 'select select--block', id: 'field-type', name: 'type', disabled: !!existing, 'aria-describedby': 'field-type-hint' },
    Object.entries(FIELD_TYPES).map(([value, label]) => h('option', { value, selected: (existing?.type ?? 'Text') === value }, label)));
  const optionsField = h('div', { class: 'field' },
    h('label', { class: 'field__label', for: 'field-options' }, 'Opções'),
    h('textarea', { class: 'input', id: 'field-options', name: 'options', rows: 5, 'aria-describedby': 'field-options-hint options-error' }, (existing?.options ?? []).join('\n')),
    h('p', { class: 'field__hint', id: 'field-options-hint' }, 'Uma por linha. Ao tirar uma opção, os contratos que já a usam continuam com ela.'),
    h('p', { class: 'field__error', id: 'options-error', 'data-error-for': 'options' }));
  const form = h('form', { class: 'form', novalidate: true, id: 'field-form' },
    alertEl,
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'field-label' }, 'Nome'),
      h('input', { class: 'input', id: 'field-label', name: 'label', maxlength: 60, value: existing?.label ?? '', placeholder: 'Ex.: Centro de custo', required: true, 'aria-describedby': 'label-error' }),
      h('p', { class: 'field__error', id: 'label-error', 'data-error-for': 'label' })),
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'field-type' }, 'Tipo'),
      type,
      h('p', { class: 'field__hint', id: 'field-type-hint' }, existing ? 'O tipo não muda depois de criado.' : 'Lista de opções é a melhor para filtrar (ex.: filiais, áreas).'),
      h('p', { class: 'field__error', 'data-error-for': 'type' })),
    optionsField);
  const syncOptions = () => { optionsField.hidden = type.value !== 'Choice'; };
  type.addEventListener('change', syncOptions);
  syncOptions();

  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'field-form' }, existing ? 'Salvar' : 'Criar campo');
  const { close } = openModal({
    title: existing ? `Editar ${existing.label}` : 'Novo campo',
    description: existing
      ? `Renomear não muda a chave (${existing.key}), então filtros e integrações continuam valendo.`
      : 'O campo aparece em todos os contratos, para preencher quando fizer sentido.',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  form.elements.label.focus();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    clearErrors(form);
    alertEl.hidden = true;
    const body = {
      label: form.elements.label.value.trim(),
      type: type.value,
      options: form.elements.options.value.split('\n').map((o) => o.trim()).filter(Boolean),
    };
    setBusy(submit, true);
    try {
      await api(existing ? `/contract-fields/${existing.id}` : '/contract-fields', { method: existing ? 'PUT' : 'POST', body });
      close();
      toast(existing ? 'Campo salvo.' : 'Campo criado. Já dá para preencher nos contratos.');
      load();
    } catch (err) {
      setBusy(submit, false);
      if (err instanceof ApiError && applyErrors(form, err.errors)) return;
      alertEl.textContent = err.message;
      alertEl.hidden = false;
    }
  });
}

async function removeField(f) {
  const ok = await confirmModal({
    title: `Excluir o campo ${f.label}?`,
    description: f.contractCount
      ? `O valor dele some de ${plural(f.contractCount, 'contrato', 'contratos')}, da busca e das planilhas. Não dá para desfazer.`
      : 'Nenhum contrato tem valor neste campo.',
    confirmLabel: 'Excluir campo',
    danger: true,
  });
  if (!ok) return;
  try {
    await api(`/contract-fields/${f.id}`, { method: 'DELETE' });
    toast(`Campo ${f.label} excluído.`);
    load();
  } catch (err) {
    toast(err.message, 'error');
  }
}

// ---------- Etiquetas ----------

function renderTags() {
  if (!tags.length) {
    clear(tagsEl).append(h('p', { class: 'dash-empty' },
      'Nenhuma etiqueta ainda. Ponha etiquetas na tela de um contrato, ou em vários de uma vez selecionando-os na lista de contratos.'));
    return;
  }
  clear(tagsEl).append(h('table', { class: 'table table--stack' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Etiqueta'), h('th', {}, 'Contratos'), h('th', {}, h('span', { class: 'visually-hidden' }, 'Ações')))),
    h('tbody', {}, tags.map((t) => h('tr', {},
      h('td', { 'data-label': 'Etiqueta' }, tagChip(t.name)),
      h('td', { 'data-label': 'Contratos' }, contractsLink(t.contractCount, tagListHref(t.name))),
      h('td', { class: 'cell-actions' }, h('span', { class: 'row-actions' },
        h('button', { type: 'button', class: 'btn btn--link', onclick: () => renameTag(t) }, 'Renomear'),
        h('button', { type: 'button', class: 'btn btn--link is-danger', onclick: () => removeTag(t) }, 'Excluir'))))))));
}

function renameTag(tag) {
  const alertEl = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const form = h('form', { class: 'form', novalidate: true, id: 'tag-form' },
    alertEl,
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'tag-name' }, 'Nome novo'),
      h('input', { class: 'input', id: 'tag-name', name: 'newName', maxlength: TAG_MAX_LENGTH, value: tag.name, required: true, 'aria-describedby': 'tag-name-hint newName-error' }),
      h('p', { class: 'field__hint', id: 'tag-name-hint' }, 'Com o nome de outra etiqueta, as duas viram uma só.'),
      h('p', { class: 'field__error', id: 'newName-error', 'data-error-for': 'newName' })));
  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'tag-form' }, 'Renomear');
  const { close } = openModal({
    title: `Renomear ${tag.name}`,
    description: `Muda em ${plural(tag.contractCount, 'contrato', 'contratos')}, inclusive nos que estão na lixeira.`,
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  form.elements.newName.select();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    clearErrors(form);
    alertEl.hidden = true;
    setBusy(submit, true);
    try {
      const result = await api('/contract-tags/rename', { method: 'POST', body: { name: tag.name, newName: form.elements.newName.value } });
      close();
      toast(`Etiqueta renomeada para ${result.name} em ${plural(result.contracts, 'contrato', 'contratos')}.`);
      load();
    } catch (err) {
      setBusy(submit, false);
      if (err instanceof ApiError && applyErrors(form, err.errors)) return;
      alertEl.textContent = err.message;
      alertEl.hidden = false;
    }
  });
}

async function removeTag(tag) {
  const ok = await confirmModal({
    title: `Excluir a etiqueta ${tag.name}?`,
    description: `Ela sai de ${plural(tag.contractCount, 'contrato', 'contratos')}. Os contratos continuam como estão.`,
    confirmLabel: 'Excluir etiqueta',
    danger: true,
  });
  if (!ok) return;
  try {
    const result = await api('/contract-tags/delete', { method: 'POST', body: { name: tag.name } });
    toast(`Etiqueta ${result.name} tirada de ${plural(result.contracts, 'contrato', 'contratos')}.`);
    load();
  } catch (err) {
    toast(err.message, 'error');
  }
}

document.querySelector('[data-new-field]').addEventListener('click', () => openField(null));
load();
