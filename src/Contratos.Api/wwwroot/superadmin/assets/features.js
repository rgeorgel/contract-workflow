// Funcionalidades: quantas organizações usaram cada recurso no período, com a tendência e quem usou.
// O servidor conta por organização e por dia (sem saber quem usou); a contagem começa no deploy que a criou.
import { api } from './api.js';
import { formatDay, pct, planBadge, plural, tenantHref } from './common.js';
import { clear, h } from './lib/dom.js';
import { openModal } from './lib/modal.js';
import { requirePlatformAdmin } from './shell.js';

await requirePlatformAdmin();

const content = document.querySelector('[data-content]');
const actions = document.querySelector('[data-actions]');

const PERIODS = [[7, 'Últimos 7 dias'], [30, 'Últimos 30 dias'], [90, 'Últimos 90 dias']];
const SORTS = [['area', 'Por área'], ['most', 'Mais usadas primeiro'], ['least', 'Menos usadas primeiro']];
const params = new URLSearchParams(location.search);
let days = PERIODS.some(([d]) => String(d) === params.get('days')) ? Number(params.get('days')) : 30;
let sort = SORTS.some(([s]) => s === params.get('sort')) ? params.get('sort') : 'area';
let data = null;

const num = (n) => n.toLocaleString('pt-BR');
const share = (n) => (data.activeOrganizations ? Math.round((n / data.activeOrganizations) * 100) : 0);

const stat = (value, label, hint, tone) => h('li', {},
  h('div', { class: 'card sa-stat stat-card', dataset: tone ? { tone } : {} },
    h('span', { class: 'sa-stat__value' }, value),
    h('span', { class: 'sa-stat__label' }, label),
    hint ? h('span', { class: 'sa-stat__hint' }, hint) : null));

/** "+3" / "−2" / "=" em relação ao período anterior, em organizações. */
function trend(now, before) {
  const diff = now - before;
  const [cls, text] = diff > 0 ? ['up', `+${num(diff)}`] : diff < 0 ? ['down', `−${num(-diff)}`] : ['flat', '='];
  return h('span', { class: `feat-trend feat-trend--${cls}`, title: `${plural(before, 'organização', 'organizações')} no período anterior` }, text);
}

function adoption(f) {
  const p = share(f.organizations);
  return h('div', { class: 'mini-progress feat-adoption', title: `${p}% das organizações ativas no período` },
    h('span', {}, h('strong', {}, num(f.organizations)), ` · ${p}%`),
    h('span', { class: 'mini-progress__track' }, h('span', { class: 'mini-progress__bar is-calm', dataset: { pct: String(pct(f.organizations, data.activeOrganizations)) } })));
}

function row(f) {
  const unused = f.organizations === 0;
  return h('tr', { class: unused ? 'feat-row is-unused' : 'feat-row' },
    h('td', {},
      h('button', { type: 'button', class: 'feat-name', onclick: () => openFeature(f) }, f.name),
      f.baseline ? h('span', { class: 'chip feat-base', title: 'Uso básico: serve de régua para comparar' }, 'Base') : null,
      h('span', { class: 'cell-sub' }, f.description)),
    h('td', {}, unused ? h('span', { class: 'badge badge--warning' }, 'Ninguém usou') : adoption(f)),
    h('td', { class: 'num' }, trend(f.organizations, f.previousOrganizations)),
    h('td', { class: 'num' }, num(f.uses)),
    h('td', { class: 'num' }, f.lastUsedOn ? formatDay(f.lastUsedOn) : h('span', { class: 'muted' }, 'Nunca')));
}

function table(items) {
  return h('div', { class: 'table-wrap' }, h('table', { class: 'table feat-table' },
    h('thead', {}, h('tr', {},
      h('th', {}, 'Funcionalidade'), h('th', {}, 'Organizações'), h('th', { class: 'num' }, 'Tendência'),
      h('th', { class: 'num' }, 'Usos'), h('th', { class: 'num' }, 'Última vez'))),
    h('tbody', {}, items.map(row))));
}

function render() {
  const d = data;
  const used = d.items.filter((f) => f.organizations > 0).length;
  const novelties = d.items.filter((f) => !f.baseline);
  const unused = novelties.filter((f) => f.organizations === 0).length;

  let body;
  if (sort === 'area') {
    const areas = [...new Set(d.items.map((f) => f.area))];
    body = areas.map((area) => h('section', { class: 'panel feat-panel' },
      h('div', { class: 'panel__header' }, h('h2', {}, area)),
      table(d.items.filter((f) => f.area === area))));
  } else {
    const dir = sort === 'most' ? -1 : 1;
    const sorted = [...d.items].sort((a, b) => dir * (a.organizations - b.organizations) || dir * (a.uses - b.uses));
    body = [h('section', { class: 'panel feat-panel' }, table(sorted))];
  }

  clear(content).append(
    h('ul', { class: 'sa-stats' },
      stat(num(d.activeOrganizations), 'Organizações ativas', `${num(d.previousActiveOrganizations)} no período anterior`),
      stat(`${used}/${d.items.length}`, 'Funcionalidades usadas', 'por ao menos uma organização'),
      stat(num(unused), 'Novidades sem uso', 'fora as de uso básico', unused ? 'warning' : 'success'),
      stat(d.trackingSince ? formatDay(d.trackingSince) : '—', 'Contando desde', 'antes disso não há dados')),
    ...body,
    h('p', { class: 'muted cs-foot' },
      'Conta só o uso de verdade: chamadas que deram certo, sem as sessões de suporte ("Entrar como"). ',
      'Por organização e por dia, sem saber quem usou. A tendência compara com o período anterior do mesmo tamanho.'));
}

async function openFeature(f) {
  const list = h('div', { class: 'loading' }, h('div', { class: 'spinner', 'aria-label': 'Carregando' }));
  const { close } = openModal({
    title: f.name,
    description: `${f.description} ${PERIODS.find(([d]) => d === days)[1]}.`,
    body: list,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Fechar')],
  });
  try {
    const detail = await api(`/features/${encodeURIComponent(f.key)}?days=${days}`);
    list.replaceWith(detail.organizations.length
      ? h('ul', { class: 'feat-orgs' }, detail.organizations.map((o) => h('li', {},
        h('a', { href: tenantHref(o.organizationId) }, o.name),
        planBadge(o.planId, o.planName),
        h('span', { class: 'feat-orgs__uses' }, plural(o.uses, 'uso', 'usos')),
        h('span', { class: 'muted' }, `último ${formatDay(o.lastUsedOn)}`))))
      : h('div', { class: 'dash-empty' }, 'Nenhuma organização usou no período.'));
  } catch (err) {
    list.replaceWith(h('div', { class: 'alert alert--error' }, err.message));
  }
}

async function load() {
  const url = new URLSearchParams({ days: String(days), ...(sort !== 'area' ? { sort } : {}) });
  history.replaceState(null, '', `?${url}`);
  try {
    data = await api(`/features?days=${days}`);
    render();
  } catch (err) {
    clear(content).append(h('div', { class: 'alert alert--error' }, err.message));
  }
}

const select = (entries, value, onchange, label) => h('select', { class: 'select', 'aria-label': label, onchange },
  entries.map(([v, l]) => h('option', { value: String(v), selected: String(v) === String(value) }, l)));
actions.replaceChildren(
  select(SORTS, sort, (e) => { sort = e.target.value; load(); }, 'Ordem'),
  select(PERIODS, days, (e) => { days = Number(e.target.value); load(); }, 'Período'));

load();
