using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Contratos.Tests.Templates;

/// <summary>Template com questionário guiado: salvar, publicar, preencher pelo contrato e pela API pública.</summary>
[Collection(ApiCollection.Name)]
public sealed class GuidedQuestionnaireTests(ApiFactory factory)
{
    private const string Body = """
        <h1>Locação</h1>
        <p>Locatário: {{locatario.nome}}.</p>
        {{#se tem_fiador}}<p>Fiador: {{fiador.nome}}, CPF {{fiador.cpf}}.</p>{{/se}}
        {{#se tem_fiador = Não}}<p>Locação sem fiador.</p>{{/se}}
        {{#se pagamento = Parcelado}}<p>Pagamento em {{parcelas}} parcelas.</p>{{/se}}
        {{#se pagamento = À vista}}<p>Pagamento à vista.</p>{{/se}}
        """;

    private static object[] Variables() =>
    [
        new { key = "locatario.nome", label = "Nome do locatário", type = "Text", required = true },
        new { key = "tem_fiador", label = "Tem fiador?", type = "YesNo", required = true },
        new { key = "fiador.nome", label = "Nome do fiador", type = "Text", required = true },
        new { key = "fiador.cpf", label = "CPF do fiador", type = "CpfCnpj", required = true },
        new { key = "pagamento", label = "Forma de pagamento", type = "Choice", required = true, options = new[] { "À vista", "Parcelado" } },
        new { key = "parcelas", label = "Parcelas", type = "Number", required = true },
    ];

    private static object[] Questions() =>
    [
        new { id = "q1", title = "Quem vai alugar?", keys = new[] { "locatario.nome" } },
        new { id = "q2", title = "Tem fiador?", help = "Se não tiver, o contrato sai sem a cláusula do fiador.", keys = new[] { "tem_fiador" } },
        new { id = "q3", title = "Dados do fiador", keys = new[] { "fiador.nome", "fiador.cpf" }, showIf = new { key = "tem_fiador" } },
        new { id = "q4", title = "Como vai ser o pagamento?", keys = new[] { "pagamento" } },
        new { id = "q5", title = "Em quantas parcelas?", keys = new[] { "parcelas" }, showIf = new { key = "pagamento", answer = "Parcelado" } },
    ];

    private static async Task<Guid> PublishGuidedAsync(TestAccount admin)
    {
        var created = await (await admin.Client.PostAsync("/api/v1/templates", new { name = "Locação guiada" })).JsonAsync();
        var id = created.GetProperty("id").GetGuid();
        var save = await admin.Client.PutAsync($"/api/v1/templates/{id}", new
        {
            name = "Locação guiada", bodyHtml = Body, variables = Variables(), fillMode = "Guided", questions = Questions(),
            defaultSignerRoles = new[] { new { role = "Locatário", action = "Sign", order = 1 } },
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var publish = await admin.Client.PostAsync($"/api/v1/templates/{id}/publish");
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        return id;
    }

    private static async Task<Guid> DraftAsync(TestAccount admin, Guid templateId)
    {
        var created = await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Locação Rua Aurora" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.JsonAsync()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email", role = "Locatário" })).StatusCode);
        return id;
    }

    [Fact]
    public async Task Guided_template_is_saved_published_and_shown_to_the_contract()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = await PublishGuidedAsync(admin);

        var template = await (await admin.Client.GetAsync($"/api/v1/templates/{templateId}")).JsonAsync();
        var current = template.GetProperty("current");
        Assert.Equal("Guided", current.GetProperty("fillMode").GetString());
        Assert.Equal(5, current.GetProperty("questions").GetArrayLength());
        var pagamento = current.GetProperty("variables").EnumerateArray().Single(v => v.GetProperty("key").GetString() == "pagamento");
        Assert.Equal(["À vista", "Parcelado"], pagamento.GetProperty("options").EnumerateArray().Select(o => o.GetString()));

        var contractId = await DraftAsync(admin, templateId);
        var contract = await (await admin.Client.GetAsync($"/api/v1/contracts/{contractId}")).JsonAsync();
        var questions = contract.GetProperty("template").GetProperty("questionnaire").GetProperty("questions");
        Assert.Equal("q5", questions[4].GetProperty("id").GetString());
        Assert.Equal("Parcelado", questions[4].GetProperty("showIf").GetProperty("answer").GetString());
    }

    [Fact]
    public async Task Answers_decide_which_clauses_and_required_fields_count()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var contractId = await DraftAsync(admin, await PublishGuidedAsync(admin));

        // Sem fiador e à vista: os dados do fiador e as parcelas que vieram junto são descartados.
        var saved = await (await admin.Client.PutAsync($"/api/v1/contracts/{contractId}", new
        {
            title = "Locação Rua Aurora",
            variableValues = new Dictionary<string, string>
            {
                ["locatario.nome"] = "Marina Costa", ["tem_fiador"] = "nao", ["fiador.nome"] = "Rui",
                ["pagamento"] = "à vista", ["parcelas"] = "10",
            },
        })).JsonAsync();
        var values = saved.GetProperty("variableValues");
        Assert.Equal("Não", values.GetProperty("tem_fiador").GetString());
        Assert.Equal("À vista", values.GetProperty("pagamento").GetString());
        Assert.False(values.TryGetProperty("fiador.nome", out _));
        Assert.False(values.TryGetProperty("parcelas", out _));

        var preview = await (await admin.Client.GetAsync($"/api/v1/contracts/{contractId}/preview")).Content.ReadAsStringAsync();
        Assert.Contains("Locação sem fiador.", preview);
        Assert.Contains("Pagamento à vista.", preview);
        Assert.DoesNotContain("Fiador:", preview);
        Assert.DoesNotContain("parcelas", preview);

        // O fiador e as parcelas são obrigatórios, mas estão em perguntas escondidas: dá para enviar.
        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.PostAsync($"/api/v1/contracts/{contractId}/send")).StatusCode);
    }

    [Fact]
    public async Task Visible_required_questions_must_be_answered_to_send()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var contractId = await DraftAsync(admin, await PublishGuidedAsync(admin));
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{contractId}", new
        {
            title = "Locação Rua Aurora",
            variableValues = new Dictionary<string, string>
            {
                ["locatario.nome"] = "Marina Costa", ["tem_fiador"] = "Sim", ["pagamento"] = "Parcelado",
            },
        })).StatusCode);

        var send = await admin.Client.PostAsync($"/api/v1/contracts/{contractId}/send");
        Assert.Equal(HttpStatusCode.BadRequest, send.StatusCode);
        var errors = (await send.JsonAsync()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("variableValues.fiador.nome", out _));
        Assert.True(errors.TryGetProperty("variableValues.fiador.cpf", out _));
        Assert.True(errors.TryGetProperty("variableValues.parcelas", out _));
    }

    [Fact]
    public async Task Publishing_refuses_a_guided_template_with_loose_variables()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var created = await (await admin.Client.PostAsync("/api/v1/templates", new { name = "Incompleto" })).JsonAsync();
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/templates/{id}", new
        {
            name = "Incompleto", bodyHtml = Body, variables = Variables(), fillMode = "Guided",
            questions = Questions().Take(2).ToArray(),
        })).StatusCode);

        var publish = await admin.Client.PostAsync($"/api/v1/templates/{id}/publish");
        Assert.Equal(HttpStatusCode.BadRequest, publish.StatusCode);
        var message = (await publish.JsonAsync()).GetProperty("errors").GetProperty("questions")[0].GetString();
        Assert.Contains("Nome do fiador", message);

        // Voltar para o formulário publica (as perguntas ficam guardadas para depois).
        var asForm = await (await admin.Client.PutAsync($"/api/v1/templates/{id}", new
        {
            name = "Incompleto", bodyHtml = Body, variables = Variables(), fillMode = "Form", questions = Questions().Take(2).ToArray(),
        })).JsonAsync();
        Assert.Equal(2, asForm.GetProperty("draft").GetProperty("questions").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/templates/{id}/publish")).StatusCode);
    }

    [Fact]
    public async Task Public_api_shows_the_questionnaire_and_applies_it_on_create()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = await PublishGuidedAsync(admin);
        var key = await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "CRM" });
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await key.JsonAsync()).GetProperty("token").GetString());

        var template = JsonDocument.Parse(await http.GetStringAsync($"/api/public/v1/templates/{templateId}")).RootElement;
        Assert.Equal("guided", template.GetProperty("fillMode").GetString());
        Assert.Equal("tem_fiador", template.GetProperty("questions")[2].GetProperty("showIf").GetProperty("key").GetString());
        var tipo = template.GetProperty("variables").EnumerateArray().Single(v => v.GetProperty("key").GetString() == "pagamento");
        Assert.Equal(2, tipo.GetProperty("options").GetArrayLength());
        Assert.False(template.GetProperty("variables")[0].TryGetProperty("options", out _));

        var res = await http.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId,
            variables = new Dictionary<string, string>
            {
                ["locatario.nome"] = "Marina Costa", ["tem_fiador"] = "false", ["pagamento"] = "Boleto",
            },
            signers = new object[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var errors = (await res.JsonAsync()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("variables.pagamento", out _) || errors.TryGetProperty("variableValues.pagamento", out _));
        Assert.DoesNotContain(errors.EnumerateObject(), e => e.Name.Contains("fiador", StringComparison.Ordinal));
    }
}
