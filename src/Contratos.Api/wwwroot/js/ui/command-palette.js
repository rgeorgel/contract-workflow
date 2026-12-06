// Busca rápida (Ctrl+K / ⌘K): pula para um contrato, um template ou uma página sem passar pelo menu.

import { api } from '../api.js';
import { clear, h } from './dom.js';
import { trackFeature } from '../usage.js';
import { contractNumber } from '../utils/format.js';
import { CONTRACT_STATUS, contractHref } from '../utils/status.js';

const IS_MAC = /Mac|iPhone|iPad/.test(navigator.platform || navigator.userAgent);
export const SHORTCUT_LABEL = IS_MAC ? '⌘K' : 'Ctrl K';

let open = null;
let templatesPromise = null;

/**
 * Liga o atalho na página. `pages`: [{ label, href, hint? }] que a pessoa pode abrir (já filtradas pelo perfil).
 * Devolve a função que abre a busca (para um botão na navegação).
 */
export function installCommandPalette(pages) {
  document.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === 'k') {
      e.preventDefault();
      if (open) open.close(); else show(pages);
    }
  });
  return () => show(pages);
}

function show(pages) {
  trackFeature('ui.quick_search');
  const input = h('input', {
    class: 'input cmdk__input', type: 'search', placeholder: 'Buscar contrato, template ou página', autocomplete: 'off',
    role: 'combobox', 'aria-expanded': 'true', 'aria-controls': 'cmdk-list', 'aria-autocomplete': 'list', 'aria-label': 'Buscar',
  });
  const list = h('ul', { class: 'cmdk__list', id: 'cmdk-list', role: 'listbox', 'aria-label': 'Resultados' });
  const dialog = h('dialog', { class: 'modal cmdk', 'aria-label': 'Busca rápida' },
    h('div', { class: 'cmdk__search' }, input),
    list,
    h('p', { class: 'cmdk__help' }, h('kbd', {}, '↑'), h('kbd', {}, '↓'), ' para escolher · ', h('kbd', {}, 'Enter'), ' para abrir · ', h('kbd', {}, 'Esc'), ' para fechar'));

  let items = [];
  let active = 0;
  let timer = null;
  let controller = null;
  let seq = 0;

  const setActive = (i) => {
    if (!items.length) return;
    active = (i + items.length) % items.length;
    items.forEach((it, idx) => it.el.setAttribute('aria-selected', String(idx === active)));
    input.setAttribute('aria-activedescendant', items[active].el.id);
    items[active].el.scrollIntoView({ block: 'nearest' });
  };

  const go = (href) => {
    dialog.close();
    location.assign(href);
  };

  function render(sections, loading) {
    clear(list);
    items = [];
    for (const section of sections) {
      if (!section.items.length) continue;
      list.append(h('li', { class: 'cmdk__heading', role: 'presentation' }, section.label));
      for (const it of section.items) {
        const idx = items.length;
        const el = h('li', {
          class: 'cmdk__item', role: 'option', id: `cmdk-opt-${idx}`, 'aria-selected': 'false',
          onclick: () => go(it.href), onmousemove: () => { if (active !== idx) setActive(idx); },
        }, h('span', { class: 'cmdk__label' }, it.label), it.hint ? h('span', { class: 'cmdk__hint' }, it.hint) : null);
        items.push({ ...it, el });
        list.append(el);
      }
    }
    if (loading) list.append(h('li', { class: 'cmdk__empty', role: 'presentation' }, 'Buscando…'));
    else if (!items.length) list.append(h('li', { class: 'cmdk__empty', role: 'presentation' }, 'Nada encontrado.'));
    setActive(0);
  }

  const norm = (s) => String(s ?? '').normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();

  async function search() {
    const term = input.value.trim();
    const mine = ++seq;
    const pageHits = pages.filter((p) => !term || norm(p.label).includes(norm(term)) || norm(p.hint).includes(norm(term)));
    if (!term) { render([{ label: 'Ir para', items: pageHits }], false); return; }

    render([{ label: 'Ir para', items: pageHits }], true);
    controller?.abort();
    controller = new AbortController();
    templatesPromise ??= api('/templates').catch(() => []);
    const [contracts, templates] = await Promise.all([
      api(`/contracts?q=${encodeURIComponent(term)}&pageSize=6`, { signal: controller.signal }).then((r) => r.items).catch(() => []),
      templatesPromise,
    ]);
    if (mine !== seq) return; // chegou depois de outra busca
    render([
      { label: 'Contratos', items: contracts.map((c) => ({
        label: `Nº ${contractNumber(c.number)} · ${c.title}`,
        hint: CONTRACT_STATUS[c.status]?.label ?? c.status,
        href: contractHref(c),
      })) },
      { label: 'Templates', items: templates.filter((t) => norm(t.name).includes(norm(term))).slice(0, 5).map((t) => ({
        label: t.name, hint: 'Template', href: `/template-editor.html?id=${encodeURIComponent(t.id)}`,
      })) },
      { label: 'Ir para', items: pageHits },
    ], false);
  }

  input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(search, 200); });
  input.addEventListener('keydown', (e) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); setActive(active + 1); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); setActive(active - 1); }
    else if (e.key === 'Enter' && items[active]) { e.preventDefault(); go(items[active].href); }
    // Num campo de busca com texto, o Esc só limparia o texto: aqui ele fecha, como em qualquer diálogo.
    else if (e.key === 'Escape') { e.preventDefault(); dialog.close(); }
  });
  // Clique fora do conteúdo (no fundo escuro) fecha.
  dialog.addEventListener('click', (e) => { if (e.target === dialog) dialog.close(); });
  dialog.addEventListener('close', () => { controller?.abort(); dialog.remove(); open = null; });

  document.body.append(dialog);
  dialog.showModal();
  open = dialog;
  input.focus();
  search();
}
