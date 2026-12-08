using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Contratos.Infrastructure.Integrations;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contratos.Tests.Integrations;

/// <summary>Integrações → Chamadas da API: o registro de cada chamada à API pública e o <c>X-Request-Id</c>.</summary>
[Collection(ApiCollection.Name)]
public sealed class PublicApiRequestLogTests(ApiFactory factory)
{
    internal static HttpClient Public(ApiFactory factory, string token, string? userAgent = null)
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (userAgent is not null)
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        return http;
    }

    internal static async Task<(Guid Id, string Token)> CreateKeyAsync(TestAccount admin, string name = "CRM")
    {
        var res = await admin.Client.PostAsync("/api/v1/integrations/keys", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await res.JsonAsync();
        return (body.GetProperty("key").GetProperty("id").GetGuid(), body.GetProperty("token").GetString()!);
    }

    internal static async Task<JsonElement> RequestsAsync(TestAccount admin, string query = "")
    {
        var res = await admin.Client.GetAsync("/api/v1/integrations/requests" + query);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.JsonAsync();
    }

    /// <summary>Lê a resposta até o fim: o registro é gravado quando a chamada termina.</summary>
    private static async Task<(HttpResponseMessage Response, string Body)> CallAsync(Task<HttpResponseMessage> call)
    {
        var res = await call;
        return (res, await res.Content.ReadAsStringAsync());
    }

    private static string RequestId(HttpResponseMessage res) => res.Headers.GetValues("X-Request-Id").Single();

    [Fact]
    public async Task Each_call_is_recorded_with_status_error_body_and_the_request_id()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (keyId, token) = await CreateKeyAsync(admin, "CRM");
        var api = Public(factory, token, "meu-crm/2.1");

        var (ok, _) = await CallAsync(api.GetAsync("/api/public/v1/account?segredo=nao-guarde"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.False(string.IsNullOrEmpty(RequestId(ok)));

        var invalid = new HttpRequestMessage(HttpMethod.Post, "/api/public/v1/contracts")
        {
            Content = JsonContent.Create(new { templateId = Guid.NewGuid(), signers = Array.Empty<object>() }),
        };
        invalid.Headers.Add("Idempotency-Key", "pedido-4521");
        var (bad, badBody) = await CallAsync(api.SendAsync(invalid));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        // O X-Request-Id é o traceId do corpo: o cliente acha a chamada por qualquer um dos dois.
        Assert.Equal(JsonDocument.Parse(badBody).RootElement.GetProperty("traceId").GetString(), RequestId(bad));

        var (missing, _) = await CallAsync(api.GetAsync($"/api/public/v1/contracts/{Guid.NewGuid()}"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var page = await RequestsAsync(admin);
        Assert.Equal(3, page.GetProperty("last24h").GetInt32());
        Assert.Equal(2, page.GetProperty("errors24h").GetInt32());
        Assert.Equal(30, page.GetProperty("retentionDays").GetInt32());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextBefore").ValueKind);
        var items = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, items.Count);

        // As mais novas primeiro.
        Assert.Equal(404, items[0].GetProperty("status").GetInt32());
        Assert.Equal("not_found", items[0].GetProperty("errorCode").GetString());

        var post = items[1];
        Assert.Equal("POST", post.GetProperty("method").GetString());
        Assert.Equal("/api/public/v1/contracts", post.GetProperty("path").GetString());
        Assert.Equal(400, post.GetProperty("status").GetInt32());
        Assert.Equal("validation", post.GetProperty("errorCode").GetString());
        Assert.Equal(badBody, post.GetProperty("errorBody").GetString());
        Assert.Equal("pedido-4521", post.GetProperty("idempotencyKey").GetString());
        Assert.Equal(RequestId(bad), post.GetProperty("requestId").GetString());

        var get = items[2];
        Assert.Equal("GET", get.GetProperty("method").GetString());
        Assert.Equal("/api/public/v1/account", get.GetProperty("path").GetString()); // sem a query string
        Assert.Equal(200, get.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, get.GetProperty("errorBody").ValueKind);
        Assert.Equal(JsonValueKind.Null, get.GetProperty("errorCode").ValueKind);
        Assert.Equal("meu-crm/2.1", get.GetProperty("userAgent").GetString());
        Assert.Equal(keyId, get.GetProperty("keyId").GetGuid());
        Assert.Equal("CRM", get.GetProperty("keyName").GetString());
        Assert.StartsWith(get.GetProperty("keyPrefix").GetString()!, token);
        Assert.False(get.GetProperty("isTest").GetBoolean());
        Assert.True(get.GetProperty("durationMs").GetInt32() >= 0);
        Assert.DoesNotContain(items, i => i.GetRawText().Contains("nao-guarde", StringComparison.Ordinal));

        // Filtros: só erros, uma chave, um id de requisição.
        Assert.Equal(2, (await RequestsAsync(admin, "?errorsOnly=true")).GetProperty("items").GetArrayLength());
        var byId = (await RequestsAsync(admin, $"?requestId={Uri.EscapeDataString(RequestId(bad))}")).GetProperty("items");
        Assert.Equal(post.GetProperty("id").GetInt64(), byId.EnumerateArray().Single().GetProperty("id").GetInt64());

        var (otherKey, otherToken) = await CreateKeyAsync(admin, "ERP");
        await CallAsync(Public(factory, otherToken).GetAsync("/api/public/v1/templates"));
        var onlyOther = (await RequestsAsync(admin, $"?keyId={otherKey}")).GetProperty("items").EnumerateArray().Single();
        Assert.Equal("/api/public/v1/templates", onlyOther.GetProperty("path").GetString());
        Assert.Equal("ERP", onlyOther.GetProperty("keyName").GetString());
        Assert.Equal(3, (await RequestsAsync(admin, $"?keyId={keyId}")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Revoked_key_calls_are_recorded_but_unknown_keys_are_not()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (keyId, token) = await CreateKeyAsync(admin);
        var api = Public(factory, token);
        await CallAsync(api.GetAsync("/api/public/v1/account"));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/integrations/keys/{keyId}")).StatusCode);
        var (revoked, _) = await CallAsync(api.GetAsync("/api/public/v1/account"));
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        await CallAsync(Public(factory, "ctr_chave-que-nao-existe-000000000000000000000").GetAsync("/api/public/v1/account"));
        await CallAsync(factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") })
            .GetAsync("/api/public/v1/account"));

        var items = (await RequestsAsync(admin)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([401, 200], items.Select(i => i.GetProperty("status").GetInt32()));
        Assert.Equal(keyId, items[0].GetProperty("keyId").GetGuid());
        Assert.Equal(RequestId(revoked), items[0].GetProperty("requestId").GetString());
    }

    [Fact]
    public async Task Only_admins_of_the_same_organization_see_the_calls()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (_, token) = await CreateKeyAsync(admin);
        await CallAsync(Public(factory, token).GetAsync("/api/public/v1/account"));
        Assert.Equal(1, (await RequestsAsync(admin)).GetProperty("items").GetArrayLength());

        var other = await TestAccounts.CreateAdminAsync(factory);
        Assert.Equal(0, (await RequestsAsync(other)).GetProperty("items").GetArrayLength());

        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.GetAsync("/api/v1/integrations/requests")).StatusCode);
    }

    [Fact]
    public async Task The_list_is_paged_from_the_newest()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (_, token) = await CreateKeyAsync(admin);
        var api = Public(factory, token);
        for (var i = 0; i < 53; i++)
            await CallAsync(api.GetAsync("/api/public/v1/account"));

        var first = await RequestsAsync(admin);
        var firstIds = first.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToList();
        Assert.Equal(50, firstIds.Count);
        Assert.Equal(firstIds.OrderDescending(), firstIds);
        var next = first.GetProperty("nextBefore").GetInt64();
        Assert.Equal(firstIds[^1], next);

        var second = await RequestsAsync(admin, $"?before={next}");
        var secondIds = second.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToList();
        Assert.Equal(3, secondIds.Count);
        Assert.All(secondIds, id => Assert.True(id < next));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextBefore").ValueKind);
    }

    [Fact]
    public async Task Purge_removes_old_calls_and_keeps_only_the_newest_per_organization()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (keyId, token) = await CreateKeyAsync(admin);
        var api = Public(factory, token);
        for (var i = 0; i < 5; i++)
            await CallAsync(api.GetAsync("/api/public/v1/account"));

        List<long> recent;
        Guid orgId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.ApiRequestLogs.Where(l => l.ApiKeyId == keyId).OrderByDescending(l => l.Id).ToListAsync();
            recent = rows.Select(r => r.Id).ToList();
            orgId = rows[0].OrganizationId;
            // Duas antigas, gravadas depois (id maior): saem pelo prazo, não pelo limite.
            for (var i = 0; i < 2; i++)
                db.ApiRequestLogs.Add(new ApiRequestLog
                {
                    OrganizationId = orgId, ApiKeyId = keyId, Method = "GET", Path = "/api/public/v1/account", StatusCode = 200,
                    RequestId = $"antiga-{i}", CreatedAt = DateTimeOffset.UtcNow.AddDays(-31),
                });
            await db.SaveChangesAsync();
        }

        var writer = new ApiRequestLogWriter(factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            Options.Create(new ApiRequestLogOptions { RetentionDays = 30, MaxPerOrganization = 3 }), NullLogger<ApiRequestLogWriter>.Instance);
        Assert.True(await writer.PurgeAsync(CancellationToken.None) >= 4);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var left = await db.ApiRequestLogs.Where(l => l.OrganizationId == orgId).OrderByDescending(l => l.Id).Select(l => l.Id).ToListAsync();
            Assert.Equal(recent.Take(3), left);
        }
    }
}

/// <summary>Os 429 entram no registro, mas um sistema em laço não o enche: um a cada 10 s por chave.</summary>
public sealed class PublicLowLimitApiFactory : ApiFactory
{
    protected override int PublicApiPermitsPerMinute => 3;
}

public sealed class PublicApiRequestLogRateLimitTests(PublicLowLimitApiFactory factory) : IClassFixture<PublicLowLimitApiFactory>
{
    [Fact]
    public async Task Rate_limited_calls_are_recorded_once_per_window()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (_, token) = await PublicApiRequestLogTests.CreateKeyAsync(admin);
        var api = PublicApiRequestLogTests.Public(factory, token);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            var res = await api.GetAsync("/api/public/v1/account");
            await res.Content.ReadAsStringAsync();
            statuses.Add(res.StatusCode);
            Assert.True(res.Headers.Contains("X-Request-Id"));
        }
        Assert.Equal(3, statuses.Count(s => s == HttpStatusCode.TooManyRequests));

        var items = (await PublicApiRequestLogTests.RequestsAsync(admin)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([429, 200, 200, 200], items.Select(i => i.GetProperty("status").GetInt32()));
        Assert.Equal("rate_limited", items[0].GetProperty("errorCode").GetString());
    }
}
