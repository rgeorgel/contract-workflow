using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Contratos.Tests.Contracts;

/// <summary>Envelope: vários templates num contrato só, com um PDF, um link por signatário e variáveis compartilhadas.</summary>
[Collection(ApiCollection.Name)]
public sealed class EnvelopeTests(ApiFactory factory)
{
    private const string LgpdBody =
        "<h1>Termo LGPD</h1><p>Eu, {{contratante.nome}}, autorizo o tratamento dos meus dados. Foro de {{foro}}.</p>";

    /// <summary>Template com "contratante.nome" (opcional aqui, obrigatório no outro) e uma variável só dele.</summary>
    private static async Task<Guid> CreateLgpdAsync(TestAccount admin, string name = "Termo LGPD")
    {
        var id = (await (await admin.Client.PostAsync("/api/v1/templates", new { name })).JsonAsync()).GetProperty("id").GetGuid();
        var save = await admin.Client.PutAsync($"/api/v1/templates/{id}", new
        {
            name,
            bodyHtml = LgpdBody,
            variables = new object[]
            {
                new { key = "contratante.nome", label = "Nome do titular", type = "Text", required = false },
                new { key = "foro", label = "Cidade do foro", type = "Text", required = true },
            },
            defaultSignerRoles = new object[] { new { role = "Titular dos dados", action = "Sign", order = 1 } },
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/templates/{id}/publish")).StatusCode);
        return id;
    }

    private static async Task<(TestAccount Admin, Guid Main, Guid Lgpd)> SetupAsync(ApiFactory factory)
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var main = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        return (admin, main, await CreateLgpdAsync(admin));
    }

    private static async Task<JsonElement> CreateAsync(TestAccount admin, Guid main, params Guid[] additional)
    {
        var res = await admin.Client.PostAsync("/api/v1/contracts", new { templateId = main, title = "Admissão", additionalTemplateIds = additional });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return await res.JsonAsync();
    }

    private static IEnumerable<string> Keys(JsonElement contract) =>
        contract.GetProperty("template").GetProperty("variables").EnumerateArray().Select(v => v.GetProperty("key").GetString()!);

    private static IEnumerable<string> DocumentNames(JsonElement contract) =>
        contract.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("name").GetString()!);

    [Fact]
    public async Task An_envelope_shares_variables_and_goes_out_as_one_pdf_that_counts_as_one_contract()
    {
        var (admin, main, lgpd) = await SetupAsync(factory);
        var draft = await CreateAsync(admin, main, lgpd);
        var id = draft.GetProperty("id").GetGuid();

        Assert.Equal(["Prestação de serviços", "Termo LGPD"], DocumentNames(draft));
        // A variável em comum aparece uma vez, obrigatória porque o principal exige; a do LGPD vem junto.
        Assert.Equal(["contratante.nome", "contratante.cpf", "valor", "foro"], Keys(draft));
        var nome = draft.GetProperty("template").GetProperty("variables")[0];
        Assert.Equal("Nome do contratante", nome.GetProperty("label").GetString());
        Assert.True(nome.GetProperty("required").GetBoolean());
        var roles = draft.GetProperty("template").GetProperty("suggestedRoles").EnumerateArray().Select(r => r.GetProperty("role").GetString());
        Assert.Equal(["Contratante", "Testemunha", "Titular dos dados"], roles);

        var values = new Dictionary<string, string>
        {
            ["contratante.nome"] = "Café Aurora Ltda",
            ["contratante.cpf"] = "529.982.247-25",
            ["valor"] = "1500,50",
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{id}", new { title = "Admissão", variableValues = values })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" })).StatusCode);

        // Falta a variável que só o segundo documento tem.
        var missing = await admin.Client.PostAsync($"/api/v1/contracts/{id}/send");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.True((await missing.JsonAsync()).GetProperty("errors").TryGetProperty("variableValues.foro", out _));

        values["foro"] = "Curitiba";
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{id}", new { title = "Admissão", variableValues = values })).StatusCode);

        var preview = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/preview")).Content.ReadAsStringAsync();
        Assert.Equal(2, preview.Split("<section class=\"doc\">").Length - 1);

        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);
        var pdf = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/document")).Content.ReadAsStringAsync();
        Assert.Contains("Contratante: Café Aurora Ltda", pdf);
        Assert.Contains("Eu, Café Aurora Ltda, autorizo", pdf);
        Assert.Contains("Foro de Curitiba", pdf);
        Assert.True(pdf.IndexOf("Contratante: Café", StringComparison.Ordinal) < pdf.IndexOf("Termo LGPD", StringComparison.Ordinal));

        // Um envelope é um envio: um documento no provedor, um link por pessoa, 1 da cota.
        await factory.ProcessBackgroundAsync();
        var sent = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}")).JsonAsync();
        Assert.Equal("Sent", sent.GetProperty("status").GetString());
        Assert.Single(sent.GetProperty("signers").EnumerateArray());
        var usage = (await (await admin.Client.GetAsync("/api/v1/organization/settings")).JsonAsync()).GetProperty("usage");
        Assert.Equal(1, usage.GetProperty("contractsSent").GetInt32());

        var created = (await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync())
            .EnumerateArray().Single(e => e.GetProperty("type").GetString() == "Created");
        Assert.Equal("Prestação de serviços + Termo LGPD", created.GetProperty("payload").GetProperty("documents").GetString());
    }

    [Fact]
    public async Task Documents_can_change_while_draft_keeping_the_version_each_one_already_used()
    {
        var (admin, main, lgpd) = await SetupAsync(factory);
        var id = (await CreateAsync(admin, main)).GetProperty("id").GetGuid();

        var added = await admin.Client.PutAsync($"/api/v1/contracts/{id}/documents", new { templateIds = new[] { main, lgpd } });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var envelope = await added.JsonAsync();
        Assert.Equal(["Prestação de serviços", "Termo LGPD"], DocumentNames(envelope));
        var lgpdV1 = envelope.GetProperty("documents")[1].GetProperty("versionId").GetGuid();

        await admin.Client.PutAsync($"/api/v1/contracts/{id}", new
        {
            title = "Admissão",
            variableValues = new Dictionary<string, string> { ["contratante.nome"] = "Café Aurora Ltda", ["foro"] = "Curitiba" },
        });

        // Nova versão do LGPD publicada depois: o rascunho continua com a que já tinha, mesmo mudando a ordem.
        await admin.Client.PutAsync($"/api/v1/templates/{lgpd}", new
        {
            name = "Termo LGPD",
            bodyHtml = "<h1>Termo LGPD</h1><p>Foro de {{foro}}. Versão 2.</p>",
            variables = new object[] { new { key = "foro", label = "Cidade do foro", type = "Text", required = true } },
        });
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/templates/{lgpd}/publish")).StatusCode);

        var reordered = await (await admin.Client.PutAsync($"/api/v1/contracts/{id}/documents", new { templateIds = new[] { lgpd, main } })).JsonAsync();
        Assert.Equal(["Termo LGPD", "Prestação de serviços"], DocumentNames(reordered));
        Assert.Equal(lgpdV1, reordered.GetProperty("documents")[0].GetProperty("versionId").GetGuid());
        Assert.Equal("Termo LGPD", reordered.GetProperty("template").GetProperty("name").GetString());

        // Tirou o LGPD: o valor que só ele usava sai junto; o compartilhado fica.
        var single = await (await admin.Client.PutAsync($"/api/v1/contracts/{id}/documents", new { templateIds = new[] { main } })).JsonAsync();
        Assert.Equal(["Prestação de serviços"], DocumentNames(single));
        var kept = single.GetProperty("variableValues");
        Assert.False(kept.TryGetProperty("foro", out _));
        Assert.Equal("Café Aurora Ltda", kept.GetProperty("contratante.nome").GetString());

        var events = (await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync()).EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "DocumentsChanged").ToList();
        Assert.Equal(3, events.Count);
    }

    [Fact]
    public async Task Invalid_documents_are_refused()
    {
        var (admin, main, lgpd) = await SetupAsync(factory);

        var repeated = await admin.Client.PostAsync("/api/v1/contracts", new { templateId = main, additionalTemplateIds = new[] { lgpd, main } });
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        Assert.True((await repeated.JsonAsync()).GetProperty("errors").TryGetProperty("additionalTemplateIds", out _));

        var unpublished = (await (await admin.Client.PostAsync("/api/v1/templates", new { name = "Sem versão" })).JsonAsync()).GetProperty("id").GetGuid();
        var notPublished = await admin.Client.PostAsync("/api/v1/contracts", new { templateId = main, additionalTemplateIds = new[] { unpublished } });
        Assert.Equal(HttpStatusCode.BadRequest, notPublished.StatusCode);

        var tooMany = await admin.Client.PostAsync("/api/v1/contracts",
            new { templateId = main, additionalTemplateIds = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray() });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);

        // Template de outra organização não entra.
        var other = await TestAccounts.CreateAdminAsync(factory);
        var foreign = (await TemplatesApiTests.CreatePublishedAsync(other)).GetProperty("id").GetGuid();
        var notMine = await admin.Client.PostAsync("/api/v1/contracts", new { templateId = main, additionalTemplateIds = new[] { foreign } });
        Assert.Equal(HttpStatusCode.BadRequest, notMine.StatusCode);

        var id = (await CreateAsync(admin, main, lgpd)).GetProperty("id").GetGuid();
        var empty = await admin.Client.PutAsync($"/api/v1/contracts/{id}/documents", new { templateIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task The_list_names_the_envelope_and_the_template_filter_finds_any_of_its_documents()
    {
        var (admin, main, lgpd) = await SetupAsync(factory);
        var id = (await CreateAsync(admin, main, lgpd)).GetProperty("id").GetGuid();

        var byLgpd = await (await admin.Client.GetAsync($"/api/v1/contracts?templateId={lgpd}")).JsonAsync();
        var item = Assert.Single(byLgpd.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal("Prestação de serviços + 1", item.GetProperty("templateName").GetString());
    }

    [Fact]
    public async Task The_public_api_creates_and_returns_envelopes()
    {
        var (admin, main, lgpd) = await SetupAsync(factory);
        var key = (await (await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "RH" })).JsonAsync()).GetProperty("token").GetString();
        var api = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        var res = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId = main,
            additionalTemplateIds = new[] { lgpd },
            title = "Admissão Marina",
            variables = new Dictionary<string, string>
            {
                ["contratante.nome"] = "Marina Costa", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "3200", ["foro"] = "Recife",
            },
            signers = new object[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
            send = true,
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await res.JsonAsync();
        var docs = body.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Prestação de serviços", "Termo LGPD"], docs);
        Assert.Equal("Prestação de serviços", body.GetProperty("template").GetProperty("name").GetString());

        var missing = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId = main,
            additionalTemplateIds = new[] { lgpd },
            variables = new Dictionary<string, string> { ["contratante.nome"] = "Marina", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "1" },
            signers = new object[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.True((await missing.JsonAsync()).GetProperty("errors").TryGetProperty("variables.foro", out _));

        // Contrato comum continua com "documents" de um item, igual ao template.
        var plain = await (await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId = lgpd,
            variables = new Dictionary<string, string> { ["foro"] = "Recife" },
            signers = new object[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
        })).JsonAsync();
        Assert.Single(plain.GetProperty("documents").EnumerateArray());
    }
}
