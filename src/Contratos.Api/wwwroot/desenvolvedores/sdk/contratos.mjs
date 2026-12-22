// SDK oficial da API pública do Contratos para JavaScript (Node.js 18+, Deno e Bun).
// Um arquivo, sem dependências: copie para o seu projeto ou importe direto.
// Documentação: /desenvolvedores/#sdks. Referência das rotas: /desenvolvedores/openapi.json.
//
//   import { Contratos } from './contratos.mjs';
//   const contratos = new Contratos({ apiKey: process.env.CONTRATOS_API_KEY, baseUrl: 'https://app.exemplo.com.br' });
//   const conta = await contratos.getAccount();
//
// A chave dá acesso a todos os contratos da conta: use o SDK só no servidor, nunca no navegador.

import { createHmac, timingSafeEqual } from 'node:crypto';

export const SDK_VERSION = '1.1.0';
const API_PATH = '/api/public/v1';

/**
 * Erro da API (Problem Details) ou de rede. Use `code` para decidir o que fazer: é estável.
 * `title` é legível em português e pode ser mostrado ao usuário.
 */
export class ContratosError extends Error {
  constructor({ status, code, title, errors, requestId, retryAfter, contractId, body, cause }) {
    super(title || `Erro ${status ?? 'de rede'} na API do Contratos`, cause ? { cause } : undefined);
    this.name = 'ContratosError';
    /** Status HTTP; 0 quando a resposta nem chegou (rede, tempo esgotado). */
    this.status = status ?? 0;
    /** Ex.: `validation`, `quota_exceeded`, `rate_limited`, `network_error`. */
    this.code = code ?? (status ? `http_${status}` : 'network_error');
    this.title = this.message;
    /** Erros por campo, nas validações: `{ 'signers[0].email': ['E-mail inválido.'] }`. */
    this.errors = errors ?? {};
    /** Cabeçalho `X-Request-Id` (o mesmo `traceId` do corpo): ache a chamada em Integrações → Chamadas da API. */
    this.requestId = requestId ?? null;
    /** Segundos para tentar de novo, no 429. */
    this.retryAfter = retryAfter ?? null;
    /** Em `POST /contracts` com `send: true`, quando o rascunho foi criado mas não enviado. */
    this.contractId = contractId ?? null;
    /** O corpo inteiro do erro, como veio. */
    this.body = body ?? null;
  }
}

/** A assinatura de um webhook não confere (segredo errado, corpo alterado ou evento antigo). */
export class ContratosSignatureError extends Error {
  constructor(message) {
    super(message);
    this.name = 'ContratosSignatureError';
  }
}

const sleep = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

function normalizeBaseUrl(baseUrl) {
  if (!baseUrl) throw new TypeError('Informe baseUrl: o endereço do Contratos, ex.: https://app.exemplo.com.br');
  const trimmed = String(baseUrl).replace(/\/+$/, '');
  return trimmed.endsWith(API_PATH) ? trimmed : trimmed + API_PATH;
}

function query(params) {
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(params ?? {})) {
    if (value === undefined || value === null || value === '') continue;
    // tag e field podem repetir: tag=VIP&tag=Renovação
    for (const item of Array.isArray(value) ? value : [value]) {
      search.append(key, item instanceof Date ? item.toISOString() : String(item));
    }
  }
  const text = search.toString();
  return text ? `?${text}` : '';
}

const id = (value, name = 'id') => {
  if (!value) throw new TypeError(`Informe ${name}.`);
  return encodeURIComponent(value);
};

export class Contratos {
  /**
   * @param {object} options
   * @param {string} options.apiKey Chave criada em Integrações (`ctr_…` ou, para testes, `ctr_test_…`).
   * @param {string} options.baseUrl Endereço do Contratos (com ou sem `/api/public/v1`).
   * @param {number} [options.timeoutMs=30000] Tempo máximo de cada tentativa.
   * @param {number} [options.maxRetries=2] Novas tentativas em 429, 5xx e falhas de rede (veja `request`).
   * @param {typeof fetch} [options.fetch] Outro `fetch` (testes, proxy).
   * @param {string} [options.userAgent] Acrescentado ao User-Agent (ex.: `meu-crm/2.1`).
   */
  constructor({ apiKey, baseUrl, timeoutMs = 30_000, maxRetries = 2, fetch: fetchImpl, userAgent } = {}) {
    if (!apiKey) throw new TypeError('Informe apiKey: a chave criada em Integrações (ctr_…).');
    this.apiKey = apiKey;
    this.baseUrl = normalizeBaseUrl(baseUrl);
    this.timeoutMs = timeoutMs;
    this.maxRetries = Math.max(0, maxRetries);
    this.fetch = fetchImpl ?? globalThis.fetch;
    if (typeof this.fetch !== 'function') throw new TypeError('fetch indisponível: use Node.js 18+ ou passe options.fetch.');
    const runtime = typeof process !== 'undefined' && process.versions?.node ? ` node/${process.versions.node}` : '';
    this.userAgent = `contratos-js/${SDK_VERSION}${runtime}${userAgent ? ` ${userAgent}` : ''}`;
  }

  /** Chave de teste (`ctr_test_…`): contratos simulados, sem cota e sem mensagem para ninguém. */
  get isTestMode() {
    return this.apiKey.startsWith('ctr_test_');
  }

  /**
   * Chamada genérica, para rotas novas que o SDK ainda não tem.
   * Tenta de novo sozinho em 429 (esperando o `Retry-After`) e, em GET ou com `idempotencyKey`,
   * também em 5xx e falhas de rede.
   * `body` vai como JSON; um `FormData` vai como está (envio de arquivo).
   * @returns {Promise<any>} O JSON da resposta; `Uint8Array` com `binary: true`; `null` em 202/204 sem corpo.
   */
  async request(method, path, { body, params, idempotencyKey, binary = false } = {}) {
    const url = this.baseUrl + path + query(params);
    const headers = {
      Authorization: `Bearer ${this.apiKey}`,
      Accept: binary ? 'application/pdf' : 'application/json',
      'User-Agent': this.userAgent,
    };
    // FormData: quem monta o Content-Type (com o separador das partes) é o fetch.
    const form = body instanceof FormData;
    if (body !== undefined && !form) headers['Content-Type'] = 'application/json';
    if (idempotencyKey) headers['Idempotency-Key'] = String(idempotencyKey);
    const retrySafe = method === 'GET' || Boolean(idempotencyKey);

    for (let attempt = 0; ; attempt++) {
      let res;
      try {
        res = await this.fetch(url, {
          method,
          headers,
          body: body === undefined || form ? body : JSON.stringify(body),
          signal: AbortSignal.timeout(this.timeoutMs),
        });
      } catch (cause) {
        if (retrySafe && attempt < this.maxRetries) {
          await sleep(500 * 2 ** attempt);
          continue;
        }
        const timedOut = cause?.name === 'TimeoutError';
        throw new ContratosError({
          status: 0,
          code: timedOut ? 'timeout' : 'network_error',
          title: timedOut ? `A API não respondeu em ${this.timeoutMs} ms.` : `Falha de rede ao chamar a API: ${cause?.message ?? cause}`,
          cause,
        });
      }

      const requestId = res.headers.get('x-request-id');
      if (res.ok) {
        if (binary) return new Uint8Array(await res.arrayBuffer());
        const text = await res.text();
        return text ? JSON.parse(text) : null;
      }

      const retryAfter = Number(res.headers.get('retry-after')) || null;
      // 429 é recusado antes de qualquer efeito: dá para repetir qualquer chamada.
      const retryable = res.status === 429 || (retrySafe && res.status >= 500);
      if (retryable && attempt < this.maxRetries) {
        await res.body?.cancel?.();
        await sleep(res.status === 429 ? Math.min(retryAfter ?? 1, 60) * 1000 : 500 * 2 ** attempt);
        continue;
      }
      let problem = {};
      const text = await res.text();
      try { problem = text ? JSON.parse(text) : {}; } catch { problem = { title: text }; }
      throw new ContratosError({
        status: res.status,
        code: problem.code,
        title: problem.title,
        errors: problem.errors,
        requestId: requestId ?? problem.traceId,
        retryAfter,
        contractId: problem.contractId,
        body: problem,
      });
    }
  }

  // ---------- Conta ----------

  /** Conta, plano e quanto resta da cota (`GET /account`). */
  getAccount() { return this.request('GET', '/account'); }

  // ---------- Templates ----------

  /** Templates com versão publicada (`GET /templates`). */
  listTemplates() { return this.request('GET', '/templates'); }

  /** Variáveis, papéis e questionário do template (`GET /templates/{id}`). */
  getTemplate(templateId) { return this.request('GET', `/templates/${id(templateId, 'templateId')}`); }

  // ---------- Contratos ----------

  /**
   * Uma página de contratos (`GET /contracts`).
   * @param {object} [params] `status`, `templateId`, `externalReference`, `q`, `tag` (lista), `field` (lista `chave:valor`),
   *   `approval`, `department`, `createdFrom`, `createdTo`, `updatedFrom`, `sort`, `include` (`signers`), `page`, `pageSize`.
   */
  listContracts(params = {}) { return this.request('GET', '/contracts', { params }); }

  /** Todos os contratos do filtro, página por página: `for await (const c of contratos.iterateContracts({ status: 'sent' }))`. */
  async *iterateContracts(params = {}) {
    let page = params.page ?? 1;
    for (;;) {
      const result = await this.listContracts({ pageSize: 100, ...params, page });
      yield* result.items;
      if (!result.hasMore) return;
      page += 1;
    }
  }

  /**
   * Cria o contrato e, com `send: true`, envia na mesma chamada (`POST /contracts`).
   * Passe `idempotencyKey` (o id do pedido, por exemplo): repetir a chamada devolve o mesmo contrato.
   */
  createContract(contract, { idempotencyKey } = {}) {
    return this.request('POST', '/contracts', { body: contract, idempotencyKey });
  }

  /**
   * Cria o contrato com um PDF pronto no lugar do template (`POST /contracts` com arquivo).
   * `contract` tem os mesmos campos de `createContract`, menos `templateId`, `additionalTemplateIds` e `variables`.
   * @param {Uint8Array|ArrayBuffer|Blob} pdf O arquivo, em bytes (ex.: `await readFile('contrato.pdf')`).
   * @param {{ fileName?: string, idempotencyKey?: string }} [options] Sem `title`, o nome do arquivo vira o título.
   */
  createContractFromPdf(contract, pdf, { fileName = 'documento.pdf', idempotencyKey } = {}) {
    if (!pdf) throw new TypeError('Informe pdf: o conteúdo do arquivo.');
    const form = new FormData();
    form.append('data', JSON.stringify(contract ?? {}));
    form.append('file', new Blob([pdf], { type: 'application/pdf' }), fileName);
    return this.request('POST', '/contracts', { body: form, idempotencyKey });
  }

  getContract(contractId) { return this.request('GET', `/contracts/${id(contractId, 'contractId')}`); }

  /** Envia um rascunho (`POST /contracts/{id}/send`). */
  sendContract(contractId, { idempotencyKey } = {}) {
    return this.request('POST', `/contracts/${id(contractId, 'contractId')}/send`, { idempotencyKey });
  }

  cancelContract(contractId) { return this.request('POST', `/contracts/${id(contractId, 'contractId')}/cancel`); }

  /** Etiquetas (`tags`, troca a lista) e campos personalizados (`customFields`, só as chaves enviadas). */
  updateContractLabels(contractId, labels) {
    return this.request('PUT', `/contracts/${id(contractId, 'contractId')}/labels`, { body: labels });
  }

  /** Muda o departamento dono do contrato; `null` = toda a empresa. */
  setContractDepartment(contractId, departmentId) {
    return this.request('PUT', `/contracts/${id(contractId, 'contractId')}/department`, { body: { departmentId: departmentId ?? null } });
  }

  resendSignerLink(contractId, signerId) {
    return this.request('POST', `/contracts/${id(contractId, 'contractId')}/signers/${id(signerId, 'signerId')}/resend`);
  }

  /**
   * Só com chave de teste: faz o papel do signatário (`view`, `sign`, `decline`, `delivery_failed`).
   * @param {{ action: 'view'|'sign'|'decline'|'delivery_failed', reason?: string }} simulation
   */
  simulateSigner(contractId, signerId, simulation) {
    return this.request('POST', `/contracts/${id(contractId, 'contractId')}/signers/${id(signerId, 'signerId')}/simulate`, { body: simulation });
  }

  /** Linha do tempo do contrato. */
  listContractEvents(contractId) { return this.request('GET', `/contracts/${id(contractId, 'contractId')}/events`); }

  /** PDF enviado para assinatura, em bytes. */
  getContractDocument(contractId) {
    return this.request('GET', `/contracts/${id(contractId, 'contractId')}/document`, { binary: true });
  }

  /** PDF assinado (depois do evento `contract.signed_document_ready`), em bytes. */
  getSignedDocument(contractId) {
    return this.request('GET', `/contracts/${id(contractId, 'contractId')}/signed-document`, { binary: true });
  }

  listContractFields() { return this.request('GET', '/contract-fields'); }

  listContractTags() { return this.request('GET', '/contract-tags'); }

  listDepartments() { return this.request('GET', '/departments'); }

  // ---------- Webhooks ----------

  listWebhooks() { return this.request('GET', '/webhooks'); }

  /** Cadastra um endereço; o segredo (`secret`) só vem nesta resposta. */
  createWebhook(webhook) { return this.request('POST', '/webhooks', { body: webhook }); }

  deleteWebhook(webhookId) { return this.request('DELETE', `/webhooks/${id(webhookId, 'webhookId')}`); }

  /** Manda um evento `webhook.test` só para este endereço. */
  testWebhook(webhookId) { return this.request('POST', `/webhooks/${id(webhookId, 'webhookId')}/test`); }

  // ---------- Embed de templates ----------

  listEmbedOrigins() { return this.request('GET', '/embed/origins'); }

  createEmbedOrigin(origin) {
    return this.request('POST', '/embed/origins', { body: typeof origin === 'string' ? { origin } : origin });
  }

  deleteEmbedOrigin(originId) { return this.request('DELETE', `/embed/origins/${id(originId, 'originId')}`); }

  /** Sessão para mostrar a tela de templates num iframe; o link abre uma vez. */
  createEmbedSession(session = {}) { return this.request('POST', '/embed/sessions', { body: session }); }

  revokeEmbedSession(sessionId) { return this.request('DELETE', `/embed/sessions/${id(sessionId, 'sessionId')}`); }
}

/**
 * Confere a assinatura de um webhook e devolve o evento.
 * @param {string|Uint8Array} rawBody O corpo cru, exatamente como chegou (ex.: `express.raw()`), antes de converter o JSON.
 * @param {string} signatureHeader O cabeçalho `X-Contratos-Signature`.
 * @param {string} secret O segredo do webhook (`whsec_…`).
 * @param {{ toleranceSeconds?: number, now?: number }} [options] `now` em segundos Unix (para testes).
 * @throws {ContratosSignatureError} Quando não confere ou o evento é mais velho que a tolerância (5 min).
 */
export function verifyWebhook(rawBody, signatureHeader, secret, { toleranceSeconds = 300, now } = {}) {
  if (!secret) throw new TypeError('Informe o segredo do webhook (whsec_…).');
  const parts = {};
  for (const pair of String(signatureHeader ?? '').split(',')) {
    const at = pair.indexOf('=');
    if (at > 0) parts[pair.slice(0, at).trim()] = pair.slice(at + 1).trim();
  }
  const timestamp = Number(parts.t);
  if (!parts.v1 || !Number.isFinite(timestamp)) throw new ContratosSignatureError('Cabeçalho X-Contratos-Signature ausente ou malformado.');

  const body = typeof rawBody === 'string' ? Buffer.from(rawBody, 'utf8') : Buffer.from(rawBody);
  const expected = createHmac('sha256', secret).update(`${parts.t}.`).update(body).digest('hex');
  const given = Buffer.from(parts.v1);
  if (given.length !== expected.length || !timingSafeEqual(given, Buffer.from(expected))) {
    throw new ContratosSignatureError('A assinatura não confere: confira o segredo e use o corpo cru da requisição.');
  }
  const current = now ?? Date.now() / 1000;
  if (Math.abs(current - timestamp) > toleranceSeconds) {
    throw new ContratosSignatureError('Evento fora da janela de tempo (possível reenvio de um evento antigo).');
  }
  return JSON.parse(body.toString('utf8'));
}

export default Contratos;
