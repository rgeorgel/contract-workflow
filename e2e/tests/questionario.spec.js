import { expect, test } from '@playwright/test';
import { signUp } from './helpers.js';

const SHOTS = process.env.SHOTS_DIR;

const BODY = `<h1>Locação residencial</h1>
<p>Locatário: {{locatario.nome}}.</p>
{{#se tem_fiador}}<p>Fiador: {{fiador.nome}}, CPF {{fiador.cpf}}.</p>{{/se}}
{{#se tem_fiador = Não}}<p>Locação sem fiador.</p>{{/se}}
{{#se pagamento = Parcelado}}<p>Pagamento em {{parcelas}} parcelas.</p>{{/se}}
{{#se pagamento = À vista}}<p>Pagamento à vista.</p>{{/se}}`;

test('questionário guiado: perguntas montadas pelo texto, uma por vez no contrato, e o formulário completo como opção', async ({ page, request }) => {
  await signUp(page, request);

  // 1. Template em branco com trechos condicionais.
  await page.goto('/templates.html');
  await page.getByRole('button', { name: 'Novo template' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Continuar' }).click();
  await page.getByRole('dialog').getByLabel('Nome', { exact: true }).fill('Locação guiada');
  await page.getByRole('dialog').getByRole('button', { name: 'Criar e editar' }).click();
  await expect(page).toHaveURL(/template-editor\.html/);
  await page.getByRole('tab', { name: 'HTML' }).click();
  await page.getByLabel('Texto do contrato em HTML').fill(BODY);

  // "Cadastrar variáveis do texto" entende {{#se x = resposta}}: Sim/Não e Lista de opções com as respostas.
  await page.getByRole('button', { name: 'Cadastrar variáveis do texto' }).click();
  const keys = page.getByRole('textbox', { name: 'Chave' });
  await expect(keys).toHaveCount(6);
  const rowOf = (key) => page.locator('[data-variables] tr').filter({ has: page.locator(`input[value="${key}"]`) });
  await expect(rowOf('tem_fiador').getByLabel('Tipo')).toHaveValue('YesNo');
  await expect(rowOf('pagamento').getByLabel('Tipo')).toHaveValue('Choice');
  await expect(rowOf('pagamento').getByLabel('Opções, separadas por ponto e vírgula')).toHaveValue('Parcelado; À vista');
  await rowOf('fiador.cpf').getByLabel('Tipo').selectOption('CpfCnpj');

  // Como preencher: o questionário monta as perguntas sozinho, com as condições dos trechos.
  await expect(page.getByRole('radio', { name: /Formulário/ })).toBeChecked();
  await page.getByRole('radio', { name: /Questionário guiado/ }).check();
  const cards = page.locator('[data-questions] > li');
  await expect(cards).toHaveCount(5);
  await expect(cards.nth(1).getByRole('textbox', { name: 'Pergunta 2', exact: true })).toHaveValue('Tem fiador?');
  await expect(cards.nth(2).getByLabel('Quando mostrar a pergunta 3')).toHaveValue('tem_fiador');
  await expect(cards.nth(2).getByLabel('Resposta que mostra a pergunta')).toHaveValue('Sim');
  await expect(cards.nth(4).getByLabel('Quando mostrar a pergunta 5')).toHaveValue('pagamento');
  await expect(cards.nth(4).getByLabel('Resposta que mostra a pergunta')).toHaveValue('Parcelado');
  await cards.nth(2).getByRole('textbox', { name: 'Pergunta 3', exact: true }).fill('Dados do fiador');
  await cards.nth(2).getByLabel('Ajuda da pergunta 3').fill('Quem garante o aluguel se o locatário não pagar.');
  await cards.nth(0).getByRole('textbox', { name: 'Pergunta 1', exact: true }).fill('Quem vai alugar?');

  await page.getByRole('button', { name: 'Adicionar papel' }).click();
  await page.getByRole('textbox', { name: 'Papel' }).fill('Locatário');
  if (SHOTS) await page.locator('#fill-title').locator('xpath=ancestor::section').screenshot({ path: `${SHOTS}/1-editor-perguntas.png` });

  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Publicado · v1')).toBeVisible();

  // 2. Novo contrato: uma pergunta por vez.
  await page.goto('/contract-new.html');
  await page.getByRole('checkbox', { name: /Locação guiada/ }).click();
  await page.getByRole('button', { name: 'Continuar' }).click();
  await expect(page.getByRole('tab', { name: 'Uma pergunta por vez' })).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByText('Pergunta 1 de 3')).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Quem vai alugar?' })).toBeVisible();

  // Obrigatória sem resposta não deixa seguir.
  await page.getByRole('button', { name: 'Próxima pergunta' }).click();
  await expect(page.getByText('Responda para continuar.')).toBeVisible();
  await page.getByLabel('Locatario nome').fill('Marina Costa');
  await page.getByRole('button', { name: 'Próxima pergunta' }).click();

  // Sim abre a pergunta do fiador (o total passa de 3 para 4).
  await expect(page.getByRole('heading', { name: 'Tem fiador?' })).toBeVisible();
  await page.getByRole('radio', { name: 'Sim' }).check();
  await expect(page.getByText('Pergunta 2 de 4')).toBeVisible();
  await page.getByRole('button', { name: 'Próxima pergunta' }).click();
  await expect(page.getByRole('heading', { name: 'Dados do fiador' })).toBeVisible();
  await expect(page.getByText('Quem garante o aluguel se o locatário não pagar.')).toBeVisible();
  await page.getByLabel('Fiador nome').fill('Rui Barbosa');
  await page.getByLabel('Fiador cpf').fill('529.982.247-25');
  await page.getByRole('button', { name: 'Próxima pergunta' }).click();

  await page.getByRole('radio', { name: 'Parcelado' }).check();
  await expect(page.getByText('Pergunta 4 de 5')).toBeVisible();
  if (SHOTS) await page.locator('[data-step="2"]').screenshot({ path: `${SHOTS}/2-contrato-pergunta.png` });
  await page.getByRole('button', { name: 'Próxima pergunta' }).click();
  await page.getByLabel('Parcelas').fill('10');
  await page.getByRole('button', { name: 'Salvar e continuar' }).click();
  await expect(page.getByRole('heading', { name: 'Quem vai assinar' })).toBeVisible();

  // 3. Formulário completo: tudo numa tela, com as mesmas regras. "Não" esconde o fiador na hora.
  await page.locator('[data-step="3"]').getByRole('button', { name: 'Voltar' }).click();
  await page.getByRole('tab', { name: 'Formulário completo' }).click();
  await expect(page.getByRole('group', { name: 'Dados do fiador' })).toBeVisible();
  await page.getByRole('radio', { name: 'Não' }).check();
  await expect(page.getByRole('group', { name: 'Dados do fiador' })).toHaveCount(0);
  await page.getByRole('radio', { name: 'À vista' }).check();
  await expect(page.getByLabel('Parcelas')).toHaveCount(0);
  if (SHOTS) await page.locator('[data-step="2"]').screenshot({ path: `${SHOTS}/3-contrato-formulario.png` });
  await page.getByRole('button', { name: 'Salvar e continuar' }).click();

  await page.getByRole('button', { name: '+ Locatário' }).click();
  const signer = page.getByRole('dialog');
  await signer.getByLabel('Nome completo').fill('Marina Costa');
  await signer.getByRole('textbox', { name: 'E-mail' }).fill('marina@e2e.test');
  await signer.getByRole('button', { name: 'Adicionar' }).click();
  await page.getByRole('button', { name: 'Revisar' }).click();

  // Revisão: sem os dados do fiador e das parcelas; o documento sai com as cláusulas das respostas.
  const values = page.locator('[data-review-values]');
  await expect(values.getByText('Locatario nome')).toBeVisible();
  await expect(values.getByText('Fiador nome')).toHaveCount(0);
  await expect(values.getByText('Parcelas')).toHaveCount(0);
  const id = new URL(page.url()).searchParams.get('id');
  const doc = await (await page.request.get(`/api/v1/contracts/${id}/preview`)).text();
  expect(doc).toContain('Locação sem fiador.');
  expect(doc).toContain('Pagamento à vista.');
  expect(doc).not.toContain('Rui Barbosa');
  expect(doc).not.toContain('parcelas');
});
