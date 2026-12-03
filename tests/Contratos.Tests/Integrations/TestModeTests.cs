using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Contratos.Tests.Integrations;

/// <summary>
/// Chaves de API de teste (<c>ctr_test_…</c>): contratos simulados, separados dos de verdade, sem cota,
/// com o signatário simulado pela própria API e eventos só para os webhooks de teste.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TestModeTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> Variables = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    // ---------- Apoio ----------

    private HttpClient Public(string token)
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static async Task<JsonElement> CreateKeyAsync(TestAccount admin, string name, bool test)
    {
        var res = await admin.Client.PostAsync("/api/v1/integrations/keys", new { name, test });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return await res.JsonAsync();
    }

    private sealed record Setup(TestAccount Admin, HttpClient Live, HttpClient Test, Guid TemplateId);

    private async Task<Setup> SetupAsync()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var live = (await CreateKeyAsync(admin, "CRM", test: false)).GetProperty("token").GetString()!;
        var test = (await CreateKeyAsync(admin, "CRM (teste)", test: true)).GetProperty("token").GetString()!;
        return new Setup(admin, Public(live), Public(test), templateId);
    }

    private static object NewContract(Guid templateId, bool send, params object[] signers) => new
    {
        templateId,
        title = "Consultoria Café Aurora",
        variables = Variables,
        signers = signers.Length > 0
            ? signers
            : [new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" }],
        send,
    };

    private static async Task<JsonElement> CreateAsync(HttpClient api, Guid templateId, bool send = true, string? signingMode = null, params object[] signers)
    {
        var body = NewContract(templateId, send, signers);
        var res = signingMode is null
            ? await api.PostAsJsonAsync("/api/public/v1/contracts", body)
            : await api.PostAsJsonAsync("/api/public/v1/contracts", new
            {
                templateId, title = "Consultoria Café Aurora", variables = Variables, signers, send, signingMode,
            });
        Assert.True(res.StatusCode == HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await res.JsonAsync();
    }

    private static Task<HttpResponseMessage> SimulateAsync(HttpClient api, Guid contractId, Guid signerId, string action, string? reason = null) =>
        api.PostAsJsonAsync($"/api/public/v1/contracts/{contractId}/signers/{signerId}/simulate", new { action, reason });

    private static async Task<string> CodeAsync(HttpResponseMessage res) => (await res.JsonAsync()).GetProperty("code").GetString()!;

    private static string Url() => $"https://crm.test/hooks/{Guid.NewGuid():N}";

    // ---------- Chaves e isolamento ----------

    [Fact]
    public async Task Test_keys_are_marked_and_their_contracts_live_apart_from_the_real_ones()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var created = await CreateKeyAsync(admin, "Sandbox", test: true);
        var token = created.GetProperty("token").GetString()!;
        Assert.StartsWith("ctr_test_", token);
        Assert.True(created.GetProperty("key").GetProperty("isTest").GetBoolean());
        Assert.StartsWith("ctr_test_", created.GetProperty("key").GetProperty("prefix").GetString());
        var liveToken = (await CreateKeyAsync(admin, "CRM", test: false)).GetProperty("token").GetString()!;
        Assert.DoesNotContain("test", liveToken[..9], StringComparison.Ordinal);
        var (test, live) = (Public(token), Public(liveToken));

        var account = await (await test.GetAsync("/api/public/v1/account")).JsonAsync();
        Assert.False(account.GetProperty("livemode").GetBoolean());
        var liveAccount = await (await live.GetAsync("/api/public/v1/account")).JsonAsync();
        Assert.True(liveAccount.GetProperty("livemode").GetBoolean());
        var availableBefore = liveAccount.GetProperty("usage").GetProperty("availableSends").GetInt32();

        // Os templates são os mesmos.
        Assert.Single((await (await test.GetAsync("/api/public/v1/templates")).JsonAsync()).EnumerateArray());

        var testContract = await CreateAsync(test, templateId, send: true);
        var liveContract = await CreateAsync(live, templateId, send: false);
        var (testId, liveId) = (testContract.GetProperty("id").GetGuid(), liveContract.GetProperty("id").GetGuid());
        Assert.False(testContract.GetProperty("livemode").GetBoolean());
        Assert.Equal("sent", testContract.GetProperty("status").GetString());
        Assert.True(liveContract.GetProperty("livemode").GetBoolean());
        // Sequências separadas: o teste não faz a numeração de verdade pular.
        Assert.Equal(1, testContract.GetProperty("number").GetInt32());
        Assert.Equal(1, liveContract.GetProperty("number").GetInt32());

        // Cada chave só enxerga o próprio modo.
        Assert.Equal(HttpStatusCode.NotFound, (await test.GetAsync($"/api/public/v1/contracts/{liveId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await live.GetAsync($"/api/public/v1/contracts/{testId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await live.PostAsync($"/api/public/v1/contracts/{testId}/cancel", null)).StatusCode);
        var testList = await (await test.GetAsync("/api/public/v1/contracts")).JsonAsync();
        Assert.Equal(testId, Assert.Single(testList.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var liveList = await (await live.GetAsync("/api/public/v1/contracts")).JsonAsync();
        Assert.Equal(liveId, Assert.Single(liveList.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        // A tela também não mostra os de teste.
        var screen = await (await admin.Client.GetAsync("/api/v1/contracts")).JsonAsync();
        Assert.DoesNotContain(screen.GetProperty("items").EnumerateArray(), c => c.GetProperty("id").GetGuid() == testId);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/v1/contracts/{testId}")).StatusCode);

        // O envio de teste não gastou nada.
        await factory.ProcessBackgroundAsync();
        var after = await (await live.GetAsync("/api/public/v1/account")).JsonAsync();
        Assert.Equal(availableBefore, after.GetProperty("usage").GetProperty("availableSends").GetInt32());
        Assert.Equal(0, after.GetProperty("usage").GetProperty("contractsUsed").GetInt32());

        var overview = await (await admin.Client.GetAsync("/api/v1/integrations")).JsonAsync();
        Assert.Equal(1, overview.GetProperty("testContracts").GetInt32());
    }

    [Fact]
    public async Task Same_idempotency_key_in_each_mode_creates_one_contract_per_mode()
    {
        var s = await SetupAsync();
        var key = $"pedido-{Guid.NewGuid():N}";
        async Task<JsonElement> PostAsync(HttpClient api)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/public/v1/contracts")
            {
                Content = JsonContent.Create(NewContract(s.TemplateId, send: false)),
            };
            req.Headers.Add("Idempotency-Key", key);
            var res = await api.SendAsync(req);
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
            return await res.JsonAsync();
        }
        var test = await PostAsync(s.Test);
        var live = await PostAsync(s.Live);
        Assert.NotEqual(test.GetProperty("id").GetGuid(), live.GetProperty("id").GetGuid());
        Assert.Equal(test.GetProperty("id").GetGuid(), (await PostAsync(s.Test)).GetProperty("id").GetGuid());
    }

    // ---------- Simulação ----------

    [Fact]
    public async Task Signer_is_simulated_until_the_signed_pdf_and_only_test_webhooks_hear_it()
    {
        var s = await SetupAsync();
        var liveUrl = Url();
        Assert.Equal(HttpStatusCode.Created, (await s.Admin.Client.PostAsync("/api/v1/integrations/webhooks", new { url = liveUrl })).StatusCode);
        var testUrl = Url();
        var hook = await s.Test.PostAsJsonAsync("/api/public/v1/webhooks", new { url = testUrl, description = "CRM homologação" });
        Assert.Equal(HttpStatusCode.Created, hook.StatusCode);

        // Cada chave lista só os webhooks do próprio modo; a tela mostra os dois, com a marca.
        Assert.Equal(testUrl, Assert.Single((await (await s.Test.GetAsync("/api/public/v1/webhooks")).JsonAsync()).EnumerateArray()).GetProperty("url").GetString());
        Assert.Equal(liveUrl, Assert.Single((await (await s.Live.GetAsync("/api/public/v1/webhooks")).JsonAsync()).EnumerateArray()).GetProperty("url").GetString());
        var endpoints = (await (await s.Admin.Client.GetAsync("/api/v1/integrations")).JsonAsync()).GetProperty("endpoints").EnumerateArray().ToList();
        Assert.True(endpoints.Single(e => e.GetProperty("url").GetString() == testUrl).GetProperty("isTest").GetBoolean());
        Assert.False(endpoints.Single(e => e.GetProperty("url").GetString() == liveUrl).GetProperty("isTest").GetBoolean());

        var contract = await CreateAsync(s.Test, s.TemplateId);
        var id = contract.GetProperty("id").GetGuid();
        var signerId = contract.GetProperty("signers")[0].GetProperty("id").GetGuid();

        // Antes de o worker entregar ao provedor simulado, ainda não dá para assinar.
        var early = await SimulateAsync(s.Test, id, signerId, "sign");
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("not_delivered_yet", await CodeAsync(early));
        await factory.ProcessBackgroundAsync();

        var viewed = await SimulateAsync(s.Test, id, signerId, "view");
        Assert.Equal(HttpStatusCode.OK, viewed.StatusCode);
        Assert.Equal("viewed", (await viewed.JsonAsync()).GetProperty("signers")[0].GetProperty("status").GetString());

        // A chave de produção não simula (nem enxerga o contrato de teste).
        var refused = await SimulateAsync(s.Live, id, signerId, "sign");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("test_mode_only", await CodeAsync(refused));

        var signed = await (await SimulateAsync(s.Test, id, signerId, "sign")).JsonAsync();
        Assert.Equal("completed", signed.GetProperty("status").GetString());
        Assert.Equal("signed", signed.GetProperty("signers")[0].GetProperty("status").GetString());
        await factory.ProcessBackgroundAsync(); // PDF assinado e webhooks

        var pdf = await s.Test.GetAsync($"/api/public/v1/contracts/{id}/signed-document");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);

        var again = await SimulateAsync(s.Test, id, signerId, "sign");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("contract_not_open", await CodeAsync(again));

        var received = factory.Webhooks.To(testUrl);
        Assert.Equal(
            ["contract.created", "contract.sent", "signer.viewed", "signer.signed", "contract.completed", "contract.signed_document_ready"],
            received.Select(r => r.Header("X-Contratos-Event")));
        Assert.All(received, r =>
        {
            var body = JsonDocument.Parse(r.Body).RootElement;
            Assert.False(body.GetProperty("livemode").GetBoolean());
            Assert.False(body.GetProperty("data").GetProperty("contract").GetProperty("livemode").GetBoolean());
        });
        Assert.Empty(factory.Webhooks.To(liveUrl));

        // E o de verdade só vai para o webhook de produção.
        await CreateAsync(s.Live, s.TemplateId);
        await factory.ProcessBackgroundAsync();
        var live = factory.Webhooks.To(liveUrl);
        Assert.Equal(["contract.created", "contract.sent"], live.Select(r => r.Header("X-Contratos-Event")));
        Assert.All(live, r => Assert.True(JsonDocument.Parse(r.Body).RootElement.GetProperty("livemode").GetBoolean()));
        Assert.Equal(6, factory.Webhooks.To(testUrl).Count);
    }

    [Fact]
    public async Task Simulation_follows_the_signing_rules()
    {
        var s = await SetupAsync();
        var contract = await CreateAsync(s.Test, s.TemplateId, send: true, signingMode: "sequential",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email", signOrder = 1 },
            new { name = "João Pereira", email = "joao@cliente.com.br", deliveryMethod = "email", signOrder = 2 });
        var id = contract.GetProperty("id").GetGuid();
        var signers = contract.GetProperty("signers").EnumerateArray()
            .ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("id").GetGuid());
        await factory.ProcessBackgroundAsync();

        var unknown = await SimulateAsync(s.Test, id, signers["Marina Costa"], "approve");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.True((await unknown.JsonAsync()).GetProperty("errors").TryGetProperty("action", out _));

        var outOfTurn = await SimulateAsync(s.Test, id, signers["João Pereira"], "sign");
        Assert.Equal(HttpStatusCode.Conflict, outOfTurn.StatusCode);
        Assert.Equal("not_signer_turn", await CodeAsync(outOfTurn));

        Assert.Equal("partially_signed",
            (await (await SimulateAsync(s.Test, id, signers["Marina Costa"], "sign")).JsonAsync()).GetProperty("status").GetString());
        var repeated = await SimulateAsync(s.Test, id, signers["Marina Costa"], "sign");
        Assert.Equal("signer_already_final", await CodeAsync(repeated));

        var declined = await (await SimulateAsync(s.Test, id, signers["João Pereira"], "decline", "Valor diferente do combinado")).JsonAsync();
        Assert.Equal("declined", declined.GetProperty("status").GetString());
        var joao = declined.GetProperty("signers").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "João Pereira");
        Assert.Equal("Valor diferente do combinado", joao.GetProperty("declineReason").GetString());

        // Rascunho de teste: ainda não saiu, nada a simular.
        var draft = await CreateAsync(s.Test, s.TemplateId, send: false);
        var notOpen = await SimulateAsync(s.Test, draft.GetProperty("id").GetGuid(), draft.GetProperty("signers")[0].GetProperty("id").GetGuid(), "view");
        Assert.Equal("contract_not_open", await CodeAsync(notOpen));
    }

    // ---------- Limites do modo de teste ----------

    [Fact]
    public async Task Test_keys_cannot_use_the_embed_and_admins_can_purge_test_contracts()
    {
        var s = await SetupAsync();
        var embed = await s.Test.GetAsync("/api/public/v1/embed/origins");
        Assert.Equal(HttpStatusCode.Forbidden, embed.StatusCode);
        Assert.Equal("live_mode_only", await CodeAsync(embed));
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Test.PostAsJsonAsync("/api/public/v1/embed/sessions", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Live.GetAsync("/api/public/v1/embed/origins")).StatusCode);

        var test = await CreateAsync(s.Test, s.TemplateId);
        var testId = test.GetProperty("id").GetGuid();
        var signerId = test.GetProperty("signers")[0].GetProperty("id").GetGuid();
        await factory.ProcessBackgroundAsync();
        await SimulateAsync(s.Test, testId, signerId, "sign");
        await factory.ProcessBackgroundAsync();
        var live = await CreateAsync(s.Live, s.TemplateId, send: false);
        Assert.Contains(factory.Files.Keys, k => k.Contains(testId.ToString(), StringComparison.Ordinal));

        // Só Admin, pela tela.
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, s.Admin, "Editor");
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.DeleteAsync("/api/v1/integrations/test-contracts")).StatusCode);

        var purge = await s.Admin.Client.DeleteAsync("/api/v1/integrations/test-contracts");
        Assert.Equal(HttpStatusCode.OK, purge.StatusCode);
        Assert.Equal(1, (await purge.JsonAsync()).GetProperty("deleted").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await s.Test.GetAsync($"/api/public/v1/contracts/{testId}")).StatusCode);
        Assert.DoesNotContain(factory.Files.Keys, k => k.Contains(testId.ToString(), StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await s.Live.GetAsync($"/api/public/v1/contracts/{live.GetProperty("id").GetGuid()}")).StatusCode);
        Assert.Equal(0, (await (await s.Admin.Client.GetAsync("/api/v1/integrations")).JsonAsync()).GetProperty("testContracts").GetInt32());
    }
}

/// <summary>Com a Autentique configurada (produção), os contratos das chaves de teste continuam no provedor simulado.</summary>
[Collection(AutentiqueCollection.Name)]
public sealed class TestModeWithAutentiqueTests(AutentiqueApiFactory factory)
{
    [Fact]
    public async Task Test_contracts_never_reach_autentique()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var token = (await (await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "Sandbox", test = true })).JsonAsync())
            .GetProperty("token").GetString()!;
        var api = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var title = $"Teste {Guid.NewGuid():N}";
        var before = factory.Autentique.Requests.Count;

        var res = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId, title,
            variables = new Dictionary<string, string> { ["contratante.nome"] = "Café Aurora Ltda", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "1500,50" },
            signers = new[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
            send = true,
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var contract = await res.JsonAsync();
        var id = contract.GetProperty("id").GetGuid();
        var signerId = contract.GetProperty("signers")[0].GetProperty("id").GetGuid();
        await factory.ProcessBackgroundAsync();

        var signed = await (await api.PostAsJsonAsync($"/api/public/v1/contracts/{id}/signers/{signerId}/simulate", new { action = "sign" })).JsonAsync();
        Assert.Equal("completed", signed.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, signed.GetProperty("signers")[0].GetProperty("signLink").ValueKind);
        await factory.ProcessBackgroundAsync();
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync($"/api/public/v1/contracts/{id}/signed-document")).StatusCode);

        // Nada com este contrato chegou à Autentique: nem o documento, nem o link, nem a consulta do PDF assinado.
        Assert.DoesNotContain(factory.Autentique.Requests.Skip(before), r =>
            r.Variables?.ToJsonString().Contains(title, StringComparison.Ordinal) == true
            || r.Query?.Contains("fake-doc-", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(factory.Autentique.Mutations("createDocument"),
            r => r.Variables?["document"]?["name"]?.GetValue<string>().StartsWith(title, StringComparison.Ordinal) == true);
    }
}
