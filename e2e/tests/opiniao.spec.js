import { test, expect } from '@playwright/test';
import { signUp } from './helpers.js';

test('"Sugerir melhoria" no menu manda a sugestão com a tela em que a pessoa estava', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/contracts.html?q=joao');

  await page.getByRole('button', { name: 'Sugerir melhoria' }).click();
  const dialog = page.getByRole('dialog', { name: 'Sugerir melhoria' });
  await expect(dialog).toBeVisible();

  // Curta demais: avisa sem mandar.
  await dialog.getByLabel('O que podemos melhorar ou acrescentar?').fill('oi');
  await dialog.getByRole('button', { name: 'Enviar sugestão' }).click();
  await expect(dialog.getByText('Conte um pouco mais sobre a sua ideia.')).toBeVisible();

  await dialog.getByLabel('O que podemos melhorar ou acrescentar?').fill('Queria salvar os filtros da lista de contratos.');
  const sent = page.waitForRequest((r) => r.url().endsWith('/api/v1/feedback/suggestions') && r.method() === 'POST');
  await dialog.getByRole('button', { name: 'Enviar sugestão' }).click();
  expect((await sent).postDataJSON()).toEqual({ text: 'Queria salvar os filtros da lista de contratos.', page: '/contracts.html' });
  await expect(dialog).toBeHidden();
  await expect(page.getByText('Obrigado! Sua sugestão chegou para a equipe.')).toBeVisible();
});

test('conta nova não vê a pesquisa de satisfação; a busca rápida conta o uso', async ({ page, request }) => {
  await signUp(page, request);
  const nps = page.waitForResponse((r) => r.url().endsWith('/api/v1/feedback/nps'));
  await page.goto('/dashboard.html');
  expect(await (await nps).json()).toEqual({ ask: false });
  await expect(page.getByRole('radiogroup', { name: /quanto você recomendaria/ })).toHaveCount(0);

  const usage = page.waitForRequest((r) => r.url().endsWith('/api/v1/usage'));
  await page.keyboard.press('ControlOrMeta+k');
  expect((await usage).postDataJSON()).toEqual({ feature: 'ui.quick_search' });
});
