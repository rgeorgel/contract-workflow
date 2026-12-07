import { api, ApiError } from '../api.js';
import { requireUser, ROLES, roleLabel } from '../auth.js';
import { clear, h } from '../ui/dom.js';
import { applyErrors, clearErrors, isEmail, setBusy, setFieldError, showAlert } from '../ui/form.js';
import { confirmModal, openModal } from '../ui/modal.js';
import { toast } from '../ui/toast.js';

await requireUser({ roles: ['Admin'] });

const listEl = document.querySelector('[data-list]');
const departmentsEl = document.querySelector('[data-departments]');
const visibilityEl = document.querySelector('[data-visibility]');
const visibilityInput = document.getElementById('department-visibility');
/** Departamentos da organização (Jurídico, Contabilidade...): carregados junto com a lista de pessoas. */
let departments = [];
let people = [];
const departmentName = (id) => departments.find((d) => d.id === id)?.name ?? '—';
const STATUS_BADGE = { Ativo: 'badge--success', Convidado: 'badge--warning', Desativado: 'badge--neutral' };

function roleSelect(user) {
  const select = h('select', { class: 'select', 'aria-label': `Perfil de ${user.name || user.email}` },
    Object.entries(ROLES).map(([value, r]) => h('option', { value, selected: value === user.role }, r.label)));
  select.addEventListener('change', async () => {
    select.disabled = true;
    try {
      await api(`/users/${user.id}`, { method: 'PUT', body: { role: select.value } });
      toast(`Perfil alterado para ${roleLabel(select.value)}.`);
      user.role = select.value;
    } catch (err) {
      select.value = user.role;
      toast(err.message, 'error');
    } finally {
      select.disabled = false;
    }
  });
  return select;
}

// ---------- Departamentos da pessoa ----------

function departmentChecks(selected) {
  return h('div', { class: 'dept-checks' }, departments.map((d) => h('label', { class: 'check' },
    h('input', { type: 'checkbox', name: 'departmentIds', value: d.id, checked: selected.includes(d.id) }),
    h('span', {}, d.name))));
}

function departmentsCell(user) {
  const ids = user.departmentIds ?? [];
  const chips = ids.length
    ? h('span', { class: 'dept-chips' }, ids.map((id) => h('span', { class: 'badge badge--info' }, departmentName(id))))
    : h('span', { class: 'muted' }, '—');
  if (!departments.length) return chips;
  return h('span', { class: 'dept-cell' }, chips,
    h('button', { type: 'button', class: 'btn btn--link', onclick: () => editDepartments(user), 'aria-label': `Departamentos de ${user.name || user.email}` }, 'Alterar'));
}

function editDepartments(user) {
  const form = h('form', { class: 'form', id: 'user-departments-form' }, departmentChecks(user.departmentIds ?? []));
  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'user-departments-form' }, 'Salvar');
  const { close } = openModal({
    title: `Departamentos de ${user.name || user.email}`,
    description: 'Quem é de um departamento pode fazer as ações do fluxo de aprovação liberadas para ele.',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const departmentIds = [...form.querySelectorAll('input[name="departmentIds"]:checked')].map((i) => i.value);
    setBusy(submit, true);
    try {
      await api(`/users/${user.id}/departments`, { method: 'PUT', body: { departmentIds } });
      close();
      toast('Departamentos atualizados.');
      load();
    } catch (err) {
      setBusy(submit, false);
      toast(err.message, 'error');
    }
  });
}

function actionsFor(user) {
  if (user.isCurrentUser) return h('span', { class: 'muted' }, 'Você');
  const btn = (label, onclick, danger = false) =>
    h('button', { type: 'button', class: `btn btn--link${danger ? ' is-danger' : ''}`, onclick }, label);

  if (user.status === 'Convidado') {
    return h('span', { class: 'row-actions' },
      btn('Reenviar convite', async () => {
        try { await api(`/users/${user.id}/resend-invite`, { method: 'POST' }); toast('Convite reenviado.'); }
        catch (err) { toast(err.message, 'error'); }
      }),
      btn('Cancelar convite', async () => {
        const ok = await confirmModal({ title: 'Cancelar convite?', description: `${user.email} não poderá mais usar o link recebido.`, confirmLabel: 'Cancelar convite', danger: true });
        if (!ok) return;
        try { await api(`/users/${user.id}/invite`, { method: 'DELETE' }); toast('Convite cancelado.'); load(); }
        catch (err) { toast(err.message, 'error'); }
      }, true));
  }

  const active = user.status === 'Ativo';
  return btn(active ? 'Desativar' : 'Reativar', async () => {
    if (active) {
      const ok = await confirmModal({
        title: `Desativar ${user.name}?`,
        description: 'A pessoa perde o acesso na hora. Os contratos e o histórico dela continuam.',
        confirmLabel: 'Desativar', danger: true,
      });
      if (!ok) return;
    }
    try {
      await api(`/users/${user.id}`, { method: 'PUT', body: { active: !active } });
      toast(active ? 'Acesso desativado.' : 'Acesso reativado.');
      load();
    } catch (err) { toast(err.message, 'error'); }
  }, active);
}

function render(users) {
  const rows = users.map((u) => h('tr', {},
    h('td', { 'data-label': 'Pessoa' },
      h('span', { class: 'cell-main' }, u.name || '—'),
      h('span', { class: 'cell-sub' }, u.email)),
    h('td', { 'data-label': 'Perfil' }, u.isCurrentUser ? roleLabel(u.role) : roleSelect(u)),
    h('td', { 'data-label': 'Departamentos' }, departmentsCell(u)),
    h('td', { 'data-label': 'Status' }, h('span', { class: `badge ${STATUS_BADGE[u.status] ?? 'badge--neutral'}` }, u.status)),
    h('td', { class: 'cell-actions' }, actionsFor(u))));

  clear(listEl).append(h('table', { class: 'table table--stack' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Pessoa'), h('th', {}, 'Perfil'), h('th', {}, 'Departamentos'), h('th', {}, 'Status'), h('th', {}, h('span', { class: 'visually-hidden' }, 'Ações')))),
    h('tbody', {}, rows)));
}

async function load() {
  try {
    let options;
    [people, departments, options] = await Promise.all([api('/users'), api('/departments'), api('/departments/options')]);
    render(people);
    renderDepartments();
    visibilityInput.checked = options.visibility;
    // A opção só faz sentido com departamentos; ligada, continua à vista para poder desligar.
    visibilityEl.hidden = !departments.length && !options.visibility;
  } catch (err) {
    clear(listEl).append(h('div', { class: 'panel__body' }, h('div', { class: 'alert alert--error' }, err.message)));
  }
}

// ---------- Departamentos ----------

function renderDepartments() {
  if (!departments.length) {
    clear(departmentsEl).append(h('p', { class: 'dash-empty' },
      'Nenhum departamento ainda. Crie um (ex.: Jurídico) e coloque as pessoas dele para usar no fluxo de aprovação.'));
    return;
  }
  const nameOf = (id) => people.find((p) => p.id === id)?.name || people.find((p) => p.id === id)?.email || 'Pessoa removida';
  clear(departmentsEl).append(h('table', { class: 'table table--stack' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Departamento'), h('th', {}, 'Pessoas'), h('th', {}, 'No fluxo de aprovação'), h('th', {}, h('span', { class: 'visually-hidden' }, 'Ações')))),
    h('tbody', {}, departments.map((d) => h('tr', {},
      h('td', { 'data-label': 'Departamento' },
        h('span', { class: 'cell-main' }, d.name),
        d.description ? h('span', { class: 'cell-sub' }, d.description) : null,
        d.contractCount || d.templateCount
          ? h('span', { class: 'cell-sub' }, [plural(d.contractCount, 'contrato', 'contratos'), plural(d.templateCount, 'template', 'templates')].filter(Boolean).join(' · '))
          : null),
      h('td', { 'data-label': 'Pessoas' }, d.memberIds.length
        ? d.memberIds.map(nameOf).join(', ')
        : h('span', { class: 'muted' }, 'Ninguém ainda')),
      h('td', { 'data-label': 'No fluxo de aprovação' }, d.approvalActions.length
        ? d.approvalActions.map((a) => `“${a}”`).join(', ')
        : h('span', { class: 'muted' }, 'Não usado')),
      h('td', { class: 'cell-actions' }, h('span', { class: 'row-actions' },
        h('button', { type: 'button', class: 'btn btn--link', onclick: () => openDepartment(d) }, 'Editar'),
        h('button', { type: 'button', class: 'btn btn--link is-danger', onclick: () => removeDepartment(d) }, 'Excluir'))))))));
}

function openDepartment(existing) {
  const alertEl = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const form = h('form', { class: 'form', novalidate: true, id: 'department-form' },
    alertEl,
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'department-name' }, 'Nome'),
      h('input', { class: 'input', id: 'department-name', name: 'name', maxlength: 40, value: existing?.name ?? '', placeholder: 'Ex.: Jurídico', required: true }),
      h('p', { class: 'field__error', 'data-error-for': 'name' })),
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'department-description' }, 'Descrição ', h('span', { class: 'muted' }, '(opcional)')),
      h('input', { class: 'input', id: 'department-description', name: 'description', maxlength: 200, value: existing?.description ?? '' }),
      h('p', { class: 'field__error', 'data-error-for': 'description' })),
    existing ? null : h('div', { class: 'field' },
      h('span', { class: 'field__label' }, 'Pessoas'),
      people.filter((p) => p.status !== 'Desativado').length
        ? h('div', { class: 'dept-checks' }, people.filter((p) => p.status !== 'Desativado').map((p) => h('label', { class: 'check' },
          h('input', { type: 'checkbox', name: 'memberIds', value: p.id }),
          h('span', {}, p.name || p.email))))
        : null));
  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'department-form' }, existing ? 'Salvar' : 'Criar departamento');
  const { close } = openModal({
    title: existing ? `Editar ${existing.name}` : 'Novo departamento',
    description: existing ? null : 'Depois, no fluxo de aprovação, escolha o departamento em "Quem pode fazer" de uma ação.',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  form.elements.name.focus();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    clearErrors(form);
    alertEl.hidden = true;
    const body = { name: form.elements.name.value.trim(), description: form.elements.description.value.trim() || null };
    if (body.name.length < 2) { setFieldError(form, 'name', 'Dê um nome ao departamento, ex.: Jurídico.'); form.elements.name.focus(); return; }
    setBusy(submit, true);
    try {
      if (existing) {
        await api(`/departments/${existing.id}`, { method: 'PUT', body });
      } else {
        const created = await api('/departments', { method: 'POST', body });
        // As pessoas marcadas entram no departamento novo (cada uma mantém os que já tinha).
        const chosen = [...form.querySelectorAll('input[name="memberIds"]:checked')].map((i) => i.value);
        for (const id of chosen) {
          const person = people.find((p) => p.id === id);
          await api(`/users/${id}/departments`, { method: 'PUT', body: { departmentIds: [...(person.departmentIds ?? []), created.id] } });
        }
      }
      close();
      toast(existing ? 'Departamento salvo.' : `Departamento ${body.name} criado.`);
      load();
    } catch (err) {
      setBusy(submit, false);
      if (!(err instanceof ApiError && applyErrors(form, err.errors))) showAlert(alertEl, err.message);
    }
  });
}

function plural(n, one, many) {
  return n ? `${n} ${n === 1 ? one : many}` : '';
}

async function removeDepartment(d) {
  const people = d.memberIds.length
    ? `${d.memberIds.length === 1 ? 'A pessoa deixa' : `As ${d.memberIds.length} pessoas deixam`} de ser do departamento.`
    : 'O departamento sai da lista.';
  const owned = [plural(d.contractCount, 'contrato', 'contratos'), plural(d.templateCount, 'template', 'templates')].filter(Boolean).join(' e ');
  const ok = await confirmModal({
    title: `Excluir ${d.name}?`,
    description: owned
      ? `${people} O que é dele (${owned}) passa a ser de toda a empresa${visibilityInput.checked ? ', visível para todos' : ''}.`
      : `${people} Ninguém perde acesso.`,
    confirmLabel: 'Excluir', danger: true,
  });
  if (!ok) return;
  try {
    await api(`/departments/${d.id}`, { method: 'DELETE' });
    toast('Departamento excluído.');
    load();
  } catch (err) {
    toast(err.message, 'error', 7000);
  }
}

document.querySelector('[data-new-department]').addEventListener('click', () => openDepartment(null));

visibilityInput.addEventListener('change', async () => {
  const enabled = visibilityInput.checked;
  if (enabled) {
    const ok = await confirmModal({
      title: 'Separar por departamento?',
      description: 'Editores e Leitores passam a ver só os contratos e templates de toda a empresa e os dos seus departamentos (mais os que criaram e os que precisam assinar ou aprovar). Contratos sem departamento continuam visíveis para todos: dá para organizar os antigos pela lista de contratos, em "Departamento".',
      confirmLabel: 'Separar',
    });
    if (!ok) { visibilityInput.checked = false; return; }
  }
  visibilityInput.disabled = true;
  try {
    await api('/departments/visibility', { method: 'PUT', body: { enabled } });
    toast(enabled ? 'Cada departamento agora vê só o que é dele.' : 'Todos voltam a ver todos os contratos e templates.');
  } catch (err) {
    visibilityInput.checked = !enabled;
    toast(err.message, 'error', 7000);
  } finally {
    visibilityInput.disabled = false;
  }
});

// ---------- Convite ----------
function openInvite() {
  const alertEl = h('div', { class: 'alert alert--error', role: 'alert', hidden: true });
  const form = h('form', { class: 'form', novalidate: true, id: 'invite-form' },
    alertEl,
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'invite-email' }, 'E-mail'),
      h('input', { class: 'input', id: 'invite-email', name: 'email', type: 'email', autocomplete: 'off', required: true }),
      h('p', { class: 'field__error', 'data-error-for': 'email' })),
    h('div', { class: 'field' },
      h('label', { class: 'field__label', for: 'invite-name' }, 'Nome ', h('span', { class: 'muted' }, '(opcional)')),
      h('input', { class: 'input', id: 'invite-name', name: 'name', type: 'text', maxlength: 100 }),
      h('p', { class: 'field__error', 'data-error-for': 'name' })),
    h('fieldset', { class: 'field fieldset' },
      h('legend', { class: 'field__label' }, 'Perfil'),
      h('div', { class: 'radio-cards' },
        Object.entries(ROLES).map(([value, r]) => h('label', { class: 'radio-card' },
          h('input', { type: 'radio', name: 'role', value, checked: value === 'Editor' }),
          h('span', {}, h('strong', {}, r.label), r.description)))),
      h('p', { class: 'field__error', 'data-error-for': 'role' })),
    departments.length ? h('fieldset', { class: 'field fieldset' },
      h('legend', { class: 'field__label' }, 'Departamentos ', h('span', { class: 'muted' }, '(opcional)')),
      departmentChecks([]),
      h('p', { class: 'field__error', 'data-error-for': 'departmentIds' })) : null);

  const submit = h('button', { type: 'submit', class: 'btn btn--primary', form: 'invite-form' }, 'Enviar convite');
  const { close } = openModal({
    title: 'Convidar pessoa',
    description: 'Ela recebe um e-mail para criar a senha e entrar na equipe.',
    body: form,
    actions: [h('button', { type: 'button', class: 'btn btn--secondary', onclick: () => close() }, 'Cancelar'), submit],
  });
  form.elements.email.focus();

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    clearErrors(form);
    alertEl.hidden = true;
    const email = form.elements.email.value.trim();
    if (!isEmail(email)) { setFieldError(form, 'email', 'E-mail inválido.'); form.elements.email.focus(); return; }

    setBusy(submit, true);
    try {
      const departmentIds = [...form.querySelectorAll('input[name="departmentIds"]:checked')].map((i) => i.value);
      await api('/users/invite', { method: 'POST', body: { email, name: form.elements.name.value.trim(), role: form.elements.role.value, departmentIds } });
      close();
      toast(`Convite enviado para ${email}.`);
      load();
    } catch (err) {
      if (!(err instanceof ApiError && applyErrors(form, err.errors))) showAlert(alertEl, err.message);
    } finally {
      setBusy(submit, false);
    }
  });
}

document.querySelector('[data-invite]').addEventListener('click', openInvite);
load();
