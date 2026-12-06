// Etiquetas e campos personalizados: chips, campo de etiquetas, resumo e o editor de um contrato.
import { api, ApiError } from '../api.js';
import { h } from './dom.js';
import { setBusy } from './form.js';
import { openModal } from './modal.js';

export const FIELD_TYPES = { Text: 'Texto', Number: 'Número', Date: 'Data', Choice: 'Lista de opções' };
export const MAX_TAGS = 20;
export const TAG_MAX_LENGTH = 40;

/** Para comparar: sem acento, minúsculas e espaços simples (a mesma regra do servidor). */
export const foldTag = (t) => t.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase().replace(/\s+/g, ' ').trim();
const cleanTag = (t) => t.replace(/\s+/g, ' ').trim();

/** A mesma etiqueta sempre com a mesma cor, em qualquer tela. */
function tagTone(name) {
  // FNV-1a: com um multiplicador simples (31 % 6 = 1), o resto por 6 seria só a soma das letras e muitas
  // etiquetas cairiam na mesma cor.
  let hash = 0x811c9dc5;
  for (const ch of foldTag(name)) hash = Math.imul(hash ^ ch.codePointAt(0), 0x01000193) >>> 0;
  return hash % 6;
}

/** Uma etiqueta. Com href vira link (filtra a lista); com onRemove ganha o "×". */
export function tagChip(name, { href, onClick, onRemove } = {}) {
  const cls = `tag tag--${tagTone(name)}`;
  if (onRemove) {
    return h('span', { class: cls },
      h('span', {}, name),
      h('button', { type: 'button', class: 'tag__remove', 'aria-label': `Tirar a etiqueta ${name}`, onclick: onRemove }, '×'));
  }
  if (href) return h('a', { class: cls, href, title: `Ver os contratos com a etiqueta ${name}` }, name);
  if (onClick) return h('button', { type: 'button', class: cls, onclick: onClick, title: `Filtrar pela etiqueta ${name}` }, name);
  return h('span', { class: cls }, name);
}

export const tagListHref = (name) => `/contracts.html?tag=${encodeURIComponent(name)}`;

/** Valor de um campo como a pessoa lê. */
export function formatFieldValue(field, value) {
  if (value === undefined || value === null || value === '') return '';
  if (field?.type === 'Date') {
    const [y, m, d] = value.split('-');
    return d ? `${d}/${m}/${y}` : value;
  }
  if (field?.type === 'Number') {
    const n = Number(value);
    return Number.isFinite(n) ? n.toLocaleString('pt-BR', { maximumFractionDigits: 10 }) : value;
  }
  return value;
}

let fieldsPromise = null;
/** Campos da organização (uma chamada por página). */
export function loadFields() {
  fieldsPromise ??= api('/contract-fields').catch(() => []);
  return fieldsPromise;
}

/** Etiquetas em uso, com a contagem. */
export const loadTags = () => api('/contract-tags').catch(() => []);

/**
 * Campo de etiquetas: os chips e um texto. Enter, vírgula ou Tab põem a etiqueta; Backspace com o texto vazio tira a
 * última. As sugestões vêm das etiquetas que já existem, e a grafia de uma delas é reaproveitada.
 */
export function tagInput({ tags = [], suggestions = [], id = 'tag-input', describedBy } = {}) {
  const current = [...tags];
  const listId = `${id}-list`;
  const chips = h('span', { class: 'tag-input__chips' });
  const input = h('input', {
    class: 'tag-input__text', id, type: 'text', list: listId, maxlength: TAG_MAX_LENGTH, autocomplete: 'off',
    placeholder: 'Escreva e tecle Enter', 'aria-describedby': describedBy,
  });
  const datalist = h('datalist', { id: listId });
  const el = h('div', { class: 'tag-input', onclick: (e) => { if (e.target === el || e.target === chips) input.focus(); } },
    chips, input, datalist);

  function renderSuggestions() {
    const used = new Set(current.map(foldTag));
    datalist.replaceChildren(...suggestions.filter((s) => !used.has(foldTag(s))).map((s) => h('option', { value: s })));
  }

  function render() {
    chips.replaceChildren(...current.map((t, i) => tagChip(t, { onRemove: () => { current.splice(i, 1); render(); input.focus(); } })));
    input.placeholder = current.length ? '' : 'Escreva e tecle Enter';
    renderSuggestions();
  }

  function add(raw) {
    const clean = cleanTag(raw);
    if (!clean) return;
    const known = suggestions.find((s) => foldTag(s) === foldTag(clean));
    const tag = (known ?? clean).slice(0, TAG_MAX_LENGTH);
    if (!current.some((t) => foldTag(t) === foldTag(tag))) current.push(tag);
    render();
  }

  /** O que ficou digitado também vale (a pessoa nem sempre tecla Enter antes de salvar). */
  function commit() {
    if (input.value.trim()) { add(input.value); input.value = ''; }
  }

  input.addEventListener('keydown', (e) => {
    if ((e.key === 'Enter' || e.key === ',' || (e.key === 'Tab' && input.value.trim())) && !e.isComposing) {
      if (!input.value.trim()) return;
      e.preventDefault();
      commit();
    } else if (e.key === 'Backspace' && !input.value && current.length) {
      current.pop();
      render();
    }
  });
  // Escolher uma sugestão da lista põe a etiqueta na hora.
  input.addEventListener('input', (e) => {
    if (e.inputType === 'insertReplacementText' || (!e.inputType && suggestions.includes(input.value))) commit();
  });
  input.addEventListener('blur', commit);
  render();

  return {
    el,
    input,
    get value() { commit(); return [...current]; },
    focus: () => input.focus(),
  };
}

/** Resumo das etiquetas e dos campos preenchidos (tela do contrato e revisão do rascunho). */
export function labelsSummary(contract, fields, { emptyText = 'Nenhuma etiqueta nem campo preenchido.' } = {}) {
  const tags = contract.tags ?? [];
  const values = contract.customFields ?? {};
  const filled = fields.filter((f) => values[f.key]);
  if (!tags.length && !filled.length) return h('p', { class: 'muted labels-empty' }, emptyText);
  return h('div', { class: 'labels-summary' },
    tags.length ? h('div', { class: 'tag-list', 'aria-label': 'Etiquetas' }, tags.map((t) => tagChip(t, { href: tagListHref(t) }))) : null,
    filled.length ? h('dl', { class: 'facts' }, filled.flatMap((f) => [h('dt', {}, f.label), h('dd', {}, formatFieldValue(f, values[f.key]))])) : null);
}

function fieldControl(field, value) {
  const name = `customFields.${field.key}`;
  const id = `cf-${field.key}`;
  const common = { class: 'input', id, name, 'aria-describedby': `${id}-error` };
  let control;
  if (field.type === 'Choice') {
    // Uma opção que saiu da lista continua aparecendo enquanto o contrato tiver esse valor.
    const options = value && !field.options.includes(value) ? [...field.options, value] : field.options;
    control = h('select', { ...common, class: 'select select--block' },
      h('option', { value: '' }, '—'),
      options.map((o) => h('option', { value: o, selected: o === value }, o)));
  } else if (field.type === 'Date') {
    control = h('input', { ...common, type: 'date', value: value ?? '' });
  } else if (field.type === 'Number') {
    control = h('input', { ...common, type: 'text', inputmode: 'decimal', value: value ? value.replace('.', ',') : '', placeholder: 'Ex.: 1500,00' });
  } else {
    control = h('input', { ...common, type: 'text', maxlength: 500, value: value ?? '' });
  }
  return h('div', { class: 'field' },
    h('label', { class: 'field__label', for: id }, field.label),
    control,
    h('p', { class: 'field__error', id: `${id}-error`, 'data-error-for': name }));
}

/**
 * Editor das etiquetas e dos campos de um contrato, num modal. Manda só o que mudou: um valor antigo, de uma opção
 * que saiu da lista, não atrapalha quem só mexeu nas etiquetas.
 */
export async function openLabelsEditor({ contract, onSaved }) {
  const [fields, known] = await Promise.all([loadFields(), loadTags()]);
  const original = contract.customFields ?? {};
  const tags = tagInput({ tags: contract.tags ?? [], suggestions: known.map((t) => t.name), id: 'labels-tags', describedBy: 'labels-tags-hint labels-tags-error' });
  const alert = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const form = h('form', { class: 'form', id: 'labels-form', novalidate: true },
    alert,
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'labels-tags' }, 'Etiquetas'),
      tags.el,
      h('p', { class: 'field__hint', id: 'labels-tags-hint' }, `Até ${MAX_TAGS}. Ex.: Renovação, VIP, Unidade Centro.`),
      h('p', { class: 'field__error', id: 'labels-tags-error', 'data-error-for': 'tags' })),
    fields.length
      ? h('div', { class: 'form-grid form-grid--2 labels-fields' }, fields.map((f) => fieldControl(f, original[f.key])))
      : h('p', { class: 'field__hint' }, 'Campos como centro de custo ou filial são cadastrados por um Admin em ',
        h('a', { href: '/labels.html' }, 'Etiquetas e campos'), '.'));

  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'labels-form' }, 'Salvar');
  const { close } = openModal({
    title: 'Etiquetas e campos',
    description: 'Organizam o contrato para a equipe e não mudam o documento. Valem em qualquer status.',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  tags.focus();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    for (const slot of form.querySelectorAll('[data-error-for]')) slot.textContent = '';
    alert.hidden = true;
    const customFields = {};
    for (const f of fields) {
      const value = form.elements[`customFields.${f.key}`].value.trim();
      if (value !== (original[f.key] ?? '') && !(f.type === 'Number' && value === (original[f.key] ?? '').replace('.', ','))) {
        customFields[f.key] = value || null;
      }
    }
    setBusy(submit, true);
    try {
      const saved = await api(`/contracts/${contract.id}/labels`, { method: 'PUT', body: { tags: tags.value, customFields } });
      close();
      onSaved?.(saved);
    } catch (err) {
      setBusy(submit, false);
      let shown = false;
      for (const [key, messages] of Object.entries(err instanceof ApiError ? err.errors ?? {} : {})) {
        const slot = form.querySelector(`[data-error-for="${CSS.escape(key)}"]`);
        if (slot) { slot.textContent = Array.isArray(messages) ? messages[0] : String(messages); shown = true; }
      }
      if (!shown) {
        alert.textContent = err.message || 'Não foi possível salvar.';
        alert.hidden = false;
      }
    }
  });
}
