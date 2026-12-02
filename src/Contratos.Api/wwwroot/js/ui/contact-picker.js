import { api } from '../api.js';
import { h } from './dom.js';
import { DELIVERY } from '../utils/status.js';
import { formatPhone } from '../utils/format.js';

const LIMIT = 6;
let seq = 0;

/** Linha de apoio do contato: e-mail ou celular, o que houver. */
export function contactLine(c) {
  return [c.email, c.phone && formatPhone(c.phone)].filter(Boolean).join(' · ') || DELIVERY[c.deliveryMethod];
}

/**
 * Autocompletar da agenda num campo de texto (padrão combobox do ARIA): ao focar mostra os usados há menos
 * tempo; ao digitar, busca por nome, e-mail, celular ou CPF. ↑/↓ navegam, Enter escolhe, Esc fecha.
 * O campo precisa estar dentro de um elemento com position: relative (a lista fica logo abaixo dele).
 */
export function attachContactPicker(input, { onPick }) {
  const listId = `contact-picker-${++seq}`;
  const list = h('ul', { class: 'combo-list', id: listId, role: 'listbox', 'aria-label': 'Contatos da agenda', hidden: true });
  input.after(list);
  input.setAttribute('role', 'combobox');
  input.setAttribute('aria-autocomplete', 'list');
  input.setAttribute('aria-controls', listId);
  input.setAttribute('aria-expanded', 'false');

  let items = [];
  let active = -1;
  let timer = null;
  let controller = null;

  const close = () => {
    list.hidden = true;
    input.setAttribute('aria-expanded', 'false');
    input.removeAttribute('aria-activedescendant');
    active = -1;
  };

  const pick = (contact) => {
    close();
    onPick(contact);
  };

  const render = (found, term) => {
    items = found;
    if (found.length === 0) {
      // Sem resultado ao digitar: fica quieto (é alguém novo). Sem nada digitado e agenda vazia: nada a mostrar.
      close();
      return;
    }
    list.replaceChildren(
      h('li', { class: 'combo-list__head', role: 'presentation' }, term ? 'Da agenda' : 'Usados recentemente'),
      ...found.map((c, i) => h('li', {
        id: `${listId}-${i}`, class: 'combo-list__item', role: 'option', 'aria-selected': 'false',
        // mousedown (e não click): escolhe antes de o campo perder o foco e fechar a lista.
        onmousedown: (e) => { e.preventDefault(); pick(c); },
      },
      h('strong', {}, c.name),
      h('span', {}, contactLine(c)))));
    list.hidden = false;
    input.setAttribute('aria-expanded', 'true');
    input.removeAttribute('aria-activedescendant');
    active = -1;
  };

  const search = () => {
    clearTimeout(timer);
    timer = setTimeout(async () => {
      const term = input.value.trim();
      controller?.abort();
      controller = new AbortController();
      const params = new URLSearchParams({ sort: 'recent', pageSize: String(LIMIT) });
      if (term) params.set('q', term);
      try {
        const result = await api(`/contacts?${params}`, { signal: controller.signal });
        if (document.activeElement === input) render(result.items, term);
      } catch {
        // Agenda fora do ar não atrapalha: o signatário pode ser digitado normalmente.
        close();
      }
    }, 180);
  };

  input.addEventListener('focus', search);
  input.addEventListener('input', search);
  input.addEventListener('blur', () => { clearTimeout(timer); close(); });
  input.addEventListener('keydown', (e) => {
    if (list.hidden) {
      if (e.key === 'ArrowDown') { e.preventDefault(); search(); }
      return;
    }
    const options = list.querySelectorAll('[role="option"]');
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      highlightOption(options, Math.min(active + 1, items.length - 1));
    } else if (e.key === 'ArrowUp') {
      e.preventDefault();
      highlightOption(options, Math.max(active - 1, 0));
    } else if (e.key === 'Enter' && active >= 0) {
      e.preventDefault();
      pick(items[active]);
    } else if (e.key === 'Escape') {
      // Fecha só a lista, não o diálogo em volta.
      e.preventDefault();
      e.stopPropagation();
      close();
    }
  });

  function highlightOption(options, i) {
    active = i;
    options.forEach((li, n) => li.setAttribute('aria-selected', String(n === i)));
    const li = options[i];
    if (li) {
      input.setAttribute('aria-activedescendant', li.id);
      li.scrollIntoView({ block: 'nearest' });
    }
  }
}
