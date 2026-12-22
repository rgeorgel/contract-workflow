import { expect } from '@playwright/test';

const MAILPIT = process.env.MAILPIT_URL ?? 'http://localhost:8026';
const PLATFORM_KEY = process.env.PLATFORM_API_KEY ?? 'dev-platform-key-troque-por-uma-de-32-caracteres';

export const unique = (prefix) => `${prefix}-${Date.now()}-${Math.floor(Math.random() * 1e4)}`;

/** Espera o e-mail chegar no Mailpit e devolve o primeiro link que contém `path`. */
export async function linkFromEmail(request, to, path) {
  let link = null;
  await expect.poll(async () => {
    const search = await request.get(`${MAILPIT}/api/v1/search`, { params: { query: `to:"${to}"` } });
    const { messages } = await search.json();
    for (const m of messages ?? []) {
      const full = await (await request.get(`${MAILPIT}/api/v1/message/${m.ID}`)).json();
      const match = full.Text.match(new RegExp(`https?://\\S*${path.replace(/[.?]/g, '\\$&')}\\S*`));
      if (match) { link = match[0]; return true; }
    }
    return false;
  }, { message: `e-mail para ${to} com ${path}`, timeout: 20_000 }).toBe(true);
  return link;
}

/**
 * O simulador do provedor fake só existe com Signature__Provider=Fake. Sem ele, a rota não existe (404);
 * com ele, a rota responde (400 aqui, por faltar o token antiforgery).
 */
export async function fakeProviderEnabled(request) {
  const zero = '00000000-0000-0000-0000-000000000000';
  const res = await request.post(`/api/v1/dev/fake-provider/contracts/${zero}/signers/${zero}/sign`);
  return res.status() !== 404 && res.status() !== 405;
}

export const FAKE_PROVIDER_HINT = 'precisa do provedor fake: rode com "npm run test:isolado" (stack própria) ou SIGNATURE_PROVIDER=Fake';

/** Troca o plano da organização logada na página pela API da plataforma. */
export async function setPlan(page, plan) {
  const org = await (await page.request.get('/api/v1/organization/settings')).json();
  const res = await page.request.put(`/api/platform/organizations/${org.slug}/plan`, {
    headers: { Authorization: `Bearer ${PLATFORM_KEY}` },
    data: { plan },
  });
  expect(res.status(), 'API da plataforma (PLATFORM_API_KEY)').toBe(200);
}

/**
 * Cadastro pela tela, confirmação pelo link do e-mail e login. Devolve os dados da conta.
 * A conta vai para o plano Empresa (sem esbarrar em cota), a não ser que o teste peça outro.
 */
export async function signUp(page, request, { plan = 'empresa' } = {}) {
  const account = {
    org: `Empresa ${unique('e2e')}`,
    name: 'Ana Teste',
    email: `${unique('ana')}@e2e.test`,
    password: 'senha-e2e-123',
  };

  await page.goto('/signup.html');
  await page.getByLabel('Nome da empresa').fill(account.org);
  await page.getByLabel('Seu nome').fill(account.name);
  await page.getByLabel('E-mail de trabalho').fill(account.email);
  await page.getByLabel('Senha', { exact: true }).fill(account.password);
  await page.getByRole('button', { name: 'Criar conta' }).click();
  await expect(page.getByRole('heading', { name: 'Verifique seu e-mail' })).toBeVisible();

  const confirm = await linkFromEmail(request, account.email, '/signup.html?step=confirm');
  await page.goto(confirm);
  await expect(page.getByRole('heading', { name: 'E-mail confirmado' })).toBeVisible();
  // O token sai da barra de endereço.
  expect(page.url()).not.toContain('token=');

  await page.getByRole('link', { name: 'Entrar' }).last().click();
  await page.getByLabel('E-mail').fill(account.email);
  await page.getByLabel('Senha', { exact: true }).fill(account.password);
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page).toHaveURL(/dashboard\.html/);
  if (plan) await setPlan(page, plan);
  return account;
}

/** PDF A4 mínimo, com um texto em cada página. */
export function makePdf(...texts) {
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    `<< /Type /Pages /Count ${texts.length} /Kids [${texts.map((_, i) => `${4 + i * 2} 0 R`).join(' ')}] >>`,
    '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
    ...texts.flatMap((text, i) => {
      const stream = `BT /F1 20 Tf 60 760 Td (${text}) Tj ET`;
      return [
        `<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents ${5 + i * 2} 0 R >>`,
        `<< /Length ${stream.length} >>\nstream\n${stream}\nendstream`,
      ];
    }),
  ];
  let body = '%PDF-1.4\n';
  const offsets = objects.map((o, i) => { const at = body.length; body += `${i + 1} 0 obj\n${o}\nendobj\n`; return at; });
  const xref = body.length;
  body += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n${offsets.map((o) => `${String(o).padStart(10, '0')} 00000 n \n`).join('')}`;
  body += `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF`;
  return Buffer.from(body, 'latin1');
}
