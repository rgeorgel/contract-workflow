using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Contratos.Sdk;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Contratos.Tests.Integrations;

/// <summary>
/// Os SDKs do portal (<c>/desenvolvedores/sdk/</c>): o de .NET roda aqui contra a API de verdade; o de JavaScript e o de
/// Python rodam no e2e. Aqui também se confere que cada SDK e a coleção do Postman cobrem todas as rotas do OpenAPI.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed partial class PublicApiSdkTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> Variables = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    private HttpClient Http() => factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private ContratosClient Sdk(string token) =>
        new(new ContratosClientOptions { ApiKey = token, BaseUrl = "https://localhost/", UserAgent = "testes/1.0" }, Http());

    private async Task<(TestAccount Admin, ContratosClient Sdk, Guid TemplateId)> SetupAsync()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var res = await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "SDK", test = true });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var token = (await res.JsonAsync()).GetProperty("token").GetString()!;
        return (admin, Sdk(token), templateId);
    }

    [Fact]
    public async Task DotNet_sdk_creates_follows_and_downloads_a_test_contract()
    {
        var (admin, sdk, templateId) = await SetupAsync();
        Assert.True(sdk.IsTestMode);

        var account = await sdk.GetAccountAsync();
        Assert.False(account.GetProperty("livemode").GetBoolean());
        Assert.Equal(templateId, (await sdk.GetTemplateAsync(templateId)).GetProperty("id").GetGuid());

        var reference = $"pedido-{Guid.NewGuid():N}";
        var request = new
        {
            templateId,
            title = "Consultoria Café Aurora",
            externalReference = reference,
            variables = Variables,
            signers = new[] { new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "email" } },
            send = true,
        };
        var contract = await sdk.CreateContractAsync(request, idempotencyKey: reference);
        var id = contract.GetProperty("id").GetGuid();
        Assert.Equal("sent", contract.GetProperty("status").GetString());
        // A mesma Idempotency-Key devolve o mesmo contrato.
        Assert.Equal(id, (await sdk.CreateContractAsync(request, idempotencyKey: reference)).GetProperty("id").GetGuid());

        var listed = new List<JsonElement>();
        await foreach (var c in sdk.IterateContractsAsync(new ContractQuery { ExternalReference = reference, PageSize = 1 }))
            listed.Add(c);
        Assert.Equal(id, Assert.Single(listed).GetProperty("id").GetGuid());

        var labeled = await sdk.UpdateContractLabelsAsync(id, new { tags = new[] { "VIP" } });
        Assert.Equal(["VIP"], labeled.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Contains("VIP", (await sdk.ListContractTagsAsync()).GetRawText());

        await factory.ProcessBackgroundAsync();
        var signerId = contract.GetProperty("signers")[0].GetProperty("id").GetGuid();
        var signed = await sdk.SimulateSignerAsync(id, signerId, "sign");
        Assert.Equal("completed", signed.GetProperty("status").GetString());
        await factory.ProcessBackgroundAsync();

        var pdf = await sdk.GetSignedDocumentAsync(id);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.NotEqual(JsonValueKind.Undefined, (await sdk.ListContractEventsAsync(id)).ValueKind);

        // O registro mostra quem chamou: a versão do SDK vai no User-Agent.
        var calls = (await PublicApiRequestLogTests.RequestsAsync(admin)).GetProperty("items").EnumerateArray().ToList();
        Assert.All(calls, c => Assert.StartsWith($"contratos-dotnet/{ContratosClient.Version} ", c.GetProperty("userAgent").GetString()));
        Assert.All(calls, c => Assert.EndsWith(" testes/1.0", c.GetProperty("userAgent").GetString()));
        Assert.Contains(calls, c => c.GetProperty("idempotencyKey").GetString() == reference);
    }

    [Fact]
    public async Task DotNet_sdk_reports_api_errors_with_code_fields_and_request_id()
    {
        var (_, sdk, templateId) = await SetupAsync();

        var invalid = await Assert.ThrowsAsync<ContratosException>(() =>
            sdk.CreateContractAsync(new { templateId, signers = Array.Empty<object>() }));
        Assert.Equal(400, invalid.Status);
        Assert.Equal("validation", invalid.Code);
        Assert.NotEmpty(invalid.Errors);
        Assert.NotNull(invalid.RequestId);
        Assert.Equal(invalid.Body!.Value.GetProperty("traceId").GetString(), invalid.RequestId);

        var missing = await Assert.ThrowsAsync<ContratosException>(() => sdk.GetContractAsync(Guid.NewGuid()));
        Assert.Equal(404, missing.Status);
        Assert.Equal("not_found", missing.Code);

        var revoked = new ContratosClient("ctr_chave-que-nao-existe-000000000000000000000", "https://localhost/api/public/v1", Http());
        Assert.Equal(401, (await Assert.ThrowsAsync<ContratosException>(() => revoked.GetAccountAsync())).Status);
    }

    [Fact]
    public async Task DotNet_sdk_manages_webhooks_and_verifies_their_signature()
    {
        var (_, sdk, _) = await SetupAsync();
        var url = $"https://crm.test/hooks/{Guid.NewGuid():N}";

        var created = await sdk.CreateWebhookAsync(new { url, description = "SDK", events = new[] { "contract.completed" } });
        var webhookId = created.GetProperty("webhook").GetProperty("id").GetGuid();
        var secret = created.GetProperty("secret").GetString()!;
        Assert.Contains(webhookId.ToString(), (await sdk.ListWebhooksAsync()).GetRawText());

        await sdk.TestWebhookAsync(webhookId);
        await factory.ProcessBackgroundAsync();
        var delivery = Assert.Single(factory.Webhooks.To(url));
        var header = delivery.Header(ContratosWebhook.SignatureHeader);

        var ev = ContratosWebhook.Verify(delivery.Body, header, secret);
        Assert.Equal("webhook.test", ev.GetProperty("type").GetString());
        Assert.Throws<ContratosSignatureException>(() => ContratosWebhook.Verify(delivery.Body + " ", header, secret));
        Assert.Throws<ContratosSignatureException>(() => ContratosWebhook.Verify(delivery.Body, header, "whsec_outro"));
        Assert.Throws<ContratosSignatureException>(() => ContratosWebhook.Verify(delivery.Body, header, secret, now: DateTimeOffset.UtcNow.AddMinutes(10)));
        Assert.Throws<ContratosSignatureException>(() => ContratosWebhook.Verify(delivery.Body, null, secret));

        await sdk.DeleteWebhookAsync(webhookId);
        Assert.DoesNotContain(webhookId.ToString(), (await sdk.ListWebhooksAsync()).GetRawText());
    }

    // ---------- Cobertura ----------

    private async Task<List<(string OperationId, string Route)>> OperationsAsync()
    {
        var spec = await (await Http().GetAsync("/desenvolvedores/openapi.json")).JsonAsync();
        return spec.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject().Select(m => (m.Value.GetProperty("operationId").GetString()!, $"{m.Name.ToUpperInvariant()} {p.Name}")))
            .ToList();
    }

    private async Task<string> DownloadAsync(string file, string contentType)
    {
        var res = await Http().GetAsync($"/desenvolvedores/sdk/{file}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(contentType, res.Content.Headers.ContentType?.MediaType);
        return await res.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Every_sdk_and_the_postman_collection_cover_every_documented_operation()
    {
        var operations = await OperationsAsync();
        Assert.NotEmpty(operations);

        var js = await DownloadAsync("contratos.mjs", "text/javascript");
        var py = await DownloadAsync("contratos.py", "text/x-python");
        var cs = await DownloadAsync("ContratosClient.cs", "text/plain");
        Assert.Contains("class ContratosClient", cs);
        var dotnet = typeof(ContratosClient).GetMethods(BindingFlags.Public | BindingFlags.Instance).Select(m => m.Name).ToHashSet();

        foreach (var (operationId, route) in operations)
        {
            Assert.True(Regex.IsMatch(js, $@"^  (async )?{operationId}\(", RegexOptions.Multiline), $"contratos.mjs sem {operationId} ({route})");
            var snake = Snake().Replace(operationId, "_$1").ToLowerInvariant();
            Assert.True(py.Contains($"    def {snake}(", StringComparison.Ordinal), $"contratos.py sem {snake} ({route})");
            var pascal = char.ToUpperInvariant(operationId[0]) + operationId[1..] + "Async";
            Assert.True(dotnet.Contains(pascal), $"ContratosClient.cs sem {pascal} ({route})");
        }

        var collection = JsonDocument.Parse(await DownloadAsync("contratos.postman_collection.json", "application/json")).RootElement;
        var spec = await (await Http().GetAsync("/desenvolvedores/openapi.json")).JsonAsync();
        Assert.Equal(spec.GetProperty("info").GetProperty("version").GetString(), collection.GetProperty("info").GetProperty("version").GetString());
        var postman = collection.GetProperty("item").EnumerateArray()
            .SelectMany(folder => folder.GetProperty("item").EnumerateArray())
            .Select(i => i.GetProperty("request"))
            .Select(r => $"{r.GetProperty("method").GetString()} /" + string.Join("/", r.GetProperty("url").GetProperty("path").EnumerateArray()
                .Select(s => s.GetString()!.StartsWith(':') ? $"{{{s.GetString()![1..]}}}" : s.GetString())))
            .Order(StringComparer.Ordinal).ToList();
        // Se falhar depois de mudar o openapi.json: node tools/sdk/gerar-postman.mjs
        Assert.Equal(operations.Select(o => o.Route).Order(StringComparer.Ordinal), postman);
    }

    [GeneratedRegex("(?<=[a-z])([A-Z])")]
    private static partial Regex Snake();
}
