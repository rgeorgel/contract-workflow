import { h } from './dom.js';

/** Pixels de largura do desenho: nítido no zoom normal sem estourar a memória do celular. */
const MAX_WIDTH = 1600;

let library = null;
/** O pdf.js é grande: só carrega quando há um PDF para mostrar. */
function loadLibrary() {
  library ??= import('/js/vendor/pdfjs/pdf.min.mjs').then((pdfjs) => {
    pdfjs.GlobalWorkerOptions.workerSrc = '/js/vendor/pdfjs/pdf.worker.min.mjs';
    return pdfjs;
  }).catch((err) => { library = null; throw err; });
  return library;
}

/**
 * Páginas de um PDF, uma embaixo da outra. Cada página só é desenhada quando chega perto da tela.
 * `onPage({ number, total, sheet, width, height })` roda uma vez por página, na ordem, com o tamanho dela em pontos;
 * `sheet` é a folha (position: relative) para pôr coisas por cima, em porcentagem.
 */
export function pdfView({ onPage = null } = {}) {
  const el = h('div', { class: 'pdf-view' });
  let current = 0;
  let observer = null;
  let task = null;

  async function draw(page, canvas) {
    const base = page.getViewport({ scale: 1 });
    const width = Math.min(MAX_WIDTH, Math.max(600, el.clientWidth) * (window.devicePixelRatio || 1));
    const viewport = page.getViewport({ scale: width / base.width });
    canvas.width = Math.round(viewport.width);
    canvas.height = Math.round(viewport.height);
    await page.render({ canvasContext: canvas.getContext('2d'), viewport }).promise;
    canvas.dataset.drawn = 'true';
  }

  return {
    el,
    async load(url) {
      const mine = ++current;
      observer?.disconnect();
      task?.destroy();
      el.replaceChildren(h('div', { class: 'pdf-view__loading' }, h('div', { class: 'spinner', 'aria-label': 'Carregando o documento' })));
      try {
        const pdfjs = await loadLibrary();
        if (mine !== current) return;
        // isEvalSupported: a CSP não deixa, e assim o pdf.js nem tenta.
        task = pdfjs.getDocument({ url, isEvalSupported: false });
        const doc = await task.promise;
        const sheets = [];
        const pages = new Map();
        for (let number = 1; number <= doc.numPages; number++) {
          const page = await doc.getPage(number);
          if (mine !== current) return;
          const { width, height } = page.getViewport({ scale: 1 });
          const canvas = h('canvas', { class: 'pdf-view__canvas', role: 'img', 'aria-label': `Página ${number} de ${doc.numPages}` });
          const sheet = h('div', { class: 'pdf-view__sheet', dataset: { page: number } }, canvas);
          sheet.style.aspectRatio = `${width} / ${height}`;
          pages.set(sheet, { page, canvas });
          sheets.push({ number, total: doc.numPages, sheet, width, height });
        }
        el.replaceChildren(...sheets.map((s) => h('section', { class: 'pdf-view__page' },
          h('div', { class: 'pdf-view__label' }, h('span', {}, `Página ${s.number} de ${s.total}`)), s.sheet)));
        observer = new IntersectionObserver((entries) => {
          for (const entry of entries) {
            if (!entry.isIntersecting) continue;
            observer.unobserve(entry.target);
            const { page, canvas } = pages.get(entry.target);
            draw(page, canvas).catch(() => { canvas.dataset.drawn = 'error'; });
          }
        }, { rootMargin: '600px 0px' });
        for (const s of sheets) {
          onPage?.(s);
          observer.observe(s.sheet);
        }
      } catch {
        if (mine !== current) return;
        el.replaceChildren(h('p', { class: 'pdf-view__error' }, 'Não foi possível mostrar o PDF aqui. ',
          h('a', { href: url, target: '_blank', rel: 'noopener' }, 'Abrir o arquivo')));
      }
    },
  };
}
