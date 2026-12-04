// Gráficos do painel em SVG. Sem style inline (a CSP bloqueia): cores e tamanhos vêm do CSS por classe, e o
// desenho usa o tamanho real do container (redesenha ao redimensionar), para texto e cantos não saírem esticados.
import { h } from './dom.js';

const NS = 'http://www.w3.org/2000/svg';
const s = (tag, attrs = {}, ...kids) => {
  const node = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v !== null && v !== undefined) node.setAttribute(k, String(v));
  for (const kid of kids) if (kid !== null && kid !== undefined) node.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
  return node;
};

const num = new Intl.NumberFormat('pt-BR');
export const formatNumber = (n) => num.format(n);

/** Escala com números redondos (inteiros): 0, passo, 2×passo… até cobrir o máximo, com no máximo 4 marcas. */
function ticksFor(max) {
  if (max <= 0) return [0, 1];
  const raw = max / 3;
  const mag = 10 ** Math.floor(Math.log10(raw));
  const step = Math.max(1, [1, 2, 5, 10].map((m) => m * mag).find((v) => v >= raw));
  const ticks = [];
  for (let v = 0; v < max + step; v += step) ticks.push(v);
  return ticks;
}

/** Barra com os cantos de cima arredondados e a base reta, apoiada na linha do zero. */
function barPath(x, y, w, hgt) {
  const r = Math.min(4, w / 2, hgt);
  return `M${x},${y + hgt}V${y + r}Q${x},${y} ${x + r},${y}H${x + w - r}Q${x + w},${y} ${x + w},${y + r}V${y + hgt}Z`;
}

/**
 * Colunas agrupadas por intervalo (dia, semana, mês), uma cor por série.
 * - points: [{ ... }], com o valor de cada série em point[serie.key]
 * - series: [{ key, label, cls }] (cls dá a cor pelo CSS: .vchart__bar--<cls>)
 * - tick(point): texto curto do eixo; describe(point): nome do intervalo na leitura e na tabela
 * Passar o mouse ou focar (Tab) um intervalo mostra os números dele na linha de leitura acima do gráfico.
 */
export function columnChart({ points, series, tick, describe, label }) {
  const totals = series.map((se) => points.reduce((a, p) => a + p[se.key], 0));
  // Legenda com o total de cada série; a linha de leitura embaixo mostra o intervalo sob o mouse (ou foco).
  const hint = 'Passe o mouse ou use Tab no gráfico para ver cada intervalo.';
  const readout = h('p', { class: 'vchart__readout', 'aria-live': 'polite' });
  const showHint = () => readout.replaceChildren(h('span', { class: 'vchart__readout-hint' }, hint));
  const showPoint = (p) => readout.replaceChildren(
    h('span', { class: 'vchart__readout-label' }, describe(p)),
    ...series.map((se) => h('span', { class: 'vchart__readout-item' },
      h('span', { class: `vchart__key vchart__key--${se.cls}`, 'aria-hidden': 'true' }),
      h('strong', {}, formatNumber(p[se.key])), ` ${se.label.toLowerCase()}`)));
  showHint();

  const plot = h('div', { class: 'vchart__plot' });
  const root = h('figure', { class: 'vchart' },
    h('div', { class: 'vchart__legend' }, series.map((se, i) => h('span', { class: 'vchart__legend-item' },
      h('span', { class: `vchart__swatch vchart__key--${se.cls}`, 'aria-hidden': 'true' }),
      se.label, h('strong', {}, formatNumber(totals[i]))))),
    plot,
    readout,
    h('details', { class: 'vchart__table' },
      h('summary', {}, 'Ver os números em tabela'),
      h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, 'Período'), series.map((se) => h('th', { scope: 'col', class: 'num' }, se.label)))),
        h('tbody', {}, points.map((p) => h('tr', {}, h('th', { scope: 'row' }, describe(p)),
          series.map((se) => h('td', { class: 'num' }, formatNumber(p[se.key]))))))))));

  let lastWidth = 0;
  let drawn = false;
  const draw = () => {
    const W = Math.round(plot.clientWidth);
    if (!W || W === lastWidth) return;
    lastWidth = W;
    const H = 190, top = 10, bottom = 24, left = 34, right = 4;
    const pw = W - left - right, ph = H - top - bottom;
    const max = Math.max(0, ...points.flatMap((p) => series.map((se) => p[se.key])));
    const ticks = ticksFor(max);
    const yMax = ticks[ticks.length - 1];
    const y = (v) => top + ph - (v / yMax) * ph;

    // As colunas crescem só no primeiro desenho; ao redimensionar, redesenha parado.
    const svg = s('svg', { class: `vchart__svg${drawn ? ' no-anim' : ''}`, width: W, height: H, viewBox: `0 0 ${W} ${H}`, role: 'img', 'aria-label': label });
    for (const t of ticks) {
      svg.append(s('line', { class: t === 0 ? 'vchart__baseline' : 'vchart__grid', x1: left, x2: W - right, y1: y(t), y2: y(t) }));
      svg.append(s('text', { class: 'vchart__tick', x: left - 8, y: y(t), 'text-anchor': 'end', 'dominant-baseline': 'middle' }, formatNumber(t)));
    }

    const n = points.length;
    const slot = pw / n;
    const gap = 2; // espaço da cor do fundo entre colunas vizinhas
    const pad = Math.max(2, slot * (n > 20 ? 0.2 : 0.3));
    const bw = Math.max(1, (slot - pad - gap * (series.length - 1)) / series.length);
    const every = Math.ceil(n / Math.max(1, Math.floor(pw / 64)));

    points.forEach((p, i) => {
      const x0 = left + i * slot;
      const g = s('g', { class: 'vchart__group' });
      series.forEach((se, j) => {
        const v = p[se.key];
        if (!v) return;
        const bh = Math.max(2, (v / yMax) * ph);
        // Atraso da animação em 12 faixas, da esquerda para a direita (classe, sem style inline).
        const wave = Math.min(11, Math.floor((i * 12) / n));
        g.append(s('path', { class: `vchart__bar vchart__key--${se.cls} vchart__bar--d${wave}`, d: barPath(x0 + pad / 2 + j * (bw + gap), top + ph - bh, bw, bh) }));
      });
      // Área de toque do intervalo inteiro: o leitor mira a data, não uma coluna de 4px.
      const hit = s('rect', {
        class: 'vchart__hit', x: x0, y: top, width: slot, height: ph, tabindex: 0,
        'aria-label': `${describe(p)}: ${series.map((se) => `${p[se.key]} ${se.label.toLowerCase()}`).join(', ')}`,
      });
      const on = () => { svg.querySelectorAll('.vchart__group.is-active').forEach((el) => el.classList.remove('is-active')); g.classList.add('is-active'); svg.classList.add('has-active'); showPoint(p); };
      const off = () => { g.classList.remove('is-active'); svg.classList.remove('has-active'); showHint(); };
      hit.addEventListener('pointerenter', on);
      hit.addEventListener('focus', on);
      hit.addEventListener('pointerleave', off);
      hit.addEventListener('blur', off);
      g.append(hit);
      svg.append(g);
      if (i % every === 0)
        svg.append(s('text', { class: 'vchart__tick', x: x0 + slot / 2, y: H - 6, 'text-anchor': 'middle' }, tick(p)));
    });
    plot.replaceChildren(svg);
    drawn = true;
  };
  new ResizeObserver(draw).observe(plot);
  return root;
}

/**
 * Lista de barras horizontais (uma cor): nome, barra proporcional e valor com a porcentagem do total.
 * rows: [{ label, value, href?, hint? }]; total: base da porcentagem (padrão: a soma).
 */
export function barList(rows, { total } = {}) {
  const base = total ?? rows.reduce((a, r) => a + r.value, 0);
  const pct = (v) => (base ? Math.min(100, Math.round((v / base) * 100)) : 0);
  return h('ul', { class: 'barlist' }, rows.map((r) => {
    const content = [
      h('span', { class: 'barlist__label' }, r.label, r.hint ? h('small', {}, r.hint) : null),
      h('span', { class: 'barlist__value' }, h('strong', {}, formatNumber(r.value)), base ? h('small', {}, `${pct(r.value)}%`) : null),
      h('span', { class: 'mini-progress__track barlist__track', 'aria-hidden': 'true' },
        h('span', { class: 'mini-progress__bar barlist__bar', dataset: { pct: pct(r.value) } })),
    ];
    return h('li', {}, r.href ? h('a', { class: 'barlist__row', href: r.href }, content) : h('div', { class: 'barlist__row' }, content));
  }));
}
