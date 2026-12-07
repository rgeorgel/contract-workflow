import { expect, test } from '@playwright/test';
import { linkFromEmail, signUp, unique } from './helpers.js';

// Opcional: SHOTS_DIR=/caminho salva prints das telas, para revisão visual.
const shot = async (page, name) => {
  if (process.env.SHOTS_DIR) await page.screenshot({ path: `${process.env.SHOTS_DIR}/${name}.png`, fullPage: true });
};

async function call(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(path, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}: ${res.status()}`).toBeTruthy();
  return res.json().catch(() => null);
}

async function publishTemplate(page, name) {
  const created = await call(page, 'POST', '/api/v1/templates', { name });
  await call(page, 'PUT', `/api/v1/templates/${created.id}`, {
    name,
    bodyHtml: '<h1>Contrato</h1><p>Contratante: {{contratante}}.</p>',
    variables: [{ key: 'contratante', label: 'Nome do contratante', type: 'Text', required: true }],
    defaultSignerRoles: [],
  });
  await call(page, 'POST', `/api/v1/templates/${created.id}/publish`);
  return created.id;
}

test('cada departamento vê só o que é dele, e o Admin reorganiza os contratos', async ({ page, browser, request }) => {
  await signUp(page, request);
  const templateName = unique('Serviços');
  const templateId = await publishTemplate(page, templateName);
  const hrTemplate = unique('Admissão');
  const hrTemplateId = await publishTemplate(page, hrTemplate);
  const sales = await call(page, 'POST', '/api/v1/departments', { name: 'Comercial' });
  const hr = await call(page, 'POST', '/api/v1/departments', { name: 'RH' });

  // Um Editor do Comercial.
  const email = `${unique('vendas')}@e2e.test`;
  await call(page, 'POST', '/api/v1/users/invite', { email, role: 'Editor', departmentIds: [sales.id] });
  const link = await linkFromEmail(request, email, '/invite.html');
  const context = await browser.newContext();
  const editor = await context.newPage();
  await editor.goto(link);
  await editor.getByLabel('Seu nome').fill('Vera Vendas');
  await editor.getByLabel('Crie uma senha').fill('senha-e2e-123');
  await editor.getByRole('button', { name: 'Aceitar convite e entrar' }).click();
  await expect(editor).toHaveURL(/dashboard\.html/);

  // Contratos de cada área, criados pelo Admin.
  const hiring = unique('Admissão Ana');
  const office = unique('Aluguel do escritório');
  await call(page, 'POST', '/api/v1/contracts', { templateId, title: hiring, departmentId: hr.id });
  await call(page, 'POST', '/api/v1/contracts', { templateId, title: office, departmentId: null });

  // 1. O Admin liga a separação na tela de Usuários.
  await page.goto('/users.html');
  const toggle = page.getByLabel('Cada departamento vê só o que é dele');
  await expect(toggle).not.toBeChecked();
  await expect(page.locator('[data-departments]')).toContainText('1 contrato');
  await toggle.check();
  await page.getByRole('dialog').getByRole('button', { name: 'Separar' }).click();
  await expect(page.getByText('Cada departamento agora vê só o que é dele.')).toBeVisible();
  await shot(page, 'dep-1-usuarios');

  // 2. O template do RH sai da vista do Comercial.
  await page.goto(`/template-editor.html?id=${hrTemplateId}`);
  await page.getByLabel('Departamento').selectOption({ label: 'RH' });
  await expect(page.getByText('Template agora é de RH.')).toBeVisible();

  // 3. O Editor cria um contrato: o departamento já vem como Comercial (o único dele).
  await editor.goto('/contract-new.html');
  await expect(editor.getByRole('checkbox', { name: new RegExp(hrTemplate) })).toHaveCount(0);
  await editor.getByRole('checkbox', { name: new RegExp(templateName) }).click();
  const department = editor.getByLabel('Departamento');
  await expect(department).toHaveValue(sales.id);
  await expect(department.locator('option')).toHaveText(['Toda a empresa', 'Comercial']);
  const deal = unique('Venda ACME');
  await editor.getByLabel('Título do contrato').fill(deal);
  await shot(editor, 'dep-2-novo-contrato');
  await editor.getByRole('button', { name: 'Continuar' }).click();
  await expect(editor.getByLabel('Nome do contratante')).toBeVisible();

  // 4. Na lista, o Editor vê o dele e o de toda a empresa, mas não o do RH.
  await editor.goto('/contracts.html');
  await expect(editor.getByRole('link', { name: deal })).toBeVisible();
  await expect(editor.getByRole('link', { name: office })).toBeVisible();
  await expect(editor.getByRole('link', { name: hiring })).toHaveCount(0);
  await shot(editor, 'dep-3-lista-editor');

  // 5. O Admin filtra pelo RH e passa o contrato para o Comercial, em massa.
  await page.goto(`/contracts.html?department=${hr.id}`);
  await expect(page.getByRole('link', { name: hiring })).toBeVisible();
  await expect(page.getByRole('link', { name: office })).toHaveCount(0);
  await page.getByRole('checkbox', { name: 'Selecionar os contratos desta página' }).check();
  await page.getByRole('button', { name: 'Departamento' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Departamento').selectOption({ label: 'Comercial' });
  await dialog.getByRole('button', { name: 'Aplicar' }).click();
  await expect(page.getByText('1 contrato passou para Comercial.')).toBeVisible();

  // 6. Agora o Editor vê; no detalhe, o departamento e a troca na linha do tempo.
  await editor.goto('/contracts.html');
  // Rascunho abre o assistente: o detalhe fica em contract.html.
  const href = await editor.getByRole('link', { name: hiring }).getAttribute('href');
  await editor.goto(`/contract.html?id=${new URLSearchParams(href.split('?')[1]).get('id')}`);
  await expect(editor.locator('[data-facts]')).toContainText('Comercial');
  await expect(editor.locator('[data-timeline]')).toContainText('RH → Comercial');
  await shot(editor, 'dep-4-detalhe');
  await context.close();
});
