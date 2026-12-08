#!/usr/bin/env node
// Gera a coleção do Postman (v2.1, também importa no Insomnia e no Bruno) a partir do OpenAPI do portal.
// Rode depois de mudar o openapi.json:  node tools/sdk/gerar-postman.mjs
// O teste PublicApiSdkTests confere que a coleção tem exatamente as rotas do OpenAPI.

import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const docs = join(root, 'src', 'Contratos.Api', 'wwwroot', 'desenvolvedores');
const spec = JSON.parse(readFileSync(join(docs, 'openapi.json'), 'utf8'));
const output = join(docs, 'sdk', 'contratos.postman_collection.json');

// Corpos de exemplo por operação: valores que a API aceita de verdade (CPF válido, canal existente).
const EXAMPLES = {
  createContract: {
    templateId: '{{templateId}}',
    title: 'Consultoria Café Aurora',
    externalReference: 'pedido-4521',
    variables: { 'contratante.nome': 'Café Aurora Ltda', 'contratante.cpf': '529.982.247-25', valor: '1500,50' },
    signers: [{ name: 'Marina Costa', email: 'marina@cafeaurora.com.br', deliveryMethod: 'email' }],
    send: false,
  },
  updateContractLabels: { tags: ['VIP'], customFields: {} },
  setContractDepartment: { departmentId: null },
  simulateSigner: { action: 'sign' },
  createWebhook: { url: 'https://crm.exemplo.com.br/webhooks/contratos', description: 'CRM', events: ['contract.completed', 'contract.signed_document_ready'] },
  createEmbedOrigin: { origin: 'https://crm.exemplo.com.br' },
  createEmbedSession: { permissions: ['edit', 'publish'], user: { id: 'usuario-42', name: 'Marina Costa' }, parentOrigin: 'https://crm.exemplo.com.br', expiresInMinutes: 60 },
};

// O {id} de cada rota vira uma variável com nome que diz o que é.
const PATH_VARIABLES = {
  templates: 'templateId', contracts: 'contractId', signers: 'signerId',
  webhooks: 'webhookId', origins: 'originId', sessions: 'sessionId',
};

function urlFor(path, parameters) {
  const segments = path.split('/').filter(Boolean);
  const variables = [];
  const pathParts = segments.map((segment, i) => {
    const match = /^\{(.+)\}$/.exec(segment);
    if (!match) return segment;
    const name = match[1];
    variables.push({ key: name, value: `{{${PATH_VARIABLES[segments[i - 1]] ?? name}}}` });
    return `:${name}`;
  });
  const query = parameters.filter((p) => p.in === 'query').map((p) => ({
    key: p.name,
    value: '',
    disabled: true,
    ...(p.description ? { description: p.description } : {}),
  }));
  return {
    raw: `{{baseUrl}}/${pathParts.join('/')}`,
    host: ['{{baseUrl}}'],
    path: pathParts,
    ...(query.length ? { query } : {}),
    ...(variables.length ? { variable: variables } : {}),
  };
}

const folders = new Map();
for (const [path, operations] of Object.entries(spec.paths)) {
  for (const [method, op] of Object.entries(operations)) {
    if (!['get', 'post', 'put', 'delete', 'patch'].includes(method)) continue;
    const parameters = [...(operations.parameters ?? []), ...(op.parameters ?? [])];
    const header = [];
    if (parameters.some((p) => p.in === 'header' && p.name === 'Idempotency-Key')) {
      header.push({ key: 'Idempotency-Key', value: '{{$guid}}', description: 'Valor único da operação no seu sistema (ex.: o id do pedido).' });
    }
    const request = {
      method: method.toUpperCase(),
      header,
      url: urlFor(path, parameters),
      description: [op.summary, op.description].filter(Boolean).join('\n\n'),
    };
    if (op.requestBody) {
      header.push({ key: 'Content-Type', value: 'application/json' });
      request.body = {
        mode: 'raw',
        raw: JSON.stringify(EXAMPLES[op.operationId] ?? {}, null, 2),
        options: { raw: { language: 'json' } },
      };
    }
    const tag = op.tags?.[0] ?? 'Outros';
    if (!folders.has(tag)) folders.set(tag, []);
    folders.get(tag).push({ name: op.summary ?? op.operationId, request });
  }
}

const collection = {
  info: {
    name: spec.info.title,
    description: `${spec.info.description}\n\nAntes de usar: em Variables, troque baseUrl pelo endereço do Contratos e apiKey pela sua chave (comece com uma chave de teste, ctr_test_…). Gerada a partir do OpenAPI ${spec.info.version}.`,
    version: spec.info.version,
    schema: 'https://schema.getpostman.com/json/collection/v2.1.0/collection.json',
  },
  auth: { type: 'bearer', bearer: [{ key: 'token', value: '{{apiKey}}', type: 'string' }] },
  variable: [
    { key: 'baseUrl', value: 'https://app.exemplo.com.br/api/public/v1' },
    { key: 'apiKey', value: 'ctr_test_COLE_A_SUA_CHAVE' },
    ...Object.values(PATH_VARIABLES).map((key) => ({ key, value: '' })),
  ],
  item: [...folders.entries()].map(([name, item]) => ({ name, item })),
};

writeFileSync(output, `${JSON.stringify(collection, null, 2)}\n`);
console.log(`Coleção gravada em ${output} (${[...folders.values()].flat().length} rotas).`);
