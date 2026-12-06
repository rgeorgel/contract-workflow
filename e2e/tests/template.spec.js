import { expect, test } from '@playwright/test';
import { signUp } from './helpers.js';

test('template a partir de modelo pronto, com pré-visualização ao vivo antes de salvar', async ({ page, request }) => {
  await signUp(page, request);

  // 1. Modal: galeria por setor. Filtrar, buscar, escolher e conferir o modelo antes de criar.
  await page.goto('/templates.html');
  await page.getByRole('button', { name: 'Novo template' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('radio', { name: 'Em branco' })).toBeChecked();
  await dialog.getByRole('button', { name: /Advocacia/ }).click();
  await expect(dialog.getByRole('radio', { name: 'Prestação de serviços advocatícios (honorários)' })).toBeVisible();
  await expect(dialog.getByRole('radio', { name: 'Locação residencial' })).toBeHidden();
  await dialog.getByRole('searchbox', { name: 'Buscar modelo' }).fill('locacao');
  await expect(dialog.getByRole('radio', { name: 'Locação residencial' })).toBeVisible();
  await expect(dialog.getByRole('radio', { name: 'Locação comercial' })).toBeVisible();
  await dialog.getByRole('searchbox', { name: 'Buscar modelo' }).fill('');
  await dialog.getByRole('button', { name: /Geral/ }).click();
  await dialog.getByText('Prestação de serviços', { exact: true }).click();
  await expect(dialog.getByRole('radio', { name: 'Prestação de serviços', exact: true })).toBeChecked();
  await dialog.getByRole('button', { name: 'Continuar' }).click();

  // Conferência: o texto com os campos em destaque, quem assina e o nome sugerido.
  await expect(dialog.getByRole('article').getByRole('heading', { name: 'Contrato de Prestação de Serviços' })).toBeVisible();
  await expect(dialog.getByRole('article').getByText('Nome do contratante').first()).toBeVisible();
  await expect(dialog.getByRole('list').getByText('Contratante')).toBeVisible();
  await expect(dialog.getByLabel('Nome', { exact: true })).toHaveValue('Prestação de serviços');
  await dialog.getByRole('button', { name: 'Criar e editar' }).click();

  // 2. Editor já vem com texto, variáveis e signatários do modelo.
  await expect(page).toHaveURL(/template-editor\.html/);
  await expect(page.getByLabel('Texto do contrato em HTML')).toHaveValue(/Contrato de Prestação de Serviços/);
  await expect(page.getByRole('textbox', { name: 'Chave' })).toHaveCount(14);
  const preview = page.frameLocator('[data-frame]');
  await expect(preview.getByRole('heading', { name: 'Contrato de Prestação de Serviços' })).toBeVisible();

  // 3. Editar o texto (aqui no modo HTML) atualiza a pré-visualização sem salvar.
  await page.getByRole('tab', { name: 'HTML' }).click();
  const body = page.getByLabel('Texto do contrato em HTML');
  await body.fill(`${await body.inputValue()}\n<p>Cláusula escrita agora: {{contratante.nome}}.</p>`);
  await expect(page.getByText('Alterações não salvas')).toBeVisible();
  await expect(preview.getByText(/Cláusula escrita agora/)).toBeVisible();

  // Renomear o rótulo de uma variável também aparece (o texto de exemplo usa o rótulo).
  await page.getByRole('textbox', { name: 'Rótulo' }).first().fill('Razão social do cliente');
  await expect(preview.getByText(/Razão social do cliente/).first()).toBeVisible();

  // 4. O modelo publica sem ajustes.
  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Publicado · v1')).toBeVisible();
});

test('editor visual: formatação, variável digitada vira etiqueta e o HTML sai limpo', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/templates.html');
  await page.getByRole('button', { name: 'Novo template' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Continuar' }).click();
  await page.getByRole('dialog').getByLabel('Nome', { exact: true }).fill('Do zero');
  await page.getByRole('dialog').getByRole('button', { name: 'Criar e editar' }).click();
  await expect(page).toHaveURL(/template-editor\.html/);

  // O modo visual é o padrão.
  await expect(page.getByRole('tab', { name: 'Visual' })).toHaveAttribute('aria-selected', 'true');
  const editor = page.getByRole('textbox', { name: 'Texto do contrato', exact: true });
  await editor.click();
  await page.keyboard.type('Contrato simples');
  await page.getByLabel('Estilo do parágrafo').selectOption('h1');
  await page.keyboard.press('End');
  await page.keyboard.press('Enter');
  await page.keyboard.type('Cliente: {{cliente.nome}}, com prazo ');
  await page.keyboard.press('ControlOrMeta+b');
  await page.keyboard.type('importante');
  await page.keyboard.press('ControlOrMeta+b');
  await page.keyboard.type('.');

  // {{chave}} digitada vira etiqueta, destacada até a variável ser cadastrada.
  const chip = editor.locator('.var-chip');
  await expect(chip).toHaveText('cliente.nome');
  await expect(chip).toHaveClass(/var-chip--missing/);
  await page.getByRole('button', { name: 'Cadastrar variáveis do texto' }).click();
  await expect(chip).not.toHaveClass(/var-chip--missing/);
  await expect(chip).toHaveText('Cliente nome');

  // Inserir variável pelo menu, no fim do texto.
  await page.keyboard.press('End');
  await page.getByLabel('Inserir variável').selectOption('cliente.nome');
  await expect(editor.locator('.var-chip')).toHaveCount(2);

  const preview = page.frameLocator('[data-frame]');
  await expect(preview.getByRole('heading', { name: 'Contrato simples' })).toBeVisible();
  await expect(preview.getByText(/Cliente:/)).toBeVisible();

  // O HTML gerado é o de sempre: tags simples e {{chaves}}.
  await page.getByRole('tab', { name: 'HTML' }).click();
  const html = page.getByLabel('Texto do contrato em HTML');
  await expect(html).toHaveValue(/<h1>Contrato simples<\/h1>/);
  await expect(html).toHaveValue(/<p>Cliente: \{\{cliente\.nome\}\}, com prazo <strong>importante<\/strong>\.\{\{cliente\.nome\}\}<\/p>/);

  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Publicado · v1')).toBeVisible();
});

test('trecho condicional {{#se}}: a chave é cadastrada e a publicação recusa trecho aberto', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/templates.html');
  await page.getByRole('button', { name: 'Novo template' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Continuar' }).click();
  await page.getByRole('dialog').getByLabel('Nome', { exact: true }).fill('Com condicional');
  await page.getByRole('dialog').getByRole('button', { name: 'Criar e editar' }).click();
  await expect(page).toHaveURL(/template-editor\.html/);

  await page.getByRole('tab', { name: 'HTML' }).click();
  const body = page.getByLabel('Texto do contrato em HTML');
  await body.fill('<h1>Acordo</h1><p>{{cliente.nome}}{{#se processo.numero}}, no processo {{processo.numero}}{{/se}}.</p><p>{{#se exito}}Êxito de {{exito}}%.</p>');

  // A chave do {{#se}} também entra em "Cadastrar variáveis do texto".
  await page.getByRole('button', { name: 'Cadastrar variáveis do texto' }).click();
  await expect(page.getByRole('textbox', { name: 'Chave' })).toHaveCount(3);
  await expect(page.getByRole('textbox', { name: 'Chave' }).nth(2)).toHaveValue('exito');

  // Na pré-visualização (dados de exemplo) os trechos aparecem, sem as marcas.
  const preview = page.frameLocator('[data-frame]');
  await expect(preview.getByText(/no processo/)).toBeVisible();
  await expect(preview.getByText(/#se|\/se/)).toHaveCount(0);

  // Trecho sem {{/se}} não publica.
  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Feche o trecho {{#se exito}} com {{/se}}.')).toBeVisible();

  await page.getByRole('tab', { name: 'HTML' }).click();
  await body.fill((await body.inputValue()).replace('%.</p>', '%.{{/se}}</p>'));
  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Publicado · v1')).toBeVisible();
});

test('valor por extenso: modelo pronto já traz, e o menu insere a variável por extenso', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/templates.html');
  await page.getByRole('button', { name: 'Novo template' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: /Geral/ }).click();
  await dialog.getByText('Prestação de serviços', { exact: true }).click();
  await dialog.getByRole('button', { name: 'Continuar' }).click();
  // Na conferência, o extenso aparece como o rótulo da variável.
  await expect(dialog.getByRole('article').getByText('Valor total (por extenso)')).toBeVisible();
  await dialog.getByRole('button', { name: 'Criar e editar' }).click();
  await expect(page).toHaveURL(/template-editor\.html/);

  // Pré-visualização com os dados de exemplo: R$ 1.500,00 (mil e quinhentos reais).
  const preview = page.frameLocator('[data-frame]');
  await expect(preview.getByText(/R\$\s1\.500,00 \(mil e quinhentos reais\)/)).toBeVisible();

  // O menu oferece "(por extenso)" só para moeda, número e data; a etiqueta mostra o rótulo com o sufixo.
  const insert = page.getByLabel('Inserir variável');
  await expect(insert.locator('option', { hasText: 'valor.total (por extenso)' })).toHaveCount(1);
  await expect(insert.locator('option', { hasText: 'contratante.nome (por extenso)' })).toHaveCount(0);
  const editor = page.getByRole('textbox', { name: 'Texto do contrato', exact: true });
  const inWords = editor.locator('.var-chip[data-filter="extenso"]');
  await expect(inWords).toHaveCount(1); // o do modelo
  await expect(inWords).toHaveText('Valor total (por extenso)');
  await editor.locator('p').last().click();
  await page.keyboard.press('End');
  await page.keyboard.type(' Multa: ');
  await insert.selectOption('valor.total|extenso');
  await expect(inWords).toHaveCount(2);

  // No HTML a etiqueta vira {{valor.total | extenso}} e o modelo continua publicável.
  await page.getByRole('tab', { name: 'HTML' }).click();
  await expect(page.getByLabel('Texto do contrato em HTML')).toHaveValue(/Multa: \{\{valor\.total \| extenso\}\}/);
  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Publicado · v1')).toBeVisible();
});

test('lugar da assinatura: inserir pelo menu, caixa na pré-visualização e rubrica em todas as páginas', async ({ page, request }) => {
  await signUp(page, request);
  await page.goto('/templates.html');
  await page.getByRole('button', { name: 'Novo template' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Continuar' }).click();
  await page.getByRole('dialog').getByLabel('Nome', { exact: true }).fill('Com assinaturas');
  await page.getByRole('dialog').getByRole('button', { name: 'Criar e editar' }).click();
  await expect(page).toHaveURL(/template-editor\.html/);

  // Sem papel cadastrado, o menu não oferece lugar de assinatura.
  const insert = page.getByLabel('Inserir variável');
  await expect(insert.locator('option', { hasText: 'Assinatura:' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Adicionar papel' }).click();
  await page.getByRole('textbox', { name: 'Papel' }).fill('Locador');
  await page.getByRole('textbox', { name: 'Papel' }).press('Tab');
  await expect(insert.locator('option', { hasText: 'Assinatura: Locador' })).toHaveCount(1);

  const editor = page.getByRole('textbox', { name: 'Texto do contrato', exact: true });
  await editor.click();
  await page.keyboard.type('Contrato de locação.');
  await page.keyboard.press('Enter');
  await insert.selectOption({ label: 'Assinatura: Locador' });
  const field = editor.locator('.sign-chip');
  await expect(field).toHaveText('Assinatura: Locador');
  await expect(field).not.toHaveClass(/var-chip--missing/);

  // Digitado com um papel que não existe: fica destacado.
  await page.keyboard.press('End');
  await page.keyboard.type(' {{assinatura Fiador}}');
  await expect(editor.locator('.sign-chip', { hasText: 'Fiador' })).toHaveClass(/var-chip--missing/);

  // Na pré-visualização, uma caixa com o papel; no PDF fica só o espaço em branco.
  const preview = page.frameLocator('[data-frame]');
  await expect(preview.getByText('Assinatura: Locador')).toBeVisible();

  // No HTML, a marca é {{assinatura Papel}}.
  await page.getByRole('tab', { name: 'HTML' }).click();
  const html = page.getByLabel('Texto do contrato em HTML');
  await expect(html).toHaveValue(/\{\{assinatura Locador\}\} \{\{assinatura Fiador\}\}/);

  // Publicar com o Fiador sem papel é recusado; sem ele, publica com a rubrica ligada.
  await page.getByLabel('Pedir rubrica em todas as páginas').check();
  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText(/Cadastre o papel “Fiador”/)).toBeVisible();
  await html.fill((await html.inputValue()).replace(' {{assinatura Fiador}}', ''));
  await page.getByRole('button', { name: /^Publicar v1/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publicar' }).click();
  await expect(page.getByText('Publicado · v1')).toBeVisible();
  await page.reload();
  await expect(page.getByLabel('Pedir rubrica em todas as páginas')).toBeChecked();
});
