using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Contratos.Tests.Integrations;

/// <summary>
/// Etiquetas e campos personalizados pela API pública: o CRM lê os campos cadastrados, cria o contrato já
/// organizado, filtra por eles e muda depois, em qualquer status. Os webhooks levam o que o contrato tem.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PublicApiLabelsTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> Values = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    private async Task<HttpClient> KeyAsync(TestAccount admin)
    {
        var res = await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "CRM" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await res.JsonAsync()).GetProperty("token").GetString());
        return http;
    }

    private static async Task<JsonElement> CreateAsync(HttpClient api, Guid templateId, object? tags, object? customFields, string reference)
    {
        var res = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId, variables = Values, externalReference = reference, tags, customFields,
            signers = new[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return await res.JsonAsync();
    }

    private static async Task<List<string>> ReferencesAsync(HttpClient api, string query) =>
        (await (await api.GetAsync($"/api/public/v1/contracts?{query}")).JsonAsync()).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("externalReference").GetString()!).Order().ToList();

    [Fact]
    public async Task Api_reads_the_fields_creates_filters_and_updates_labels()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await admin.Client.PostAsync("/api/v1/contract-fields",
            new { label = "Centro de custo", type = "Choice", options = new[] { "Vendas", "Jurídico" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.Client.PostAsync("/api/v1/contract-fields",
            new { label = "Valor do negócio", type = "Number" })).StatusCode);
        var hook = $"https://crm.test/hooks/{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await admin.Client.PostAsync("/api/v1/integrations/webhooks",
            new { url = hook, events = new[] { "contract.created" } })).StatusCode);
        var api = await KeyAsync(admin);

        // Os campos cadastrados, com a chave, o tipo em snake_case e as opções só na lista.
        var fields = (await (await api.GetAsync("/api/public/v1/contract-fields")).JsonAsync()).EnumerateArray().ToList();
        Assert.Equal(2, fields.Count);
        Assert.Equal("centro_de_custo", fields[0].GetProperty("key").GetString());
        Assert.Equal("choice", fields[0].GetProperty("type").GetString());
        Assert.Equal(2, fields[0].GetProperty("options").GetArrayLength());
        Assert.Equal("number", fields[1].GetProperty("type").GetString());
        Assert.False(fields[1].TryGetProperty("options", out _));

        // Criar já organizado: valor normalizado (opção com a grafia cadastrada, número com ponto).
        var created = await CreateAsync(api, templateId, new[] { "Renovação", "VIP" },
            new Dictionary<string, string> { ["centro_de_custo"] = "juridico", ["valor_do_negocio"] = "12.500,00" }, "deal-1");
        Assert.Equal(["Renovação", "VIP"], created.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Jurídico", created.GetProperty("customFields").GetProperty("centro_de_custo").GetString());
        Assert.Equal("12500", created.GetProperty("customFields").GetProperty("valor_do_negocio").GetString());
        var second = await CreateAsync(api, templateId, new[] { "vip" }, null, "deal-2");
        Assert.Equal(["VIP"], second.GetProperty("tags").EnumerateArray().Select(t => t.GetString())); // grafia que já existe
        var plain = await CreateAsync(api, templateId, null, null, "deal-3");
        Assert.Equal(0, plain.GetProperty("tags").GetArrayLength());
        Assert.Equal(JsonValueKind.Object, plain.GetProperty("customFields").ValueKind);

        // Erro de validação com o nome do campo do corpo.
        var bad = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId, variables = Values, customFields = new Dictionary<string, string> { ["centro_de_custo"] = "Marketing" },
            signers = new[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.True((await bad.JsonAsync()).GetProperty("errors").TryGetProperty("customFields.centro_de_custo", out _));

        // Filtros: etiqueta sem diferença de maiúsculas, campo pela chave; campo que não existe é erro.
        Assert.Equal(["deal-1", "deal-2"], await ReferencesAsync(api, "tag=VIP"));
        Assert.Equal(["deal-1"], await ReferencesAsync(api, "tag=vip&field=centro_de_custo:Jur%C3%ADdico"));
        Assert.Equal(["deal-1"], await ReferencesAsync(api, "field=valor_do_negocio:12500"));
        var unknown = await api.GetAsync("/api/public/v1/contracts?field=filial:Centro");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.GetAsync("/api/public/v1/contracts?field=sem-valor")).StatusCode);
        var listed = (await (await api.GetAsync("/api/public/v1/contracts?externalReference=deal-1")).JsonAsync()).GetProperty("items")[0];
        Assert.Equal(2, listed.GetProperty("tags").GetArrayLength());
        Assert.Equal("Jurídico", listed.GetProperty("customFields").GetProperty("centro_de_custo").GetString());

        // Mudar depois: só o que vier muda.
        var id = plain.GetProperty("id").GetGuid();
        var before = plain.GetProperty("updatedAt").GetDateTimeOffset();
        var updated = await api.PutAsJsonAsync($"/api/public/v1/contracts/{id}/labels",
            new { customFields = new Dictionary<string, string?> { ["centro_de_custo"] = "Vendas" } });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var after = await updated.JsonAsync();
        Assert.Equal("Vendas", after.GetProperty("customFields").GetProperty("centro_de_custo").GetString());
        Assert.True(after.GetProperty("updatedAt").GetDateTimeOffset() > before);
        var retagged = await (await api.PutAsJsonAsync($"/api/public/v1/contracts/{id}/labels", new { tags = new[] { "VIP", "Novo" } })).JsonAsync();
        Assert.Equal(["VIP", "Novo"], retagged.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Vendas", retagged.GetProperty("customFields").GetProperty("centro_de_custo").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await api.PutAsJsonAsync($"/api/public/v1/contracts/{Guid.NewGuid()}/labels", new { tags = new[] { "x" } })).StatusCode);

        // Etiquetas em uso.
        var tags = (await (await api.GetAsync("/api/public/v1/contract-tags")).JsonAsync()).EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("contractCount").GetInt32());
        Assert.Equal(new Dictionary<string, int> { ["Novo"] = 1, ["Renovação"] = 1, ["VIP"] = 3 }, tags);

        // O webhook leva as etiquetas e os campos.
        await factory.ProcessBackgroundAsync();
        var first = factory.Webhooks.To(hook)
            .Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("data").GetProperty("contract"))
            .Single(c => c.GetProperty("externalReference").GetString() == "deal-1");
        Assert.Equal(2, first.GetProperty("tags").GetArrayLength());
        Assert.Equal("Jurídico", first.GetProperty("customFields").GetProperty("centro_de_custo").GetString());
    }
}
