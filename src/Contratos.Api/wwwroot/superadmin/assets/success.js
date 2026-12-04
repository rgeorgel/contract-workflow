// Sucesso do cliente: carteira paga por faixa de saúde, em risco, oportunidades de upgrade e quem não ativou.
import { api } from './api.js';
import {
  accessLine, chip, formatDate, formatDateTime, formatMoney, formatRelative, healthBadge, planBadge, plural, statusBadge, tenantHref,
} from './common.js';
import { clear, h } from './lib/dom.js';
import { requirePlatformAdmin } from './shell.js';

await requirePlatformAdmin();

const content = document.querySelector('[data-content]');
const actions = document.querySelector('[data-actions]');

const TABS = [
  ['risco', 'Em risco', 'Contas pagas em atenção ou risco: ligue antes que cancelem. Da nota mais baixa para a mais alta.'],
  ['oportunidades', 'Oportunidades', 'Perto do limite, usando crédito avulso ou sem espaço para mais usuários ou templates.'],
  ['ativacao', 'Não ativaram', 'Cadastros de 2 a 30 dias atrás que ainda não enviaram nenhum contrato.'],
];
let tab = TABS.some(([k]) => k === location.hash.slice(1)) ? location.hash.slice(1) : 'risco';
let data = null;

const STEPS = {
  no_access: ['danger', 'Não voltou depois do cadastro'],
  no_template: ['warning', 'Não criou template'],
  no_contract: ['info', 'Criou template, não enviou'],
};

const stat = (value, label, hint, tone) => h('li', {},
  h('div', { class: 'card sa-stat stat-card', dataset: tone ? { tone } : {} },
    h('span', { class: 'sa-stat__value' }, value),
    h('span', { class: 'sa-stat__label' }, label),
    hint ? h('span', { class: 'sa-stat__hint' }, hint) : null));

const pctOf = (n, total) => (total ? `${Math.round((n / total) * 100)}% das contas pagas` : '—');

/** Nome, selos, dono (com e-mail clicável) e último acesso: a parte comum das três listas. */
function tenantHead(t, ...extraBadges) {
  return h('div', { class: 'cs-row__head' },
    h('div', { class: 'cs-row__who' },
      h('a', { class: 'cs-row__name', href: tenantHref(t.id) }, t.name),
      h('span', { class: 'cs-row__meta' },
        t.owner ? h('a', { href: `mailto:${t.owner.email}`, title: `Escrever para ${t.owner.name}` }, t.owner.email) : null,
        h('span', { class: 'access' }, accessLine(t.lastSeenAt)),
        h('span', {}, `${plural(t.health.sends30, 'envio', 'envios')} em 30 dias`))),
    h('span', { class: 'chips cs-row__badges' }, planBadge(t.planId, t.planName), statusBadge(t.status), ...extraBadges));
}

function riskRow(r) {
  const t = r.tenant;
  return h('li', { class: 'cs-row' },
    tenantHead(t, healthBadge(t.health)),
    h('div', { class: 'cs-row__body' },
      h('ul', { class: 'cs-reasons' }, t.health.reasons.map((x) => h('li', {}, x.text, h('strong', {}, ` −${x.points}`)))),
      r.mrr ? h('span', { class: 'cs-row__value' }, `${formatMoney(r.mrr)}/mês`) : h('span', { class: 'cs-row__value muted' }, 'Plano manual')));
}

function opportunityRow(o) {
  const t = o.tenant;
  return h('li', { class: 'cs-row' },
    tenantHead(t),
    h('div', { class: 'cs-row__body' },
      h('ul', { class: 'cs-reasons cs-reasons--up' }, o.signals.map((s) => h('li', {}, s.text))),
      o.suggestedPlanId
        ? h('span', { class: 'cs-row__value' }, 'Sugerir ', planBadge(o.suggestedPlanId, o.suggestedPlanName), ` ${formatMoney(o.suggestedPlanPrice)}/mês`)
        : h('span', { class: 'cs-row__value muted' }, 'Já no maior plano: oferecer pacotes')));
}

function activationRow(n) {
  const t = n.tenant;
  const [kind, label] = STEPS[n.step] ?? ['neutral', n.step];
  return h('li', { class: 'cs-row' },
    tenantHead(t, h('span', { class: `badge badge--${kind}` }, label)),
    h('div', { class: 'cs-row__body' },
      h('span', { class: 'chips' },
        chip(`Cadastro há ${plural(n.daysSinceSignup, 'dia', 'dias')}`, null, 1, formatDateTime(t.createdAt)),
        chip(`${t.usage.templatesUsed} templates`, t.usage.templatesUsed ? 'info' : null, t.usage.templatesUsed),
        chip(plural(t.usage.creditsAvailable, 'crédito disponível', 'créditos disponíveis'), t.usage.creditsAvailable ? 'warning' : null, t.usage.creditsAvailable)),
      h('span', { class: 'cs-row__value muted' }, `desde ${formatDate(t.createdAt)}`)));
}

function list(items, row, empty) {
  if (!items.length) return h('div', { class: 'dash-empty' }, empty);
  return h('ul', { class: 'cs-list' }, items.map(row));
}

function render() {
  const d = data;
  const counts = { risco: d.atRisk.length, oportunidades: d.opportunities.length, ativacao: d.notActivated.length };
  const [, , hint] = TABS.find(([k]) => k === tab);
  const body = tab === 'risco' ? list(d.atRisk, riskRow, 'Nenhuma conta paga em atenção ou risco.')
    : tab === 'oportunidades' ? list(d.opportunities, opportunityRow, 'Nenhuma conta perto dos limites do plano.')
    : list(d.notActivated, activationRow, 'Todos os cadastros recentes já enviaram contrato.');

  clear(content).append(
    h('ul', { class: 'sa-stats' },
      stat(d.paying.toLocaleString('pt-BR'), 'Contas pagas', `${formatMoney(d.mrrAtRisk)} de MRR em atenção ou risco`),
      stat(d.healthy.toLocaleString('pt-BR'), 'Saudáveis', pctOf(d.healthy, d.paying), 'success'),
      stat(d.attention.toLocaleString('pt-BR'), 'Atenção', pctOf(d.attention, d.paying), d.attention ? 'warning' : null),
      stat(d.risk.toLocaleString('pt-BR'), 'Em risco', pctOf(d.risk, d.paying), d.risk ? 'danger' : null)),
    h('div', { class: 'tabs', role: 'tablist' }, TABS.map(([key, label]) => h('button', {
      type: 'button', role: 'tab', 'aria-selected': String(tab === key),
      onclick: () => { tab = key; history.replaceState(null, '', `#${key}`); render(); },
    }, `${label} `, h('span', { class: 'cs-count' }, counts[key])))),
    h('p', { class: 'muted cs-hint' }, hint),
    h('section', { class: 'panel' }, body),
    h('p', { class: 'muted cs-foot' },
      'A nota começa em 100 e perde pontos por: tempo sem acesso, queda nos envios, pagamento pendente, cancelamento agendado, ',
      'plano pago subutilizado, webhook falhando e contratos em "Erro no envio". 70+ saudável, 40–69 atenção, abaixo de 40 risco.'));
}

const updatedEl = h('span', { class: 'muted ops-updated' });
actions.replaceChildren(updatedEl);

try {
  data = await api('/customer-success');
  updatedEl.textContent = `Calculado ${formatRelative(data.generatedAt)}`;
  render();
} catch (err) {
  clear(content).append(h('div', { class: 'alert alert--error' }, err.message));
}
