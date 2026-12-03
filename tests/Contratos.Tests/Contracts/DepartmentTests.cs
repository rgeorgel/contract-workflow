using System.Net;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;

namespace Contratos.Tests.Contracts;

[Collection(ApiCollection.Name)]
public sealed class DepartmentTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> ValidValues = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    private static async Task<Guid> CreateDepartmentAsync(TestAccount admin, string name)
    {
        var res = await admin.Client.PostAsync("/api/v1/departments", new { name, description = $"Pessoas do {name}" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.JsonAsync()).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> UserIdAsync(TestAccount admin, string email) =>
        (await (await admin.Client.GetAsync("/api/v1/users")).JsonAsync()).EnumerateArray()
            .Single(u => u.GetProperty("email").GetString() == email).GetProperty("id").GetGuid();

    private static async Task JoinAsync(TestAccount admin, string email, params Guid[] departmentIds) =>
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/users/{await UserIdAsync(admin, email)}/departments",
            new { departmentIds })).StatusCode);

    /// <summary>Rascunho → Jurídico (o departamento revisa) → Aprovado.</summary>
    private static object LegalFlow(Guid legal) => new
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
            new { id = "devolver", from = "juridico", to = "rascunho", name = "Devolver", roles = Array.Empty<string>(), userIds = Array.Empty<Guid>(), departmentIds = new[] { legal }, requiresComment = true },
        },
    };

    private static async Task SaveFlowAsync(TestAccount admin, object flow, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var current = await admin.Client.GetAsync("/api/v1/approval-workflow");
        var res = await admin.Client.PutAsync("/api/v1/approval-workflow", new { active = true, flow }, current.Headers.ETag!.Tag);
        Assert.Equal(expected, res.StatusCode);
    }

    private static async Task<Guid> ReadyDraftAsync(TestAccount who, Guid templateId)
    {
        var id = (await (await who.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Consultoria" })).JsonAsync()).GetProperty("id").GetGuid();
        await who.Client.PutAsync($"/api/v1/contracts/{id}", new { title = "Consultoria", variableValues = ValidValues });
        await who.Client.PostAsync($"/api/v1/contracts/{id}/signers", new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });
        return id;
    }

    [Fact]
    public async Task Admins_manage_departments_with_unique_names()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var legal = await CreateDepartmentAsync(admin, "Jurídico");

        var duplicate = await admin.Client.PostAsync("/api/v1/departments", new { name = "juridico" });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.GetAsync("/api/v1/departments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.PostAsync("/api/v1/departments", new { name = "Financeiro" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/departments/{legal}", new { name = "Jurídico e compliance" })).StatusCode);
        await JoinAsync(admin, editor.Email, legal);
        await JoinAsync(admin, admin.Email, legal); // o Admin pode se colocar num departamento

        var list = await (await admin.Client.GetAsync("/api/v1/departments")).JsonAsync();
        var item = Assert.Single(list.EnumerateArray());
        Assert.Equal("Jurídico e compliance", item.GetProperty("name").GetString());
        Assert.Equal(2, item.GetProperty("memberIds").GetArrayLength());

        // Departamento de outra organização não entra.
        var other = await TestAccounts.CreateAdminAsync(factory);
        var foreign = await CreateDepartmentAsync(other, "Financeiro");
        var res = await admin.Client.PutAsync($"/api/v1/users/{await UserIdAsync(admin, editor.Email)}/departments", new { departmentIds = new[] { foreign } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.DeleteAsync($"/api/v1/departments/{foreign}")).StatusCode);
    }

    [Fact]
    public async Task Invites_can_put_the_person_in_departments()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var legal = await CreateDepartmentAsync(admin, "Jurídico");
        var email = TestAccounts.NewEmail("advogada");
        var invite = await admin.Client.PostAsync("/api/v1/users/invite", new { email, role = "Leitor", departmentIds = new[] { legal } });
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);

        var users = await (await admin.Client.GetAsync("/api/v1/users")).JsonAsync();
        var invited = users.EnumerateArray().Single(u => u.GetProperty("email").GetString() == email);
        Assert.Equal(legal, Assert.Single(invited.GetProperty("departmentIds").EnumerateArray()).GetGuid());
    }

    [Fact]
    public async Task A_department_approves_and_membership_counts_even_for_contracts_already_in_review()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var lawyer = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var accountant = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var legal = await CreateDepartmentAsync(admin, "Jurídico");
        await JoinAsync(admin, lawyer.Email, legal);
        await SaveFlowAsync(admin, LegalFlow(legal));

        var id = await ReadyDraftAsync(editor, templateId);
        Assert.Equal(HttpStatusCode.OK, (await editor.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "pedir" })).StatusCode);

        // Quem espera: o departamento, pelo nome. Só quem é do Jurídico recebe o aviso e vê o contrato no painel.
        var review = await (await editor.Client.GetAsync($"/api/v1/contracts/{id}")).JsonAsync();
        Assert.Equal(["Jurídico"], review.GetProperty("approval").GetProperty("waitingOn").EnumerateArray().Select(w => w.GetString()));
        await factory.ProcessBackgroundAsync();
        Assert.Contains(factory.Emails.To(lawyer.Email), m => m.Subject.Contains("aguarda sua aprovação"));
        Assert.DoesNotContain(factory.Emails.To(accountant.Email), m => m.Subject.Contains("aguarda sua aprovação"));
        Assert.DoesNotContain(factory.Emails.To(admin.Email), m => m.Subject.Contains("aguarda sua aprovação"));
        var dashboard = await (await lawyer.Client.GetAsync("/api/v1/dashboard/summary")).JsonAsync();
        Assert.Equal(1, dashboard.GetProperty("awaitingMyApprovalCount").GetInt32());

        // Nem o Admin aprova: a ação é do Jurídico.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "aprovar" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "aprovar" })).StatusCode);

        // Entrou no departamento agora: já pode aprovar o contrato que estava esperando.
        await JoinAsync(admin, accountant.Email, legal);
        Assert.Equal(HttpStatusCode.OK, (await accountant.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "aprovar" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await editor.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);
    }

    [Fact]
    public async Task A_department_in_use_cannot_be_deleted()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var legal = await CreateDepartmentAsync(admin, "Jurídico");
        await JoinAsync(admin, editor.Email, legal);
        await SaveFlowAsync(admin, LegalFlow(legal));

        var inFlow = await admin.Client.DeleteAsync($"/api/v1/departments/{legal}");
        Assert.Equal(HttpStatusCode.Conflict, inFlow.StatusCode);
        Assert.Contains("“Aprovar”", (await inFlow.JsonAsync()).GetProperty("title").GetString());

        // Tirado do fluxo, mas ainda há um contrato em análise que depende dele.
        var id = await ReadyDraftAsync(editor, templateId);
        await editor.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "pedir" });
        var defaults = await (await admin.Client.GetAsync("/api/v1/approval-workflow")).JsonAsync();
        await SaveFlowAsync(admin, defaults.GetProperty("defaultFlow"));
        var inFlight = await admin.Client.DeleteAsync($"/api/v1/departments/{legal}");
        Assert.Equal(HttpStatusCode.Conflict, inFlight.StatusCode);
        Assert.Contains("em aprovação", (await inFlight.JsonAsync()).GetProperty("title").GetString());

        // Aprovado e enviado: agora sai, e as pessoas deixam de ser do departamento.
        Assert.Equal(HttpStatusCode.OK, (await editor.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId = "aprovar" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await editor.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/departments/{legal}")).StatusCode);
        var users = await (await admin.Client.GetAsync("/api/v1/users")).JsonAsync();
        Assert.All(users.EnumerateArray(), u => Assert.Equal(0, u.GetProperty("departmentIds").GetArrayLength()));
    }

    [Fact]
    public async Task The_flow_refuses_departments_from_another_organization()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var other = await TestAccounts.CreateAdminAsync(factory);
        var foreign = await CreateDepartmentAsync(other, "Jurídico");
        await SaveFlowAsync(admin, LegalFlow(foreign), HttpStatusCode.BadRequest);

        var workflow = await (await admin.Client.GetAsync("/api/v1/approval-workflow")).JsonAsync();
        Assert.Equal(0, workflow.GetProperty("departments").GetArrayLength());
    }
}
