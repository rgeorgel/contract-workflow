import { api } from '../api.js';
import { canEditContracts, isAdmin, requireUser } from '../auth.js';
import { barList, columnChart, formatNumber } from '../ui/charts.js';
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

  // Prazo vencendo: abertos que expiram nos próximos 7 dias, o mais urgente primeiro.
  if (summary.expiringSoonCount > 0) {
    const n = summary.expiringSoonCount;
    document.querySelector('[data-expiring-sub]').textContent =
      `${n} ${n === 1 ? 'contrato aberto expira' : 'contratos abertos expiram'} nos próximos 7 dias sem todas as assinaturas.`;
    const when = (d) => (d <= 0 ? 'vence hoje' : d === 1 ? 'vence amanhã' : `vence em ${d} dias`);
    document.querySelector('[data-expiring-list]').replaceChildren(h('ul', { class: 'dash-list' }, summary.expiringSoon.map((e) => h('li', {},
      h('a', { href: `/contract.html?id=${e.id}` },
        h('span', { class: 'cell-number' }, contractNumber(e.number)),
        h('span', {}, h('strong', {}, e.title), h('br'), progress(e.signersSigned, e.signersTotal)),
        h('span', { class: 'days', title: formatDate(e.expiresAt) }, when(e.daysLeft)))))));
    document.querySelector('[data-expiring]').hidden = false;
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

// ---------- Desempenho: números de um período, com o período anterior para comparar ----------

function setupPerformance() {
  const KEY = 'dashboard.days';
  const buttons = [...document.querySelectorAll('[data-period] button')];
  const select = (days) => {
    for (const b of buttons) b.setAttribute('aria-pressed', String(b.dataset.days === String(days)));
    try { localStorage.setItem(KEY, String(days)); } catch { /* modo privado */ }
    loadPerformance(days);
  };
  for (const b of buttons) b.addEventListener('click', () => select(Number(b.dataset.days)));
  let saved = 30;
  try { saved = Number(localStorage.getItem(KEY)) || 30; } catch { /* modo privado */ }
  select(buttons.some((b) => Number(b.dataset.days) === saved) ? saved : 30);
}

// Datas da API vêm como "2026-12-03" (dia de Brasília): formata em UTC para não voltar um dia.
const day = (iso) => new Date(`${iso}T12:00:00Z`);
const fmt = (opts) => new Intl.DateTimeFormat('pt-BR', { timeZone: 'UTC', ...opts });
const dm = fmt({ day: '2-digit', month: '2-digit' });
const weekdayDm = fmt({ weekday: 'short', day: '2-digit', month: '2-digit' });
const monthShort = fmt({ month: 'short', year: '2-digit' });
const monthLong = fmt({ month: 'long', year: 'numeric' });
const addDays = (iso, n) => { const d = day(iso); d.setUTCDate(d.getUTCDate() + n); return d; };

const BUCKETS = {
  day: { tick: (p) => dm.format(day(p.start)), describe: (p) => weekdayDm.format(day(p.start)) },
  week: { tick: (p) => dm.format(day(p.start)), describe: (p) => `Semana de ${dm.format(day(p.start))} a ${dm.format(addDays(p.start, 6))}` },
  month: { tick: (p) => monthShort.format(day(p.start)).replace('. de ', '/').replace(' de ', '/'), describe: (p) => monthLong.format(day(p.start)) },
};

function formatDays(d) {
  if (d === null || d === undefined) return '—';
  if (d < 1) {
    const hours = Math.round(d * 24);
    return hours < 1 ? 'menos de 1 h' : `${hours} h`;
  }
  return `${d.toLocaleString('pt-BR', { maximumFractionDigits: 1 })} ${d < 2 ? 'dia' : 'dias'}`;
}

function compare(current, previous) {
  const diff = current - previous;
  if (diff === 0) return `igual ao período anterior (${formatNumber(previous)})`;
  return `${diff > 0 ? '+' : '−'}${formatNumber(Math.abs(diff))} vs. período anterior (${formatNumber(previous)})`;
}

let perfRequest = 0;
async function loadPerformance(days) {
  const body = document.querySelector('[data-perf-body]');
  const id = ++perfRequest;
  body.classList.add('is-loading'); // mantém o desenho anterior, esmaecido, até chegar o novo
  let a;
  try {
    a = await api(`/dashboard/analytics?days=${days}`);
  } catch {
    if (id === perfRequest) {
      body.classList.remove('is-loading');
      body.replaceChildren(h('p', { class: 'dash-empty' }, 'Não foi possível carregar os números agora. Tente de novo em instantes.'));
    }
    return;
  }
  if (id !== perfRequest) return; // outro período foi escolhido no meio do caminho
  body.classList.remove('is-loading');

  const range = `dateField=sent&from=${a.from}&to=${a.to}`;
  const list = (extra) => `/contracts.html?${extra ? `${extra}&` : ''}${range}`;
  document.querySelector('[data-perf-sub]').textContent =
    `Contratos enviados de ${dm.format(day(a.from))} a ${dm.format(day(a.to))}, comparados com ${a.granularity === 'month'
      ? `o período anterior de mesmo tamanho (${a.days} dias)` : `os ${a.days} dias anteriores`}.`;

  const kpi = (value, label, hint, href) => h('li', {},
    h(href ? 'a' : 'div', { class: 'card stat-card', href: href ?? null },
      h('span', { class: 'stat__value' }, value),
      h('span', { class: 'stat__label' }, label),
      hint ? h('span', { class: 'stat__hint' }, hint) : null));
  const completedSent = a.outcomes.Completed ?? 0;

  const panel = (title, sub, ...content) => h('section', { class: 'panel' },
    h('div', { class: 'panel__header' }, h('div', {}, h('h3', {}, title), sub ? h('p', { class: 'muted panel__sub' }, sub) : null)),
    ...content);
  const empty = (text) => h('p', { class: 'dash-empty' }, text);
  const noneSent = a.sent === 0;

  const OUTCOME_ORDER = ['Completed', 'PartiallySigned', 'Sent', 'Declined', 'Expired', 'Cancelled'];
  const OUTCOME_LABEL = {
    Completed: 'Concluídos', PartiallySigned: 'Parcialmente assinados', Sent: 'Aguardando assinatura',
    Declined: 'Recusados', Expired: 'Expirados', Cancelled: 'Cancelados',
  };
  const outcomes = OUTCOME_ORDER
    .filter((k) => k === 'Completed' || a.outcomes[k] > 0)
    .map((k) => ({ label: OUTCOME_LABEL[k], value: a.outcomes[k] ?? 0, href: list(`status=${k}`) }));

  const f = a.signers;
  const funnel = [
    { label: 'Receberam o link', value: f.total },
    { label: 'Abriram o documento', value: f.viewed },
    { label: 'Assinaram', value: f.signed },
    f.declined ? { label: 'Recusaram', value: f.declined } : null,
    f.deliveryFailed ? { label: 'Falha na entrega', value: f.deliveryFailed } : null,
  ].filter(Boolean);

  const bucket = BUCKETS[a.granularity];
  body.replaceChildren(
    h('ul', { class: 'stats stats--4' },
      kpi(formatNumber(a.sent), 'Enviados', compare(a.sent, a.sentPrevious), list()),
      kpi(formatNumber(a.completed), 'Concluídos', compare(a.completed, a.completedPrevious),
        `/contracts.html?status=Completed&dateField=completed&from=${a.from}&to=${a.to}`),
      kpi(a.completionRate === null ? '—' : `${Math.round(a.completionRate * 100)}%`, 'Taxa de conclusão',
        noneSent ? 'Nenhum envio no período' : `${formatNumber(completedSent)} de ${formatNumber(a.sent)} enviados já concluídos`),
      kpi(formatDays(a.avgDaysToComplete), 'Tempo médio até concluir',
        a.medianDaysToComplete === null ? 'Nenhum concluído no período'
          : `mediana ${formatDays(a.medianDaysToComplete)}${a.avgDaysToCompletePrevious === null ? '' : ` · antes ${formatDays(a.avgDaysToCompletePrevious)}`}`)),
    h('div', { class: 'dash-grid' },
      panel('Enviados e concluídos', a.granularity === 'day' ? 'Por dia' : a.granularity === 'week' ? 'Por semana' : 'Por mês',
        h('div', { class: 'panel__body' }, columnChart({
          points: a.volume,
          series: [{ key: 'sent', label: 'Enviados', cls: 'sent' }, { key: 'completed', label: 'Concluídos', cls: 'completed' }],
          tick: bucket.tick, describe: bucket.describe,
          label: `Contratos enviados e concluídos ${a.granularity === 'day' ? 'por dia' : a.granularity === 'week' ? 'por semana' : 'por mês'}`,
        }))),
      panel('Onde estão os enviados', 'Situação hoje dos contratos enviados no período',
        noneSent ? empty('Nenhum contrato enviado neste período.') : h('div', { class: 'panel__body' }, barList(outcomes, { total: a.sent })))),
    h('div', { class: 'dash-grid dash-grid--3' },
      panel('Signatários', 'Até onde chegou quem recebeu os contratos do período',
        f.total ? h('div', { class: 'panel__body' }, barList(funnel, { total: f.total })) : empty('Ninguém recebeu contratos neste período.')),
      panel('Templates mais usados', 'Pelo documento principal',
        a.topTemplates.length ? h('div', { class: 'panel__body' }, barList(a.topTemplates.map((t) => ({ label: t.name, value: t.count, href: list(`templateId=${t.id}`) })), { total: a.sent }))
          : empty('Nenhum contrato enviado neste período.')),
      panel('Quem mais enviou', 'Por quem criou o contrato',
        a.topCreators.length ? h('div', { class: 'panel__body' }, barList(a.topCreators.map((c) => ({ label: c.name, value: c.count, href: list(`createdBy=${c.id}`) })), { total: a.sent }))
          : empty('Nenhum contrato enviado neste período.'))));
}

// No fim: as funções e constantes acima já existem quando o período é carregado.
if (total > 0) setupPerformance();
