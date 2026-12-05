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

test('ações em massa: selecionar, exportar planilha e mandar vários rascunhos para a lixeira', async ({ page, request }) => {
  await signUp(page, request);
  const t = await template(page);
  const prefix = unique('Lote');
  for (const n of [1, 2, 3]) await apiWrite(page, 'POST', '/contracts', { templateId: t.id, title: `${prefix} ${n}` });

  await page.goto('/contracts.html');
  const rows = page.getByRole('row').filter({ hasText: prefix });
  await expect(rows).toHaveCount(3);
  const bar = page.getByRole('group', { name: 'Ações com os contratos selecionados' });
  await expect(bar).toBeHidden();

  // Um a um, e depois a página toda pelo cabeçalho.
  await page.getByRole('checkbox', { name: /Selecionar o contrato nº/ }).first().check();
  await expect(page.getByText('1 contrato selecionado')).toBeVisible();
  await page.getByRole('checkbox', { name: 'Selecionar os contratos desta página' }).check();
  await expect(page.getByText('3 contratos selecionados')).toBeVisible();

  // Planilha: baixa um .csv com os três.
  const downloadPromise = page.waitForEvent('download');
  await bar.getByRole('button', { name: 'Exportar planilha' }).click();
  const file = await downloadPromise;
  expect(file.suggestedFilename()).toMatch(/^contratos-\d{4}-\d{2}-\d{2}\.csv$/);
  const csv = await (await file.createReadStream()).toArray();
  const text = Buffer.concat(csv).toString('utf8');
  for (const n of [1, 2, 3]) expect(text).toContain(`${prefix} ${n}`);

  // PDFs: rascunho ainda não tem; o aviso explica.
  await bar.getByRole('button', { name: 'Baixar PDFs' }).click();
  await expect(page.getByText('Nenhum dos contratos escolhidos tem PDF ainda')).toBeVisible();

  // Lixeira: confirma e os três saem da lista.
  await bar.getByRole('button', { name: 'Mover para a lixeira' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('heading', { name: 'Mover 3 contratos para a lixeira?' })).toBeVisible();
  await dialog.getByRole('button', { name: 'Mover para a lixeira' }).click();
  await expect(page.getByText('3 contratos foram para a lixeira.')).toBeVisible();
  await expect(rows).toHaveCount(0);
  await expect(bar).toBeHidden();

  await page.goto('/trash.html');
  await expect(page.getByRole('row').filter({ hasText: prefix })).toHaveCount(3);
});

test('busca rápida: Ctrl+K encontra o contrato e abre', async ({ page, request }) => {
  await signUp(page, request);
  const t = await template(page);
  const title = unique('Contrato da busca');
  const contract = await apiWrite(page, 'POST', '/contracts', { templateId: t.id, title });

  await page.goto('/dashboard.html');
  await expect(page.getByRole('button', { name: /Buscar/ })).toBeVisible();
  await page.keyboard.press('ControlOrMeta+k');
  const search = page.getByRole('combobox', { name: 'Buscar' });
  await expect(search).toBeFocused();

  // Sem texto: as páginas. Com texto: o contrato, e Enter abre o primeiro resultado.
  await expect(page.getByRole('option', { name: /Contatos/ })).toBeVisible();
  await search.fill(title);
  await expect(page.getByRole('option', { name: new RegExp(title) })).toBeVisible();
  await search.press('Enter');
  await expect(page).toHaveURL(new RegExp(`id=${contract.id}`));

  // Esc fecha, mesmo com texto no campo.
  await page.keyboard.press('ControlOrMeta+k');
  await search.fill('abc');
  await page.keyboard.press('Escape');
  await expect(search).toBeHidden();
});
