import { expect, test } from '@playwright/test';
import { FAKE_PROVIDER_HINT, fakeProviderEnabled, makePdf, signUp, unique } from './helpers.js';

const file = (name, ...texts) => ({ name, mimeType: 'application/pdf', buffer: makePdf(...texts) });

/** A página foi mesmo desenhada: há pontos escuros (o texto) na folha branca. */
async function expectDrawn(canvas) {
  await canvas.scrollIntoViewIfNeeded();
  await expect(canvas).toHaveAttribute('data-drawn', 'true');
  const dark = await canvas.evaluate((c) => {
    const { data } = c.getContext('2d').getImageData(0, 0, c.width, c.height);
    let count = 0;
    for (let i = 0; i < data.length; i += 4) if (data[i] < 100 && data[i + 3] > 0) count++;
    return count;
  });
  expect(dark).toBeGreaterThan(50);
}

async function addSigner(page, name, email) {
  await page.getByRole('button', { name: 'Adicionar signatário' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Nome completo').fill(name);
  await dialog.getByRole('textbox', { name: 'E-mail' }).fill(email);
  await dialog.getByRole('button', { name: 'Adicionar' }).click();
  await expect(dialog).toHaveCount(0);
}

test('PDF pronto: envia o arquivo, marca onde cada um assina e manda para assinatura', async ({ page, request }) => {
  test.skip(!(await fakeProviderEnabled(request)), FAKE_PROVIDER_HINT);
  const problems = [];
  // O iframe da prévia de templates não roda script (sandbox), e o próprio Playwright esbarra nisso.
  page.on('console', (m) => { if (m.type() === 'error' && !/about:blank.*sandboxed/.test(m.text())) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(e.message));
  const account = await signUp(page, request);
  const title = unique('Fornecimento');
  problems.length = 0;

  // 1. Escolhe o arquivo: o título vem do nome dele.
  await page.goto('/contract-new.html');
  await page.getByRole('button', { name: 'Enviar um PDF' }).click();
  await expect(page.getByRole('button', { name: 'Continuar' })).toBeDisabled();
  const input = page.locator('[data-pdf-input]');
  await input.setInputFiles({ name: 'foto.png', mimeType: 'image/png', buffer: Buffer.from('x') });
  await expect(page.getByText('Escolha um arquivo PDF.')).toBeVisible();
  await input.setInputFiles(file('Contrato_do_fornecedor.pdf', 'Primeira versao'));
  await expect(page.getByLabel('Título do contrato')).toHaveValue('Contrato do fornecedor');
  await page.getByLabel('Título do contrato').fill(title);
  await page.getByRole('button', { name: 'Continuar' }).click();

  // 2. Vai direto para os signatários, sem a etapa Dados. O arquivo pode ser trocado.
  // Folga: num storage recém-criado, a primeira gravação demora.
  await expect(page.getByRole('heading', { name: 'Quem vai assinar' })).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('.stepper li:visible')).toHaveText([/Documento/, /Signatários/, /Lugar da assinatura/, /Revis/]);
  const bar = page.locator('[data-pdf-bar]');
  await expect(bar).toContainText('Contrato_do_fornecedor.pdf');
  await expect(bar).not.toContainText('null');
  await bar.locator('input[type=file]').setInputFiles(file('final.pdf', 'Clausulas', 'Assinaturas'));
  await expect(bar).toContainText('final.pdf · 2 páginas');
  await addSigner(page, 'Marina Costa', 'marina@e2e.test');
  await addSigner(page, 'Ana Teste', account.email);
  await page.getByRole('button', { name: 'Continuar' }).last().click();

  // 3. Clica na página para pôr a assinatura; arrasta; usa o teclado.
  const editor = page.locator('.places');
  await expectDrawn(editor.locator('canvas').nth(1));
  const sheet = editor.locator('.pdf-view__sheet').nth(1);
  await expect(editor.getByRole('radio', { name: /Marina Costa/ })).toBeChecked();
  const box = await sheet.boundingBox();
  await sheet.click({ position: { x: box.width * 0.3, y: box.height * 0.5 } });
  const marina = sheet.getByRole('group', { name: /Assinatura de Marina Costa/ });
  await expect(marina).toBeVisible();
  const before = await marina.boundingBox();
  await page.mouse.move(before.x + 20, before.y + 20);
  await page.mouse.down();
  await page.mouse.move(before.x + 80, before.y + 70, { steps: 4 });
  await page.mouse.up();
  const after = await marina.boundingBox();
  expect(Math.round(after.x - before.x)).toBe(60);
  expect(Math.round(after.y - before.y)).toBe(50);
  await expect(marina).toHaveCount(1); // arrastar não cria outro

  await editor.getByText('Ana Teste').first().click();
  await editor.getByRole('button', { name: '+ Assinatura de Ana Teste' }).last().click();
  const ana = sheet.getByRole('group', { name: /Assinatura de Ana Teste/ });
  await expect(ana).toBeFocused();
  await page.keyboard.press('Shift+ArrowRight');
  await expect(editor.getByText('Todos têm um lugar para assinar.')).toBeVisible();
  await page.keyboard.press('Delete');
  await expect(ana).toHaveCount(0);
  await expect(editor.getByText(/página de auditoria: Ana Teste/)).toBeVisible();
  await editor.getByRole('button', { name: '+ Assinatura de Ana Teste' }).last().click();
  await editor.getByLabel(/Pedir rubrica/).check();
  await page.locator('[data-save-places="4"]').click();

  // 4. A revisão mostra o PDF com os lugares, e nada de "Dados".
  const review = page.locator('.review');
  await expect(review.getByRole('heading', { name: 'Dados', exact: true })).toHaveCount(0);
  await expect(review.locator('[data-review-template]')).toHaveText('final.pdf');
  await expect(review.locator('.pdf-view__sheet').nth(1).locator('.sign-place')).toHaveCount(2);
  await expectDrawn(review.locator('canvas').first());

  // Volta e recarrega: os lugares ficaram salvos.
  const id = new URL(page.url()).searchParams.get('id');
  const saved = (await (await page.request.get(`/api/v1/contracts/${id}`)).json()).pdf;
  expect(saved.initialsOnEveryPage).toBe(true);
  expect(saved.signaturePlaces.map((p) => p.page)).toEqual([2, 2]);
  await page.goto(`/contract-new.html?id=${id}&step=5`);
  await expect(page.locator('.places .sign-place')).toHaveCount(2);
  await page.locator('[data-save-places="4"]').click();

  await page.getByRole('button', { name: 'Enviar para assinatura' }).click();
  await page.getByRole('dialog').getByRole('button', { name: /Enviar/ }).click();
  await expect(page).toHaveURL(/contract\.html/);
  await expect(page.getByText('com o PDF Contrato_do_fornecedor.pdf')).toBeVisible();
  await expect(page.getByText('PDF trocado')).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Dados do contrato' })).toBeHidden();

  // Quem é da empresa vê o mesmo PDF na fila e assina.
  await expect.poll(async () => (await (await page.request.get('/api/v1/contracts/to-sign')).json()).items.filter((i) => i.canSimulate).length,
    { timeout: 20_000 }).toBe(1);
  await page.goto('/to-sign.html');
  await expectDrawn(page.locator('[data-current-doc] canvas').first());
  await page.getByRole('button', { name: 'Assinar (simulado)' }).click();
  await expect(page.getByText(/Contrato nº \d+ assinado\./)).toBeVisible();

  expect(problems).toEqual([]);
});

test('PDF pronto: arquivo ilegível é recusado com explicação, e dá para voltar ao template', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/contract-new.html');
  await page.getByRole('button', { name: 'Enviar um PDF' }).click();
  await page.locator('[data-pdf-input]').setInputFiles({ name: 'estragado.pdf', mimeType: 'application/pdf', buffer: Buffer.from('%PDF-1.7 nada') });
  await page.getByRole('button', { name: 'Continuar' }).click();
  await expect(page.getByText(/Não foi possível ler o PDF/)).toBeVisible();
  await page.getByRole('button', { name: 'Usar um template' }).click();
  await expect(page.locator('[data-source-pdf]')).toBeHidden();
  await expect(page.getByLabel('Título do contrato')).toHaveValue('');
});

test('PDF pronto: o editor cabe no celular', async ({ page, request }) => {
  await signUp(page, request);
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/contract-new.html');
  await page.getByRole('button', { name: 'Enviar um PDF' }).click();
  await page.locator('[data-pdf-input]').setInputFiles(file('celular.pdf', 'Contrato'));
  await page.getByRole('button', { name: 'Continuar' }).click();
  await addSigner(page, 'Marina Costa', 'marina@e2e.test');
  await page.getByRole('button', { name: 'Continuar' }).last().click();
  await expectDrawn(page.locator('.places canvas').first());
  await page.locator('.places .pdf-view__sheet').click({ position: { x: 100, y: 200 } });
  await expect(page.locator('.places .sign-place')).toHaveCount(1);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
});
