import { h } from './dom.js';
import { pdfView } from './pdf-view.js';

/** O espaço da assinatura: o mesmo dos campos {{assinatura Papel}} dos templates (62 × 20 mm), em pontos do PDF. */
const FIELD = { width: 62 * 72 / 25.4, height: 20 * 72 / 25.4 };
const COLORS = 6;
const round = (n) => Math.round(n * 100) / 100;
const clamp = (n, max) => round(Math.min(Math.max(n, 0), Math.max(0, max)));

const colorOf = (signers, id) => signers.findIndex((s) => s.id === id) % COLORS + 1;
/** Tamanho da assinatura em % da página. */
const sizeOn = (page) => ({ w: Math.min(100, FIELD.width / page.width * 100), h: Math.min(100, FIELD.height / page.height * 100) });

function position(el, place, size) {
  el.style.left = `${place.x}%`;
  el.style.top = `${place.y}%`;
  el.style.width = `${size.w}%`;
  el.style.height = `${size.h}%`;
}

/** Os lugares já escolhidos, só para ver (revisão e aprovação). */
export function showPlaces(page, places, signers) {
  for (const place of places.filter((p) => p.page === page.number)) {
    const signer = signers.find((s) => s.id === place.signerId);
    if (!signer) continue;
    const mark = h('div', { class: `sign-place sign-place--${colorOf(signers, signer.id)}` }, h('span', { class: 'sign-place__name' }, signer.name));
    position(mark, place, sizeOn(page));
    page.sheet.append(mark);
  }
}

/**
 * Editor: escolhe a pessoa e clica na página onde ela assina. O lugar pode ser arrastado, movido pelas setas e tirado.
 * Devolve { el, load(url, { signers, places, initials }), value(), changed() }.
 */
export function placesEditor() {
  const view = pdfView({ onPage: addPage });
  const people = h('div', { class: 'places__people', role: 'radiogroup', 'aria-label': 'De quem é a assinatura' });
  const initials = h('input', { type: 'checkbox', name: 'initials' });
  const status = h('p', { class: 'places__status muted', 'aria-live': 'polite' });
  const el = h('div', { class: 'places' },
    h('div', { class: 'places__bar' }, people,
      h('label', { class: 'checkbox' }, initials, h('span', {}, 'Pedir rubrica em todas as páginas', h('br'),
        h('small', { class: 'muted' }, 'Só de quem tem a ação Assinar, no rodapé.'))), status),
    view.el);

  let signers = [];
  let places = [];
  let pages = [];
  let active = null;
  let dirty = false;
  initials.addEventListener('change', () => { dirty = true; });

  function touch() {
    dirty = true;
    renderPeople();
  }

  function renderPeople() {
    people.replaceChildren(...signers.map((s) => {
      const count = places.filter((p) => p.signerId === s.id).length;
      const input = h('input', { type: 'radio', name: 'place-signer', value: s.id, checked: s.id === active });
      input.addEventListener('change', () => { active = s.id; renderPeople(); people.querySelector('input:checked')?.focus(); });
      return h('label', { class: `places__person sign-place--${colorOf(signers, s.id)}` }, input,
        h('span', {}, s.name), h('small', {}, count ? `${count} ${count === 1 ? 'lugar' : 'lugares'}` : 'sem lugar'));
    }));
    const without = signers.filter((s) => !places.some((p) => p.signerId === s.id));
    status.textContent = without.length
      ? `Sem lugar marcado, a assinatura aparece só na página de auditoria: ${without.map((s) => s.name).join(', ')}.`
      : 'Todos têm um lugar para assinar.';
    for (const page of pages) {
      page.add.textContent = `+ Assinatura de ${signers.find((s) => s.id === active)?.name ?? ''}`;
    }
  }

  function add(page, x, y) {
    if (!active) return;
    const size = sizeOn(page);
    const place = { signerId: active, page: page.number, x: clamp(x - size.w / 2, 100 - size.w), y: clamp(y - size.h / 2, 100 - size.h) };
    places.push(place);
    const mark = renderPlace(page, place);
    touch();
    mark.focus();
  }

  function renderPlace(page, place) {
    const size = sizeOn(page);
    const signer = signers.find((s) => s.id === place.signerId);
    const remove = () => {
      places = places.filter((p) => p !== place);
      mark.remove();
      touch();
      page.add.focus();
    };
    const mark = h('div', {
      class: `sign-place sign-place--edit sign-place--${colorOf(signers, place.signerId)}`,
      tabindex: '0', role: 'group',
      'aria-label': `Assinatura de ${signer.name} na página ${page.number}. Setas movem, Delete tira.`,
    }, h('span', { class: 'sign-place__name' }, signer.name),
    h('button', { type: 'button', class: 'sign-place__remove', 'aria-label': `Tirar a assinatura de ${signer.name} da página ${page.number}`, onclick: remove }, '×'));
    const moveTo = (x, y) => {
      place.x = clamp(x, 100 - size.w);
      place.y = clamp(y, 100 - size.h);
      position(mark, place, size);
      dirty = true;
    };
    mark.addEventListener('keydown', (e) => {
      if (e.target !== mark) return;
      const step = e.shiftKey ? 5 : 0.5;
      const move = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step] }[e.key];
      if (move) { e.preventDefault(); moveTo(place.x + move[0], place.y + move[1]); }
      if (e.key === 'Delete' || e.key === 'Backspace') { e.preventDefault(); remove(); }
    });
    mark.addEventListener('pointerdown', (e) => {
      if (e.button !== 0 || e.target.closest('button')) return;
      e.preventDefault();
      mark.focus();
      mark.setPointerCapture(e.pointerId);
      const box = page.sheet.getBoundingClientRect();
      const from = { x: e.clientX, y: e.clientY, left: place.x, top: place.y };
      const drag = (m) => moveTo(from.left + (m.clientX - from.x) / box.width * 100, from.top + (m.clientY - from.y) / box.height * 100);
      const end = () => {
        mark.removeEventListener('pointermove', drag);
        mark.removeEventListener('pointerup', end);
        mark.removeEventListener('pointercancel', end);
      };
      mark.addEventListener('pointermove', drag);
      mark.addEventListener('pointerup', end);
      mark.addEventListener('pointercancel', end);
    });
    position(mark, place, size);
    page.sheet.append(mark);
    return mark;
  }

  function addPage(page) {
    // Pelo teclado: põe a assinatura perto do rodapé, e as setas levam ao lugar certo.
    page.add = h('button', { type: 'button', class: 'btn btn--link', onclick: () => add(page, 50, 80) });
    page.sheet.previousElementSibling.append(page.add);
    page.sheet.classList.add('is-editable');
    page.sheet.addEventListener('click', (e) => {
      if (e.target.closest('.sign-place')) return;
      const box = page.sheet.getBoundingClientRect();
      add(page, (e.clientX - box.left) / box.width * 100, (e.clientY - box.top) / box.height * 100);
    });
    pages.push(page);
    for (const place of places.filter((p) => p.page === page.number)) renderPlace(page, place);
    renderPeople();
  }

  return {
    el,
    load(url, data) {
      signers = data.signers;
      places = data.places.filter((p) => signers.some((s) => s.id === p.signerId)).map((p) => ({ ...p }));
      initials.checked = data.initials;
      active = (signers.find((s) => !places.some((p) => p.signerId === s.id)) ?? signers[0])?.id ?? null;
      pages = [];
      dirty = false;
      renderPeople();
      return view.load(url);
    },
    value: () => ({ places, initialsOnEveryPage: initials.checked }),
    changed: () => dirty,
  };
}
