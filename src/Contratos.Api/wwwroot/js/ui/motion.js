// Animações pequenas do painel. As de entrada são só CSS (classes anim-*); aqui fica o que precisa de JS.
// Quem pediu "reduzir movimento" no sistema vê o valor final direto.
import { h } from './dom.js';

export const reducedMotion = () => window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false;

const easeOut = (t) => 1 - (1 - t) ** 3;

/**
 * Conta de `from` até `to` no texto do elemento. O texto final é o mesmo de sem animação,
 * e leitores de tela leem o valor certo pelo aria-label durante a contagem.
 */
export function countUp(el, to, { from = 0, duration = 900, format = String } = {}) {
  const final = format(to);
  if (reducedMotion() || !Number.isFinite(to) || to === from) {
    el.textContent = final;
    return;
  }
  el.setAttribute('aria-label', final);
  const start = performance.now();
  const step = (now) => {
    const t = Math.min(1, (now - start) / duration);
    el.textContent = t < 1 ? format(Math.round(from + (to - from) * easeOut(t))) : final;
    if (t < 1) requestAnimationFrame(step);
    else el.removeAttribute('aria-label');
  };
  requestAnimationFrame(step);
}

/** Valor que conta ao aparecer: <span> com o número formatado. */
export function counter(value, format = String, opts = {}) {
  const el = h('span', {}, format(value));
  if (Number.isFinite(value)) countUp(el, value, { ...opts, format });
  return el;
}

const NS = 'http://www.w3.org/2000/svg';
const svg = (tag, attrs) => {
  const node = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, String(v));
  return node;
};

/**
 * Anel de progresso (0–1). O traço usa pathLength=100, então o dashoffset é "quanto falta" em %;
 * o CSS anima a partir de 100 (vazio) até o valor do atributo.
 */
export function ring(fraction, { label } = {}) {
  const pct = Math.max(0, Math.min(100, Math.round((fraction ?? 0) * 100)));
  const root = svg('svg', { class: 'ring', viewBox: '0 0 48 48', width: 48, height: 48, role: 'img', 'aria-label': label ?? `${pct}%` });
  root.append(
    svg('circle', { class: 'ring__track', cx: 24, cy: 24, r: 20, pathLength: 100 }),
    svg('circle', { class: 'ring__value', cx: 24, cy: 24, r: 20, pathLength: 100, 'stroke-dasharray': 100, 'stroke-dashoffset': 100 - pct, transform: 'rotate(-90 24 24)' }));
  return root;
}

/**
 * Linha pequena da tendência (sem eixos), com a área preenchida embaixo. Desenhada num viewBox fixo esticado
 * para a largura do card; o traço não engrossa (vector-effect). O CSS revela da esquerda para a direita.
 */
export function sparkline(values, { cls = 'sent', label } = {}) {
  const W = 100, H = 32, n = values.length;
  const max = Math.max(1, ...values);
  const x = (i) => (n <= 1 ? W : (i / (n - 1)) * W);
  const y = (v) => H - 2 - (v / max) * (H - 4);
  const line = values.map((v, i) => `${i ? 'L' : 'M'}${x(i).toFixed(2)},${y(v).toFixed(2)}`).join('');
  const root = svg('svg', { class: `spark spark--${cls}`, viewBox: `0 0 ${W} ${H}`, preserveAspectRatio: 'none', role: 'img', 'aria-label': label ?? 'Tendência' });
  root.append(
    svg('path', { class: 'spark__area', d: `${line}L${W},${H}L0,${H}Z` }),
    svg('path', { class: 'spark__line', d: line, 'vector-effect': 'non-scaling-stroke' }));
  return root;
}
