import { api, resetCsrf } from '../api.js';
import { getMe, logout, roleLabel } from '../auth.js';
import { EMBED } from '../embed.js';
import { installCommandPalette, SHORTCUT_LABEL } from '../ui/command-palette.js';
import { h, icon, ICONS } from '../ui/dom.js';
import { openSuggestion } from '../ui/feedback.js';
import { trackFeature } from '../usage.js';

// Navegação lateral agrupada por assunto. Grupos sem nenhum item visível para o perfil não aparecem.
const GROUPS = [
  { label: null, links: [
    { key: 'dashboard', href: '/dashboard.html', label: 'Painel', icon: ICONS.home },
  ] },
  { label: 'Contratos', links: [
    { key: 'contracts', href: '/contracts.html', label: 'Contratos', icon: ICONS.doc },
    { key: 'templates', href: '/templates.html', label: 'Templates', icon: ICONS.layout },
    { key: 'contacts', href: '/contacts.html', label: 'Contatos', icon: ICONS.contacts },
    { key: 'labels', href: '/labels.html', label: 'Etiquetas e campos', icon: ICONS.tag, roles: ['Admin'] },
    { key: 'trash', href: '/trash.html', label: 'Lixeira', icon: ICONS.trash },
  ] },
  { label: 'Equipe', links: [
    { key: 'users', href: '/users.html', label: 'Usuários e departamentos', icon: ICONS.users, roles: ['Admin'] },
    { key: 'workflow', href: '/workflow.html', label: 'Fluxo de aprovação', icon: ICONS.flow, roles: ['Admin'] },
  ] },
  { label: 'Conta', links: [
    { key: 'settings', href: '/settings.html', label: 'Configurações', icon: ICONS.sliders },
    { key: 'integrations', href: '/integrations.html', label: 'Integrações e API', icon: ICONS.plug, roles: ['Admin'] },
  ] },
];

/** <app-nav active="users">: navegação da área logada (barra lateral; no celular, barra no topo com menu), conforme o perfil. */
class AppNav extends HTMLElement {
  async connectedCallback() {
    // Dentro do sistema do cliente, a navegação é dele.
    if (EMBED) { this.hidden = true; return; }
    const me = await getMe();
    const active = this.getAttribute('active');
    const allowed = (l) => !l.roles || l.roles.includes(me.role);
    const linkEl = (l, ...extra) => h('a', {
      class: 'app-nav__link', href: l.href, 'aria-current': l.key === active ? 'page' : null,
    }, icon(l.icon), h('span', { class: 'app-nav__label' }, l.label), ...extra);

    // "Para assinar": sempre no menu, para todo mundo saber que a fila existe; o número só aparece com algo pendente.
    const signLabel = (n) => `Para assinar${n > 0 ? ` (${n})` : ''}`;
    const countEl = (n) => h('span', { class: 'app-nav__count', 'aria-hidden': 'true', hidden: !(n > 0) }, String(n ?? 0));
    const signCounts = [countEl(me.toSign), countEl(me.toSign)];
    const signLink = linkEl({ key: 'to-sign', href: '/to-sign.html', label: 'Para assinar', icon: ICONS.pen }, signCounts[0]);
    // No celular o menu fica fechado: com assinatura pendente, o aviso aparece também na barra do topo.
    const signPill = h('a', {
      class: 'app-nav__sign', href: '/to-sign.html', 'aria-current': active === 'to-sign' ? 'page' : null,
    }, icon(ICONS.pen), signCounts[1]);
    const setSign = (n) => {
      for (const c of signCounts) { c.textContent = String(n); c.hidden = !(n > 0); }
      for (const a of [signLink, signPill]) { a.title = signLabel(n); a.setAttribute('aria-label', signLabel(n)); }
      signPill.hidden = !(n > 0);
    };
    setSign(me.toSign ?? 0);
    // A tela da fila avisa quando o número muda (alguém acabou de assinar).
    document.addEventListener('tosignchange', (e) => setSign(e.detail));

    const groups = GROUPS.map((g, i) => {
      const links = g.links.filter(allowed).map((l) => linkEl(l));
      if (i === 0) links.push(signLink);
      if (!links.length) return null;
      const id = g.label ? `app-nav-group-${i}` : null;
      return h('div', { class: 'app-nav__group' },
        g.label ? h('p', { class: 'app-nav__heading', id }, g.label) : null,
        h('ul', { role: 'list', 'aria-labelledby': id }, links.map((a) => h('li', {}, a))));
    });

    // Busca rápida (Ctrl+K): as páginas do menu que a pessoa pode abrir, mais os atalhos de criar.
    const editor = me.role === 'Admin' || me.role === 'Editor';
    const pages = [
      ...GROUPS.flatMap((g) => g.links.filter(allowed)).map((l) => ({ label: l.label, href: l.href, hint: 'Página' })),
      { label: 'Para assinar', href: '/to-sign.html', hint: 'Página' },
      ...(editor ? [
        { label: 'Novo contrato', href: '/contract-new.html', hint: 'Criar' },
        { label: 'Envio em lote', href: '/contract-bulk.html', hint: 'Criar' },
      ] : []),
    ];
    const openSearch = installCommandPalette(pages);
    const searchBtn = h('button', { type: 'button', class: 'app-nav__search', onclick: () => { setOpen(false); openSearch(); } },
      h('span', {}, 'Buscar'), h('kbd', { 'aria-hidden': 'true' }, SHORTCUT_LABEL));
    searchBtn.setAttribute('aria-keyshortcuts', 'Control+K Meta+K');

    // "Sugerir melhoria": a equipe do produto recebe no portal. Na sessão de suporte não aparece (não é a voz do cliente).
    const suggestBtn = me.impersonation ? null : h('button', {
      type: 'button', class: 'app-nav__link app-nav__suggest', onclick: () => { setOpen(false); openSuggestion(); },
    }, icon(ICONS.idea), h('span', { class: 'app-nav__label' }, 'Sugerir melhoria'));

    const header = h('header', { class: 'app-nav' });
    const panel = h('div', { class: 'app-nav__panel', id: 'app-nav-panel' },
      searchBtn,
      h('nav', { class: 'app-nav__links', 'aria-label': 'Principal' }, groups),
      suggestBtn ? h('div', { class: 'app-nav__extra' }, suggestBtn) : null,
      h('div', { class: 'app-nav__user' },
        h('span', { class: 'app-nav__avatar', 'aria-hidden': 'true' }, initials(me.name)),
        h('span', { class: 'app-nav__who' }, h('strong', {}, me.name), h('small', {}, roleLabel(me.role))),
        themeToggle(),
        h('button', { type: 'button', class: 'btn btn--ghost btn--sm app-nav__logout', onclick: logout, title: 'Sair', 'aria-label': 'Sair' }, icon(ICONS.logout))));

    // Celular: o botão abre/fecha o menu por cima da página.
    const setOpen = (open) => {
      header.toggleAttribute('data-open', open);
      toggle.setAttribute('aria-expanded', String(open));
      toggle.setAttribute('aria-label', open ? 'Fechar menu' : 'Abrir menu');
      toggle.replaceChildren(icon(open ? ICONS.close : ICONS.menu));
    };
    const toggle = h('button', {
      type: 'button', class: 'btn btn--ghost btn--sm app-nav__toggle', 'aria-controls': 'app-nav-panel',
      onclick: () => setOpen(!header.hasAttribute('data-open')),
    });
    setOpen(false);
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && header.hasAttribute('data-open')) { setOpen(false); toggle.focus(); }
    });

    header.append(
      h('div', { class: 'app-nav__bar' },
        h('a', { class: 'app-nav__brand', href: '/dashboard.html', title: me.organization.name }, icon(ICONS.logo), h('span', { class: 'app-nav__org' }, me.organization.name)),
        signPill,
        toggle),
      panel);

    // replaceChildren escreve null como texto: só entra o que existe (o aviso aparece só com pagamento pendente).
    this.replaceChildren(...[header, impersonationBanner(me), overdueBanner(me)].filter(Boolean));
  }
}

/** Iniciais para o avatar: primeira e última palavra do nome. */
function initials(name) {
  const parts = String(name ?? '').trim().split(/\s+/).filter(Boolean);
  if (!parts.length) return '?';
  const first = parts[0][0];
  const last = parts.length > 1 ? parts[parts.length - 1][0] : '';
  return (first + last).toUpperCase();
}

/** Alterna o tema claro/escuro (js/theme.js aplica e guarda a escolha). O ícone mostra o tema que o clique ativa. */
function themeToggle() {
  const theme = window.contratosTheme;
  if (!theme) return null;
  const btn = h('button', {
    type: 'button', class: 'btn btn--ghost btn--sm app-nav__theme',
    onclick: () => {
      const next = theme.get() === 'dark' ? 'light' : 'dark';
      theme.set(next);
      if (next === 'dark') trackFeature('ui.dark_theme');
    },
  });
  const render = () => {
    const dark = theme.get() === 'dark';
    const label = dark ? 'Ativar tema claro' : 'Ativar tema escuro';
    btn.setAttribute('aria-label', label);
    btn.title = label;
    btn.replaceChildren(icon(dark ? ICONS.sun : ICONS.moon));
  };
  render();
  document.addEventListener('themechange', render);
  return btn;
}

const timeFmt =new Intl.DateTimeFormat('pt-BR', { hour: '2-digit', minute: '2-digit' });

/** Sessão de suporte ("Entrar como"): alguém da equipe está usando esta conta. Sempre visível, com o botão de encerrar. */
function impersonationBanner(me) {
  if (!me.impersonation) return null;
  const back = h('button', {
    type: 'button', class: 'btn btn--sm impersonation-banner__btn',
    onclick: async () => {
      back.disabled = true;
      try {
        const res = await api('/auth/stop-impersonation', { method: 'POST' });
        resetCsrf();
        location.assign(res.redirect);
      } catch {
        location.assign('/login.html');
      }
    },
  }, 'Encerrar sessão de suporte');
  const until = me.impersonation.expiresAt ? ` Sessão até ${timeFmt.format(new Date(me.impersonation.expiresAt))}.` : '';
  return h('div', { class: 'impersonation-banner', role: 'status' },
    h('div', { class: 'container impersonation-banner__inner' },
      h('span', {},
        h('strong', {}, `Sessão de suporte: ${me.impersonation.impersonatorName} está usando a conta de ${me.name}`),
        ` (${me.organization.name}). Cada alteração fica registrada.${until}`),
      back));
}

/** Pagamento da assinatura recusado: aviso em todas as páginas, com o que está bloqueado e como regularizar. */
function overdueBanner(me) {
  if (!me.organization.paymentOverdue) return null;
  const admin = me.role === 'Admin';
  return h('div', { class: 'overdue-banner', role: 'alert' },
    h('div', { class: 'container overdue-banner__inner' },
      h('span', {},
        h('strong', {}, 'Pagamento da assinatura pendente. '),
        'Criar contratos, templates e usuários está bloqueado até o pagamento ser aprovado; os contratos existentes continuam disponíveis.',
        admin ? null : ' Peça a um Admin para atualizar o cartão.'),
      admin ? h('a', { class: 'btn btn--sm overdue-banner__btn', href: '/settings.html' }, 'Atualizar pagamento') : null));
}

customElements.define('app-nav', AppNav);
