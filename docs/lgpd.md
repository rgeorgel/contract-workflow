# LGPD: dados pessoais no sistema

Revisão da fase 6. Descreve o que o sistema guarda, para quê, onde e por quanto tempo. Não substitui parecer jurídico: a organização cliente é a **controladora** dos dados dos signatários; a plataforma atua como **operadora**.

## Inventário

| Dado | Titular | Onde fica | Finalidade | Retenção |
| --- | --- | --- | --- | --- |
| Nome, e-mail, hash da senha | Usuários internos | `users` | Acesso ao sistema | Enquanto a conta existir; desativar mantém o registro para auditoria |
| Nome, e-mail, telefone, CPF (opcional) | Signatários | `contract_signers` | Entregar o link e, com CPF, restringir quem assina | Até alguém da organização excluir o contrato |
| Nome, e-mail, telefone, CPF (opcional), canal preferido | Pessoas da agenda | `contacts` | Preencher signatários de novos contratos e reunir os contratos de cada pessoa | Até alguém da organização excluir o contato |
| Valores das variáveis (podem conter nomes, CPF/CNPJ, endereços) | Partes do contrato | `contracts.variable_values`, PDFs no bucket | Gerar o contrato | Até a exclusão do contrato |
| PDFs original e assinado | Partes do contrato | Bucket S3 privado (`org/{org}/contracts/{id}/`) | Prova do que foi assinado | Até a exclusão do contrato |
| PDF enviado pronto pelo cliente (o conteúdo é livre: pode ter qualquer dado, inclusive sensível) e o nome do arquivo | Partes do contrato e quem for citado | Bucket S3 privado (`org/{org}/contracts/{id}/`), `contracts.uploaded_pdf`; o nome do arquivo também em `contract_events` | Mandar para assinatura um documento que já existe | Até a exclusão do contrato; ao trocar o arquivo no rascunho, o anterior é apagado na hora |
| Eventos (visualizou, assinou, recusou, motivo da recusa) | Signatários | `contract_events` | Trilha de auditoria | Até a exclusão do contrato |
| Notas internas da equipe (texto livre, pode citar pessoas) e quem foi mencionado | Usuários internos e quem for citado | `contract_notes` | Combinar o contrato dentro da equipe | Até quem escreveu (ou um Admin) apagar a nota, ou o contrato ser apagado de vez |
| Número, título, quem excluiu, quando | — | `deletion_log` | Rastro mínimo de exclusão e contagem de uso | Indefinida (sem conteúdo do contrato nem dados dos signatários) |
| Payload dos webhooks | Signatários (ids do provedor) | `webhook_inbox` | Idempotência e reprocessamento | Ver "Pontos em aberto" |
| Chamadas da API pública: chave, método, caminho (sem a query string), status, tempo, id da requisição, `Idempotency-Key`, `User-Agent` e, só nos erros, o começo da resposta (pode citar o nome de um signatário, como em "ainda não é a vez de Marina") | Signatários, quando citados num erro | `api_request_logs` | Quem integra depurar a integração pela tela de Integrações (só Admins da própria organização) | 30 dias, até as 10 mil chamadas mais recentes da organização. O corpo enviado nunca é gravado |
| Uso das funcionalidades (organização, funcionalidade, dia, contagem) | — | `feature_usage` | Saber o que os clientes usam para decidir o que melhorar | Indefinida (sem dado pessoal: não registra quem usou nem o conteúdo) |
| Nota de 0 a 10, comentário opcional, quem respondeu | Usuários internos | `nps_responses` | Pesquisa de satisfação com o produto | Até a organização ser excluída; o comentário é opcional e a pessoa pode fechar sem responder |
| Texto da sugestão, tela de onde veio (sem a busca), quem sugeriu | Usuários internos | `suggestions` | Ouvir os pedidos de melhoria e, se preciso, falar com quem pediu | Até a organização ser excluída |

A agenda só recebe alguém quando um Admin ou Editor cadastra a pessoa, marca "Salvar nos contatos" ao adicionar um signatário ou pede "Importar dos contratos". O lote e a API pública só reconhecem quem já está nela (pelo e-mail ou CPF), sem criar contatos.

A exclusão é sempre pedida por um Admin ou por quem criou o contrato. Primeiro ele vai para a lixeira: some de todas as telas e da API, mas os dados continuam guardados por **30 dias**, para poder ser restaurado. Depois desse prazo (ou antes, com "Apagar de vez" e confirmação pelo número), o worker remove contrato, signatários, eventos, notas internas e PDFs (e, se foi pedido, o documento no provedor). Um pedido de eliminação do titular, portanto, se completa em até 30 dias, ou na hora com "Apagar de vez".

## Medidas técnicas

- **Isolamento por organização**: filtro global no EF Core (`organization_id`) e testes de integração que tentam ler, alterar, baixar e buscar dados de outra organização.
- **Segredos** (chave da Autentique, secret do webhook, credenciais S3 e SMTP) só em variáveis de ambiente, nunca no banco, no Git ou no frontend.
- **Bucket privado**: PDFs saem só pela API, que confere a organização; não há URL pública.
- **Logs sem dados pessoais**: o log de requisições registra caminho, status, `UserId` e `OrganizationId` (identificadores), nunca a query string; e-mails do sistema não registram destinatário nem assunto. O EF Core não registra valores de parâmetros (`EnableSensitiveDataLogging` desligado).
- **Senhas** com PBKDF2 (ASP.NET Core Identity), bloqueio após 5 tentativas, rate limit nas rotas de autenticação e na API.
- **Transporte**: cookies `Secure`/`HttpOnly`/`SameSite=Strict`, HSTS fora de desenvolvimento, CSP restritiva.
- **Templates sanitizados** e Gotenberg sem acesso à rede (o HTML de um cliente não consegue buscar dados internos).
- **API pública e webhooks**: as chaves de API ficam só como hash; o segredo de cada webhook fica cifrado (Data Protection). Os webhooks levam dados dos signatários (nome, e-mail, telefone, CPF) para o sistema que a própria organização cadastrou, só por `https` e só para endereços públicos (nada de rede interna). A organização é a controladora desse envio. No embed de templates, o sistema do cliente pode informar o nome de quem edita; ele fica no histórico de versões do template. As sessões guardam só o hash dos tokens e são apagadas 7 dias depois de vencer.

## Suboperadores

| Serviço | Dados que recebe | Observação |
| --- | --- | --- |
| Autentique | PDF, nome, e-mail/telefone, CPF dos signatários | Uma conta da plataforma para todos os clientes |
| Storage S3 | PDFs | Preferir região no Brasil (AWS sa-east-1, por exemplo) |
| SMTP | Nome e e-mail dos usuários internos | Confirmação de cadastro, convites, nova senha |

## Direitos do titular

- **Usuário interno**: o Admin desativa o acesso; exclusão definitiva hoje é manual (ver abaixo).
- **Signatário**: a organização cliente atende o pedido e, se for o caso, exclui o contrato. Tirar a pessoa da agenda (Contatos → Excluir) apaga o registro em `contacts` e deixa os contratos como estão. Como o contrato assinado pode ter obrigação legal de guarda, a decisão é dela.

## Pontos em aberto

- [ ] Limpar `webhook_inbox` processado após 30 dias (o payload tem ids do provedor e motivos de recusa).
- [ ] Exclusão definitiva de usuário interno (hoje: desativar). Respostas da pesquisa e sugestões apontam para o usuário; na exclusão, apagar essas linhas ou anonimizar.
- [ ] Exportação dos dados de uma organização (portabilidade) e encerramento de conta.
- [ ] Criptografia em repouso: ativar no Postgres gerenciado e no bucket (SSE) em produção.
- [ ] Contrato de operador com a Autentique e com o provedor de S3.
