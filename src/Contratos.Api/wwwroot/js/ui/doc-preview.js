import { h } from './dom.js';

/** Altura do documento recolhido: dá para ler o começo e rolar dentro dele. */
const COLLAPSED = 600;

/**
 * Documento do contrato com os dados preenchidos, num iframe da própria página (a pré-visualização é HTML
 * sem script, servida com frame-ancestors 'self'). Recolhido mostra o começo; "Ver o documento inteiro" abre tudo.
 * Devolve { el, load(contractId) }: chame load de novo para atualizar depois de uma mudança.
 */
export function docPreview({ title = 'Documento do contrato com os dados preenchidos' } = {}) {
  let expanded = false;
  // allow-same-origin (sem allow-scripts): nada roda lá dentro, e a página consegue medir a altura do documento.
  const frame = h('iframe', { class: 'doc-preview__frame', title, sandbox: 'allow-same-origin', loading: 'lazy' });
  const toggle = h('button', { type: 'button', class: 'btn btn--secondary btn--sm', hidden: true });
  const open = h('a', { class: 'btn btn--link', target: '_blank', rel: 'noopener' }, 'Abrir em outra aba');
  const loading = h('div', { class: 'doc-preview__loading' }, h('div', { class: 'spinner', 'aria-label': 'Carregando o documento' }));
  const el = h('div', { class: 'doc-preview' },
    h('div', { class: 'doc-preview__stage' }, loading, frame),
    h('div', { class: 'doc-preview__bar' }, toggle, open));

  const fit = () => {
    const doc = frame.contentDocument?.documentElement;
    if (!doc) return;
    const full = doc.scrollHeight;
    frame.style.height = `${expanded ? full : Math.min(full, COLLAPSED)}px`;
    toggle.hidden = full <= COLLAPSED + 40;
    toggle.textContent = expanded ? 'Recolher o documento' : 'Ver o documento inteiro';
  };
  frame.addEventListener('load', () => { loading.hidden = true; fit(); });
  toggle.addEventListener('click', () => {
    expanded = !expanded;
    fit();
    if (!expanded) el.scrollIntoView({ block: 'nearest' });
  });

  return {
    el,
    load(contractId) {
      const url = `/api/v1/contracts/${contractId}/preview`;
      open.href = url;
      loading.hidden = false;
      frame.src = `${url}?t=${Date.now()}`;
    },
  };
}
