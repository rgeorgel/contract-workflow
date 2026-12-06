using System.Net;
using System.Text.Json;
using Contratos.Application.Platform;
using Contratos.Application.Templates;
using Contratos.Infrastructure.Feedback;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contratos.Tests.Platform;

/// <summary>Uso das funcionalidades, pesquisa de satisfação e sugestões: do app até o portal super admin.</summary>
[Collection(ApiCollection.Name)]
public sealed class ProductInsightsTests(ApiFactory factory)
{
    private const string Api = "/superadmin/api/v1";

    private static async Task<Guid> OrgIdAsync(TestAccount account) =>
        (await (await account.Client.GetAsync("/api/v1/auth/me")).JsonAsync()).GetProperty("organization").GetProperty("id").GetGuid();

    private static async Task<Guid> UserIdAsync(TestAccount account) =>
        (await (await account.Client.GetAsync("/api/v1/auth/me")).JsonAsync()).GetProperty("id").GetGuid();

    private static async Task<Dictionary<string, JsonElement>> TenantFeaturesAsync(ApiClient sa, Guid orgId)
    {
        var res = await sa.GetAsync($"{Api}/tenants/{orgId}/product?days=30");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.JsonAsync()).GetProperty("features").EnumerateArray()
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f);
    }

    private static int Uses(Dictionary<string, JsonElement> features, string key) => features[key].GetProperty("uses").GetInt32();

    /// <summary>Conta como alguém com a conta antiga o bastante para a pesquisa aparecer.</summary>
    private async Task AgeAccountAsync(string email, int days)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var normalized = email.ToUpperInvariant();
        await db.Users.Where(u => u.NormalizedEmail == normalized)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, DateTimeOffset.UtcNow.AddDays(-days)));
    }

    private static async Task<bool> AskNpsAsync(ApiClient client) =>
        (await (await client.GetAsync("/api/v1/feedback/nps")).JsonAsync()).GetProperty("ask").GetBoolean();

    // ---------- Uso das funcionalidades ----------

    [Fact]
    public async Task Conta_o_uso_por_organizacao_so_quando_a_chamada_da_certo()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var orgId = await OrgIdAsync(admin);
        var (sa, _) = await factory.CreatePlatformAdminAsync();

        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var save = await admin.Client.PutAsync($"/api/v1/templates/{templateId}", new
        {
            name = "Prestação de serviços",
            bodyHtml = "<p>{{contratante.nome}}, valor {{valor}} ({{valor | extenso}}).</p><p>{{#se contratante.cpf}}CPF {{contratante.cpf}}{{/se}}</p>",
            variables = new object[]
            {
                new { key = "contratante.nome", label = "Nome", type = "Text", required = true },
                new { key = "contratante.cpf", label = "CPF", type = "CpfCnpj", required = false },
                new { key = "valor", label = "Valor", type = "Money", required = true },
            },
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Contrato contado" })).StatusCode);
        // Erro não conta.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsync("/api/v1/contracts", new { templateId = Guid.NewGuid(), title = "Não existe" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created,
            (await admin.Client.PostAsync("/api/v1/templates", new { name = "Da galeria", starterId = TemplateStarters.Catalog().Starters[0].Id })).StatusCode);

        // Uso que só a tela percebe: só as chaves marcadas para isso.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PostAsync("/api/v1/usage", new { feature = FeatureCatalog.QuickSearch })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PostAsync("/api/v1/usage", new { feature = FeatureCatalog.QuickSearch })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/v1/usage", new { feature = FeatureCatalog.ContractCreate })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/v1/usage", new { feature = "nao.existe" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await factory.CreateApiClient().PostAsync("/api/v1/usage", new { feature = FeatureCatalog.QuickSearch })).StatusCode);

        var features = await TenantFeaturesAsync(sa, orgId);
        Assert.Equal(1, Uses(features, FeatureCatalog.ContractCreate));
        Assert.Equal(1, Uses(features, FeatureCatalog.TemplatePublish));
        Assert.Equal(1, Uses(features, FeatureCatalog.TemplateStarter));
        Assert.Equal(1, Uses(features, FeatureCatalog.AmountInWords));
        Assert.Equal(1, Uses(features, FeatureCatalog.Conditional));
        Assert.Equal(2, Uses(features, FeatureCatalog.QuickSearch));
        Assert.Equal(0, Uses(features, FeatureCatalog.Guided));
        Assert.Equal(0, Uses(features, FeatureCatalog.Envelope));
        Assert.Equal(JsonValueKind.Null, features[FeatureCatalog.Guided].GetProperty("lastUsedOn").ValueKind);
        Assert.Equal(FeatureUsageRecorder.Today(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd"),
            features[FeatureCatalog.ContractCreate].GetProperty("lastUsedOn").GetString());
        // Todas as funcionalidades do catálogo vêm, usadas ou não.
        Assert.Equal(FeatureCatalog.All.Count, features.Count);

        // Visão de todas as organizações e o detalhe de uma funcionalidade.
        var overview = await (await sa.GetAsync($"{Api}/features?days=7")).JsonAsync();
        Assert.Equal(7, overview.GetProperty("days").GetInt32());
        Assert.True(overview.GetProperty("activeOrganizations").GetInt32() >= 1);
        var create = overview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == FeatureCatalog.ContractCreate);
        Assert.True(create.GetProperty("organizations").GetInt32() >= 1);
        Assert.True(create.GetProperty("baseline").GetBoolean());

        var detail = await (await sa.GetAsync($"{Api}/features/{FeatureCatalog.QuickSearch}?days=30")).JsonAsync();
        var mine = detail.GetProperty("organizations").EnumerateArray().Single(o => o.GetProperty("organizationId").GetGuid() == orgId);
        Assert.Equal(2, mine.GetProperty("uses").GetInt32());
        Assert.Equal(admin.OrganizationName, mine.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await sa.GetAsync($"{Api}/features/nao.existe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await sa.GetAsync($"{Api}/tenants/{Guid.NewGuid()}/product")).StatusCode);

        // O portal é só da equipe.
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.Client.GetAsync($"{Api}/features")).StatusCode);
    }

    [Fact]
    public async Task Entrar_como_nao_conta_uso_nem_fala_pelo_cliente()
    {
        var customer = await TestAccounts.CreateAdminAsync(factory);
        await AgeAccountAsync(customer.Email, 30);
        var orgId = await OrgIdAsync(customer);
        var (sa, _) = await factory.CreatePlatformAdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await sa.PostAsync($"{Api}/tenants/{orgId}/users/{await UserIdAsync(customer)}/impersonate")).StatusCode);

        // A equipe usando a conta: as escritas acontecem, mas nada entra na contagem.
        var starterId = TemplateStarters.Catalog().Starters[0].Id;
        Assert.Equal(HttpStatusCode.Created, (await sa.PostAsync("/api/v1/templates", new { name = "Pela equipe", starterId })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await sa.PostAsync("/api/v1/usage", new { feature = FeatureCatalog.QuickSearch })).StatusCode);

        // E não responde a pesquisa nem sugere em nome do cliente.
        Assert.False(await AskNpsAsync(sa));
        var nps = await sa.PostAsync("/api/v1/feedback/nps", new { score = 10 });
        Assert.Equal(HttpStatusCode.Forbidden, nps.StatusCode);
        Assert.Equal("impersonating", (await nps.JsonAsync()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await sa.PostAsync("/api/v1/feedback/suggestions", new { text = "Sugestão da equipe" })).StatusCode);

        var features = await TenantFeaturesAsync(sa, orgId);
        Assert.Equal(0, Uses(features, FeatureCatalog.TemplateStarter));
        Assert.Equal(0, Uses(features, FeatureCatalog.QuickSearch));

        // O próprio cliente conta normalmente.
        Assert.True(await AskNpsAsync(customer.Client));
        Assert.Equal(HttpStatusCode.Created, (await customer.Client.PostAsync("/api/v1/templates", new { name = "Do cliente", starterId })).StatusCode);
        Assert.Equal(1, Uses(await TenantFeaturesAsync(sa, orgId), FeatureCatalog.TemplateStarter));
    }

    // ---------- Pesquisa de satisfação ----------

    [Fact]
    public async Task Pesquisa_aparece_depois_de_duas_semanas_e_some_depois_de_responder()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var orgId = await OrgIdAsync(admin);

        // Conta nova: ainda não.
        Assert.False(await AskNpsAsync(admin.Client));
        await AgeAccountAsync(admin.Email, 20);
        Assert.True(await AskNpsAsync(admin.Client));

        var invalid = await admin.Client.PostAsync("/api/v1/feedback/nps", new { score = 11 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.True((await invalid.JsonAsync()).GetProperty("errors").TryGetProperty("score", out _));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsync("/api/v1/feedback/nps", new { score = 8, comment = new string('x', 1001) })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.Client.PostAsync("/api/v1/feedback/nps", new { score = 9, comment = "  Facilitou muito o envio.  " })).StatusCode);
        Assert.False(await AskNpsAsync(admin.Client));
        var again = await admin.Client.PostAsync("/api/v1/feedback/nps", new { score = 3 });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("already_answered", (await again.JsonAsync()).GetProperty("code").GetString());

        // "Agora não": some por um tempo, sem nota.
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        await AgeAccountAsync(editor.Email, 20);
        Assert.True(await AskNpsAsync(editor.Client));
        Assert.Equal(HttpStatusCode.NoContent, (await editor.Client.PostAsync("/api/v1/feedback/nps/dismiss")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.Client.PostAsync("/api/v1/feedback/nps/dismiss")).StatusCode);
        Assert.False(await AskNpsAsync(editor.Client));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.NpsResponses.Where(r => r.OrganizationId == orgId).OrderBy(r => r.Id).ToListAsync();
            Assert.Equal(new int?[] { 9, null }, rows.Select(r => r.Score));
            Assert.Equal("Facilitou muito o envio.", rows[0].Comment);
        }

        // No portal: a resposta com o comentário, a organização e quem respondeu.
        var (sa, _) = await factory.CreatePlatformAdminAsync();
        var voice = await (await sa.GetAsync($"{Api}/feedback?days=90")).JsonAsync();
        Assert.Equal(11, voice.GetProperty("nps").GetProperty("distribution").GetArrayLength());
        Assert.True(voice.GetProperty("nps").GetProperty("responses").GetInt32() >= 1);
        Assert.True(voice.GetProperty("nps").GetProperty("dismissed").GetInt32() >= 1);
        var mine = voice.GetProperty("responses").EnumerateArray().Single(r => r.GetProperty("organizationId").GetGuid() == orgId);
        Assert.Equal(9, mine.GetProperty("score").GetInt32());
        Assert.Equal("Facilitou muito o envio.", mine.GetProperty("comment").GetString());
        Assert.Equal(admin.Email, mine.GetProperty("person").GetProperty("email").GetString());
        Assert.Equal("Admin", mine.GetProperty("person").GetProperty("role").GetString());

        var product = await (await sa.GetAsync($"{Api}/tenants/{orgId}/product")).JsonAsync();
        Assert.Equal(9, product.GetProperty("nps").EnumerateArray().Single().GetProperty("score").GetInt32());
    }

    [Theory]
    [InlineData(new[] { 10, 9, 8, 7, 3 }, 20)]
    [InlineData(new[] { 0, 6, 9 }, -33)]
    [InlineData(new[] { 10, 10 }, 100)]
    [InlineData(new[] { 7, 8 }, 0)]
    public void Nps_e_promotores_menos_detratores(int[] scores, int expected) =>
        Assert.Equal(expected, ProductInsightsService.Nps(scores));

    [Fact]
    public void Nps_sem_respostas_e_nulo() => Assert.Null(ProductInsightsService.Nps([]));

    // ---------- Sugestões ----------

    [Fact]
    public async Task Sugestao_chega_ao_portal_e_a_equipe_muda_a_situacao()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var orgId = await OrgIdAsync(admin);
        var (sa, _) = await factory.CreatePlatformAdminAsync();

        var tooShort = await admin.Client.PostAsync("/api/v1/feedback/suggestions", new { text = " oi " });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.True((await tooShort.JsonAsync()).GetProperty("errors").TryGetProperty("text", out _));

        // A tela vai sem a busca (que pode ter nomes); um endereço de fora é descartado.
        var created = await admin.Client.PostAsync("/api/v1/feedback/suggestions",
            new { text = "Queria filtrar os contratos por signatário.", page = "/contracts.html?q=joao" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.JsonAsync()).GetProperty("id").GetGuid();
        var external = await (await admin.Client.PostAsync("/api/v1/feedback/suggestions",
            new { text = "Outra ideia qualquer", page = "https://exemplo.com/x" })).JsonAsync();

        var open = await (await sa.GetAsync($"{Api}/suggestions")).JsonAsync();
        var item = open.GetProperty("items").EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == id);
        Assert.Equal("new", item.GetProperty("status").GetString());
        Assert.Equal("/contracts.html", item.GetProperty("page").GetString());
        Assert.Equal(orgId, item.GetProperty("organizationId").GetGuid());
        Assert.Equal(admin.Email, item.GetProperty("person").GetProperty("email").GetString());
        Assert.Equal("empresa", item.GetProperty("planId").GetString());
        Assert.Equal(JsonValueKind.Null, open.GetProperty("items").EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == external.GetProperty("id").GetGuid()).GetProperty("page").ValueKind);
        Assert.True(open.GetProperty("counts").GetProperty("new").GetInt32() >= 2);

        var planned = await sa.PutAsync($"{Api}/suggestions/{id}/status", new { status = "planned" });
        Assert.Equal(HttpStatusCode.OK, planned.StatusCode);
        Assert.Equal("planned", (await planned.JsonAsync()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await sa.PutAsync($"{Api}/suggestions/{id}/status", new { status = "talvez" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await sa.PutAsync($"{Api}/suggestions/{Guid.NewGuid()}/status", new { status = "done" })).StatusCode);

        static bool Has(JsonElement list, Guid id) => list.GetProperty("items").EnumerateArray().Any(s => s.GetProperty("id").GetGuid() == id);
        Assert.True(Has(await (await sa.GetAsync($"{Api}/suggestions?status=planned")).JsonAsync(), id));
        Assert.False(Has(await (await sa.GetAsync($"{Api}/suggestions?status=done")).JsonAsync(), id));
        Assert.Equal(HttpStatusCode.OK, (await sa.PutAsync($"{Api}/suggestions/{id}/status", new { status = "archived" })).StatusCode);
        Assert.False(Has(await (await sa.GetAsync($"{Api}/suggestions")).JsonAsync(), id));
        Assert.True(Has(await (await sa.GetAsync($"{Api}/suggestions?status=all")).JsonAsync(), id));

        var product = await (await sa.GetAsync($"{Api}/tenants/{orgId}/product")).JsonAsync();
        Assert.Equal(2, product.GetProperty("suggestions").GetArrayLength());

        // Limite por pessoa por dia (já foram 2).
        for (var i = 2; i < 10; i++)
            Assert.Equal(HttpStatusCode.Created, (await admin.Client.PostAsync("/api/v1/feedback/suggestions", new { text = $"Ideia número {i}" })).StatusCode);
        var limited = await admin.Client.PostAsync("/api/v1/feedback/suggestions", new { text = "Mais uma ideia" });
        Assert.Equal(HttpStatusCode.Conflict, limited.StatusCode);
        Assert.Equal("too_many_suggestions", (await limited.JsonAsync()).GetProperty("code").GetString());
    }
}
