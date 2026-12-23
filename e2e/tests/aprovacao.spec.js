import { expect, test } from '@playwright/test';
import { linkFromEmail, signUp, unique } from './helpers.js';

// Opcional: SHOTS_DIR=/caminho salva prints das telas, para revisão visual.
const shot = async (page, name) => {
  if (process.env.SHOTS_DIR) await page.screenshot({ path: `${process.env.SHOTS_DIR}/${name}.png`, fullPage: true });
};

async function post(page, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.post(path, { data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${path}: ${res.status()}`).toBeTruthy();
  return res.json().catch(() => null);
}

/** Template publicado pela API (o editor de templates tem o próprio teste). */
async function publishTemplate(page, name) {
  const created = await post(page, '/api/v1/templates', { name });
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const save = await page.request.put(`/api/v1/templates/${created.id}`, {
    headers: { 'X-CSRF-TOKEN': token },
    data: {
      name,
      bodyHtml: '<h1>Prestação de serviços</h1><p>Contratante: {{contratante}}.</p>',
      variables: [{ key: 'contratante', label: 'Nome do contratante', type: 'Text', required: true }],
      defaultSignerRoles: [],
    },
  });
  expect(save.ok()).toBeTruthy();
  await post(page, `/api/v1/templates/${created.id}/publish`);
}

/** Convida um Editor e aceita o convite numa sessão separada (outro navegador). */
async function inviteEditor(page, browser, request) {
  const email = `${unique('editor')}@e2e.test`;
  await post(page, '/api/v1/users/invite', { email, role: 'Editor' });
  const link = await linkFromEmail(request, email, '/invite.html');
  const context = await browser.newContext();
  const editor = await context.newPage();
  await editor.goto(link);
  await editor.getByLabel('Seu nome').fill('Edu Editor');
  await editor.getByLabel('Crie uma senha').fill('senha-e2e-123');
  await editor.getByRole('button', { name: 'Aceitar convite e entrar' }).click();
  await expect(editor).toHaveURL(/dashboard\.html/);
  return { editor, context };
}

test('Editor pede aprovação, o Admin devolve com comentário, aprova, e o Editor envia', async ({ page, browser, request }) => {
  await signUp(page, request);
  const templateName = unique('Serviços');
  const title = unique('Contrato de consultoria');
  await publishTemplate(page, templateName);
  const { editor, context } = await inviteEditor(page, browser, request);

  // 1. O Editor monta o contrato: no fim, o botão é "Enviar para aprovação".
  await editor.goto('/contract-new.html');
  await editor.getByRole('checkbox', { name: new RegExp(templateName) }).click();
  await editor.getByLabel('Título do contrato').fill(title);
  await editor.getByRole('button', { name: 'Continuar' }).click();
  await editor.getByLabel('Nome do contratante').fill('Café Aurora Ltda');
  await editor.getByRole('button', { name: 'Salvar e continuar' }).click();
  await editor.getByRole('button', { name: 'Adicionar signatário' }).click();
  const signer = editor.getByRole('dialog');
  await signer.getByLabel('Nome completo').fill('Marina Costa');
  await signer.getByRole('textbox', { name: 'E-mail' }).fill('marina@e2e.test');
  await signer.getByRole('button', { name: 'Adicionar' }).click();
  await editor.getByRole('button', { name: 'Revisar' }).click();
  await expect(editor.getByText('Este contrato passa por aprovação antes de ir para assinatura.')).toBeVisible();
  // Quem monta já vê o documento como vai sair, com os dados preenchidos.
  await expect(editor.frameLocator('.doc-preview__frame').getByText('Contratante: Café Aurora Ltda.')).toBeVisible();
  await shot(editor, '1-editor-revisar');
  await editor.getByRole('button', { name: 'Enviar para aprovação' }).click();
  await editor.getByRole('dialog').getByRole('button', { name: 'Enviar para aprovação' }).click();
  await expect(editor).toHaveURL(/contract\.html\?id=/);
  const editorStatus = editor.locator('[data-status] .badge');
  await expect(editorStatus).toHaveText('Em aprovação');
  await expect(editor.getByText('Aguardando: Admins.')).toBeVisible();
  const contractUrl = editor.url();

  // 2. O Admin vê no painel e devolve: o comentário é obrigatório.
  await page.goto('/dashboard.html');
  const awaiting = page.getByRole('region', { name: 'Aguardando sua aprovação' });
  await expect(awaiting.getByRole('link', { name: new RegExp(title) })).toBeVisible();
  await shot(page, '2-admin-painel');
  await awaiting.getByRole('link', { name: new RegExp(title) }).click();
  await expect(page.locator('[data-status] .badge')).toHaveText('Em aprovação');
  // Quem revisa lê o documento preenchido na própria tela, sem baixar nada.
  await expect(page.getByRole('region', { name: 'Documento' })
    .frameLocator('.doc-preview__frame').getByText('Contratante: Café Aurora Ltda.')).toBeVisible();
  await shot(page, '3-admin-contrato');
  await page.getByRole('button', { name: 'Devolver para ajustes' }).click();
  const back = page.getByRole('dialog');
  await back.getByRole('button', { name: 'Devolver para ajustes' }).click();
  await expect(back.getByText('Escreva um comentário: esta ação exige.')).toBeVisible();
  await back.getByLabel(/Comentário/).fill('Inclua o CNPJ do contratante no título.');
  await back.getByRole('button', { name: 'Devolver para ajustes' }).click();
  await expect(page.locator('[data-status] .badge')).toHaveText('Rascunho');

  // 3. O Editor vê o motivo, ajusta e pede de novo.
  await editor.goto(contractUrl);
  await expect(editor.locator('.approval-comment')).toContainText('Inclua o CNPJ do contratante no título.');
  await editor.getByRole('link', { name: 'Continuar edição' }).click();
  await editor.getByRole('button', { name: 'Salvar e continuar' }).click();
  await editor.getByRole('button', { name: 'Revisar' }).click();
  await expect(editor.getByText('“Inclua o CNPJ do contratante no título.”')).toBeVisible();
  await editor.getByLabel('Título', { exact: true }).fill(`${title} · CNPJ 12.345.678/0001-90`);
  await editor.getByRole('button', { name: 'Enviar para aprovação' }).click();
  await editor.getByRole('dialog').getByRole('button', { name: 'Enviar para aprovação' }).click();
  await expect(editorStatus).toHaveText('Em aprovação');

  // 4. O Admin aprova; o Editor envia para assinatura.
  await page.reload();
  await page.getByRole('button', { name: 'Aprovar', exact: true }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Aprovar', exact: true }).click();
  await expect(page.locator('[data-status] .badge')).toHaveText('Aprovado');

  await editor.reload();
  await expect(editorStatus).toHaveText('Aprovado');
  await shot(editor, '4-editor-aprovado');
  await editor.getByRole('button', { name: 'Enviar para assinatura' }).click();
  await editor.getByRole('dialog').getByRole('button', { name: 'Enviar' }).click();
  await expect(editorStatus).toHaveText('Enviado');
  await expect(editor.locator('[data-timeline]').getByText('Aprovar', { exact: true })).toBeVisible();
  await context.close();
});

test('o Admin desenha um nível a mais no fluxo, e o Editor só vê o desenho', async ({ page, browser, request }) => {
  await signUp(page, request);
  await page.goto('/workflow.html');
  await expect(page.locator('.wf-node')).toHaveCount(3);
  await expect(page.getByText('✓ O fluxo está completo.')).toBeVisible();
  await shot(page, '5-fluxo-padrao');

  // Puxa uma seta de "Em aprovação" até um espaço vazio: nasce um status novo, já ligado.
  const review = page.locator('.wf-node', { hasText: 'Em aprovação' });
  await review.hover();
  const handle = await review.locator('.wf-handle--bottom').boundingBox();
  await page.mouse.move(handle.x + handle.width / 2, handle.y + handle.height / 2);
  await page.mouse.down();
  await page.mouse.move(handle.x + 120, handle.y + 140, { steps: 8 });
  await page.mouse.up();
  await expect(page.locator('.wf-node')).toHaveCount(4);
  await page.getByLabel('Nome', { exact: true }).fill('Jurídico');
  await page.getByRole('button', { name: 'Fechar' }).click();
  await expect(page.getByText('O contrato ficaria preso em “Jurídico”: adicione uma ação que saia dele.')).toBeVisible();

  // Liga o Jurídico ao Aprovado.
  const legal = page.locator('.wf-node', { hasText: 'Jurídico' });
  const approved = page.locator('.wf-node', { hasText: 'Aprovado' });
  await legal.hover();
  const from = await legal.locator('.wf-handle--top').boundingBox();
  const to = await approved.boundingBox();
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await page.mouse.down();
  await page.mouse.move(to.x + to.width / 2, to.y + to.height / 2, { steps: 8 });
  await page.mouse.up();
  await page.getByLabel('Nome do botão').fill('Liberar no jurídico');
  await page.getByRole('button', { name: 'Fechar' }).click();
  await expect(page.getByText('✓ O fluxo está completo.')).toBeVisible();
  await page.getByRole('button', { name: 'Organizar' }).click();
  await page.getByRole('button', { name: 'Salvar' }).click();
  await expect(page.getByText('Fluxo salvo.')).toBeVisible();
  await shot(page, '6-fluxo-juridico');

  await page.reload();
  await expect(page.locator('.wf-node')).toHaveCount(4);
  await expect(page.locator('.wf-label', { hasText: 'Liberar no jurídico' })).toBeVisible();

  // O Editor só olha.
  const { editor, context } = await inviteEditor(page, browser, request);
  await editor.goto('/workflow.html');
  await expect(editor.locator('.wf-node')).toHaveCount(4);
  await expect(editor.getByRole('button', { name: 'Salvar' })).toBeHidden();
  await expect(editor.getByRole('switch')).toBeDisabled();
  await context.close();
});

test('departamentos: o Admin cria o Jurídico, convida alguém nele e libera a aprovação para o departamento', async ({ page, request }) => {
  await signUp(page, request);

  // 1. Cria o departamento em Usuários.
  await page.goto('/users.html');
  // Com a lista na tela, os botões já respondem (antes disso, o clique se perde).
  await expect(page.locator('[data-list]').getByRole('row', { name: /Ana Teste/ })).toBeVisible();
  await page.getByRole('button', { name: 'Novo departamento' }).click();
  const create = page.getByRole('dialog');
  await create.getByLabel('Nome').fill('Jurídico');
  await create.getByLabel(/Descrição/).fill('Contratos e compliance');
  await create.getByRole('button', { name: 'Criar departamento' }).click();
  const departments = page.locator('#departamentos');
  await expect(departments.getByText('Jurídico', { exact: true })).toBeVisible();
  await expect(departments.getByText('Ninguém ainda')).toBeVisible();

  // 2. Convida uma advogada (Leitor) já no Jurídico.
  const email = `${unique('advogada')}@e2e.test`;
  await page.getByRole('button', { name: 'Convidar pessoa' }).click();
  const invite = page.getByRole('dialog');
  await invite.getByLabel('E-mail').fill(email);
  await invite.getByLabel('Nome').fill('Lia Advogada');
  await invite.getByText('Leitor', { exact: true }).click();
  await invite.getByRole('checkbox', { name: 'Jurídico' }).check();
  await invite.getByRole('button', { name: 'Enviar convite' }).click();
  await expect(page.locator('[data-list]').getByRole('row', { name: /Lia Advogada/ }).getByText('Jurídico')).toBeVisible();
  await expect(departments.getByText('Lia Advogada')).toBeVisible();
  await shot(page, '7-usuarios-departamentos');

  // 3. No fluxo, "Aprovar" passa a ser do Jurídico, e não mais dos Admins.
  await page.goto('/workflow.html');
  await page.locator('.wf-label', { hasText: /^Aprovar\s*Admin$/ }).click();
  await page.getByRole('checkbox', { name: 'Admins' }).uncheck();
  await page.getByRole('checkbox', { name: /Jurídico/ }).check();
  await expect(page.locator('.wf-label', { hasText: 'Aprovar' }).filter({ hasText: 'Jurídico' })).toBeVisible();
  await page.getByRole('button', { name: 'Salvar' }).click();
  await expect(page.getByText('Fluxo salvo.')).toBeVisible();
  await shot(page, '8-fluxo-departamento');

  // O departamento agora está em uso: não dá para excluir.
  await page.goto('/users.html');
  await expect(departments.getByText('“Aprovar”')).toBeVisible();
  await departments.getByRole('button', { name: 'Excluir' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Excluir' }).click();
  await expect(page.getByText(/está no fluxo de aprovação/)).toBeVisible();
});
