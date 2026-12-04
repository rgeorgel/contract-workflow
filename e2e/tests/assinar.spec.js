import { expect, test } from '@playwright/test';
import { FAKE_PROVIDER_HINT, fakeProviderEnabled, signUp, unique } from './helpers.js';

/** POST/PUT pela sessão da página, com o token antiforgery, como o api.js faz. */
async function apiWrite(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(`/api/v1${path}`, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}`).toBeTruthy();
  return res.status() === 204 ? null : res.json();
}

/** Contrato enviado em que quem está logado assina junto com alguém de fora. */
async function sentWithMe(page, templateId, title, myEmail, expiresAt) {
  const c = await apiWrite(page, 'POST', '/contracts', { templateId, title });
  await apiWrite(page, 'PUT', `/contracts/${c.id}`, { title, variableValues: { 'cliente.nome': 'Marina Costa' }, signingMode: 'Parallel', expiresAt });
  await apiWrite(page, 'POST', `/contracts/${c.id}/signers`, { name: 'Marina Costa', email: 'marina@e2e.test', deliveryMethod: 'Email', role: 'Contratante' });
  await apiWrite(page, 'POST', `/contracts/${c.id}/signers`, { name: 'Ana Teste', email: myEmail, deliveryMethod: 'Email', role: 'Contratada' });
  await apiWrite(page, 'POST', `/contracts/${c.id}/send`);
  return c.id;
}

test('para eu assinar: a empresa assina os seus contratos numa fila só', async ({ page, request }) => {
  test.skip(!(await fakeProviderEnabled(request)), FAKE_PROVIDER_HINT);
  const account = await signUp(page, request);
  const id = unique('Ass');

  const name = `${id} Prestação de serviços`;
  const t = await apiWrite(page, 'POST', '/templates', { name });
  await apiWrite(page, 'PUT', `/templates/${t.id}`, {
    name, bodyHtml: '<h1>Prestação de serviços</h1><p>Cliente: {{cliente.nome}}.</p>',
    variables: [{ key: 'cliente.nome', label: 'Nome do cliente', type: 'Text', required: true }], defaultSignerRoles: [],
  });
  await apiWrite(page, 'POST', `/templates/${t.id}/publish`);

  const soon = new Date(Date.now() + 5 * 86_400_000).toISOString().slice(0, 10);
  const first = await sentWithMe(page, t.id, `${id} Contrato com prazo`, account.email.toUpperCase(), soon);
  const second = await sentWithMe(page, t.id, `${id} Contrato sem prazo`, account.email);
  // Os links saem pela outbox: espera os dois ficarem prontos para assinar.
  await expect.poll(async () => {
    const q = await (await page.request.get('/api/v1/contracts/to-sign')).json();
    return q.items.filter((i) => i.canSimulate).length;
  }, { timeout: 20_000 }).toBe(2);

  // O painel e o menu mostram o que espera a assinatura.
  await page.goto('/dashboard.html');
  await expect(page.getByRole('heading', { name: 'Aguardando a sua assinatura' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Para assinar (2)' }).first()).toBeVisible();

  // A tela do contrato avisa e leva para a fila, já nele.
  await page.goto(`/contract.html?id=${second}`);
  await expect(page.getByText('Você é signatário deste contrato e já pode assinar.')).toBeVisible();
  await page.getByRole('link', { name: 'Assinar agora' }).click();
  await expect(page).toHaveURL(/to-sign\.html\?contract=/);
  await expect(page.locator('[data-current-title]')).toHaveText(`${id} Contrato sem prazo`);
  await expect(page.frameLocator('.doc-preview__frame').getByText('Cliente: Marina Costa.')).toBeVisible();

  // Assina este; a fila passa sozinha para o outro.
  await page.getByRole('button', { name: 'Assinar (simulado)' }).click();
  await expect(page.getByText(/Contrato nº \d+ assinado\./)).toBeVisible();
  await expect(page.locator('[data-current-title]')).toHaveText(`${id} Contrato com prazo`);
  await expect(page.locator('.sign-queue__items').first().getByRole('button')).toHaveCount(1);
  await expect(page.getByRole('link', { name: 'Para assinar (1)' }).first()).toBeVisible(); // o menu acompanha

  await page.getByRole('button', { name: 'Assinar (simulado)' }).click();
  await expect(page.getByRole('heading', { name: 'Nada para assinar' })).toBeVisible();
  await expect(page.locator('[data-lead]')).toHaveText('Tudo assinado.');

  // A assinatura ficou registrada no contrato como a da pessoa, e o banner sumiu.
  await page.goto(`/contract.html?id=${first}`);
  await expect(page.locator('[data-signers]')).toContainText('Ana Teste');
  await expect(page.getByText('Você é signatário deste contrato e já pode assinar.')).toHaveCount(0);
  const contract = await (await page.request.get(`/api/v1/contracts/${first}`)).json();
  expect(contract.signers.find((s) => s.name === 'Ana Teste').status).toBe('Signed');
});

test('para eu assinar: o menu mostra a fila mesmo sem nada pendente', async ({ page, request }) => {
  const account = await signUp(page, request);

  // Sem número: o link existe só para a pessoa saber onde fica a fila.
  const link = page.locator('.app-nav__links').getByRole('link', { name: 'Para assinar', exact: true });
  await expect(link).toBeVisible();
  await link.click();
  await expect(page).toHaveURL(/to-sign\.html/);
  await expect(page.getByRole('heading', { name: 'Nada para assinar' })).toBeVisible();
  await expect(page.locator('[data-my-email]')).toHaveText(account.email);
  await expect(link).toHaveAttribute('aria-current', 'page');
});
