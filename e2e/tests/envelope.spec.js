import { expect, test } from '@playwright/test';
import { FAKE_PROVIDER_HINT, fakeProviderEnabled, signUp, unique } from './helpers.js';

/** POST/PUT pela sessão da página, com o token antiforgery, como o api.js faz. */
async function apiWrite(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(`/api/v1${path}`, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}`).toBeTruthy();
  return res.json();
}

async function publishTemplate(page, name, bodyHtml, variables) {
  const t = await apiWrite(page, 'POST', '/templates', { name });
  await apiWrite(page, 'PUT', `/templates/${t.id}`, { name, bodyHtml, variables, defaultSignerRoles: [] });
  await apiWrite(page, 'POST', `/templates/${t.id}/publish`);
}

const nome = { key: 'colaborador.nome', label: 'Nome do colaborador', type: 'Text', required: true };

test('envelope: vários documentos, dados em comum uma vez, um link e um PDF', async ({ page, request }) => {
  test.skip(!(await fakeProviderEnabled(request)), FAKE_PROVIDER_HINT);
  await signUp(page, request);
  const id = unique('Adm');
  const trabalho = `${id} Contrato de trabalho`;
  const lgpd = `${id} Termo LGPD`;
  const imagem = `${id} Uso de imagem`;
  await publishTemplate(page, trabalho, '<h1>Contrato de trabalho</h1><p>{{colaborador.nome}}, salário {{salario}}.</p>',
    [nome, { key: 'salario', label: 'Salário', type: 'Money', required: true }]);
  await publishTemplate(page, lgpd, '<h1>Termo LGPD</h1><p>Eu, {{colaborador.nome}}, autorizo. Foro: {{foro}}.</p>',
    [nome, { key: 'foro', label: 'Cidade do foro', type: 'Text', required: true }]);
  await publishTemplate(page, imagem, '<h1>Uso de imagem</h1><p>{{colaborador.nome}} autoriza o uso de imagem.</p>', [nome]);

  // 1. Escolhe dois modelos: viram um envelope, na ordem do clique.
  await page.goto('/contract-new.html');
  await page.getByRole('checkbox', { name: new RegExp(trabalho) }).click();
  await page.getByRole('checkbox', { name: new RegExp(lgpd) }).click();
  const envelope = page.locator('[data-envelope]');
  await expect(envelope.getByText('Envelope com 2 documentos')).toBeVisible();
  await expect(envelope.getByRole('listitem')).toHaveText([new RegExp(trabalho), new RegExp(lgpd)]);
  await expect(page.getByLabel('Título do contrato')).toHaveValue(trabalho);
  await page.getByLabel('Título do contrato').fill(`${id} Admissão Marina`);
  await page.getByRole('button', { name: 'Continuar' }).click();

  // 2. O nome em comum aparece uma vez só. Adiciona e tira um terceiro documento no rascunho.
  await expect(page.getByLabel(/Nome do colaborador/)).toHaveCount(1);
  await page.getByLabel(/Nome do colaborador/).fill('Marina Costa');
  await page.getByRole('button', { name: '+ Documento' }).click();
  await page.getByRole('dialog').getByRole('button', { name: new RegExp(imagem) }).click();
  await expect(page.locator('[data-documents]')).toContainText(`3. ${imagem}`);
  await expect(page.getByLabel(/Nome do colaborador/)).toHaveValue('Marina Costa'); // o que foi digitado fica
  await page.getByRole('button', { name: `Tirar ${imagem} do envelope` }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Tirar' }).click();
  await expect(page.locator('[data-documents]')).not.toContainText(imagem);

  await page.getByLabel(/Salário/).fill('3.200,00');
  await page.getByLabel(/Cidade do foro/).fill('Curitiba');
  await page.getByRole('button', { name: 'Salvar e continuar' }).click();

  // 3. Um signatário recebe tudo num link.
  await page.getByRole('button', { name: 'Adicionar signatário' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Nome completo').fill('Marina Costa');
  await dialog.getByRole('textbox', { name: 'E-mail' }).fill('marina@e2e.test');
  await dialog.getByRole('button', { name: 'Adicionar' }).click();
  await page.getByRole('button', { name: 'Revisar' }).click();

  // 4. Revisão lista os documentos; o envio avisa que vão juntos.
  await expect(page.getByText('Documentos (2)')).toBeVisible();
  await expect(page.locator('[data-review-template] li')).toHaveText([`${trabalho} · v1`, `${lgpd} · v1`]);
  await page.getByRole('button', { name: 'Enviar para assinatura' }).click();
  await expect(page.getByRole('dialog')).toContainText('com os 2 documentos num só');
  await page.getByRole('dialog').getByRole('button', { name: 'Enviar' }).click();
  await expect(page).toHaveURL(/contract\.html\?id=/);
  await expect(page.getByText('Documentos (2)')).toBeVisible();

  // Um PDF só, gerado no envio.
  const pdf = await page.request.get(page.url().replace('/contract.html?id=', '/api/v1/contracts/') + '/document');
  expect(pdf.headers()['content-type']).toBe('application/pdf');

  // Assina uma vez e o envelope inteiro fica concluído.
  await expect.poll(async () => {
    await page.reload();
    // A página monta o conteúdo depois do load: espera o status antes de contar.
    await expect(page.locator('[data-status] .badge')).toHaveText('Enviado');
    return page.getByText('Simular (provedor fake):').count();
  }, { timeout: 30_000 }).toBeGreaterThan(0);
  await page.getByRole('button', { name: 'Assinar', exact: true }).click();
  await expect(page.locator('[data-status] .badge')).toHaveText('Concluído');

  // Na lista, o contrato aparece com o principal + 1.
  await page.goto('/contracts.html');
  await expect(page.getByText(`${trabalho} + 1`)).toBeVisible();
});
