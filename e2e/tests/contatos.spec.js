import { expect, test } from '@playwright/test';
import { signUp, unique } from './helpers.js';

/** POST/PUT pela sessão da página, com o token antiforgery, como o api.js faz. */
async function apiWrite(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(`/api/v1${path}`, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}`).toBeTruthy();
  return res.json();
}

async function publishTemplate(page, name) {
  const t = await apiWrite(page, 'POST', '/templates', { name });
  await apiWrite(page, 'PUT', `/templates/${t.id}`, {
    name,
    bodyHtml: '<p>Prestação de serviços para {{cliente.nome}}.</p>',
    variables: [{ key: 'cliente.nome', label: 'Nome do cliente', type: 'Text', required: true }],
    defaultSignerRoles: [{ role: 'Cliente', action: 'Sign', order: 1 }],
  });
  await apiWrite(page, 'POST', `/templates/${t.id}/publish`);
}

/** Do template até a etapa de signatários de um rascunho novo. */
async function draftUntilSigners(page, template, title) {
  await page.goto('/contract-new.html');
  await page.getByRole('checkbox', { name: new RegExp(template) }).click();
  await page.getByLabel('Título do contrato').fill(title);
  await page.getByRole('button', { name: 'Continuar' }).click();
  await page.getByLabel('Nome do cliente').fill('Café Aurora');
  await page.getByRole('button', { name: 'Salvar e continuar' }).click();
  await page.getByRole('button', { name: 'Adicionar signatário' }).click();
  return page.getByRole('dialog');
}

test('agenda: salva o signatário, preenche o próximo contrato e lista os contratos da pessoa', async ({ page, request }) => {
  await signUp(page, request);
  const template = unique('Servicos');
  await publishTemplate(page, template);

  // Agenda vazia, com o caminho para importar ou criar.
  await page.goto('/contacts.html');
  await expect(page.getByRole('heading', { name: 'Sua agenda está vazia' })).toBeVisible();

  // 1º contrato: pessoa nova, salva na agenda (marcado por padrão).
  let dialog = await draftUntilSigners(page, template, 'Primeiro contrato');
  await dialog.getByLabel('Nome completo').fill('Joana Prestes');
  await dialog.getByRole('textbox', { name: 'E-mail' }).fill('joana@e2e.test');
  await dialog.getByRole('textbox', { name: /Celular/ }).fill('11 98765-4321');
  await expect(dialog.getByRole('checkbox', { name: /Salvar nos contatos/ })).toBeChecked();
  await dialog.getByRole('button', { name: 'Adicionar' }).click();
  await expect(page.getByText('E-mail: joana@e2e.test')).toBeVisible();
  await expect(page.getByText('Na agenda', { exact: true })).toBeVisible();

  // 2º contrato: começa a digitar, escolhe na lista e o resto vem preenchido.
  dialog = await draftUntilSigners(page, template, 'Segundo contrato');
  const name = dialog.getByRole('combobox', { name: 'Nome completo' });
  await name.fill('joa');
  const option = dialog.getByRole('option', { name: /Joana Prestes/ });
  await expect(option).toBeVisible();
  await name.press('ArrowDown');
  await name.press('Enter');
  await expect(name).toHaveValue('Joana Prestes');
  await expect(dialog.getByRole('textbox', { name: 'E-mail' })).toHaveValue('joana@e2e.test');
  await expect(dialog.getByRole('textbox', { name: /Celular/ })).toHaveValue('+55 11 98765-4321');
  await expect(dialog.getByRole('checkbox', { name: /Atualizar o contato/ })).toBeChecked();
  await dialog.getByRole('button', { name: 'Adicionar' }).click();
  await expect(page.getByText('E-mail: joana@e2e.test')).toBeVisible();

  // Na agenda: uma pessoa só, com os dois contratos; o link filtra a lista de contratos.
  await page.goto('/contacts.html');
  const row = page.getByRole('row', { name: /Joana Prestes/ });
  await expect(row).toHaveCount(1);
  await expect(row.getByText('+55 11 98765-4321')).toBeVisible();
  await row.getByRole('link', { name: '2 contratos' }).click();
  await expect(page).toHaveURL(/contracts\.html\?contactId=/);
  await expect(page.getByText('Com Joana Prestes')).toBeVisible();
  await expect(page.getByRole('link', { name: 'Primeiro contrato' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Segundo contrato' })).toBeVisible();

  // Tirar o filtro volta à lista inteira.
  await page.getByRole('button', { name: 'Tirar o filtro de Joana Prestes' }).click();
  await expect(page).not.toHaveURL(/contactId=/);
});

test('agenda: criar, editar e excluir pela tela', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/contacts.html');
  await page.getByRole('button', { name: 'Novo contato' }).first().click();
  let dialog = page.getByRole('dialog');
  await dialog.getByLabel('Nome completo').fill('Caio Dias');
  await dialog.getByRole('radio', { name: 'WhatsApp' }).check();
  await dialog.getByRole('button', { name: 'Adicionar' }).click();
  // WhatsApp sem celular: o erro aparece no campo.
  await expect(dialog.getByText(/Informe o telefone/)).toBeVisible();
  await dialog.getByRole('textbox', { name: 'Celular' }).fill('21 99876-5432');
  await dialog.getByRole('button', { name: 'Adicionar' }).click();
  await expect(page.getByText('Caio Dias entrou na agenda.')).toBeVisible();

  const row = page.getByRole('row', { name: /Caio Dias/ });
  await row.getByRole('button', { name: 'Editar' }).click();
  dialog = page.getByRole('dialog');
  await dialog.getByLabel('Nome completo').fill('Caio Dias Souza');
  await dialog.getByRole('button', { name: 'Salvar' }).click();
  await expect(page.getByRole('row', { name: /Caio Dias Souza/ })).toBeVisible();

  await page.getByRole('row', { name: /Caio Dias Souza/ }).getByRole('button', { name: 'Excluir' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Excluir' }).click();
  await expect(page.getByRole('heading', { name: 'Sua agenda está vazia' })).toBeVisible();
});
