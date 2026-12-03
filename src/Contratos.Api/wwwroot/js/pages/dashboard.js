import { api } from '../api.js';
import { canEditContracts, isAdmin, requireUser } from '../auth.js';
import { h } from '../ui/dom.js';
import { contractNumber, formatDate, formatRelative } from '../utils/format.js';
import { ACTIONS, progress } from '../utils/status.js';

const STALE_DAYS = 3;
const me = await requireUser();
const summary = await api(`/dashboard/summary?staleDays=${STALE_DAYS}`);
const total = Object.values(summary.counts).reduce((a, b) => a + b, 0);

document.querySelector('[data-first-name]').textContent = me.name.split(' ')[0];
if (canEditContracts(me) && summary.hasPublishedTemplate) document.querySelector('[data-new]').hidden = false;

if (total === 0) {
  // Conta nova: mostra os primeiros passos em vez de números zerados.
  document.querySelector('[data-lead]').textContent = `A conta de ${me.organization.name} está pronta. Os próximos passos:`;
  // Conta no Avulso com os contratos de boas-vindas: diz quantos são e até quando valem.
  api('/organization/billing').then((b) => {
    const welcome = b.contractsLimit === 0 ? b.credits.find((g) => g.source === 'welcome' && g.remaining > 0) : null;
    if (!welcome) return;
    document.querySelector('[data-lead]').textContent =
      `A conta de ${me.organization.name} está pronta, com ${welcome.remaining} ${welcome.remaining === 1 ? 'contrato grátis' : 'contratos grátis'} para testar até ${formatDate(welcome.expiresAt)}. Os próximos passos:`;
  }).catch(() => {});
  const steps = [
    { title: 'Montar o primeiro template', text: 'Cole o modelo de contrato e marque as variáveis.', href: '/templates.html', done: summary.hasPublishedTemplate },
    { title: 'Gerar e enviar um contrato', text: 'Preencha os dados, adicione quem assina e envie.', href: summary.hasPublishedTemplate ? '/contract-new.html' : null },
    isAdmin(me)
      ? { title: 'Convidar a equipe', text: 'Defina quem é Admin, Editor ou Leitor.', href: '/users.html' }
      : { title: 'Conferir as configurações', text: 'Veja os padrões de envio da sua empresa.', href: '/settings.html' },
  ];
  const list = document.querySelector('[data-steps]');
  list.replaceChildren(...steps.map((s, i) => {
    const badge = s.done ? h('span', { class: 'badge badge--success' }, 'Feito')
      : s.href ? h('span', { class: 'badge badge--info' }, 'Abrir') : h('span', { class: 'badge badge--neutral' }, 'Depois do template');
    const content = [h('span', { class: 'step-badge' }, String(i + 1)), h('div', {}, h('h2', {}, s.title), h('p', { class: 'muted' }, s.text)), badge];
    return h('li', {}, s.href ? h('a', { class: 'card next-step', href: s.href }, content) : h('div', { class: 'card next-step' }, content));
  }));
  list.hidden = false;
} else {
  const c = summary.counts;
  const lead = summary.open
    ? `${summary.open} ${summary.open === 1 ? 'contrato aguarda' : 'contratos aguardam'} assinatura.`
    : 'Nenhum contrato aguardando assinatura.';
  const approvals = summary.awaitingMyApprovalCount
    ? ` ${summary.awaitingMyApprovalCount} ${summary.awaitingMyApprovalCount === 1 ? 'espera' : 'esperam'} a sua aprovação.`
    : '';
  const signatures = summary.awaitingMySignatureCount
    ? ` ${summary.awaitingMySignatureCount} ${summary.awaitingMySignatureCount === 1 ? 'espera' : 'esperam'} a sua assinatura.`
    : '';
  document.querySelector('[data-lead]').textContent = lead + signatures + approvals;

  const stat = (value, label, href, tone) => h('li', {},
    h('a', { class: 'card stat-card', href, 'data-tone': tone }, h('span', { class: 'stat__value' }, String(value)), h('span', { class: 'stat__label' }, label)));
  document.querySelector('[data-stats]').replaceChildren(
    stat(summary.open, 'Aguardando assinatura', '/contracts.html?status=Sent', summary.open ? 'warning' : null),
    stat(c.PartiallySigned, 'Parcialmente assinados', '/contracts.html?status=PartiallySigned'),
    stat(summary.completedThisMonth, 'Concluídos no mês', '/contracts.html?status=Completed', 'success'),
    stat(c.Draft, 'Rascunhos', '/contracts.html?status=Draft'),
    summary.sendErrors
      ? stat(summary.sendErrors, 'Com erro no envio', '/contracts.html?status=Sent', 'danger')
      : stat(c.Declined, 'Recusados', '/contracts.html?status=Declined', c.Declined ? 'danger' : null));

  // Assinatura: contratos em que já é a vez de quem está vendo assinar. Vem antes de tudo.
  if (summary.awaitingMySignatureCount > 0) {
    const n = summary.awaitingMySignatureCount;
    document.querySelector('[data-to-sign-sub]').textContent =
      `Você é signatário de ${n} ${n === 1 ? 'contrato' : 'contratos'}. Assine um atrás do outro, numa fila só.`;
    document.querySelector('[data-to-sign-list]').replaceChildren(h('ul', { class: 'dash-list' }, summary.awaitingMySignature.map((s) => h('li', {},
      h('a', { href: `/to-sign.html?contract=${s.id}` },
        h('span', { class: 'cell-number' }, contractNumber(s.number)),
        h('span', {}, h('strong', {}, s.title), h('br'), h('small', {}, [s.role, s.action !== 'Sign' ? ACTIONS[s.action] : null].filter(Boolean).join(' · ') || 'Signatário')),
        h('small', {}, s.expiresAt ? `prazo ${formatDate(s.expiresAt)}` : formatRelative(s.sentAt)))))));
    document.querySelector('[data-to-sign]').hidden = false;
  }

  // Aprovação: o que espera uma ação de quem está vendo vem antes de tudo.
  if (summary.awaitingMyApprovalCount > 0) {
    const n = summary.awaitingMyApprovalCount;
    document.querySelector('[data-awaiting-sub]').textContent =
      `${n} ${n === 1 ? 'contrato espera' : 'contratos esperam'} uma ação sua antes de ir para assinatura.`;
    document.querySelector('[data-awaiting-list]').replaceChildren(h('ul', { class: 'dash-list' }, summary.awaitingMyApproval.map((a) => h('li', {},
      h('a', { href: `/contract.html?id=${a.id}` },
        h('span', { class: 'cell-number' }, contractNumber(a.number)),
        h('span', {}, h('strong', {}, a.title), h('br'), h('small', {}, `${a.stage}${a.createdByName ? ` · criado por ${a.createdByName}` : ''}`)),
        h('small', {}, formatRelative(a.updatedAt)))))));
    document.querySelector('[data-awaiting]').hidden = false;
  }

  document.querySelector('[data-stale-sub]').textContent = `Enviados há mais de ${summary.staleDays} dias, ainda sem todas as assinaturas.`;
  document.querySelector('[data-stale]').replaceChildren(summary.stale.length
    ? h('ul', { class: 'dash-list' }, summary.stale.map((s) => h('li', {},
      h('a', { href: `/contract.html?id=${s.id}` },
        h('span', { class: 'cell-number' }, contractNumber(s.number)),
        h('span', {}, h('strong', {}, s.title), h('br'), progress(s.signersSigned, s.signersTotal)),
        h('span', { class: 'days' }, `${s.days} dias`)))))
    : h('p', { class: 'dash-empty' }, 'Nada parado. Tudo andando no prazo.'));

  document.querySelector('[data-recent]').replaceChildren(summary.recentlyCompleted.length
    ? h('ul', { class: 'dash-list' }, summary.recentlyCompleted.map((r) => h('li', {},
      h('a', { href: `/contract.html?id=${r.id}` },
        h('span', { class: 'cell-number' }, contractNumber(r.number)),
        h('strong', {}, r.title),
        h('small', {}, formatRelative(r.completedAt))))))
    : h('p', { class: 'dash-empty' }, 'Os contratos concluídos aparecem aqui.'));
  document.querySelector('[data-overview]').hidden = false;
}

document.querySelector('[data-main]').hidden = false;
