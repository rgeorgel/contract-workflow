import { api } from '../api.js';
import { requireUser } from '../auth.js';
import { h } from '../ui/dom.js';
import { setBusy } from '../ui/form.js';
import { docPreview } from '../ui/doc-preview.js';
import { toast } from '../ui/toast.js';
import { trackFeature } from '../usage.js';
import { contractNumber, formatDate, formatRelative } from '../utils/format.js';
import { ACTIONS, DELIVERY, progress } from '../utils/status.js';

const me = await requireUser();
trackFeature('contract.to_sign');
document.querySelector('[data-my-email]').textContent = me.email;

/** Enquanto alguém assina na aba do provedor, a fila é consultada neste ritmo (e ao voltar para esta aba). */
const WATCH_MS = 4000;
/** Depois disso sem a assinatura chegar, para de consultar sozinho (o botão "Já assinei" continua). */
const WATCH_LIMIT_MS = 15 * 60_000;

const wanted = new URLSearchParams(location.search).get('contract');
const preview = docPreview();
document.querySelector('[data-current-doc]').append(preview.el);

let queue = { items: [], impersonating: false };
let selected = null; // signerId
let previewOf = null;
/** Assinatura aberta no provedor que a tela está esperando: { signerId, number, since }. */
let watching = null;
let watchTimer = null;

const key = (i) => i.signerId;
const find = (signerId) => queue.items.find((i) => key(i) === signerId);
const myTurn = () => queue.items.filter((i) => i.myTurn);

async function load() {
  queue = await api('/contracts/to-sign');
  // O número do menu acompanha a fila (o app-nav leu o seu ao abrir a página).
  document.dispatchEvent(new CustomEvent('tosignchange', { detail: queue.items.filter((i) => i.myTurn).length }));
  // A assinatura esperada saiu da fila: chegou do provedor. Avisa e passa para a próxima.
  if (watching && !find(watching.signerId)) {
    toast(`Contrato nº ${contractNumber(watching.number)} assinado.`);
    if (selected === watching.signerId) selected = null;
    stopWatching();
  }
  if (!selected || !find(selected)) {
    const fromUrl = wanted && !previewOf ? queue.items.find((i) => i.contractId === wanted) : null;
    selected = key(fromUrl ?? myTurn()[0] ?? queue.items[0] ?? {}) ?? null;
  }
  render();
}

function render() {
  const turn = myTurn();
  const waiting = queue.items.filter((i) => !i.myTurn);
  document.querySelector('[data-lead]').textContent = turn.length
    ? `${turn.length} ${turn.length === 1 ? 'contrato espera' : 'contratos esperam'} a sua assinatura. Ao concluir um, o próximo abre aqui.`
    : waiting.length
      ? 'Nenhum é a sua vez agora: os da fila esperam outras pessoas assinarem antes.'
      : 'Tudo assinado.';
  document.querySelector('[data-impersonation]').hidden = !queue.impersonating;
  document.querySelector('[data-empty]').hidden = queue.items.length > 0;
  document.querySelector('[data-queue]').hidden = queue.items.length === 0;
  if (!queue.items.length) return;

  document.querySelector('[data-list]').replaceChildren(...(turn.length
    ? turn.map(listItem)
    : [h('li', { class: 'sign-queue__none' }, 'Nenhuma assinatura liberada para você agora.')]));
  document.querySelector('[data-waiting]').hidden = waiting.length === 0;
  document.querySelector('[data-waiting-list]').replaceChildren(...waiting.map(listItem));
  renderCurrent(find(selected));
}

function listItem(i) {
  const current = key(i) === selected;
  const sub = i.myTurn
    ? [i.expiresAt ? `Prazo ${formatDate(i.expiresAt)}` : null, i.sentAt ? `enviado ${formatRelative(i.sentAt)}` : null].filter(Boolean).join(' · ')
    : `Aguardando ${i.waitingFor.join(', ')}`;
  return h('li', {},
    h('button', {
      type: 'button', class: 'sign-queue__item', 'aria-current': current ? 'true' : null,
      onclick: () => select(key(i)),
    },
    h('span', { class: 'cell-number' }, contractNumber(i.number)),
    h('span', { class: 'sign-queue__text' }, h('strong', {}, i.title), h('small', {}, sub)),
    watching?.signerId === key(i) ? h('span', { class: 'badge badge--info' }, 'Assinando') : null));
}

function select(signerId) {
  selected = signerId;
  render();
  // No celular a lista fica em cima: leva até o contrato escolhido.
  if (matchMedia('(max-width: 959px)').matches) document.querySelector('.sign-queue__main').scrollIntoView({ behavior: 'smooth' });
}

function renderCurrent(i) {
  document.querySelector('[data-current-number]').textContent = contractNumber(i.number);
  document.querySelector('[data-current-title]').textContent = i.title;
  const as = [i.role, i.action !== 'Sign' ? ACTIONS[i.action] : null].filter(Boolean).join(' · ');
  document.querySelector('[data-current-meta]').textContent =
    `Você assina como ${i.signerName}${as ? ` (${as})` : ''}${i.expiresAt ? ` · prazo ${formatDate(i.expiresAt)}` : ''}`;
  document.querySelector('[data-current-open]').href = `/contract.html?id=${i.contractId}`;
  document.querySelector('[data-current-pdf]').href = `/api/v1/contracts/${i.contractId}/document`;
  if (previewOf !== i.contractId) {
    previewOf = i.contractId;
    preview.load(i.contractId, i);
  }

  const body = document.querySelector('[data-current-body]');
  const signed = h('div', { class: 'sign-box__progress' }, progress(i.signersSigned, i.signersTotal));
  if (!i.myTurn) {
    body.replaceChildren(signed, h('p', {}, 'A assinatura é em ordem. Antes de você falta: ', h('strong', {}, i.waitingFor.join(', ')), '.'));
    return;
  }
  if (queue.impersonating) {
    body.replaceChildren(signed, h('p', { class: 'muted' }, 'Numa sessão de suporte não dá para assinar por esta pessoa.'));
    return;
  }

  const actions = [];
  let text;
  if (watching?.signerId === key(i)) {
    text = h('p', {}, h('strong', {}, 'Assine na aba que abriu.'), ' Esta tela atualiza sozinha quando a assinatura chegar.');
    actions.push(
      h('button', { type: 'button', class: 'btn btn--primary', onclick: (e) => checkNow(e.currentTarget) }, 'Já assinei'),
      i.signLink ? h('a', { class: 'btn btn--secondary', href: i.signLink, target: '_blank', rel: 'noopener' }, 'Abrir de novo') : null);
  } else if (i.signLink) {
    text = h('p', {}, 'A assinatura acontece na página segura do provedor, numa nova aba. Ao terminar, volte aqui: o próximo da fila já estará esperando.');
    actions.push(h('button', { type: 'button', class: 'btn btn--primary', 'data-sign': '', onclick: () => openSign(i) }, 'Assinar agora'));
  } else if (i.canSimulate) {
    text = h('p', {}, 'Provedor fake (desenvolvimento): a assinatura é simulada.');
    actions.push(h('button', { type: 'button', class: 'btn btn--primary', 'data-sign': '', onclick: (e) => simulate(i, e.currentTarget) }, 'Assinar (simulado)'));
  } else {
    text = h('p', {}, `O link desta assinatura não ficou disponível aqui. Use o que chegou para você por ${DELIVERY[i.deliveryMethod] ?? 'mensagem'}.`);
    if (i.canResend) actions.push(h('button', { type: 'button', class: 'btn btn--secondary', onclick: (e) => resend(i, e.currentTarget) }, 'Reenviar o link para mim'));
  }
  body.replaceChildren(signed, text, ...(actions.some(Boolean) ? [h('div', { class: 'sign-box__actions' }, actions.filter(Boolean))] : []));
}

// ---------- Assinar ----------

function openSign(i) {
  // noopener: a aba do provedor não tem como mexer nesta.
  window.open(i.signLink, '_blank', 'noopener');
  watch(i);
}

function watch(i) {
  stopWatching();
  watching = { signerId: key(i), number: i.number, since: Date.now() };
  watchTimer = setInterval(() => {
    if (Date.now() - watching.since > WATCH_LIMIT_MS) { stopWatching(); render(); return; }
    if (document.visibilityState === 'visible') load().catch(() => {});
  }, WATCH_MS);
  render();
}

function stopWatching() {
  clearInterval(watchTimer);
  watchTimer = null;
  watching = null;
}

async function checkNow(btn) {
  setBusy(btn, true);
  const before = watching?.signerId;
  try {
    await load();
    // Ainda na fila: o provedor não avisou. Pode levar alguns segundos depois de assinar.
    if (before && find(before)) toast('A assinatura ainda não chegou. Se já assinou, aguarde alguns segundos.');
  } catch (err) {
    toast(err.message, 'error');
  } finally {
    if (btn.isConnected) setBusy(btn, false);
  }
}

async function simulate(i, btn) {
  setBusy(btn, true);
  try {
    await api(`/dev/fake-provider/contracts/${i.contractId}/signers/${i.signerId}/sign`, { method: 'POST' });
    watching = { signerId: key(i), number: i.number, since: Date.now() };
    await load();
  } catch (err) {
    toast(err.message, 'error');
    if (btn.isConnected) setBusy(btn, false);
  }
}

async function resend(i, btn) {
  setBusy(btn, true);
  try {
    await api(`/contracts/${i.contractId}/signers/${i.signerId}/resend`, { method: 'POST' });
    toast('Link reenviado.');
  } catch (err) {
    toast(err.message, 'error');
  } finally {
    if (btn.isConnected) setBusy(btn, false);
  }
}

// Voltou da aba do provedor: confere na hora, sem esperar o próximo ciclo.
document.addEventListener('visibilitychange', () => {
  if (watching && document.visibilityState === 'visible') load().catch(() => {});
});

await load();
document.querySelector('[data-main]').hidden = false;
