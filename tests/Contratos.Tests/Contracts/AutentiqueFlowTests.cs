using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contratos.Tests.Contracts;

/// <summary>Fluxo completo com o provedor Autentique: GraphQL, webhooks assinados, PDF assinado e reconciliação.</summary>
[Collection(AutentiqueCollection.Name)]
public sealed class AutentiqueFlowTests(AutentiqueApiFactory factory)
{
    private FakeAutentique Autentique => factory.Autentique;

    private async Task<(TestAccount Admin, Guid Id)> SentAsync(string title = "Prestação de serviços")
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var id = (await (await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title })).JsonAsync()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{id}", new
        {
            title,
            variableValues = new Dictionary<string, string> { ["contratante.nome"] = "Café Aurora Ltda", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "1500,50" },
            signingMode = "Sequential",
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email", role = "Contratante" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "João Pereira", phone = "+55 (11) 98765-4321", deliveryMethod = "WhatsApp", role = "Contratado", cpf = "529.982.247-25" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{id}/send", null)).StatusCode);
        await factory.ProcessBackgroundAsync();
        return (admin, id);
    }

    private async Task<Contract> LoadAsync(Guid id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Contracts.IgnoreQueryFilters().Include(c => c.Signers).AsNoTracking().SingleAsync(c => c.Id == id);
    }

    private async Task<int> EventCountAsync(Guid id, string type)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ContractEvents.IgnoreQueryFilters().CountAsync(e => e.ContractId == id && e.Type == type);
    }

    private async Task<HttpStatusCode> PostWebhookAsync(string body, string signature)
    {
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/autentique")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Autentique-Signature", signature);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task Sends_the_document_with_signers_mapped_to_autentique_fields()
    {
        var (admin, id) = await SentAsync();

        var contract = await LoadAsync(id);
        Assert.NotNull(contract.AutentiqueDocumentId);
        var create = Autentique.Mutations("createDocument").Last(r => r.Variables!["document"]!["name"]!.GetValue<string>().StartsWith("Prestação", StringComparison.Ordinal));
        Assert.Equal($"Bearer {FakeAutentique.ApiKey}", create.Authorization);
        Assert.Contains("sandbox: true", create.Query);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(create.File!, 0, 4));

        var document = create.Variables!["document"]!;
        Assert.True(document["sortable"]!.GetValue<bool>());
        Assert.True(document["refusable"]!.GetValue<bool>());
        Assert.Equal("pt-BR", document["locale"]!["language"]!.GetValue<string>());
        Assert.Contains("enviou este documento", document["message"]!.GetValue<string>());

        var signers = create.Variables["signers"]!.AsArray();
        Assert.Equal("marina@cliente.com.br", signers[0]!["email"]!.GetValue<string>());
        Assert.Equal("SIGN", signers[0]!["action"]!.GetValue<string>());
        Assert.Null(signers[0]!["phone"]);
        Assert.Equal("+5511987654321", signers[1]!["phone"]!.GetValue<string>());
        Assert.Equal("DELIVERY_METHOD_WHATSAPP", signers[1]!["delivery_method"]!.GetValue<string>());
        Assert.Equal("52998224725", signers[1]!["configs"]!["cpf"]!.GetValue<string>());
        // Template sem campos de assinatura nem rubrica: a Autentique decide (assinaturas na página de auditoria).
        Assert.Null(signers[0]!["positions"]);

        // A Autentique devolveu as assinaturas fora de ordem e com o dono da conta junto: o vínculo é pelo contato.
        var ids = Autentique.Documents[contract.AutentiqueDocumentId!];
        var ordered = contract.SignersInSendOrder();
        Assert.Equal(ids[0], ordered[0].AutentiquePublicId);
        Assert.Equal(ids[1], ordered[1].AutentiquePublicId);
        Assert.StartsWith("https://assina.ae/", ordered[0].ShortLink);

        // Sem simulador com o provedor real.
        var detail = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}")).JsonAsync();
        Assert.False(detail.GetProperty("permissions").GetProperty("canSimulate").GetBoolean());
    }

    [Fact]
    public async Task Signature_fields_and_initials_from_the_template_become_autentique_positions()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var created = await (await admin.Client.PostAsync("/api/v1/templates", new { name = "Locação com campos" })).JsonAsync();
        var templateId = created.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/templates/{templateId}", new
        {
            name = "Locação com campos",
            bodyHtml = "<p>Locação.</p><p>{{assinatura Locador}}</p><p>{{assinatura Locatário}}</p><p>{{assinatura Testemunha}}</p>",
            variables = Array.Empty<object>(),
            defaultSignerRoles = new object[]
            {
                new { role = "Locador", action = "Sign", order = 1 },
                new { role = "Locatário", action = "Sign", order = 2 },
                new { role = "Testemunha", action = "SignAsWitness", order = 3 },
            },
            initialsOnEveryPage = true,
        })).StatusCode);
        var published = await (await admin.Client.PostAsync($"/api/v1/templates/{templateId}/publish")).JsonAsync();
        Assert.True(published.GetProperty("current").GetProperty("initialsOnEveryPage").GetBoolean());

        var id = (await (await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Locação com campos" })).JsonAsync()).GetProperty("id").GetGuid();
        // Papéis escritos de outro jeito (sem acento, minúsculas) também valem.
        foreach (var (name, email, role, action) in new[]
        {
            ("Paulo Locador", "paulo@cliente.com.br", "Locador", "Sign"),
            ("Lia Locatária", "lia@cliente.com.br", "locatario", "Sign"),
            ("Teo Testemunha", "teo@cliente.com.br", "Testemunha", "SignAsWitness"),
        })
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
                new { name, email, deliveryMethod = "Email", role, action })).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{id}/send", null)).StatusCode);
        await factory.ProcessBackgroundAsync();

        var create = Autentique.Mutations("createDocument").Last(r => r.Variables!["document"]!["name"]!.GetValue<string>().StartsWith("Locação com campos", StringComparison.Ordinal));
        var signers = create.Variables!["signers"]!.AsArray();
        string Positions(int i) => signers[i]!["positions"]!.ToJsonString();

        // O leitor de teste põe os campos na página 1, x 10, y 50, 51, 52… na ordem do documento.
        Assert.Equal("""[{"x":"10","y":"50","angle":0,"scale":1,"element":"SIGNATURE","z":1},{"x":"80","y":"92.5","angle":0,"scale":1,"element":"SQUARE_INITIALS","mode":"ALL"}]""", Positions(0));
        Assert.Equal("""[{"x":"10","y":"51","angle":0,"scale":1,"element":"SIGNATURE","z":1},{"x":"71","y":"92.5","angle":0,"scale":1,"element":"SQUARE_INITIALS","mode":"ALL"}]""", Positions(1));
        // Testemunha assina no campo dela e não rubrica.
        Assert.Equal("""[{"x":"10","y":"52","angle":0,"scale":1,"element":"SIGNATURE","z":1}]""", Positions(2));
    }

    [Fact]
    public async Task Every_signer_gets_a_sign_link_that_disappears_once_they_cannot_sign()
    {
        var (admin, id) = await SentAsync("Links de assinatura");
        var contract = await LoadAsync(id);
        var ids = Autentique.Documents[contract.AutentiqueDocumentId!];

        // E-mail e WhatsApp: a Autentique não devolve link no createDocument, então cada um é pedido à parte.
        var ordered = contract.SignersInSendOrder();
        Assert.Equal(FakeAutentique.LinkFor(ids[0]), ordered[0].ShortLink);
        Assert.Equal(FakeAutentique.LinkFor(ids[1]), ordered[1].ShortLink);
        var linkRequests = Autentique.Mutations("createLinkToSignature").Select(r => r.Query!).ToList();
        Assert.Contains(linkRequests, q => q.Contains(ids[0], StringComparison.Ordinal));
        Assert.Contains(linkRequests, q => q.Contains(ids[1], StringComparison.Ordinal));

        var key = (await (await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "CRM" })).JsonAsync()).GetProperty("token").GetString()!;
        using var api = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        api.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        async Task<Dictionary<string, JsonElement>> SignersAsync() =>
            (await (await api.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync()).GetProperty("signers").EnumerateArray()
                .ToDictionary(s => s.GetProperty("name").GetString()!, s => s);

        var signers = await SignersAsync();
        Assert.Equal(FakeAutentique.LinkFor(ids[0]), signers["Marina Costa"].GetProperty("signLink").GetString());
        Assert.Equal(FakeAutentique.LinkFor(ids[1]), signers["João Pereira"].GetProperty("signLink").GetString());
        Assert.Equal("whatsapp", signers["João Pereira"].GetProperty("deliveryMethod").GetString());

        // Quem assinou não tem mais link; quem falta continua com o dele.
        var (signed, signature) = FakeAutentique.Webhook("signature.accepted", new JsonObject { ["public_id"] = FakeAutentique.Dashed(ids[0]) });
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(signed, signature));
        await factory.ProcessBackgroundAsync();
        signers = await SignersAsync();
        Assert.Equal("signed", signers["Marina Costa"].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, signers["Marina Costa"].GetProperty("signLink").ValueKind);
        Assert.Equal(FakeAutentique.LinkFor(ids[1]), signers["João Pereira"].GetProperty("signLink").GetString());

        // Cancelado: nenhum link.
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync($"/api/public/v1/contracts/{id}/cancel", null)).StatusCode);
        Assert.All((await SignersAsync()).Values, s => Assert.Equal(JsonValueKind.Null, s.GetProperty("signLink").ValueKind));
    }

    [Fact]
    public async Task A_failure_creating_sign_links_does_not_create_the_document_twice()
    {
        Autentique.FailSignLink = true;
        try
        {
            var (_, id) = await SentAsync("Sem links da Autentique");
            var contract = await LoadAsync(id);
            Assert.NotNull(contract.AutentiqueDocumentId);
            Assert.All(contract.Signers, s => Assert.Null(s.ShortLink));
            Assert.Single(Autentique.Mutations("createDocument"),
                r => r.Variables!["document"]!["name"]!.GetValue<string>().StartsWith("Sem links", StringComparison.Ordinal));
        }
        finally
        {
            Autentique.FailSignLink = false;
        }
    }

    [Fact]
    public async Task Signed_webhooks_drive_the_contract_to_completed_and_archive_the_signed_pdf()
    {
        var (admin, id) = await SentAsync();
        var docId = (await LoadAsync(id)).AutentiqueDocumentId!;
        var ids = Autentique.Documents[docId];

        // Assinatura inválida: recusado, nada gravado.
        var (viewed, viewedSig) = FakeAutentique.Webhook("signature.viewed", new JsonObject { ["public_id"] = FakeAutentique.Dashed(ids[0]), ["document"] = docId });
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(viewed, FakeAutentique.Sign(viewed, "outro-secret")));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(viewed, ""));

        // Válido e reentregue: aplicado uma vez só.
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(viewed, viewedSig));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(viewed, viewedSig.ToUpperInvariant()));
        await factory.ProcessBackgroundAsync();
        Assert.Equal(1, await EventCountAsync(id, ContractEventTypes.SignerViewed));

        // Formato alternativo da documentação: recurso direto em data, documento como objeto.
        // Assinado com o secret do segundo endpoint (o de eventos de assinatura).
        var (signed1, _) = FakeAutentique.Webhook("signature.accepted",
            new JsonObject { ["public_id"] = FakeAutentique.Dashed(ids[0]), ["document"] = new JsonObject { ["id"] = docId } }, resourceUnderObject: false);
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(signed1, FakeAutentique.Sign(signed1, FakeAutentique.SecondWebhookSecret)));
        // Sem o documento no evento: o contrato é achado pela assinatura.
        var (signed2, sig2) = FakeAutentique.Webhook("signature.accepted", new JsonObject { ["public_id"] = FakeAutentique.Dashed(ids[1]) });
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(signed2, sig2));
        // Evento que o sistema não usa: aceito e ignorado.
        var (updated, updatedSig) = FakeAutentique.Webhook("document.updated", new JsonObject { ["id"] = docId });
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(updated, updatedSig));
        var (finished, finishedSig) = FakeAutentique.Webhook("document.finished", new JsonObject { ["id"] = docId });
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(finished, finishedSig));

        await factory.ProcessBackgroundAsync(); // eventos + guarda do PDF assinado

        var contract = await LoadAsync(id);
        Assert.Equal(ContractStatus.Completed, contract.Status);
        Assert.All(contract.Signers, s => Assert.Equal(SignerStatus.Signed, s.Status));
        Assert.NotNull(contract.SignedDocumentKey);

        var pdf = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/signed-document")).Content.ReadAsByteArrayAsync();
        Assert.Equal(FakeAutentique.SignedPdf, pdf);
        // O link do arquivo não é da Autentique: o token da API não vai junto.
        Assert.Null(Autentique.Requests.Last(r => r.Url == FakeAutentique.SignedPdfUrl).Authorization);
    }

    [Fact]
    public async Task Cancelling_blocks_signing_and_deletes_the_document_in_autentique()
    {
        var (admin, id) = await SentAsync();
        var docId = (await LoadAsync(id)).AutentiqueDocumentId!;

        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/cancel")).StatusCode);
        await factory.ProcessBackgroundAsync();

        var block = Autentique.Mutations("updateDocument").Last(r => r.Variables!["id"]!.GetValue<string>() == docId);
        var deadline = DateTimeOffset.Parse(block.Variables!["document"]!["deadline_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(deadline <= DateTimeOffset.UtcNow.AddSeconds(5));
        Assert.Contains(Autentique.Mutations("deleteDocument"), r => r.Query!.Contains(docId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resend_goes_out_at_once_and_a_refusal_for_being_too_soon_is_shown_not_hidden()
    {
        var (admin, id) = await SentAsync();
        var signer = (await LoadAsync(id)).Signers.Single(s => s.Email == "marina@cliente.com.br");
        var url = $"/api/v1/contracts/{id}/signers/{signer.Id}/resend";

        // Sem esperar a outbox: a mutation sai durante a requisição.
        var before = Autentique.Mutations("resendSignatures").Count();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.SendAsync(HttpMethod.Post, url, null)).StatusCode);
        var sent = Autentique.Mutations("resendSignatures").ToList();
        Assert.Equal(before + 1, sent.Count);
        Assert.Contains(signer.AutentiquePublicId!, sent.Last().Query!, StringComparison.Ordinal);
        Assert.Equal(1, await EventCountAsync(id, ContractEventTypes.LinkResent));

        Autentique.RefuseResend = true;
        try
        {
            var refused = await admin.Client.SendAsync(HttpMethod.Post, url, null);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var problem = await refused.JsonAsync();
            Assert.Equal("resend_too_soon", problem.GetProperty("code").GetString());
            Assert.Contains("Marina Costa", problem.GetProperty("title").GetString(), StringComparison.Ordinal);
            // A linha do tempo não diz "Link reenviado" quando nada saiu.
            Assert.Equal(1, await EventCountAsync(id, ContractEventTypes.LinkResent));
        }
        finally
        {
            Autentique.RefuseResend = false;
        }
    }

    [Fact]
    public async Task Reconciliation_applies_what_the_webhooks_missed()
    {
        var (admin, id) = await SentAsync();
        var docId = (await LoadAsync(id)).AutentiqueDocumentId!;
        foreach (var publicId in Autentique.Documents[docId])
            Autentique.SignatureState[publicId] = (DateTimeOffset.UtcNow.AddHours(-30), DateTimeOffset.UtcNow.AddHours(-29));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE contracts SET sent_at = now() - interval '2 days' WHERE id = {id}");
        }

        await factory.ProcessBackgroundAsync(); // consulta e aplica
        await factory.ProcessBackgroundAsync(); // guarda o PDF assinado

        var contract = await LoadAsync(id);
        Assert.Equal(ContractStatus.Completed, contract.Status);
        Assert.NotNull(contract.ProviderCheckedAt);
        Assert.NotNull(contract.SignedDocumentKey);
        Assert.Equal(2, await EventCountAsync(id, ContractEventTypes.SignerSigned));

        // Já consultado e concluído: não volta a perguntar.
        bool IsStatusQuery(FakeAutentique.Captured r) => r.Query?.Contains(docId, StringComparison.Ordinal) == true && r.Query.Contains("rejected", StringComparison.Ordinal);
        var queries = Autentique.Requests.Count(IsStatusQuery);
        await factory.ProcessBackgroundAsync();
        Assert.Equal(queries, Autentique.Requests.Count(IsStatusQuery));
    }

    [Fact]
    public async Task Rate_limit_is_retried_and_out_of_credits_ends_as_send_error()
    {
        var before = Autentique.Mutations("createDocument").Count();
        Autentique.FailNext = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("""{"message":"Too Many Attempts."}""") };
        var (_, id) = await SentAsync("Com limite");
        Assert.NotNull((await LoadAsync(id)).AutentiqueDocumentId); // a outbox tentou de novo (espera 0 nos testes)
        Assert.Equal(before + 2, Autentique.Mutations("createDocument").Count());

        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var draftId = (await (await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Sem créditos" })).JsonAsync()).GetProperty("id").GetGuid();
        await admin.Client.PutAsync($"/api/v1/contracts/{draftId}", new
        {
            title = "Sem créditos",
            variableValues = new Dictionary<string, string> { ["contratante.nome"] = "X", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "10" },
        });
        await admin.Client.PostAsync($"/api/v1/contracts/{draftId}/signers", new { name = "Ana", email = "ana@x.com.br", deliveryMethod = "Email", role = "Parte" });
        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{draftId}/send", null)).StatusCode);
        Autentique.FailCreateDocument = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"errors":[{"message":"unavailable_credits"}],"data":{"createDocument":null}}""", Encoding.UTF8, "application/json"),
        };
        try
        {
            for (var i = 0; i < 5; i++)
                await factory.ProcessBackgroundAsync();
        }
        finally
        {
            Autentique.FailCreateDocument = null;
        }

        var failed = await (await admin.Client.GetAsync($"/api/v1/contracts/{draftId}")).JsonAsync();
        Assert.Contains("sem créditos", failed.GetProperty("sendError").GetString());
        // A equipe da plataforma foi avisada (cinco recusas, no máximo um e-mail por dia).
        Assert.InRange(factory.Emails.To(AutentiqueApiFactory.AlertEmail).Count, 1, 2);
    }

    private async Task<(TestAccount Admin, Guid Id)> DraftWithBadEmailAsync()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var id = (await (await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Com e-mail recusado" })).JsonAsync()).GetProperty("id").GetGuid();
        await admin.Client.PutAsync($"/api/v1/contracts/{id}", new
        {
            title = "Com e-mail recusado",
            variableValues = new Dictionary<string, string> { ["contratante.nome"] = "X", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "10" },
        });
        await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers", new { name = "Ana Souza", email = "ana+teste@cliente.com.br", deliveryMethod = "Email", role = "Parte" });
        return (admin, id);
    }

    [Fact]
    public async Task Rejected_data_fails_at_once_with_a_readable_message_and_can_be_fixed_in_draft()
    {
        var (admin, id) = await DraftWithBadEmailAsync();
        var before = Autentique.Mutations("createDocument").Count();
        Autentique.FailCreateDocument = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"errors":[{"message":"validation","extensions":{"validation":{"signers.0.email":["format_is_invalid"]},"category":"validation"}}],"data":{"createDocument":null}}""", Encoding.UTF8, "application/json"),
        };
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{id}/send", null)).StatusCode);
            await factory.ProcessBackgroundAsync();
        }
        finally
        {
            Autentique.FailCreateDocument = null;
        }

        // Uma tentativa só: repetir os mesmos dados daria o mesmo erro.
        Assert.Equal(before + 1, Autentique.Mutations("createDocument").Count());
        var failed = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}")).JsonAsync();
        var error = failed.GetProperty("sendError").GetString();
        Assert.Contains("o e-mail de Ana Souza (formato inválido)", error);
        Assert.True(failed.GetProperty("permissions").GetProperty("canReturnToDraft").GetBoolean());

        // Volta para rascunho, corrige o signatário e envia de novo.
        var draft = await admin.Client.PostAsync($"/api/v1/contracts/{id}/return-to-draft");
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        var body = await draft.JsonAsync();
        Assert.Equal("Draft", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("hasDocument").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("sendError").ValueKind);
        Assert.Equal(1, await EventCountAsync(id, ContractEventTypes.ReturnedToDraft));
        // De novo não dá: já é rascunho.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/return-to-draft")).StatusCode);

        var signerId = body.GetProperty("signers")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{id}/signers/{signerId}",
            new { name = "Ana Souza", email = "ana@cliente.com.br", deliveryMethod = "Email", role = "Parte" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{id}/send", null)).StatusCode);
        await factory.ProcessBackgroundAsync();

        var contract = await LoadAsync(id);
        Assert.NotNull(contract.AutentiqueDocumentId);
        Assert.Equal("ana@cliente.com.br", Autentique.Mutations("createDocument").Last().Variables!["signers"]![0]!["email"]!.GetValue<string>());
    }

    [Fact]
    public async Task Low_balance_degrades_readiness_and_alerts_the_team_once_a_day()
    {
        // Outro teste da coleção (falta de créditos) pode já ter mandado o alerta do dia.
        var before = factory.Emails.To(AutentiqueApiFactory.AlertEmail).Count;
        Autentique.Balance = (3, 30);
        try
        {
            await factory.ProcessBackgroundAsync();
            var afterFirst = factory.Emails.To(AutentiqueApiFactory.AlertEmail);
            Assert.InRange(afterFirst.Count, Math.Max(before, 1), before + 1);
            if (afterFirst.Count > before)
                Assert.Contains("restam 3 documentos", afterFirst[^1].TextBody);

            await factory.ProcessBackgroundAsync(); // saldo ainda baixo: sem e-mail novo no mesmo dia
            Assert.Equal(afterFirst.Count, factory.Emails.To(AutentiqueApiFactory.AlertEmail).Count);
            Assert.All(afterFirst, m => Assert.Equal("Saldo baixo na Autentique", m.Subject));

            var ready = await (await factory.CreateApiClient().GetAsync("/health/ready")).JsonAsync();
            var checks = ready.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
            Assert.Equal("Degraded", checks["signature-balance"]);
        }
        finally
        {
            Autentique.Balance = (100, 1000);
            await factory.ProcessBackgroundAsync();
        }

        var after = await (await factory.CreateApiClient().GetAsync("/health/ready")).JsonAsync();
        Assert.Contains(after.GetProperty("checks").EnumerateArray(), c => c.GetProperty("name").GetString() == "signature-balance" && c.GetProperty("status").GetString() == "Healthy");
    }
}
