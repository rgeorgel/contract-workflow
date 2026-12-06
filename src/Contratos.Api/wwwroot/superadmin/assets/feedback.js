// Voz do cliente: pesquisa de satisfação (NPS) e sugestões de melhoria enviadas pelo app.
import { api } from './api.js';
import { formatDateTime, formatRelative, planBadge, plural, ROLE_LABELS, tenantHref } from './common.js';
import { clear, h } from './lib/dom.js';
import { toast } from './lib/toast.js';
import { requirePlatformAdmin } from './shell.js';

await requirePlatformAdmin();

const content = document.querySelector('[data-content]');
const actions = document.querySelector('[data-actions]');

const PERIODS = [[30, 'Últimos 30 dias'], [90, 'Últimos 90 dias'], [365, 'Último ano']];
const STATUSES = {
  new: ['info', 'Nova'],
  reviewed: ['neutral', 'Lida'],
  planned: ['warning', 'Planejada'],
  done: ['success', 'Feita'],
  archived: ['neutral', 'Arquivada'],
};
const FILTERS = [['open', 'Em aberto'], ['new', 'Novas'], ['planned', 'Planejadas'], ['done', 'Feitas'], ['archived', 'Arquivadas'], ['all', 'Todas']];

const params = new URLSearchParams(location.search);
let days = PERIODS.some(([d]) => String(d) === params.get('days')) ? Number(params.get('days')) : 90;
let filter = FILTERS.some(([f]) => f === params.get('status')) ? params.get('status') : 'open';
let voice = null;
let suggestions = null;

const num = (n) => n.toLocaleString('pt-BR');
const when = (iso) => h('time', { datetime: iso, title: formatDateTime(iso) }, formatRelative(iso));
const scoreKind = (s) => (s >= 9 ? 'success' : s >= 7 ? 'neutral' : 'danger');
const signedScore = (n) => (n === null || n === undefined ? '—' : n > 0 ? `+${n}` : String(n));

const stat = (value, label, hint, tone) => h('li', {},
  h('div', { class: 'card sa-stat stat-card', dataset: tone ? { tone } : {} },
    h('span', { class: 'sa-stat__value' }, value),
    h('span', { class: 'sa-stat__label' }, label),
    hint ? h('span', { class: 'sa-stat__hint' }, hint) : null));

const person = (p, orgId, orgName) => h('span', { class: 'voice-who' },
  h('a', { href: tenantHref(orgId) }, orgName), ' · ',
  h('a', { href: `mailto:${p.email}`, title: `Escrever para ${p.email}` }, p.name),
  h('span', { class: 'muted' }, ` (${ROLE_LABELS[p.role] ?? p.role})`));

// ---------- NPS ----------

/** Barras de 0 a 10: vermelho (detratores), cinza (neutros), verde (promotores). Alturas por data-pct (CSP). */
function distribution(dist) {
  const max = Math.max(1, ...dist);
  return h('ol', { class: 'nps-dist', 'aria-label': 'Respostas por nota' }, dist.map((n, score) => h('li', {
    class: `nps-dist__col nps-dist__col--${scoreKind(score)}`, title: `Nota ${score}: ${plural(n, 'resposta', 'respostas')}`,
  },
  h('span', { class: 'nps-dist__count' }, n ? num(n) : ''),
  h('span', { class: 'nps-dist__bar', dataset: { pct: String(Math.round((n / max) * 20) * 5) } }),
  h('span', { class: 'nps-dist__score' }, String(score)))));
}

function npsSection() {
  const n = voice.nps;
  const pctOf = (x) => (n.responses ? `${Math.round((x / n.responses) * 100)}%` : '—');
  const tone = n.score === null ? null : n.score >= 30 ? 'success' : n.score >= 0 ? 'warning' : 'danger';
  const answered = n.responses + n.dismissed;
  return [
    h('ul', { class: 'sa-stats' },
      stat(signedScore(n.score), 'NPS', n.previousResponses ? `${signedScore(n.previousScore)} no período anterior` : 'de −100 a +100', tone),
      stat(num(n.responses), 'Respostas', answered ? `${Math.round((n.responses / answered) * 100)}% de quem viu a pesquisa respondeu` : 'ninguém viu ainda'),
      stat(pctOf(n.promoters), 'Promotores (9–10)', plural(n.promoters, 'pessoa', 'pessoas'), 'success'),
      stat(pctOf(n.detractors), 'Detratores (0–6)', plural(n.detractors, 'pessoa', 'pessoas'), n.detractors ? 'danger' : null)),
    h('div', { class: 'dash-grid voice-grid' },
      h('section', { class: 'panel' },
        h('div', { class: 'panel__header' }, h('div', {}, h('h2', {}, 'Notas'), h('p', { class: 'panel__hint' }, 'Quantas respostas para cada nota no período'))),
        h('div', { class: 'panel__body' }, n.responses ? distribution(n.distribution) : h('div', { class: 'dash-empty' }, 'Nenhuma resposta no período.'))),
      h('section', { class: 'panel' },
        h('div', { class: 'panel__header' }, h('div', {}, h('h2', {}, 'Respostas recentes'), h('p', { class: 'panel__hint' }, 'Da mais nova para a mais antiga'))),
        voice.responses.length
          ? h('ul', { class: 'voice-list' }, voice.responses.map((r) => h('li', { class: 'voice-item' },
            h('div', { class: 'voice-item__head' },
              h('span', { class: `badge badge--${scoreKind(r.score)} voice-score`, title: 'Nota' }, String(r.score)),
              person(r.person, r.organizationId, r.organizationName),
              when(r.at)),
            r.comment ? h('p', { class: 'voice-item__text' }, r.comment) : h('p', { class: 'voice-item__text muted' }, 'Sem comentário.'))))
          : h('div', { class: 'dash-empty' }, 'Nenhuma resposta no período.'))),
  ];
}

// ---------- Sugestões ----------

async function setStatus(s, status, select) {
  select.disabled = true;
  try {
    const updated = await api(`/suggestions/${encodeURIComponent(s.id)}/status`, { method: 'PUT', body: { status } });
    toast(`Marcada como ${STATUSES[status][1].toLowerCase()}.`);
    suggestions.counts[s.status] -= 1;
    suggestions.counts[updated.status] += 1;
    Object.assign(s, updated);
    renderSuggestions();
  } catch (err) {
    toast(err.message, 'error');
    select.value = s.status;
    select.disabled = false;
  }
}

function suggestionItem(s) {
  const [kind, label] = STATUSES[s.status] ?? ['neutral', s.status];
  const select = h('select', { class: 'select select--sm', 'aria-label': 'Situação da sugestão' },
    Object.entries(STATUSES).map(([v, [, l]]) => h('option', { value: v, selected: v === s.status }, l)));
  select.addEventListener('change', () => setStatus(s, select.value, select));
  return h('li', { class: 'voice-item' },
    h('div', { class: 'voice-item__head' },
      h('span', { class: `badge badge--${kind}` }, label),
      person(s.person, s.organizationId, s.organizationName),
      planBadge(s.planId, s.planName),
      when(s.at)),
    h('p', { class: 'voice-item__text' }, s.text),
    h('div', { class: 'voice-item__foot' },
      s.page ? h('span', { class: 'muted' }, 'Na tela ', h('code', {}, s.page)) : h('span'),
      select));
}

const suggestionsEl = h('section', { class: 'panel voice-suggestions', id: 'sugestoes' });

function renderSuggestions() {
  const c = suggestions.counts;
  const count = (key) => (key === 'open' ? c.new + c.reviewed + c.planned : key === 'all' ? Object.values(c).reduce((a, b) => a + b, 0) : c[key] ?? 0);
  clear(suggestionsEl).append(
    h('div', { class: 'panel__header' }, h('div', {}, h('h2', {}, 'Sugestões de melhoria'),
      h('p', { class: 'panel__hint' }, 'Enviadas pelo botão "Sugerir melhoria" do menu. Mude a situação para a fila ficar em dia.'))),
    h('div', { class: 'tabs voice-tabs', role: 'tablist' }, FILTERS.map(([key, label]) => h('button', {
      type: 'button', role: 'tab', 'aria-selected': String(filter === key),
      onclick: () => { filter = key; loadSuggestions(); },
    }, `${label} `, h('span', { class: 'cs-count' }, num(count(key)))))),
    suggestions.items.length
      ? h('ul', { class: 'voice-list' }, suggestions.items.filter((s) => filter === 'all'
        || (filter === 'open' ? ['new', 'reviewed', 'planned'].includes(s.status) : s.status === filter)).map(suggestionItem))
      : h('div', { class: 'dash-empty' }, 'Nenhuma sugestão aqui.'));
}

async function loadSuggestions() {
  syncUrl();
  suggestions = await api(`/suggestions?status=${filter}`);
  renderSuggestions();
}

function syncUrl() {
  history.replaceState(null, '', `?${new URLSearchParams({ days: String(days), status: filter })}`);
}

async function load() {
  syncUrl();
  try {
    [voice, suggestions] = await Promise.all([api(`/feedback?days=${days}`), api(`/suggestions?status=${filter}`)]);
    renderSuggestions();
    clear(content).append(...npsSection(), suggestionsEl);
  } catch (err) {
    clear(content).append(h('div', { class: 'alert alert--error' }, err.message));
  }
}

actions.replaceChildren(h('select', {
  class: 'select', 'aria-label': 'Período da pesquisa',
  onchange: (e) => { days = Number(e.target.value); load(); },
}, PERIODS.map(([d, l]) => h('option', { value: String(d), selected: d === days }, l))));

load();
