import { execFileSync } from 'node:child_process';
import { createHmac } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { expect, test } from '@playwright/test';
import { makePdf, signUp, unique } from './helpers.js';

// Os SDKs do portal, como o cliente baixa: um arquivo cada, sem dependências.
const SDK_DIR = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'src', 'Contratos.Api', 'wwwroot', 'desenvolvedores', 'sdk');
const { Contratos, ContratosError, ContratosSignatureError, verifyWebhook } = await import(join(SDK_DIR, 'contratos.mjs'));

async function call(page, method, path, data) {
  const { token } = await (await page.request.get('/api/v1/auth/csrf')).json();
  const res = await page.request.fetch(path, { method, data, headers: { 'X-CSRF-TOKEN': token } });
  expect(res.ok(), `${method} ${path}: ${res.status()}`).toBeTruthy();
  return res.json().catch(() => null);
}

async function publishTemplate(page, name) {
  const created = await call(page, 'POST', '/api/v1/templates', { name });
  await call(page, 'PUT', `/api/v1/templates/${created.id}`, {
    name,
    bodyHtml: '<h1>Contrato</h1><p>Contratante: {{contratante}}.</p>',
    variables: [{ key: 'contratante', label: 'Nome do contratante', type: 'Text', required: true }],
    defaultSignerRoles: [],
  });
  await call(page, 'POST', `/api/v1/templates/${created.id}/publish`);
  return created.id;
}

function python3() {
  try {
    execFileSync('python3', ['--version'], { stdio: 'ignore' });
    return true;
  } catch {
    return false;
  }
}

test('SDKs: JavaScript e Python falam com a API, e as chamadas aparecem em Integrações', async ({ page, request }, testInfo) => {
  const baseUrl = testInfo.project.use.baseURL;
  await signUp(page, request);
  const templateId = await publishTemplate(page, unique('Serviços'));
  const { token } = await call(page, 'POST', '/api/v1/integrations/keys', { name: 'SDK', test: true });

  // O portal serve os arquivos como estão no repositório.
  for (const [file, type] of [['contratos.mjs', 'text/javascript'], ['contratos.py', 'text/x-python'], ['ContratosClient.cs', 'text/plain'],
    ['contratos.postman_collection.json', 'application/json']]) {
    const res = await request.get(`/desenvolvedores/sdk/${file}`);
    expect(res.status(), file).toBe(200);
    expect(res.headers()['content-type'], file).toContain(type);
    expect(await res.text(), file).toBe(readFileSync(join(SDK_DIR, file), 'utf8'));
  }

  // ---------- JavaScript ----------
  const contratos = new Contratos({ apiKey: token, baseUrl, userAgent: 'e2e/1.0' });
  expect(contratos.isTestMode).toBe(true);
  expect((await contratos.getAccount()).livemode).toBe(false);

  const reference = unique('pedido');
  const body = {
    templateId,
    externalReference: reference,
    variables: { contratante: 'Café Aurora Ltda' },
    signers: [{ name: 'Marina Costa', email: 'marina@e2e.test', deliveryMethod: 'email' }],
    send: true,
  };
  const contract = await contratos.createContract(body, { idempotencyKey: reference });
  expect(contract.status).toBe('sent');
  expect((await contratos.createContract(body, { idempotencyKey: reference })).id).toBe(contract.id);

  const listed = [];
  for await (const c of contratos.iterateContracts({ externalReference: reference })) listed.push(c.id);
  expect(listed).toEqual([contract.id]);

  // PDF pronto no lugar do template.
  const pdf = makePdf('Contrato do fornecedor');
  const uploaded = await contratos.createContractFromPdf({ signers: body.signers, send: true }, pdf,
    { fileName: 'Locação do salão.pdf', idempotencyKey: `${reference}-pdf` });
  expect(uploaded).toMatchObject({ title: 'Locação do salão', source: 'upload', template: null, status: 'sent' });
  expect(Buffer.from(await contratos.getContractDocument(uploaded.id)).equals(pdf)).toBe(true);

  let invalid;
  try {
    await contratos.createContract({ templateId, signers: [] });
  } catch (err) {
    invalid = err;
  }
  expect(invalid).toBeInstanceOf(ContratosError);
  expect(invalid.status).toBe(400);
  expect(invalid.code).toBe('validation');
  expect(Object.keys(invalid.errors).length).toBeGreaterThan(0);
  expect(invalid.requestId).toBe(invalid.body.traceId);

  // Conferência do webhook, com a assinatura no formato do Contratos.
  const secret = 'whsec_e2e';
  const raw = JSON.stringify({ id: 'evt_1', type: 'contract.completed' });
  const t = Math.floor(Date.now() / 1000);
  const header = `t=${t},v1=${createHmac('sha256', secret).update(`${t}.${raw}`).digest('hex')}`;
  expect(verifyWebhook(raw, header, secret).type).toBe('contract.completed');
  expect(() => verifyWebhook(`${raw} `, header, secret)).toThrow(ContratosSignatureError);

  // ---------- Python (se a máquina tiver python3) ----------
  let pythonRequestId = null;
  if (python3()) {
    const script = `
import json, sys
sys.path.insert(0, sys.argv[1])
from contratos import Contratos, ContratosError
c = Contratos(api_key=sys.argv[2], base_url=sys.argv[3], user_agent="e2e-py/1.0")
out = {"livemode": c.get_account()["livemode"], "found": [x["id"] for x in c.iter_contracts(externalReference=sys.argv[4])]}
pdf = bytes.fromhex(sys.argv[5])
up = c.create_contract_from_pdf({"signers": [{"name": "Marina Costa", "email": "marina@e2e.test"}], "send": True}, pdf,
    file_name="Locação do salão.pdf", idempotency_key=sys.argv[4] + "-py")
out["pdf"] = {"title": up["title"], "source": up["source"], "same": c.get_contract_document(up["id"]) == pdf}
try:
    c.get_contract("00000000-0000-0000-0000-000000000000")
except ContratosError as e:
    out.update(status=e.status, code=e.code, requestId=e.request_id)
print(json.dumps(out))
`;
    const out = JSON.parse(execFileSync('python3', ['-I', '-B', '-c', script, SDK_DIR, token, baseUrl, reference, pdf.toString('hex')], { encoding: 'utf8' }));
    expect(out).toMatchObject({ livemode: false, found: [contract.id], pdf: { title: 'Locação do salão', source: 'upload', same: true }, status: 404, code: 'not_found' });
    pythonRequestId = out.requestId;
  } else {
    testInfo.annotations.push({ type: 'aviso', description: 'python3 não encontrado: SDK Python não testado' });
  }

  // ---------- Tela: Integrações → Chamadas da API ----------
  await page.goto('/integrations.html');
  const panel = page.getByRole('region', { name: 'Chamadas da API' });
  await expect(panel).toContainText(/Últimas 24 horas: \d+ chamadas, \d+ com erro/);
  const failed = panel.getByRole('row').filter({ hasText: 'validation' });
  await expect(failed).toContainText('POST');
  await expect(failed).toContainText('/api/public/v1/contracts');
  await expect(failed).toContainText('400');

  await failed.getByRole('button', { name: 'Detalhes' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText(invalid.requestId);
  await expect(dialog).toContainText('contratos-js/');
  await expect(dialog).toContainText('"code": "validation"');
  await dialog.getByRole('button', { name: 'Fechar' }).click();

  // Só erros: some o 200 do GET /account.
  await panel.getByText('Só erros').click();
  await expect(panel.getByRole('row').filter({ hasText: '/api/public/v1/account' })).toHaveCount(0);
  await expect(failed).toBeVisible();
  await panel.getByText('Só erros').click();

  // Busca pelo X-Request-Id que o cliente recebeu.
  await panel.getByPlaceholder(/X-Request-Id/).fill(pythonRequestId ?? invalid.requestId);
  await panel.getByRole('button', { name: 'Buscar' }).click();
  await expect(panel.locator('tbody tr')).toHaveCount(1);
  await expect(panel.locator('tbody tr')).toContainText(pythonRequestId ? '404' : '400');
});
