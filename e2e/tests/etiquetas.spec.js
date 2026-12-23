import { expect, test } from '@playwright/test';
import { signUp, unique } from './helpers.js';

/** POST/PUT pela sessão da página, com o token antiforgery, como o api.js faz. */
async function apiWrite(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(`/api/v1${path}`, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}`).toBeTruthy();
  return res.json();
}

async function template(page) {
  const name = unique('Servicos');
  const t = await apiWrite(page, 'POST', '/templates', { name });
  await apiWrite(page, 'PUT', `/templates/${t.id}`, {
    name,
    bodyHtml: '<p>Prestação de serviços para {{cliente.nome}}.</p>',
    variables: [{ key: 'cliente.nome', label: 'Nome do cliente', type: 'Text', required: true }],
    defaultSignerRoles: [{ role: 'Cliente', action: 'Sign', order: 1 }],
  });
  await apiWrite(page, 'POST', `/templates/${t.id}/publish`);
  return t;
}

test('etiquetas e campos: cadastrar o campo, organizar o contrato, filtrar e etiquetar em massa', async ({ page, request }) => {
  await signUp(page, request);
  const t = await template(page);
  const prefix = unique('Org');
  const [first] = await Promise.all([1, 2, 3].map((n) => apiWrite(page, 'POST', '/contracts', { templateId: t.id, title: `${prefix} ${n}` })));

  // O Admin cadastra o campo de lista de opções.
  await page.goto('/labels.html');
  await expect(page.getByText('Nenhum campo ainda')).toBeVisible();
  await page.getByRole('button', { name: 'Novo campo' }).click();
  const fieldDialog = page.getByRole('dialog');
  await fieldDialog.getByLabel('Nome').fill('Filial');
  await fieldDialog.getByLabel('Tipo').selectOption('Choice');
  await fieldDialog.getByLabel('Opções').fill('Centro\nZona Sul');
  await fieldDialog.getByRole('button', { name: 'Criar campo' }).click();
  await expect(page.getByRole('row').filter({ hasText: 'Filial' })).toContainText('Lista de opções');
  await expect(page.getByRole('row').filter({ hasText: 'Filial' })).toContainText('filial');

  // Na tela do contrato: etiquetas pelo teclado e o campo.
  await page.goto(`/contract.html?id=${first.id}`);
  const panel = page.getByRole('region', { name: 'Etiquetas e campos' });
  await panel.getByRole('button', { name: 'Adicionar' }).click();
  const dialog = page.getByRole('dialog', { name: 'Etiquetas e campos' });
  const tagBox = dialog.getByLabel('Etiquetas');
  await tagBox.fill('VIP');
  await tagBox.press('Enter');
  await tagBox.fill('Renovação');
  await tagBox.press('Enter');
  await expect(dialog.getByRole('button', { name: 'Tirar a etiqueta VIP' })).toBeVisible();
  await dialog.getByLabel('Filial').selectOption('Centro');
  await dialog.getByRole('button', { name: 'Salvar' }).click();
  await expect(page.getByText('Etiquetas e campos salvos.')).toBeVisible();
  await expect(panel.getByRole('link', { name: 'VIP' })).toBeVisible();
  await expect(panel.getByRole('link', { name: 'Renovação' })).toBeVisible();
  await expect(panel).toContainText('Centro');
  await expect(page.locator('[data-timeline]')).toContainText('Etiquetas e campos alterados');

  // Na lista: os outros dois ganham a etiqueta em massa.
  await page.goto('/contracts.html');
  const rows = page.getByRole('row').filter({ hasText: prefix });
  await expect(rows).toHaveCount(3);
  await expect(rows.filter({ hasText: `${prefix} 1` }).getByRole('button', { name: 'VIP' })).toBeVisible();
  await rows.filter({ hasText: `${prefix} 2` }).getByRole('checkbox').check();
  await rows.filter({ hasText: `${prefix} 3` }).getByRole('checkbox').check();
  await page.getByRole('group', { name: 'Ações com os contratos selecionados' }).getByRole('button', { name: 'Etiquetar' }).click();
  const bulk = page.getByRole('dialog');
  await bulk.getByLabel('Etiqueta', { exact: true }).fill('vip');
  await bulk.getByRole('button', { name: 'Aplicar' }).click();
  await expect(page.getByText(/Etiqueta posta em 2 contratos/)).toBeVisible();
  await expect(bulk).toHaveCount(0); // o aviso aparece antes de a janela sair, e ela também tem um campo "Etiqueta"

  // Filtros: etiqueta (a grafia que já existia) e o campo.
  await page.getByLabel('Etiqueta').selectOption('VIP');
  await expect(rows).toHaveCount(3);
  await expect(page).toHaveURL(/tag=VIP/);
  await page.getByLabel('Filial').selectOption('Centro');
  await expect(rows).toHaveCount(1);
  await expect(page).toHaveURL(/f\.filial=Centro/);
  // O link com os filtros abre a mesma lista.
  await page.reload();
  await expect(rows).toHaveCount(1);
  // Etiqueta vinda de um link: o filtro vale desde a primeira busca e fica na URL.
  await page.goto(`/contracts.html?tag=${encodeURIComponent('renovação')}`);
  await expect(rows).toHaveCount(1);
  await expect(page.getByLabel('Etiqueta')).toHaveValue('Renovação');
  await expect(page).toHaveURL(/tag=/);

  // Renomear a etiqueta muda todos os contratos.
  await page.goto('/labels.html');
  const tagRow = page.getByRole('row').filter({ hasText: 'VIP' });
  await expect(tagRow).toContainText('3 contratos');
  await tagRow.getByRole('button', { name: 'Renomear' }).click();
  await page.getByRole('dialog').getByLabel('Nome novo').fill('Cliente VIP');
  await page.getByRole('dialog').getByRole('button', { name: 'Renomear' }).click();
  await expect(page.getByText('Etiqueta renomeada para Cliente VIP em 3 contratos.')).toBeVisible();
  await page.getByRole('link', { name: '3 contratos' }).click();
  await expect(page.getByRole('row').filter({ hasText: prefix })).toHaveCount(3);
});
