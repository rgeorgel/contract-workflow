import { h } from './dom.js';
import { pdfView } from './pdf-view.js';
import { showPlaces } from './signature-places.js';

/** Altura do documento recolhido: dá para ler o começo e rolar dentro dele. */
const COLLAPSED = 600;

/**
 * Documento do contrato com os dados preenchidos, num iframe da própria página (a pré-visualização é HTML
 * sem script, servida com frame-ancestors 'self'). Recolhido mostra o começo; "Ver o documento inteiro" abre tudo.
 * Num contrato de PDF enviado, mostra as páginas do arquivo, com os lugares de assinatura marcados.
 * Devolve { el, load(contractId, contract) }: chame load de novo para atualizar depois de uma mudança. `contract` diz se é
 * um PDF (`pdf`) e quem assina (`signers`); sem ele, é um documento de template.
 */
export function docPreview({ title = 'Documento do contrato com os dados preenchidos' } = {}) {
  let expanded = false;
  // allow-same-origin (sem allow-scripts): nada roda lá dentro, e a página consegue medir a altura do documento.
  const frame = h('iframe', { class: 'doc-preview__frame', title, sandbox: 'allow-same-origin', loading: 'lazy' });
  const toggle = h('button', { type: 'button', class: 'btn btn--secondary btn--sm', hidden: true });
  const open = h('a', { class: 'btn btn--link', target: '_blank', rel: 'noopener' }, 'Abrir em outra aba');
  const loading = h('div', { class: 'doc-preview__loading' }, h('div', { class: 'spinner', 'aria-label': 'Carregando o documento' }));
  let pdf = null;
  let signers = [];
  const pages = pdfView({ onPage: (page) => showPlaces(page, pdf?.signaturePlaces ?? [], signers) });
  pages.el.hidden = true;
  const el = h('div', { class: 'doc-preview' },
    h('div', { class: 'doc-preview__stage' }, loading, frame, pages.el),
    h('div', { class: 'doc-preview__bar' }, toggle, open));

  const fit = () => {
    if (pdf) {
      pages.el.classList.toggle('is-collapsed', !expanded);
      toggle.hidden = false;
      toggle.textContent = expanded ? 'Recolher o documento' : 'Ver o documento inteiro';
      return;
    }
    const doc = frame.contentDocument?.documentElement;
    if (!doc) return;
    const full = doc.scrollHeight;
    frame.style.height = `${expanded ? full : Math.min(full, COLLAPSED)}px`;
    toggle.hidden = full <= COLLAPSED + 40;
    toggle.textContent = expanded ? 'Recolher o documento' : 'Ver o documento inteiro';
  };
  frame.addEventListener('load', () => { if (pdf) return; loading.hidden = true; fit(); });
  toggle.addEventListener('click', () => {
    expanded = !expanded;
    fit();
    if (!expanded) el.scrollIntoView({ block: 'nearest' });
  });

  return {
    el,
    load(contractId, contract = null) {
      pdf = contract?.pdf ?? null;
      signers = contract?.signers ?? [];
      frame.hidden = Boolean(pdf);
      pages.el.hidden = !pdf;
      if (pdf) {
        loading.hidden = true;
        open.href = `/api/v1/contracts/${contractId}/pdf`;
        fit();
        pages.load(open.href);
        return;
      }
      const url = `/api/v1/contracts/${contractId}/preview`;
      open.href = url;
      loading.hidden = false;
      frame.src = `${url}?t=${Date.now()}`;
    },
  };
}
