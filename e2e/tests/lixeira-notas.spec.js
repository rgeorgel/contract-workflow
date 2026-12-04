import { expect, test } from '@playwright/test';
import { signUp, unique } from './helpers.js';

/** POST/PUT pela sessão da página, com o token antiforgery, como o api.js faz. */
async function apiWrite(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(`/api/v1${path}`, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}`).toBeTruthy();
  return res.json();
}

async function draft(page, title) {
  const name = unique('Servicos');
  const t = await apiWrite(page, 'POST', '/templates', { name });
  await apiWrite(page, 'PUT', `/templates/${t.id}`, {
    name,
    bodyHtml: '<p>Prestação de serviços para {{cliente.nome}}.</p>',
    variables: [{ key: 'cliente.nome', label: 'Nome do cliente', type: 'Text', required: true }],
    defaultSignerRoles: [{ role: 'Cliente', action: 'Sign', order: 1 }],
  });
  await apiWrite(page, 'POST', `/templates/${t.id}/publish`);
  return apiWrite(page, 'POST', '/contracts', { templateId: t.id, title });
}

test('notas internas: menção com @ pelo autocompletar, destaque e apagar', async ({ page, request }) => {
  await signUp(page, request);
  const contract = await draft(page, 'Contrato com notas');
  await page.goto(`/contract.html?id=${contract.id}`);

  const notes = page.getByRole('region', { name: 'Notas internas' });
  const box = notes.getByRole('textbox', { name: 'Nova nota interna' });
  await box.fill('Confere o valor, ');
  await box.pressSequentially('@an');
  const option = page.getByRole('option', { name: 'Ana Teste' });
  await expect(option).toBeVisible();
  await box.press('Enter');
  await expect(box).toHaveValue('Confere o valor, @Ana Teste ');
  await box.pressSequentially('por favor?');

  // Vazia não vai.
  await notes.getByRole('button', { name: 'Adicionar nota' }).click();
  const note = notes.getByRole('listitem').filter({ hasText: 'Confere o valor' });
  await expect(note).toBeVisible();
  await expect(note.locator('.mention')).toHaveText('@Ana Teste');
  await expect(box).toHaveValue('');
  await notes.getByRole('button', { name: 'Adicionar nota' }).click();
  await expect(notes.getByText('Escreva a nota.')).toBeVisible();

  // Continua lá depois de recarregar, e quem escreveu pode apagar.
  await page.reload();
  await expect(note).toBeVisible();
  await note.getByRole('button', { name: 'Apagar nota' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Apagar' }).click();
  await expect(note).toHaveCount(0);
});

test('lixeira: excluir, restaurar e apagar de vez com o número', async ({ page, request }) => {
  await signUp(page, request);
  const title = unique('Contrato da lixeira');
  const contract = await draft(page, title);

  await page.goto(`/contract.html?id=${contract.id}`);
  await page.getByRole('button', { name: 'Excluir' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText('fica na lixeira por 30 dias')).toBeVisible();
  await dialog.getByRole('button', { name: 'Mover para a lixeira' }).click();
  await expect(page).toHaveURL(/contracts\.html/);
  await expect(page.getByRole('link', { name: title })).toHaveCount(0);

  // Na lixeira, com o prazo para ser apagado de vez; restaurar devolve à lista.
  await page.getByRole('link', { name: 'Lixeira' }).first().click();
  const row = page.getByRole('row').filter({ hasText: title });
  await expect(row).toContainText('em 30 dias');
  await row.getByRole('button', { name: 'Restaurar' }).click();
  await expect(page.getByRole('heading', { name: 'A lixeira está vazia' })).toBeVisible();
  await page.goto(`/contract.html?id=${contract.id}`);
  await expect(page.getByText('Restaurado da lixeira')).toBeVisible();

  // De novo para a lixeira e, agora, apagado de vez: só com o número certo.
  await page.getByRole('button', { name: 'Excluir' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Mover para a lixeira' }).click();
  await expect(page).toHaveURL(/contracts\.html/);
  await page.goto('/trash.html');
  await page.getByRole('row').filter({ hasText: title }).getByRole('button', { name: 'Apagar de vez' }).click();
  const confirm = page.getByRole('dialog');
  const submit = confirm.getByRole('button', { name: 'Apagar de vez' });
  await confirm.getByLabel(/Digite \d+ para confirmar/).fill(String(contract.number + 1));
  await expect(submit).toBeDisabled();
  await confirm.getByLabel(/Digite \d+ para confirmar/).fill(String(contract.number));
  await submit.click();
  await expect(page.getByRole('heading', { name: 'A lixeira está vazia' })).toBeVisible();
  await page.goto(`/contract.html?id=${contract.id}`);
  await expect(page.getByText('Contrato não encontrado')).toBeVisible();
});
