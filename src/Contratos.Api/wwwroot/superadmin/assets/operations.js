// Painel de operação: filas, webhooks, provedor e dependências, com os problemas no topo. Atualiza a cada minuto.
import { api } from './api.js';
import { formatDateTime, formatRelative, plural, SA_ICONS, tenantHref } from './common.js';
import { clear, h, icon } from './lib/dom.js';
import { toast } from './lib/toast.js';
import { requirePlatformAdmin } from './shell.js';

await requirePlatformAdmin();

const content = document.querySelector('[data-content]');
const actions = document.querySelector('[data-actions]');
const REFRESH_MS = 60_000;

const OUTBOX_TYPES = {
  SendContract: 'Envio de contrato ao provedor',
  DeleteProviderDocument: 'Exclusão no provedor',
  ResendSignature: 'Reenvio do link',
  StoreSignedDocument: 'Guardar PDF assinado',
  UsageAlert: 'E-mail: cota do plano',
  PaymentOverdueAlert: 'E-mail: pagamento pendente',
  CreditsAlert: 'E-mail: créditos acabando',
  ContractAlert: 'E-mail: contratos parados ou vencendo',
  WebhookFailingAlert: 'E-mail: webhook falhando',
  ApprovalNotify: 'E-mail: aprovação',
};
const typeLabel = (t) => OUTBOX_TYPES[t] ?? t;
const PROVIDERS = { autentique: 'Autentique', stripe: 'Stripe', fake: 'Provedor fake' };
const providerLabel = (p) => PROVIDERS[p] ?? p;

const HEALTH_LABELS = {
  database: 'Banco de dados',
  gotenberg: 'Gotenberg (PDF)',
  storage: 'Storage S3',
  'signature-balance': 'Saldo no provedor',
};
const HEALTH_BADGE = { Healthy: ['success', 'OK'], Degraded: ['warning', 'Degradado'], Unhealthy: ['danger', 'Fora do ar'] };

const STATUS_BANNER = {
  ok: ['alert--success', 'Tudo funcionando.'],
  warning: ['alert--warning', 'Há pontos de atenção.'],
  danger: ['alert--error', 'Há problemas afetando os clientes.'],
};

const panel = (id, title, hint, ...body) => h('section', { class: 'panel', id },
  h('div', { class: 'panel__header' }, h('div', {}, h('h2', {}, title), hint ? h('p', { class: 'panel__hint' }, hint) : null)), ...body);
const kv = (rows) => h('dl', { class: 'kv' }, rows.filter(Boolean).map(([k, v]) => h('div', {}, h('dt', {}, k), h('dd', {}, v ?? '—'))));
const when = (iso) => (iso ? h('time', { datetime: iso, title: formatDateTime(iso) }, formatRelative(iso)) : '—');
const badge = (kind, text) => h('span', { class: `badge badge--${kind}` }, text);
const num = (n) => n.toLocaleString('pt-BR');

const stat = (value, label, hint, tone) => h('li', {},
  h('div', { class: 'card sa-stat stat-card', dataset: tone ? { tone } : {} },
    h('span', { class: 'sa-stat__value' }, value),
    h('span', { class: 'sa-stat__label' }, label),
    hint ? h('span', { class: 'sa-stat__hint' }, hint) : null));

// ---------- Topo ----------

function banner(o) {
  const [cls, title] = STATUS_BANNER[o.status] ?? STATUS_BANNER.warning;
  return h('div', { class: `alert ${cls} ops-banner`, role: 'status' },
    h('div', { class: 'alert__body' },
      h('strong', {}, title),
      o.issues.length
        ? h('ul', { class: 'ops-issues' }, o.issues.map((i) => h('li', { dataset: { severity: i.severity } },
          h('a', { href: `#${i.section}` }, i.message))))
        : h('span', {}, 'Filas andando, dependências respondendo e nenhum envio travado.')));
}

function stats(o) {
  const w = o.worker;
  const b = o.balance;
  const workerValue = !w.enabled ? 'Desligado' : w.lastRoundAt ? formatRelative(w.lastRoundAt) : 'Sem rodada';
  const workerTone = !w.enabled ? null : o.issues.some((i) => i.code.startsWith('worker_')) ? 'danger' : 'success';
  const balanceValue = b.documents == null ? '—' : num(b.documents);
  const balanceTone = b.outOfCredits ? 'danger' : b.isLow ? 'warning' : b.documents == null ? null : 'success';
  return h('ul', { class: 'sa-stats ops-stats' },
    stat(workerValue, 'Última rodada do worker', w.enabled ? (w.lastRoundMs != null ? `levou ${num(w.lastRoundMs)} ms · nesta instância` : 'nesta instância') : 'Worker:Enabled=false nesta instância', workerTone),
    stat(balanceValue, `Documentos na ${providerLabel(b.provider)}`, b.documents == null ? 'Saldo não consultado' : `alerta abaixo de ${b.lowThreshold}`, balanceTone),
    stat(num(o.outbox.pending), 'Na outbox', `${o.outbox.due} na hora · ${o.outbox.retrying} tentando de novo`,
      o.issues.some((i) => i.code === 'outbox_backlog') ? 'danger' : o.outbox.failed24h ? 'warning' : null),
    stat(num(o.sendErrors.length), 'Erro no envio', `${o.reconciliation.open} contratos em aberto no provedor`, o.sendErrors.length ? 'warning' : null));
}

// ---------- Seções ----------

function healthPanel(o) {
  return panel('saude', 'Dependências', 'O mesmo do /health/ready, consultado agora.',
    h('ul', { class: 'ops-list' }, o.health.map((e) => {
      const [kind, text] = HEALTH_BADGE[e.status] ?? ['neutral', e.status];
      return h('li', {},
        h('span', {}, h('strong', {}, HEALTH_LABELS[e.name] ?? e.name), e.description ? h('small', {}, e.description) : null),
        h('span', { class: 'chips' }, h('span', { class: 'ops-ms' }, `${num(e.durationMs)} ms`), badge(kind, text)));
    })));
}

function workerPanel(o) {
  const w = o.worker;
  const b = o.balance;
  return panel('worker', 'Worker e provedor', 'Medidos na instância que respondeu; com várias instâncias, cada uma tem os seus.',
    h('div', { class: 'panel__body' }, kv([
      ['Worker', w.enabled ? 'Ligado' : 'Desligado nesta instância'],
      ['Instância no ar desde', formatDateTime(w.startedAt)],
      ['Última rodada completa', w.lastRoundAt ? `${formatDateTime(w.lastRoundAt)} (${formatRelative(w.lastRoundAt)})` : 'Nenhuma'],
      w.lastErrorAt ? ['Último erro', `${formatDateTime(w.lastErrorAt)}: ${w.lastError}`] : null,
      ['Provedor de assinatura', providerLabel(b.provider)],
      ['Documentos restantes', b.documents == null ? 'Não informado' : num(b.documents)],
      ['Verificações extras', b.credits == null ? '—' : num(b.credits)],
      ['Saldo consultado', b.checkedAt ? formatRelative(b.checkedAt) : 'Ainda não'],
      b.outOfCredits ? ['Situação', 'Envio recusado por falta de créditos'] : null,
    ])));
}

async function act(path, label) {
  try {
    render(await api(path, { method: 'POST' }));
    toast(label, 'success');
  } catch (err) {
    toast(err.message, 'error', 6000);
  }
}

function failureList(items, { retryPath, retryLabel, done, empty, reference }) {
  if (!items.length) return h('div', { class: 'dash-empty' }, empty);
  return h('ul', { class: 'ops-list ops-failures' }, items.map((f) => h('li', {},
    h('span', {},
      h('strong', {}, reference(f)),
      h('small', {}, `${plural(f.attempts, 'tentativa', 'tentativas')} · desistiu `, when(f.at)),
      f.organizationId ? h('small', {}, h('a', { href: tenantHref(f.organizationId) }, f.organizationName), f.reference ? ` · ${f.reference}` : null) : null,
      f.error ? h('code', { class: 'ops-error' }, f.error) : null),
    f.canRetry
      ? h('button', { type: 'button', class: 'btn btn--secondary btn--sm', onclick: (e) => { e.currentTarget.disabled = true; act(retryPath(f), done); } }, retryLabel)
      : h('span', { class: 'ops-note', title: 'O cliente corrige e tenta de novo pelo próprio contrato, no app.' }, 'Pelo app'))));
}

function outboxPanel(o) {
  const q = o.outbox;
  return panel('outbox', 'Outbox', 'Chamadas ao provedor e e-mails, com novas tentativas. As que desistiram ficam 7 dias aqui.',
    h('div', { class: 'panel__body' }, kv([
      ['Pendentes', num(q.pending)],
      ['Na hora de rodar', `${num(q.due)}${q.oldestDueAt ? ` · a mais antiga espera ${formatRelative(q.oldestDueAt)}` : ''}`],
      ['Tentando de novo', num(q.retrying)],
      ['Desistiram', `${num(q.failed24h)} em 24 h · ${num(q.failed7d)} em 7 dias`],
    ])),
    o.outboxByType.length ? h('div', { class: 'table-wrap' }, h('table', { class: 'table sa-table' },
      h('thead', {}, h('tr', {}, ['Tipo', 'Pendentes', 'Tentando', 'Desistiram (7 dias)'].map((c) => h('th', {}, c)))),
      h('tbody', {}, o.outboxByType.map((t) => h('tr', {},
        h('td', {}, typeLabel(t.type)), h('td', {}, num(t.pending)), h('td', {}, num(t.retrying)),
        h('td', {}, t.failed7d ? badge('warning', num(t.failed7d)) : '0')))))) : null,
    h('h3', { class: 'ops-sub' }, 'Desistiram'),
    failureList(o.outboxFailures, {
      reference: (f) => `${typeLabel(f.type)} #${f.id}`,
      retryPath: (f) => `/operations/outbox/${f.id}/retry`,
      retryLabel: 'Tentar de novo',
      done: 'Mensagem de volta na fila.',
      empty: 'Nenhuma mensagem desistiu nos últimos 7 dias.',
    }));
}

function sendErrorsPanel(o) {
  const r = o.reconciliation;
  return panel('envio', 'Contratos com erro no envio', 'O cliente vê o erro no contrato e pode corrigir e tentar de novo.',
    o.sendErrors.length
      ? h('ul', { class: 'ops-list' }, o.sendErrors.map((c) => h('li', {},
        h('span', {},
          h('strong', {}, `#${String(c.number).padStart(4, '0')} · ${c.title}`),
          h('small', {}, h('a', { href: tenantHref(c.organizationId) }, c.organizationName), c.sentAt ? ' · enviado ' : null, c.sentAt ? when(c.sentAt) : null),
          h('code', { class: 'ops-error' }, c.error)))))
      : h('div', { class: 'dash-empty' }, 'Nenhum contrato em "Erro no envio".'),
    h('div', { class: 'panel__body ops-foot' }, kv([
      ['Em aberto no provedor', num(r.open)],
      [`Sem consulta há mais de ${r.afterHours * 2} h`, r.overdue ? badge('warning', num(r.overdue)) : '0'],
    ])));
}

function inboxPanel(o) {
  return panel('recebidos', 'Webhooks recebidos', 'Eventos da Autentique e do Stripe: guardados ao chegar e processados pelo worker.',
    h('div', { class: 'table-wrap' }, h('table', { class: 'table sa-table' },
      h('thead', {}, h('tr', {}, ['Origem', 'Último recebido', 'Em 24 h', 'Na fila', 'Falharam (7 dias)'].map((c) => h('th', {}, c)))),
      h('tbody', {}, o.providerWebhooks.map((p) => h('tr', {},
        h('td', {}, providerLabel(p.provider)), h('td', {}, when(p.lastReceivedAt)), h('td', {}, num(p.received24h)),
        h('td', {}, num(p.pending)), h('td', {}, p.failed7d ? badge('warning', num(p.failed7d)) : '0')))))),
    h('h3', { class: 'ops-sub' }, 'Falharam em todas as tentativas'),
    failureList(o.inboxFailures, {
      reference: (f) => `${providerLabel(f.type)} · evento ${f.reference}`,
      retryPath: (f) => `/operations/inbox/${f.id}/reprocess`,
      retryLabel: 'Processar de novo',
      done: 'Webhook de volta na fila.',
      empty: 'Nenhum webhook falhou nos últimos 7 dias.',
    }));
}

function clientWebhooksPanel(o) {
  const c = o.clientWebhooks;
  return panel('clientes', 'Webhooks para os clientes', 'Entregas da API pública. Endpoint recusando costuma ser problema do lado do cliente.',
    h('div', { class: 'panel__body' }, kv([
      ['Pendentes', `${num(c.pending)} · ${num(c.due)} na hora de entregar`],
      ['Entregues em 24 h', num(c.delivered24h)],
      ['Perdidas', `${num(c.failed24h)} em 24 h · ${num(c.failed7d)} em 7 dias`],
    ])),
    h('h3', { class: 'ops-sub' }, 'Endpoints falhando'),
    c.failingEndpoints.length
      ? h('ul', { class: 'ops-list' }, c.failingEndpoints.map((e) => h('li', {},
        h('span', {},
          h('strong', {}, e.host),
          h('small', {}, h('a', { href: tenantHref(e.organizationId) }, e.organizationName),
            ` · ${plural(e.failureStreak, 'entrega perdida', 'entregas perdidas')} seguidas · última falha `, when(e.lastFailureAt),
            e.lastSuccessAt ? ' · último sucesso ' : ' · nunca entregou', e.lastSuccessAt ? when(e.lastSuccessAt) : null),
          e.lastError ? h('code', { class: 'ops-error' }, e.lastError) : null),
        e.enabled ? null : badge('neutral', 'Desativado'))))
      : h('div', { class: 'dash-empty' }, 'Nenhum endpoint falhando.'));
}

// ---------- Montagem ----------

const updatedEl = h('span', { class: 'muted ops-updated' });
const refreshBtn = h('button', { type: 'button', class: 'btn btn--secondary btn--sm', onclick: () => load() }, icon(SA_ICONS.refresh), 'Atualizar');
actions.replaceChildren(updatedEl, refreshBtn);

function render(o) {
  updatedEl.textContent = `Atualizado ${formatRelative(o.generatedAt)}`;
  updatedEl.title = formatDateTime(o.generatedAt);
  clear(content).append(
    banner(o),
    stats(o),
    h('div', { class: 'sa-grid sa-grid--2' },
      h('div', { class: 'side-stack' }, outboxPanel(o), sendErrorsPanel(o)),
      h('div', { class: 'side-stack' }, healthPanel(o), workerPanel(o), inboxPanel(o), clientWebhooksPanel(o))));
}

let loading = false;
async function load() {
  if (loading) return;
  loading = true;
  refreshBtn.disabled = true;
  try {
    render(await api('/operations'));
  } catch (err) {
    clear(content).append(h('div', { class: 'alert alert--error' }, err.message));
  } finally {
    loading = false;
    refreshBtn.disabled = false;
  }
}

await load();
// Só atualiza sozinho com a aba visível.
setInterval(() => { if (document.visibilityState === 'visible') load(); }, REFRESH_MS);
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') load(); });
