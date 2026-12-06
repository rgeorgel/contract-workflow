// Opinião de quem usa: "Sugerir melhoria" (no menu) e a pesquisa de satisfação (no painel, a cada 90 dias).
// Nada disso aparece durante a sessão de suporte ("Entrar como").
import { api } from '../api.js';
import { h } from './dom.js';
import { openModal } from './modal.js';
import { setBusy } from './form.js';
import { toast } from './toast.js';

const SUGGESTION_MAX = 2000;
const COMMENT_MAX = 1000;

/** Abre o formulário de sugestão. A tela em que a pessoa estava vai junto (só o caminho, sem a busca). */
export function openSuggestion() {
  const text = h('textarea', {
    class: 'input', id: 'suggestion-text', name: 'text', rows: 6, maxlength: SUGGESTION_MAX, required: true,
    placeholder: 'Ex.: queria poder filtrar os contratos por signatário e salvar esse filtro.',
    'aria-describedby': 'suggestion-hint suggestion-error',
  });
  const error = h('p', { class: 'field__error', id: 'suggestion-error', role: 'alert' });
  const send = h('button', { type: 'submit', class: 'btn btn--primary', form: 'suggestion-form' }, 'Enviar sugestão');
  const form = h('form', { id: 'suggestion-form', class: 'field', novalidate: true },
    h('label', { class: 'field__label', for: 'suggestion-text' }, 'O que podemos melhorar ou acrescentar?'),
    text,
    h('p', { class: 'field__hint', id: 'suggestion-hint' }, 'A equipe do produto lê todas. Se precisar de ajuda com algo que não funciona, fale também com o suporte.'),
    error);

  const { close } = openModal({
    title: 'Sugerir melhoria',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), send],
  });
  text.focus();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    error.textContent = '';
    text.removeAttribute('aria-invalid');
    if (text.value.trim().length < 5) {
      error.textContent = 'Conte um pouco mais sobre a sua ideia.';
      text.setAttribute('aria-invalid', 'true');
      text.focus();
      return;
    }
    setBusy(send, true);
    try {
      await api('/feedback/suggestions', { method: 'POST', body: { text: text.value, page: location.pathname } });
      close();
      toast('Obrigado! Sua sugestão chegou para a equipe.');
    } catch (err) {
      error.textContent = err.errors?.text?.[0] ?? err.message;
      text.setAttribute('aria-invalid', 'true');
      setBusy(send, false);
    }
  });
}

const FOLLOW_UP = (score) => (score >= 9 ? 'Que bom! O que você mais gosta?'
  : score >= 7 ? 'O que faria a nota ser 10?'
    : 'O que mais atrapalha? Vamos usar sua resposta para melhorar.');

/** Pesquisa de satisfação, num cartão no canto da tela. Só aparece quando o servidor diz que é hora. */
export async function maybeAskNps() {
  let prompt;
  try {
    prompt = await api('/feedback/nps', { redirectOn401: false });
  } catch {
    return;
  }
  if (!prompt?.ask) return;

  let score = null;
  const title = h('h2', { class: 'nps__title', id: 'nps-title' }, 'De 0 a 10, quanto você recomendaria o Contratos a um colega?');
  const scale = h('div', { class: 'nps__scale', role: 'radiogroup', 'aria-labelledby': 'nps-title' });
  const buttons = Array.from({ length: 11 }, (_, n) => h('button', {
    type: 'button', class: 'nps__score', role: 'radio', 'aria-checked': 'false', dataset: { score: String(n) },
    onclick: () => choose(n),
  }, String(n)));
  scale.append(...buttons);
  const ends = h('div', { class: 'nps__ends', 'aria-hidden': 'true' }, h('span', {}, 'Nada provável'), h('span', {}, 'Muito provável'));

  const commentLabel = h('label', { class: 'field__label', for: 'nps-comment' });
  const comment = h('textarea', { class: 'input', id: 'nps-comment', rows: 3, maxlength: COMMENT_MAX });
  const error = h('p', { class: 'field__error', role: 'alert' });
  const send = h('button', { type: 'submit', class: 'btn btn--primary btn--sm' }, 'Enviar');
  const follow = h('form', { class: 'nps__follow', hidden: true },
    h('div', { class: 'field' }, commentLabel, comment, h('p', { class: 'field__hint' }, 'Opcional.')), error,
    h('div', { class: 'nps__actions' }, send));

  const later = h('button', { type: 'button', class: 'btn btn--ghost btn--sm nps__later', onclick: dismiss }, 'Agora não');
  const card = h('section', { class: 'nps', 'aria-labelledby': 'nps-title' },
    h('div', { class: 'nps__head' }, title, later),
    scale, ends, follow);
  document.body.append(card);

  function choose(n) {
    score = n;
    for (const b of buttons) b.setAttribute('aria-checked', String(Number(b.dataset.score) === n));
    commentLabel.textContent = FOLLOW_UP(n);
    if (follow.hidden) {
      follow.hidden = false;
      comment.focus();
    }
  }

  async function dismiss() {
    card.remove();
    try { await api('/feedback/nps/dismiss', { method: 'POST' }); } catch { /* volta na próxima visita */ }
  }

  follow.addEventListener('submit', async (e) => {
    e.preventDefault();
    if (score === null) return;
    error.textContent = '';
    setBusy(send, true);
    try {
      await api('/feedback/nps', { method: 'POST', body: { score, comment: comment.value } });
      card.replaceChildren(h('div', { class: 'nps__thanks', role: 'status' },
        h('strong', {}, 'Obrigado pela resposta!'), h('span', {}, 'Ela vai direto para a equipe do produto.')));
      setTimeout(() => card.remove(), 4000);
    } catch (err) {
      if (err.code === 'already_answered') { card.remove(); toast(err.message); return; }
      error.textContent = err.errors?.comment?.[0] ?? err.errors?.score?.[0] ?? err.message;
      setBusy(send, false);
    }
  });
}
