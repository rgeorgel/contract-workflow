# contract-workflow

SaaS de workflow de contratos: templates com variáveis, geração de contratos e assinatura pela Autentique (e-mail, WhatsApp ou SMS).

## Estado atual

**Fase 1 (fundação)**
- Landing page (`/`), cadastro de organização com confirmação de e-mail, login e recuperação de senha
- Convite de usuários por e-mail (Admin), aceite do convite, perfis Admin, Editor e Leitor, desativação de acesso
- Configurações da organização (nome, lembrete, mensagem padrão, idioma) e uso do mês
- Isolamento entre organizações, antiforgery em toda escrita, rate limiting nas rotas de autenticação, CSP restritiva
- CI no GitHub Actions (build, testes com Postgres real e imagem Docker)

**Fase 2 (templates)**
- Criar, editar, duplicar, arquivar; corpo em HTML com variáveis `{{chave}}` tipadas (texto, número, data, moeda, CPF/CNPJ) trechos condicionais `{{#se chave}} … {{/se}}`, que só aparecem com a variável preenchida, e `{{chave | extenso}}` para moeda, número ou data por extenso ("mil e quinhentos reais", "2 de dezembro de 2026")
- Lugar da assinatura: `{{assinatura Papel}}` ("Inserir" → "Assinatura: papel" no editor) vira um espaço em branco no PDF, e a assinatura de quem tem aquele papel entra ali; opção "Pedir rubrica em todas as páginas" para quem assina. Ver [docs/operacao.md](docs/operacao.md#lugar-das-assinaturas-e-rubrica)
- Tipos Sim/Não e Lista de opções, com trechos `{{#se tem_fiador}}` e `{{#se pagamento = Parcelado}}` que entram conforme a resposta
- Como preencher, à escolha do autor: formulário (todos os campos numa tela) ou questionário guiado (perguntas com condições, montadas pelo texto); no contrato, o questionário também abre como formulário completo, com as mesmas regras
- Rascunho + versões publicadas imutáveis; concorrência otimista com ETag/If-Match
- Sanitização no servidor (sem scripts nem URLs externas, para o Gotenberg não buscar nada na rede) e pré-visualização com dados de exemplo

**Fase 3 (contratos e signatários)**
- Assistente em 4 passos: template → dados (formulário gerado pelas variáveis, validado por tipo) → signatários (papel, ordem, e-mail/WhatsApp/SMS) → revisar e enviar
- PDF gerado no Gotenberg, congelado no storage S3 com SHA-256; número sequencial por organização
- Envio pela outbox com retentativa (1, 5, 15, 60 min); depois de 5 falhas o contrato mostra "Erro no envio" com "Tentar de novo"
- Webhooks em `/api/v1/webhooks/autentique` (HMAC-SHA256, idempotentes via `webhook_inbox`); expiração automática
- Tela de detalhe com progresso, linha do tempo, downloads, cancelar, reenviar link e excluir (vai para a lixeira)
- Provedor **fake** para desenvolvimento: na tela do contrato, a faixa "Simular" faz o papel do signatário (abrir, assinar, recusar, falha na entrega)

**Envelope (vários documentos num contrato)**
- No assistente, escolher mais de um template monta um envelope (até 10 documentos, na ordem escolhida), por exemplo contrato de trabalho + termo LGPD + autorização de imagem
- Um PDF só (cada documento começa numa página nova), um link por signatário e um status para o conjunto; conta como 1 contrato na cota
- Variáveis com a mesma chave são preenchidas uma vez e valem em todos os documentos (rótulo e tipo do primeiro que declara, obrigatória se algum exigir); papéis sugeridos de todos os templates
- No rascunho dá para adicionar ou tirar documentos (`PUT /api/v1/contracts/{id}/documents`); cada documento mantém a versão que já usava, e os valores que só o documento tirado usava saem junto
- API pública: `additionalTemplateIds` na criação e `documents` nas respostas e webhooks; o filtro `templateId` acha envelopes em que o template é qualquer um dos documentos

**PDF pronto (sem template)**
- No assistente, "Enviar um PDF" usa um arquivo que já existe (até 20 MB, sem senha) no lugar do template. A etapa Dados some, e o arquivo vai para assinatura exatamente como chegou
- Etapa "Lugar da assinatura": clicar na página põe a assinatura de cada pessoa; dá para arrastar, mover pelas setas e pedir rubrica em todas as páginas. É opcional: sem lugar marcado, a assinatura sai na página de auditoria
- No rascunho dá para trocar o arquivo (os lugares marcados saem). Um PDF que já tem assinatura digital é aceito com aviso
- API pública: `POST /contracts` em `multipart/form-data` (`file` e `data`); `source` diz se o contrato é de `template` ou `upload`
- Fora por enquanto: juntar PDF e template no mesmo envelope, vários PDFs, envio em lote com PDF e marcar os lugares pela API

**Agenda de contatos**
- Tela Contatos (`/contacts.html`): quem costuma assinar, com nome, e-mail, celular, CPF e canal preferido; busca sem acento por nome, e-mail ou trecho do celular/CPF; um contato por e-mail na organização
- No assistente, o nome do signatário busca na agenda enquanto se digita (↑/↓ e Enter); escolher preenche o resto. "Salvar nos contatos" (marcado por padrão) guarda ou atualiza a pessoa, sem apagar o que a agenda já sabia
- Cada signatário aponta para o contato (`contract_signers.contact_id`); "N contratos" na agenda abre a lista filtrada (`GET /api/v1/contracts?contactId=`). Excluir o contato não mexe nos contratos
- "Importar dos contratos" monta a agenda com os signatários antigos, uma pessoa por e-mail (ou CPF, ou celular + nome), com os dados do contrato mais recente; o lote e a API pública reconhecem quem já está na agenda
- Leitor consulta; Admin e Editor alteram

**Lixeira**
- Excluir (Admin ou quem criou) manda o contrato para a lixeira (`/trash.html`): ele some das listas, da busca, do painel e da API, mas continua guardado, com PDFs e histórico, e pode ser restaurado em até 30 dias. Na API pública, as rotas dele respondem `404 in_trash` (com `trashedAt` e `purgeAt`), e os webhooks `contract.trashed`, `contract.restored` e `contract.deleted` acompanham cada passo
- Contrato esperando assinatura precisa ser cancelado antes (`cancel_first`): os links não ficam valendo escondidos
- Depois de 30 dias o worker apaga de vez; "Apagar de vez" faz isso na hora, com confirmação pelo número. Some tudo (signatários, linha do tempo, notas, PDFs e, se pedido, o documento no provedor) e fica só o registro mínimo em `deletion_log`
- O Admin vê a lixeira inteira; os outros, o que criaram ou excluíram. API: `GET /api/v1/contracts/trash`, `POST …/trash/{id}/restore`, `DELETE …/trash/{id}?confirmNumber=`
- Filtro global com nome no EF (`Trash`): só a lixeira e o worker desligam, e o de organização continua valendo

**Notas internas**
- Na tela do contrato, notas da equipe ("@Maria, confere o valor?"), que nunca vão para quem assina, para o PDF, para a API pública nem para os webhooks
- `@` abre a lista de pessoas ativas da equipe (↑/↓ e Enter); as menções são reconhecidas no servidor, pelo nome, e quem é mencionado recebe e-mail (pela outbox) com o link direto para a nota
- Qualquer perfil escreve (o Leitor também: comentar não altera o contrato); apaga quem escreveu ou um Admin. Somem junto quando o contrato é apagado de vez

**Etiquetas e campos personalizados**
- Etiquetas livres (até 20 por contrato) e campos da organização (texto, número, data ou lista de opções, até 20), em qualquer status: organizam o contrato sem mudar o documento. A mesma etiqueta escrita de outro jeito ("vip", "VIP") fica com a grafia que já existe
- Admin cadastra os campos e renomeia, junta ou exclui etiquetas em todos os contratos de uma vez (Contratos → Etiquetas e campos, `/labels.html`); Admin e Editor preenchem na tela do contrato, na revisão do rascunho e em massa ("Etiquetar" na lista)
- Lista: filtros por etiqueta e pelos campos de lista de opções, na URL (`tag=`, `f.chave=`); a busca acha pelas etiquetas e pelos valores; a planilha exportada ganha as colunas
- API: `PUT /api/v1/contracts/{id}/labels` (o que não vier fica como está), `/api/v1/contract-fields` e `/api/v1/contract-tags`; na pública, `tags` e `customFields` no contrato e na criação, filtros `tag` e `field=chave:valor`, `GET /contract-fields` e `/contract-tags`
- Migration `ContractTagsAndFields`: colunas `tags` (text[], índice GIN) e `custom_fields` (jsonb) em `contracts`, tabela `contract_fields` e a busca refeita com as duas

**Departamentos e visibilidade**
- Contratos e templates podem ter um departamento dono (sem departamento = toda a empresa). O contrato novo já vem com o departamento do template ou, se a pessoa é de um só, com o dela; dá para mudar na criação, no detalhe do contrato (em qualquer status, com registro na linha do tempo) e em massa ("Departamento" na lista). O Admin escolhe o departamento do template no editor
- Opção "Cada departamento vê só o que é dele" (Usuários e departamentos, desligada por padrão): Editores e Leitores veem os contratos e templates de toda a empresa, os dos seus departamentos, os que criaram e aqueles em que assinam; quem precisa aprovar vê o contrato enquanto ele espera por essa aprovação. Admin, chave de API e o processamento em segundo plano veem tudo
- A regra dos contratos é um filtro global do EF (`Filters.Department` em `AppDbContext`): vale em lista, busca, painel, ações em massa, exportação e "Para assinar" sem cada tela repetir a conta. Só o fluxo de aprovação o desliga, para quem precisa agir
- Excluir um departamento deixa os contratos e templates dele para toda a empresa (a tela avisa quantos são)
- API: `GET /api/v1/departments/options` (seletores, qualquer perfil), `PUT /api/v1/departments/visibility`, `PUT /api/v1/contracts/{id}/department`, `PUT /api/v1/templates/{id}/department`, filtro `department=<id>|none` e ação em massa `department`; na pública, `department` no contrato e nos webhooks, `departmentId` na criação, filtro `department`, `GET /departments` e `PUT /contracts/{id}/department`
- Migration `DepartmentVisibility`: `department_id` (opcional, `ON DELETE SET NULL`) em `contracts` e `templates` e `department_visibility` em `organizations`; não mexe em dados

**Fase 5 (painel e busca)**
- Painel com contadores por status, pendentes há mais de 3 dias e concluídos recentes (`GET /api/v1/dashboard/summary`)
- Busca full-text em português sem acento (`tsvector` com config `pt_unaccent`, prefixo de palavra) em título, número, valores das variáveis e signatários, mais busca parcial por nome/e-mail (trigram)
- Filtros na URL: status, template, criado por, período de criação ou de conclusão
- Ações em massa na lista: marcar contratos (ou todos os do filtro, até 200) e reenviar o link a quem não assinou, cancelar, mandar para a lixeira, exportar a planilha (CSV para o Excel) ou baixar os PDFs num .zip; cada contrato segue as regras da tela dele, e o que não der volta com o motivo
- Busca rápida com `Ctrl+K` (`⌘K` no Mac) em qualquer tela: contratos, templates e páginas
- "Para eu assinar" (`/to-sign.html`, `GET /api/v1/contracts/to-sign`): quando quem está logado é signatário (pelo e-mail de acesso), a fila mostra o que já é a sua vez, com o documento ao lado. A assinatura abre o link exclusivo no provedor e, quando ela chega, a fila passa para o próximo. Também aparece no menu (com o número), no painel e na tela do contrato. Numa sessão de suporte, a fila aparece mas não deixa assinar

**Fase 6 (endurecimento)**
- `/health/live` e `/health/ready` (banco, storage, Gotenberg), sem detalhes internos na resposta
- Rate limit em toda a API (por usuário ou IP) além das rotas de autenticação; suporte a proxy reverso (`X-Forwarded-*`), HSTS, COOP/CORP, `no-store` nas respostas da API
- Logs sem dados pessoais (só ids de usuário e organização); revisão LGPD em [docs/lgpd.md](docs/lgpd.md)
- Backup diário do banco com retenção e script de restauração (serviço `backup` do Compose)
- Testes de ponta a ponta com Playwright (cadastro, template, contrato até o PDF assinado, busca, celular), também no CI

**Fase 4 (Autentique)**
- `SIGNATURE_PROVIDER=Autentique`: envio pela API GraphQL (upload multipart do PDF, e-mail/WhatsApp/SMS, CPF, ordem, prazo, lembrete), sandbox por configuração
- Webhooks reais (`signature.viewed/accepted/rejected/delivery_failed`, `document.finished/deleted`), com HMAC sobre o corpo bruto
- PDF assinado baixado e arquivado; cancelar vence o prazo e exclui o documento lá
- Reconciliação a cada 30 min para contratos em aberto há mais de 24 h (webhooks perdidos)
- Configuração em [docs/operacao.md](docs/operacao.md#assinatura-autentique)

**Fluxo de aprovação (ligado por padrão)**
- O contrato passa por aprovação antes de ir para assinatura. No padrão, o Editor pede a aprovação e o Admin aprova ou devolve com um comentário; o Admin que clica em Enviar aprova o próprio rascunho no envio (fica na linha do tempo)
- Editor visual em `/workflow.html` (Admin): status (Rascunho, Em análise, Aprovado) e as ações entre eles, criadas puxando uma seta de um status a outro. Cada ação diz quem pode fazer (perfis, pessoas, quem criou o contrato), se quem criou fica bloqueado (ninguém aprova o próprio contrato) e se exige comentário. Tem desfazer e refazer, organizar automático e conferência ao vivo (caminho até o Aprovado, ninguém preso em análise). Os outros perfis veem o desenho sem editar
- Em análise ou aprovado, o contrato fica travado para edição. Quem pode agir recebe e-mail e vê o contrato em "Aguardando sua aprovação" no painel e no filtro da lista. Quem criou é avisado quando o contrato é aprovado ou devolvido
- Cada contrato guarda uma cópia do fluxo quando sai do rascunho: mudar o desenho não mexe em quem já está em análise. Desligar a aprovação devolve os contratos em análise ao rascunho
- A API pública não passa pelo fluxo: a chave de API é criada por um Admin e envia direto. Mas ela vê onde cada rascunho está (`approval` no contrato e na lista, filtro `approval=review|approved`), não envia um rascunho em análise (`409 approval_required`) e recebe o webhook `contract.approval_changed` a cada ação

**Integrações (todos os planos)**
- API pública em `/api/public/v1` com chave por sistema (`Authorization: Bearer ctr_...`): templates, criar e enviar contrato numa chamada (com `Idempotency-Key` e `externalReference`), consultar, cancelar, reenviar link, linha do tempo e PDFs
- Webhooks assinados com HMAC para os eventos dos contratos, com novas tentativas por ~2 dias, histórico de entregas, "Entregar de novo" e proteção contra SSRF
- Embed de templates: o sistema do cliente mostra a tela de templates (editor, variáveis, pré-visualização, publicação) num iframe, com sessão criada pela API, permissões por sessão e só nos sites cadastrados
- Modo de teste: chaves `ctr_test_…` criam contratos de teste (provedor fake mesmo com a Autentique configurada, sem cota, numeração própria, invisíveis na tela e para as chaves de produção), com o signatário simulado por `POST /contracts/{id}/signers/{signerId}/simulate`, eventos só para webhooks de teste (`livemode: false`) e "Apagar contratos de teste" em Integrações
- Tela de Integrações (Admin) e portal público de documentação em `/desenvolvedores/`, com OpenAPI em `/desenvolvedores/openapi.json`
- Registro das chamadas da API na tela de Integrações (status, tempo, resposta dos erros, busca pelo `X-Request-Id`) e SDKs de um arquivo em JavaScript, Python e C#, mais a coleção do Postman, para baixar no portal. Testes conferem que o OpenAPI lista exatamente as rotas da API e todos os status, tipos da linha do tempo e eventos de webhook do código, e que o portal cita cada um
- Detalhes em [docs/operacao.md](docs/operacao.md#api-pública-e-webhooks)

**Portal super admin**
- Em `/superadmin/`, separado do app (contas, login e cookie próprios; contas criadas pela linha de comando): painel com cadastros, MRR e contratos; lista de organizações com plano, uso, atividade e último acesso; detalhe com linha do tempo
- Trocar plano, conceder créditos, suspender e reativar a conta, com registro de quem fez
- "Entrar como" um usuário do cliente (abre o app em outra aba, 1 hora, acesso total), com cada alteração registrada na auditoria
- Operação: filas (outbox, webhooks recebidos e entregues), contratos em "Erro no envio", saldo do provedor, health checks e worker, com os problemas no topo e "Tentar de novo" para o que desistiu
- Sucesso do cliente: nota de saúde por conta (acesso, queda nos envios, pagamento, cancelamento, integração), listas de contas em risco, oportunidades de upgrade e cadastros que não ativaram
- Funcionalidades: quantas organizações usaram cada recurso no período, com tendência e quem usou (contagem por organização e dia, sem dados pessoais e sem o "Entrar como")
- Voz do cliente: pesquisa de satisfação (NPS) no painel do app a cada 90 dias e "Sugerir melhoria" no menu, com a nota, os comentários e a fila de sugestões no portal
- Detalhes em [docs/operacao.md](docs/operacao.md#portal-super-admin)

## Rodando

Tudo em Docker (app em http://localhost:7700, e-mails em http://localhost:8026):

```bash
cp .env.example.local .env
docker compose up -d --build
```

O `docker-compose.override.yml` (Postgres local, Mailpit, portas de debug) entra automaticamente em desenvolvimento. No servidor, onde o banco é externo, use só o `docker-compose.yml`: veja [docs/operacao.md](docs/operacao.md#qual-arquivo-do-compose-é-lido) e o modelo [.env.example](.env.example) (o de desenvolvimento é o [.env.example.local](.env.example.local)).

Ou só os serviços de apoio no Docker e a app com `dotnet run` (também em http://localhost:7700; pare o container `app` antes):

```bash
docker compose up -d db mailpit
dotnet run --project src/Contratos.Api
```

As migrations são aplicadas na subida em desenvolvimento. A documentação da API fica em `/scalar` (só em Development).

## Documentação

- [docs/operacao.md](docs/operacao.md): health checks, proxy, limites, API pública e webhooks, backup e restauração
- `/desenvolvedores/`: documentação da API pública para os clientes (portal no próprio site)
- [docs/lgpd.md](docs/lgpd.md): dados pessoais, retenção e medidas técnicas

## Testes

Unitários e de integração (precisam do Docker: Testcontainers sobe um Postgres real):

```bash
dotnet test
```

### Testes visuais do PDF

Fazem parte do `dotnet test`. Cada modelo da galeria, mais um contrato sem dados, um envelope e um documento com todos os elementos do editor, vira PDF no Gotenberg. Cada página vira imagem e é comparada com a referência em `tests/Contratos.Tests/Pdf/Snapshots/`. O Gotenberg dos testes é a mesma versão do `docker-compose.yml`, com o `pdftoppm` no próprio container, então as imagens saem iguais no Mac e no Linux do CI.

Quando um caso falha, a página gerada e a diferença (em vermelho) ficam em `TestResults/pdf-visual/<caso>/`. No CI, ficam no artefato `pdf-visual`. Se a mudança é intencional (texto de um modelo, CSS do documento, versão nova do Gotenberg), gere as referências de novo e confira as imagens no diff antes do commit:

```bash
PDF_SNAPSHOTS=update dotnet test --filter PdfVisualTests
```

Para atualizar o Gotenberg, troque a versão no `docker-compose.yml` e em `tests/Contratos.Tests/Pdf/Dockerfile`. Um teste confere que as duas são iguais.

### De ponta a ponta

De ponta a ponta, numa stack própria e isolada (projeto `contratos-e2e`, porta 7710, provedor fake, sem Stripe). Ela não mexe na stack de desenvolvimento nem depende do `.env`:

```bash
cd e2e && npm ci && npx playwright install chromium && npm run test:isolado
```

`npm run stack:down` derruba a stack e apaga os dados dela. Também dá para rodar contra a stack de desenvolvimento (`npx playwright test`, porta 7700). Nesse caso, os testes que precisam simular a assinatura são pulados quando o provedor não é o fake, com o motivo na saída.

## Portas locais

Escolhidas para não colidir com serviços comuns; todas ajustáveis no `.env`.

| Serviço | Porta |
| --- | --- |
| App (Docker ou `dotnet run`) | 7700 |
| Postgres | 5434 |
| Mailpit (caixa de entrada) | 8026 |
| Mailpit (SMTP) | 1026 |
| S3 local (SeaweedFS) | 8333 |
| Gotenberg | 3005 |

## Estrutura

```text
src/
  Contratos.Domain/          entidades e regras (Organization, UserRole, Slug)
  Contratos.Application/     casos de uso, contratos de serviço, e-mails
  Contratos.Infrastructure/  EF Core, Identity, SMTP, migrations
  Contratos.Api/             endpoints, segurança, wwwroot (HTML + CSS + JS puro)
tests/
  Contratos.Tests/           unitários + integração (Testcontainers)
```

Nova migration:

```bash
dotnet ef migrations add <Nome> -p src/Contratos.Infrastructure -s src/Contratos.Api -o Persistence/Migrations
```
