using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;

namespace Contratos.Tests.Contracts;

/// <summary>
/// Visibilidade por departamento: com a opção ligada, Editor e Leitor veem os contratos e templates de toda a empresa,
/// os dos seus departamentos, os que criaram e (contratos) aqueles em que assinam; quem aprova vê o que espera por ele.
/// Admin, chave de API e a opção desligada veem tudo.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class DepartmentVisibilityTests(ApiFactory factory)
{
    private sealed record Org(
        TestAccount Admin, TestAccount Sales, TestAccount People, TestAccount Reader, Guid SalesDept, Guid PeopleDept, Guid TemplateId);

    private static async Task<Guid> CreateDepartmentAsync(TestAccount admin, string name)
    {
        var res = await admin.Client.PostAsync("/api/v1/departments", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.JsonAsync()).GetProperty("id").GetGuid();
    }

    private static async Task JoinAsync(TestAccount admin, TestAccount who, params Guid[] departmentIds)
    {
        var users = await (await admin.Client.GetAsync("/api/v1/users")).JsonAsync();
        var id = users.EnumerateArray().Single(u => u.GetProperty("email").GetString() == who.Email).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/users/{id}/departments", new { departmentIds })).StatusCode);
    }

    private static async Task SetVisibilityAsync(TestAccount admin, bool enabled) =>
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync("/api/v1/departments/visibility", new { enabled })).StatusCode);

    /// <summary>Comercial (Editor), RH (Editor) e um Leitor sem departamento; um template de toda a empresa.</summary>
    private async Task<Org> SetUpAsync(bool visibility = true)
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var sales = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var people = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var salesDept = await CreateDepartmentAsync(admin, "Comercial");
        var peopleDept = await CreateDepartmentAsync(admin, "RH");
        await JoinAsync(admin, sales, salesDept);
        await JoinAsync(admin, people, peopleDept);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        if (visibility)
            await SetVisibilityAsync(admin, true);
        return new Org(admin, sales, people, reader, salesDept, peopleDept, templateId);
    }

    private static async Task<Guid> CreateAsync(TestAccount who, Guid templateId, string title, Guid? departmentId)
    {
        var res = await who.Client.PostAsync("/api/v1/contracts", new { templateId, title, departmentId });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.JsonAsync()).GetProperty("id").GetGuid();
    }

    private static async Task<List<string>> TitlesAsync(TestAccount who, string query = "") =>
        (await (await who.Client.GetAsync($"/api/v1/contracts?pageSize=100{query}")).JsonAsync())
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).Order().ToList();

    [Fact]
    public async Task Each_department_sees_its_own_contracts_plus_the_whole_company()
    {
        var o = await SetUpAsync();
        var sales = await CreateAsync(o.Admin, o.TemplateId, "Venda ACME", o.SalesDept);
        var hiring = await CreateAsync(o.Admin, o.TemplateId, "Admissão Ana", o.PeopleDept);
        await CreateAsync(o.Admin, o.TemplateId, "Aluguel do escritório", null);

        Assert.Equal(["Admissão Ana", "Aluguel do escritório", "Venda ACME"], await TitlesAsync(o.Admin));
        Assert.Equal(["Aluguel do escritório", "Venda ACME"], await TitlesAsync(o.Sales));
        Assert.Equal(["Admissão Ana", "Aluguel do escritório"], await TitlesAsync(o.People));
        Assert.Equal(["Aluguel do escritório"], await TitlesAsync(o.Reader));

        // Nem pelo id, nem pela busca, nem pelas ações em massa.
        Assert.Equal(HttpStatusCode.NotFound, (await o.Sales.Client.GetAsync($"/api/v1/contracts/{hiring}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await o.Sales.Client.GetAsync($"/api/v1/contracts/{hiring}/preview")).StatusCode);
        Assert.Empty(await TitlesAsync(o.Sales, "&q=Admissão"));
        var bulk = await (await o.Sales.Client.PostAsync("/api/v1/contracts/bulk-actions",
            new { action = "tag", ids = new[] { hiring, sales }, tag = "urgente" })).JsonAsync();
        Assert.Equal(1, bulk.GetProperty("succeeded").GetInt32());

        // O detalhe e a lista dizem o departamento; o filtro "none" é o de toda a empresa.
        var detail = await (await o.Sales.Client.GetAsync($"/api/v1/contracts/{sales}")).JsonAsync();
        Assert.Equal("Comercial", detail.GetProperty("department").GetProperty("name").GetString());
        Assert.Equal(["Aluguel do escritório"], await TitlesAsync(o.Admin, "&department=none"));
        Assert.Equal(["Admissão Ana"], await TitlesAsync(o.Admin, $"&department={o.PeopleDept}"));

        // Desligada: todo mundo vê tudo de novo.
        await SetVisibilityAsync(o.Admin, false);
        Assert.Equal(3, (await TitlesAsync(o.Reader)).Count);
    }

    [Fact]
    public async Task Creators_and_signers_keep_seeing_their_contracts()
    {
        var o = await SetUpAsync();
        var mine = await CreateAsync(o.Sales, o.TemplateId, "Proposta Beta", o.SalesDept);

        // O Editor só escolhe um dos seus departamentos (ou toda a empresa).
        var foreign = await o.Sales.Client.PutAsync($"/api/v1/contracts/{mine}/department", new { departmentId = o.PeopleDept });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        var create = await o.Sales.Client.PostAsync("/api/v1/contracts", new { templateId = o.TemplateId, title = "X", departmentId = o.PeopleDept });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);

        // O Admin passa para o RH: quem criou continua vendo, e a linha do tempo registra a troca.
        var moved = await o.Admin.Client.PutAsync($"/api/v1/contracts/{mine}/department", new { departmentId = o.PeopleDept });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await o.Sales.Client.GetAsync($"/api/v1/contracts/{mine}")).StatusCode);
        var events = await (await o.Admin.Client.GetAsync($"/api/v1/contracts/{mine}/events")).JsonAsync();
        var changed = events.EnumerateArray().First(e => e.GetProperty("type").GetString() == "DepartmentChanged");
        Assert.Equal("RH", changed.GetProperty("payload").GetProperty("to").GetString());

        // Quem assina vê o contrato, mesmo sem ser do departamento.
        Assert.Equal(HttpStatusCode.NotFound, (await o.Reader.Client.GetAsync($"/api/v1/contracts/{mine}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await o.Sales.Client.PostAsync($"/api/v1/contracts/{mine}/signers",
            new { name = "Leitora", email = o.Reader.Email.ToUpperInvariant(), deliveryMethod = "Email" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await o.Reader.Client.GetAsync($"/api/v1/contracts/{mine}")).StatusCode);

    }

    [Fact]
    public async Task Templates_follow_the_department_and_new_contracts_inherit_it()
    {
        var o = await SetUpAsync();
        var hr = (await TemplatesApiTests.CreatePublishedAsync(o.Admin, "Admissão")).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await o.People.Client.PutAsync($"/api/v1/templates/{hr}/department", new { departmentId = o.PeopleDept })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await o.Admin.Client.PutAsync($"/api/v1/templates/{hr}/department", new { departmentId = o.PeopleDept })).StatusCode);

        static async Task<List<Guid>> TemplateIdsAsync(TestAccount who) =>
            (await (await who.Client.GetAsync("/api/v1/templates")).JsonAsync()).EnumerateArray().Select(t => t.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(hr, await TemplateIdsAsync(o.People));
        Assert.DoesNotContain(hr, await TemplateIdsAsync(o.Sales));
        Assert.Equal(HttpStatusCode.NotFound, (await o.Sales.Client.GetAsync($"/api/v1/templates/{hr}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await o.Sales.Client.PostAsync("/api/v1/contracts", new { templateId = hr, title = "Tentativa" })).StatusCode);

        // A API cria no departamento do template quando ninguém escolhe.
        var token = (await (await o.Admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "CRM" })).JsonAsync()).GetProperty("token").GetString();
        var api = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var created = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId = hr, title = "Admissão Bruno",
            variables = new Dictionary<string, string> { ["contratante.nome"] = "Bruno", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "10" },
            signers = new[] { new { name = "Bruno", email = "bruno@exemplo.com.br" } },
            send = false,
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.JsonAsync();
        Assert.Equal(o.PeopleDept, body.GetProperty("department").GetProperty("id").GetGuid());
        Assert.DoesNotContain("Admissão Bruno", await TitlesAsync(o.Sales));
        Assert.Contains("Admissão Bruno", await TitlesAsync(o.People));

        // Template de toda a empresa: o departamento do dono da chave não conta.
        await JoinAsync(o.Admin, o.Admin, o.SalesDept);
        var general = await api.PostAsJsonAsync("/api/public/v1/contracts", new
        {
            templateId = o.TemplateId, title = "Geral pela API",
            variables = new Dictionary<string, string> { ["contratante.nome"] = "Bruno", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "10" },
            signers = new[] { new { name = "Bruno", email = "bruno@exemplo.com.br" } },
            send = false,
        });
        Assert.Equal(JsonValueKind.Null, (await general.JsonAsync()).GetProperty("department").ValueKind);
    }

    [Fact]
    public async Task Approvers_see_what_waits_for_them_in_other_departments()
    {
        var o = await SetUpAsync();
        var lawyer = await TestAccounts.InviteAndAcceptAsync(factory, o.Admin, "Leitor");
        var legal = await CreateDepartmentAsync(o.Admin, "Jurídico");
        await JoinAsync(o.Admin, lawyer, legal);
        var current = await o.Admin.Client.GetAsync("/api/v1/approval-workflow");
        Assert.Equal(HttpStatusCode.OK, (await o.Admin.Client.PutAsync("/api/v1/approval-workflow", new
        {
            active = true,
            flow = new
            {
                stages = new object[]
                {
                    new { id = "rascunho", name = "Rascunho", kind = "Start", x = 0, y = 0 },
                    new { id = "juridico", name = "Jurídico", kind = "Review", x = 300, y = 0 },
                    new { id = "aprovado", name = "Aprovado", kind = "Approved", x = 600, y = 0 },
                },
                transitions = new object[]
                {
                    new { id = "pedir", from = "rascunho", to = "juridico", name = "Pedir revisão", roles = new[] { "Admin", "Editor" }, userIds = Array.Empty<Guid>() },
                    new { id = "aprovar", from = "juridico", to = "aprovado", name = "Aprovar", roles = Array.Empty<string>(), userIds = Array.Empty<Guid>(), departmentIds = new[] { legal } },
                },
            },
        }, current.Headers.ETag!.Tag)).StatusCode);

        var id = await CreateAsync(o.Sales, o.TemplateId, "Venda com revisão", o.SalesDept);
        await o.Sales.Client.PutAsync($"/api/v1/contracts/{id}", new
        {
            title = "Venda com revisão",
            variableValues = new Dictionary<string, string> { ["contratante.nome"] = "Café Aurora Ltda", ["contratante.cpf"] = "529.982.247-25", ["valor"] = "1500,50" },
        });
        await o.Sales.Client.PostAsync($"/api/v1/contracts/{id}/signers", new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });
        Assert.Equal(HttpStatusCode.NotFound, (await lawyer.Client.GetAsync($"/api/v1/contracts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await o.Sales.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "pedir" })).StatusCode);

        // Em análise e esperando o Jurídico: aparece no painel, no filtro "esperando você" e abre.
        var dashboard = await (await lawyer.Client.GetAsync("/api/v1/dashboard/summary")).JsonAsync();
        Assert.Equal(1, dashboard.GetProperty("awaitingMyApprovalCount").GetInt32());
        Assert.Equal(["Venda com revisão"], await TitlesAsync(lawyer, "&approval=mine"));
        Assert.Empty(await TitlesAsync(lawyer));
        Assert.Equal(HttpStatusCode.OK, (await lawyer.Client.GetAsync($"/api/v1/contracts/{id}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await lawyer.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "aprovar" })).StatusCode);

        // Aprovado, não espera mais por ele: volta a ser só do Comercial.
        Assert.Equal(HttpStatusCode.NotFound, (await lawyer.Client.GetAsync($"/api/v1/contracts/{id}")).StatusCode);
    }

    [Fact]
    public async Task Options_tell_the_screen_what_to_offer_and_deleting_a_department_opens_its_contracts()
    {
        var o = await SetUpAsync();
        var options = await (await o.Sales.Client.GetAsync("/api/v1/departments/options")).JsonAsync();
        Assert.True(options.GetProperty("visibility").GetBoolean());
        Assert.False(options.GetProperty("canChooseAny").GetBoolean());
        var mine = options.GetProperty("departments").EnumerateArray().Where(d => d.GetProperty("mine").GetBoolean()).Select(d => d.GetProperty("name").GetString());
        Assert.Equal(["Comercial"], mine);
        Assert.Equal(HttpStatusCode.Forbidden, (await o.Sales.Client.PutAsync("/api/v1/departments/visibility", new { enabled = false })).StatusCode);

        await CreateAsync(o.Admin, o.TemplateId, "Admissão Carla", o.PeopleDept);
        var list = await (await o.Admin.Client.GetAsync("/api/v1/departments")).JsonAsync();
        Assert.Equal(1, list.EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == o.PeopleDept).GetProperty("contractCount").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await o.Admin.Client.DeleteAsync($"/api/v1/departments/{o.PeopleDept}")).StatusCode);
        Assert.Contains("Admissão Carla", await TitlesAsync(o.Sales));
    }
}
