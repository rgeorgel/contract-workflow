using System.Net;
using System.Text.Json;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contratos.Tests.Contracts;

/// <summary>"Para eu assinar": a fila de quem está logado, pelo e-mail do signatário.</summary>
[Collection(ApiCollection.Name)]
public sealed class MySignaturesTests(ApiFactory factory)
{
    private static readonly object Values = new Dictionary<string, string>
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    /// <summary>Contrato enviado, com uma pessoa de fora e quem está logado como signatários, na ordem pedida.</summary>
    private async Task<(Guid Id, Guid Outsider, Guid Me)> SentAsync(
        TestAccount admin, string mode, string myEmail, int outsiderOrder = 1, int myOrder = 2, string title = "Prestação de serviços")
    {
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var created = await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.JsonAsync()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{id}",
            new { title, variableValues = Values, signingMode = mode })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email", role = "Contratante", signOrder = outsiderOrder })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Sócia da empresa", email = myEmail, deliveryMethod = "Email", role = "Contratada", signOrder = myOrder })).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{id}/send", null)).StatusCode);
        await factory.ProcessBackgroundAsync();

        var signers = (await GetAsync(admin, $"/api/v1/contracts/{id}")).GetProperty("signers").EnumerateArray().ToList();
        Guid SignerOf(string email) => signers.Single(s => string.Equals(s.GetProperty("email").GetString(), email, StringComparison.OrdinalIgnoreCase)).GetProperty("id").GetGuid();
        return (id, SignerOf("marina@cliente.com.br"), SignerOf(myEmail));
    }

    private static async Task<JsonElement> GetAsync(TestAccount who, string url)
    {
        var res = await who.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.JsonAsync();
    }

    private static async Task<List<JsonElement>> QueueAsync(TestAccount who) =>
        (await GetAsync(who, "/api/v1/contracts/to-sign")).GetProperty("items").EnumerateArray().ToList();

    private static async Task<int> MenuCountAsync(TestAccount who) =>
        (await GetAsync(who, "/api/v1/auth/me")).GetProperty("toSign").GetInt32();

    private static Task<HttpResponseMessage> SignAsync(TestAccount who, Guid id, Guid signerId) =>
        who.Client.PostAsync($"/api/v1/dev/fake-provider/contracts/{id}/signers/{signerId}/sign");

    [Fact]
    public async Task In_order_the_signature_waits_its_turn_then_shows_up_and_leaves_the_queue_when_signed()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        // O e-mail do signatário com outra caixa ainda é a mesma pessoa.
        var (id, outsider, me) = await SentAsync(admin, "Sequential", admin.Email.ToUpperInvariant());

        var waiting = Assert.Single(await QueueAsync(admin));
        Assert.False(waiting.GetProperty("myTurn").GetBoolean());
        Assert.Equal(["Marina Costa"], waiting.GetProperty("waitingFor").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("signLink").ValueKind);
        Assert.False(waiting.GetProperty("canSimulate").GetBoolean());
        Assert.Equal(0, await MenuCountAsync(admin));
        Assert.Equal(JsonValueKind.Null, (await GetAsync(admin, $"/api/v1/contracts/{id}")).GetProperty("mySignerId").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await SignAsync(admin, id, outsider)).StatusCode);

        var mine = Assert.Single(await QueueAsync(admin));
        Assert.True(mine.GetProperty("myTurn").GetBoolean());
        Assert.Equal(me, mine.GetProperty("signerId").GetGuid());
        Assert.Equal(id, mine.GetProperty("contractId").GetGuid());
        Assert.Equal("Contratada", mine.GetProperty("role").GetString());
        Assert.Equal(1, mine.GetProperty("signersSigned").GetInt32());
        Assert.Equal(2, mine.GetProperty("signersTotal").GetInt32());
        Assert.True(mine.GetProperty("canSimulate").GetBoolean());
        Assert.Equal(1, await MenuCountAsync(admin));
        Assert.Equal(me, (await GetAsync(admin, $"/api/v1/contracts/{id}")).GetProperty("mySignerId").GetGuid());

        var dashboard = await GetAsync(admin, "/api/v1/dashboard/summary");
        Assert.Equal(1, dashboard.GetProperty("awaitingMySignatureCount").GetInt32());
        Assert.Equal(id, Assert.Single(dashboard.GetProperty("awaitingMySignature").EnumerateArray()).GetProperty("id").GetGuid());

        Assert.Equal(HttpStatusCode.NoContent, (await SignAsync(admin, id, me)).StatusCode);

        Assert.Empty(await QueueAsync(admin));
        Assert.Equal(0, await MenuCountAsync(admin));
        var done = await GetAsync(admin, $"/api/v1/contracts/{id}");
        Assert.Equal("Completed", done.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("mySignerId").ValueKind);
    }

    [Fact]
    public async Task In_parallel_it_is_my_turn_right_away_and_the_soonest_deadline_comes_first()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var (later, _, _) = await SentAsync(admin, "Parallel", admin.Email, title: "Sem prazo");
        var (sooner, _, _) = await SentAsync(admin, "Parallel", admin.Email, myOrder: 1, title: "Com prazo");
        // Prazo só no segundo: entra antes na fila.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE contracts SET expires_at = now() + interval '5 days' WHERE id = {sooner}");
        }

        var queue = await QueueAsync(admin);
        Assert.All(queue, i => Assert.True(i.GetProperty("myTurn").GetBoolean()));
        Assert.Equal([sooner, later], queue.Select(i => i.GetProperty("contractId").GetGuid()));
        Assert.Equal(2, await MenuCountAsync(admin));
    }

    [Fact]
    public async Task Each_person_sees_only_their_own_signatures_and_a_reader_cannot_simulate()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var (id, _, me) = await SentAsync(admin, "Parallel", reader.Email);

        Assert.Empty(await QueueAsync(admin));
        Assert.Empty(await QueueAsync(editor));
        var item = Assert.Single(await QueueAsync(reader));
        Assert.Equal(me, item.GetProperty("signerId").GetGuid());
        Assert.False(item.GetProperty("canSimulate").GetBoolean());
        Assert.False(item.GetProperty("canResend").GetBoolean());
        Assert.Equal(1, await MenuCountAsync(reader));

        // Quem é de outra organização não vê nada daqui.
        var other = await TestAccounts.CreateAdminAsync(factory);
        Assert.Empty(await QueueAsync(other));

        // Cancelado sai da fila.
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/cancel")).StatusCode);
        Assert.Empty(await QueueAsync(reader));
    }
}
