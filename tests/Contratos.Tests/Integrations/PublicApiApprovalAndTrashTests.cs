using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Contratos.Tests.Integrations;

/// <summary>
/// A API pública e os webhooks acompanham o fluxo de aprovação e a lixeira da tela: o sistema do cliente vê em que
/// status o rascunho está, não pula uma análise pedida por alguém, e sabe quando um contrato foi para a lixeira,
/// voltou ou foi apagado de vez.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PublicApiApprovalAndTrashTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> Values = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    private HttpClient Public(string token)
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private async Task<HttpClient> KeyAsync(TestAccount admin)
    {
        var res = await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "CRM" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return Public((await res.JsonAsync()).GetProperty("token").GetString()!);
    }

    private static async Task<string> WebhookAsync(TestAccount admin, params string[] events)
    {
        var url = $"https://crm.test/hooks/{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await admin.Client.PostAsync("/api/v1/integrations/webhooks", new { url, events })).StatusCode);
        return url;
    }

    /// <summary>Rascunho completo feito na tela, pronto para pedir aprovação.</summary>
    private static async Task<Guid> ReadyDraftAsync(TestAccount who, Guid templateId)
    {
        var id = (await (await who.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Consultoria" })).JsonAsync()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await who.Client.PutAsync($"/api/v1/contracts/{id}", new { title = "Consultoria", variableValues = Values })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await who.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" })).StatusCode);
        return id;
    }

    private static Task<HttpResponseMessage> MoveAsync(TestAccount who, Guid id, string transitionId, string? comment = null) =>
        who.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId, comment });

    private static string Code(JsonElement problem) => problem.GetProperty("code").GetString()!;

    private static JsonElement Data(FakeWebhookReceiver.Received r) => JsonDocument.Parse(r.Body).RootElement.GetProperty("data");

    [Fact]
    public async Task Api_shows_the_approval_stage_filters_by_it_and_never_skips_a_pending_review()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var api = await KeyAsync(admin);
        var hook = await WebhookAsync(admin, "contract.approval_changed");
        var id = await ReadyDraftAsync(editor, templateId);

        // Rascunho comum: sem aprovação.
        var plain = await (await api.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync();
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("approval").ValueKind);

        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(editor, id, "pedir-aprovacao")).StatusCode);
        var review = await (await api.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync();
        Assert.Equal("draft", review.GetProperty("status").GetString());
        var approval = review.GetProperty("approval");
        Assert.Equal("em-aprovacao", approval.GetProperty("stage").GetString());
        Assert.Equal("Em aprovação", approval.GetProperty("stageName").GetString());
        Assert.Equal("review", approval.GetProperty("kind").GetString());

        // Filtro e item da lista.
        var waiting = await (await api.GetAsync("/api/public/v1/contracts?approval=review")).JsonAsync();
        var item = Assert.Single(waiting.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal("review", item.GetProperty("approval").GetProperty("kind").GetString());
        Assert.Empty((await (await api.GetAsync("/api/public/v1/contracts?approval=approved")).JsonAsync()).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await api.GetAsync("/api/public/v1/contracts?approval=mine")).StatusCode);

        // A chave envia direto, mas não passa por cima de quem revisa.
        var skip = await api.PostAsync($"/api/public/v1/contracts/{id}/send", null);
        Assert.Equal(HttpStatusCode.Conflict, skip.StatusCode);
        Assert.Equal("approval_required", Code(await skip.JsonAsync()));

        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(admin, id, "devolver", "Ajustar o valor da parcela.")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await (await api.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync()).GetProperty("approval").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(editor, id, "pedir-aprovacao")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(admin, id, "aprovar")).StatusCode);

        var approved = await (await api.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync();
        Assert.Equal("approved", approved.GetProperty("approval").GetProperty("kind").GetString());
        Assert.Equal("aprovado", approved.GetProperty("approval").GetProperty("stage").GetString());
        var sent = await api.PostAsync($"/api/public/v1/contracts/{id}/send", null);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var afterSend = await sent.JsonAsync();
        Assert.Equal("sent", afterSend.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, afterSend.GetProperty("approval").ValueKind);

        // Um webhook por ação, com o que mudou.
        await factory.ProcessBackgroundAsync();
        var received = factory.Webhooks.To(hook);
        Assert.Equal(4, received.Count);
        Assert.All(received, r => Assert.Equal("contract.approval_changed", r.Header("X-Contratos-Event")));
        var returned = Data(received[1]);
        var change = returned.GetProperty("approvalChange");
        Assert.Equal("Devolver para ajustes", change.GetProperty("action").GetString());
        Assert.Equal("Em aprovação", change.GetProperty("from").GetString());
        Assert.Equal("Rascunho", change.GetProperty("to").GetString());
        Assert.Equal("Ajustar o valor da parcela.", change.GetProperty("comment").GetString());
        Assert.False(change.GetProperty("flowTurnedOff").GetBoolean());
        Assert.Equal(JsonValueKind.Null, returned.GetProperty("contract").GetProperty("approval").ValueKind);
        var last = Data(received[3]);
        Assert.Equal("Aprovar", last.GetProperty("approvalChange").GetProperty("action").GetString());
        Assert.Equal("approved", last.GetProperty("contract").GetProperty("approval").GetProperty("kind").GetString());

        // A linha do tempo também mostra as ações.
        var events = await (await api.GetAsync($"/api/public/v1/contracts/{id}/events")).JsonAsync();
        Assert.Equal(4, events.EnumerateArray().Count(e => e.GetProperty("type").GetString() == "approval_moved"));
    }

    [Fact]
    public async Task Turning_the_flow_off_tells_the_api_the_draft_is_plain_again()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var api = await KeyAsync(admin);
        var hook = await WebhookAsync(admin, "contract.approval_changed");
        var id = await ReadyDraftAsync(editor, templateId);
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(editor, id, "pedir-aprovacao")).StatusCode);

        var workflow = await (await admin.Client.GetAsync("/api/v1/approval-workflow")).JsonAsync();
        Assert.Equal(HttpStatusCode.OK,
            (await admin.Client.PutAsync("/api/v1/approval-workflow", new { active = false, flow = workflow.GetProperty("flow") })).StatusCode);

        await factory.ProcessBackgroundAsync();
        var off = Data(factory.Webhooks.To(hook).Last());
        Assert.True(off.GetProperty("approvalChange").GetProperty("flowTurnedOff").GetBoolean());
        Assert.Equal("Em aprovação", off.GetProperty("approvalChange").GetProperty("from").GetString());
        Assert.Equal(JsonValueKind.Null, off.GetProperty("approvalChange").GetProperty("to").ValueKind);
        Assert.Equal(JsonValueKind.Null, off.GetProperty("contract").GetProperty("approval").ValueKind);
        Assert.Equal(HttpStatusCode.Accepted, (await api.PostAsync($"/api/public/v1/contracts/{id}/send", null)).StatusCode);
    }

    [Fact]
    public async Task Trashed_contracts_answer_in_trash_and_every_step_reaches_the_webhook()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var api = await KeyAsync(admin);
        var hook = await WebhookAsync(admin, "contract.trashed", "contract.restored", "contract.deleted");
        var created = await (await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId,
            title = "Consultoria Café Aurora",
            variables = Values,
            signers = new object[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
            externalReference = "pedido-77",
        })).JsonAsync();
        var id = created.GetProperty("id").GetGuid();
        var number = created.GetProperty("number").GetInt32();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}")).StatusCode);

        // Todas as rotas do contrato dizem que ele está na lixeira, não que nunca existiu.
        var get = await api.GetAsync($"/api/public/v1/contracts/{id}");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        var problem = await get.JsonAsync();
        Assert.Equal("in_trash", Code(problem));
        var purgeIn = problem.GetProperty("purgeAt").GetDateTimeOffset() - problem.GetProperty("trashedAt").GetDateTimeOffset();
        Assert.Equal(30, purgeIn.TotalDays);
        foreach (var path in new[] { "events", "document", "signed-document" })
            Assert.Equal("in_trash", Code(await (await api.GetAsync($"/api/public/v1/contracts/{id}/{path}")).JsonAsync()));
        Assert.Equal("in_trash", Code(await (await api.PostAsync($"/api/public/v1/contracts/{id}/send", null)).JsonAsync()));
        Assert.Equal("not_found", Code(await (await api.GetAsync($"/api/public/v1/contracts/{Guid.NewGuid()}")).JsonAsync()));
        Assert.Empty((await (await api.GetAsync("/api/public/v1/contracts?externalReference=pedido-77")).JsonAsync()).GetProperty("items").EnumerateArray());

        // Outra organização continua sem saber que ele existe.
        var stranger = await KeyAsync(await TestAccounts.CreateAdminAsync(factory));
        Assert.Equal("not_found", Code(await (await stranger.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync()));

        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/trash/{id}/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync($"/api/public/v1/contracts/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/trash/{id}?confirmNumber={number}")).StatusCode);
        Assert.Equal("not_found", Code(await (await api.GetAsync($"/api/public/v1/contracts/{id}")).JsonAsync()));

        await factory.ProcessBackgroundAsync();
        var received = factory.Webhooks.To(hook);
        Assert.Equal(["contract.trashed", "contract.restored", "contract.trashed", "contract.deleted"],
            received.Select(r => r.Header("X-Contratos-Event")));
        var deleted = Data(received[3]).GetProperty("contract");
        Assert.Equal(id, deleted.GetProperty("id").GetGuid());
        Assert.Equal("pedido-77", deleted.GetProperty("externalReference").GetString());
        Assert.Equal("Marina Costa", deleted.GetProperty("signers")[0].GetProperty("name").GetString());
    }
}
