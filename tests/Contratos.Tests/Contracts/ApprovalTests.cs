using System.Net;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;

namespace Contratos.Tests.Contracts;

[Collection(ApiCollection.Name)]
public sealed class ApprovalTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> ValidValues = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    private sealed record Team(TestAccount Admin, TestAccount Editor, Guid TemplateId);

    private async Task<Team> TeamAsync()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        return new Team(admin, editor, templateId);
    }

    /// <summary>Rascunho completo (dados e um signatário), pronto para pedir aprovação ou enviar.</summary>
    private static async Task<Guid> ReadyDraftAsync(TestAccount who, Guid templateId, string title = "Consultoria")
    {
        var created = await who.Client.PostAsync("/api/v1/contracts", new { templateId, title });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.JsonAsync()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await who.Client.PutAsync($"/api/v1/contracts/{id}", new { title, variableValues = ValidValues })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await who.Client.PostAsync($"/api/v1/contracts/{id}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" })).StatusCode);
        return id;
    }

    private static async Task<JsonElement> GetAsync(TestAccount who, Guid id) =>
        await (await who.Client.GetAsync($"/api/v1/contracts/{id}")).JsonAsync();

    private static Task<HttpResponseMessage> MoveAsync(TestAccount who, Guid id, string transitionId, string? comment = null) =>
        who.Client.PostAsync($"/api/v1/contracts/{id}/approval", new { transitionId, comment });

    private static async Task<string?> CodeAsync(HttpResponseMessage res) =>
        (await res.JsonAsync()).TryGetProperty("code", out var c) ? c.GetString() : null;

    private static IEnumerable<string> Actions(JsonElement contract) =>
        contract.GetProperty("approval").GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()!);

    private static string StageKind(JsonElement contract) =>
        contract.GetProperty("approval").GetProperty("stage").GetProperty("kind").GetString()!;

    [Fact]
    public async Task Editor_asks_for_approval_admin_approves_and_the_editor_sends()
    {
        var t = await TeamAsync();
        var id = await ReadyDraftAsync(t.Editor, t.TemplateId);

        // Padrão: o Editor não envia direto; a tela mostra "Enviar para aprovação".
        var draft = await GetAsync(t.Editor, id);
        Assert.False(draft.GetProperty("permissions").GetProperty("canSend").GetBoolean());
        Assert.Equal(new[] { "pedir-aprovacao" }, Actions(draft));
        var send = await t.Editor.Client.PostAsync($"/api/v1/contracts/{id}/send");
        Assert.Equal(HttpStatusCode.Conflict, send.StatusCode);
        Assert.Equal("approval_required", await CodeAsync(send));

        var asked = await MoveAsync(t.Editor, id, "pedir-aprovacao");
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var review = await asked.JsonAsync();
        Assert.Equal("Review", StageKind(review));
        Assert.Equal("Draft", review.GetProperty("status").GetString());
        Assert.False(review.GetProperty("permissions").GetProperty("canEdit").GetBoolean());
        Assert.Empty(Actions(review)); // o Editor não aprova
        Assert.Contains("Admins", review.GetProperty("approval").GetProperty("waitingOn").EnumerateArray().Select(w => w.GetString()));

        // Travado enquanto está em análise.
        var edit = await t.Editor.Client.PutAsync($"/api/v1/contracts/{id}", new { title = "Mudou", variableValues = ValidValues });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal("approval_locked", await CodeAsync(edit));

        // O Admin vê no painel, na lista "esperando por mim" e recebe o e-mail.
        await factory.ProcessBackgroundAsync();
        Assert.Contains(factory.Emails.To(t.Admin.Email), m => m.Subject.Contains("aguarda sua aprovação"));
        var dashboard = await (await t.Admin.Client.GetAsync("/api/v1/dashboard/summary")).JsonAsync();
        Assert.Equal(1, dashboard.GetProperty("awaitingMyApprovalCount").GetInt32());
        var mine = await (await t.Admin.Client.GetAsync("/api/v1/contracts?approval=mine")).JsonAsync();
        var item = Assert.Single(mine.GetProperty("items").EnumerateArray());
        Assert.Equal("Em aprovação", item.GetProperty("approvalStage").GetString());
        var editorMine = await (await t.Editor.Client.GetAsync("/api/v1/contracts?approval=mine")).JsonAsync();
        Assert.Empty(editorMine.GetProperty("items").EnumerateArray());

        var admin = await GetAsync(t.Admin, id);
        Assert.Equal(new[] { "aprovar", "devolver" }, Actions(admin).Order());
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(t.Admin, id, "aprovar")).StatusCode);
        await factory.ProcessBackgroundAsync();
        Assert.Contains(factory.Emails.To(t.Editor.Email), m => m.Subject.Contains("aprovado"));

        var approved = await GetAsync(t.Editor, id);
        Assert.Equal("Approved", StageKind(approved));
        Assert.True(approved.GetProperty("permissions").GetProperty("canSend").GetBoolean());
        Assert.False(approved.GetProperty("permissions").GetProperty("canEdit").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await t.Editor.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);

        var events = (await (await t.Admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync()).EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "ApprovalMoved")
            .Select(e => e.GetProperty("payload").GetProperty("transition").GetString()).ToList();
        Assert.Equal(new string?[] { "Aprovar", "Enviar para aprovação" }, events);
    }

    [Fact]
    public async Task Returning_needs_a_comment_and_unlocks_editing()
    {
        var t = await TeamAsync();
        var id = await ReadyDraftAsync(t.Editor, t.TemplateId);
        await MoveAsync(t.Editor, id, "pedir-aprovacao");

        var noComment = await MoveAsync(t.Admin, id, "devolver");
        Assert.Equal(HttpStatusCode.BadRequest, noComment.StatusCode);
        Assert.True((await noComment.JsonAsync()).GetProperty("errors").TryGetProperty("comment", out _));

        var back = await MoveAsync(t.Admin, id, "devolver", "Ajuste o valor para 1.800,00.");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        var draft = await GetAsync(t.Editor, id);
        Assert.Equal("Start", StageKind(draft));
        Assert.True(draft.GetProperty("permissions").GetProperty("canEdit").GetBoolean());
        var comment = draft.GetProperty("approval").GetProperty("lastComment");
        Assert.Equal("Ajuste o valor para 1.800,00.", comment.GetProperty("text").GetString());
        Assert.Equal("Devolver para ajustes", comment.GetProperty("action").GetString());
        Assert.Equal(HttpStatusCode.OK, (await t.Editor.Client.PutAsync($"/api/v1/contracts/{id}",
            new { title = "Consultoria", variableValues = ValidValues })).StatusCode);

        await factory.ProcessBackgroundAsync();
        var returned = Assert.Single(factory.Emails.To(t.Editor.Email), m => m.Subject.Contains("voltou para o rascunho"));
        Assert.Contains("Ajuste o valor para 1.800,00.", returned.TextBody);
    }

    [Fact]
    public async Task Admin_send_approves_directly_and_records_it()
    {
        var t = await TeamAsync();
        var id = await ReadyDraftAsync(t.Admin, t.TemplateId);
        Assert.True((await GetAsync(t.Admin, id)).GetProperty("permissions").GetProperty("canSend").GetBoolean());

        Assert.Equal(HttpStatusCode.Accepted, (await t.Admin.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);
        var events = (await (await t.Admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync()).EnumerateArray().ToList();
        var moved = Assert.Single(events, e => e.GetProperty("type").GetString() == "ApprovalMoved");
        Assert.Equal("Aprovar direto", moved.GetProperty("payload").GetProperty("transition").GetString());
    }

    [Fact]
    public async Task An_incomplete_draft_cannot_be_sent_for_approval()
    {
        var t = await TeamAsync();
        var created = await t.Editor.Client.PostAsync("/api/v1/contracts", new { templateId = t.TemplateId, title = "Sem nada" });
        var id = (await created.JsonAsync()).GetProperty("id").GetGuid();

        var res = await MoveAsync(t.Editor, id, "pedir-aprovacao");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("Start", StageKind(await GetAsync(t.Editor, id)));
    }

    [Fact]
    public async Task A_reader_cannot_act_unless_the_flow_names_them()
    {
        var t = await TeamAsync();
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, t.Admin, "Leitor");
        var id = await ReadyDraftAsync(t.Editor, t.TemplateId);
        await MoveAsync(t.Editor, id, "pedir-aprovacao");

        Assert.Equal(HttpStatusCode.Forbidden, (await MoveAsync(reader, id, "aprovar")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(t.Admin, id, "pedir-aprovacao")).StatusCode); // não sai deste status
    }

    // ---------- Editor do fluxo ----------

    private static async Task<(JsonElement Workflow, string ETag)> WorkflowAsync(TestAccount who)
    {
        var res = await who.Client.GetAsync("/api/v1/approval-workflow");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.JsonAsync(), res.Headers.ETag!.Tag);
    }

    private static Guid UserId(JsonElement workflow, string role) =>
        workflow.GetProperty("members").EnumerateArray().First(m => m.GetProperty("role").GetString() == role).GetProperty("id").GetGuid();

    /// <summary>Dois níveis: o Jurídico (uma pessoa) e depois a diretoria (Admins, que não aprovam o próprio contrato).</summary>
    private static object TwoLevelFlow(Guid lawyerId) => new
    {
        stages = new object[]
        {
            new { id = "rascunho", name = "Rascunho", kind = "Start", x = 0, y = 0 },
            new { id = "juridico", name = "Jurídico", kind = "Review", x = 300, y = 0 },
            new { id = "diretoria", name = "Diretoria", kind = "Review", x = 600, y = 0 },
            new { id = "liberado", name = "Liberado", kind = "Approved", x = 900, y = 0 },
        },
        transitions = new object[]
        {
            new { id = "pedir", from = "rascunho", to = "juridico", name = "Pedir revisão", roles = new[] { "Admin", "Editor" }, userIds = Array.Empty<Guid>() },
            new { id = "ok-juridico", from = "juridico", to = "diretoria", name = "Revisado", roles = Array.Empty<string>(), userIds = new[] { lawyerId } },
            new { id = "liberar", from = "diretoria", to = "liberado", name = "Liberar", roles = new[] { "Admin" }, userIds = Array.Empty<Guid>(), blockCreator = true },
            new { id = "voltar", from = "diretoria", to = "rascunho", name = "Devolver", roles = new[] { "Admin" }, userIds = Array.Empty<Guid>(), creator = true, requiresComment = true },
        },
    };

    [Fact]
    public async Task The_default_flow_is_active_and_only_admins_change_it()
    {
        var t = await TeamAsync();
        var (workflow, etag) = await WorkflowAsync(t.Editor);
        Assert.True(workflow.GetProperty("active").GetBoolean());
        Assert.True(workflow.GetProperty("isDefault").GetBoolean());
        Assert.False(workflow.GetProperty("canEdit").GetBoolean());
        Assert.Equal(3, workflow.GetProperty("flow").GetProperty("stages").GetArrayLength());

        var body = new { active = true, flow = workflow.GetProperty("flow") };
        Assert.Equal(HttpStatusCode.Forbidden, (await t.Editor.Client.PutAsync("/api/v1/approval-workflow", body, etag)).StatusCode);
        var saved = await t.Admin.Client.PutAsync("/api/v1/approval-workflow", body, etag);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.False((await saved.JsonAsync()).GetProperty("isDefault").GetBoolean());

        // Quem salvou com o ETag velho perde para quem salvou antes.
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await t.Admin.Client.PutAsync("/api/v1/approval-workflow", body, etag)).StatusCode);
    }

    [Fact]
    public async Task Broken_flows_are_refused_with_the_reasons()
    {
        var t = await TeamAsync();
        var flow = new
        {
            stages = new object[]
            {
                new { id = "rascunho", name = "Rascunho", kind = "Start", x = 0, y = 0 },
                new { id = "analise", name = "Análise", kind = "Review", x = 300, y = 0 },
            },
            transitions = new object[]
            {
                new { id = "pedir", from = "rascunho", to = "analise", name = "Pedir", roles = Array.Empty<string>(), userIds = Array.Empty<Guid>() },
            },
        };
        var res = await t.Admin.Client.PutAsync("/api/v1/approval-workflow", new { active = true, flow });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var messages = (await res.JsonAsync()).GetProperty("errors").GetProperty("flow").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(messages, m => m!.Contains("Aprovado"));
        Assert.Contains(messages, m => m!.Contains("quem pode fazer"));

        var stranger = await TestAccounts.CreateAdminAsync(factory);
        var (other, _) = await WorkflowAsync(stranger);
        var foreign = await t.Admin.Client.PutAsync("/api/v1/approval-workflow", new { active = true, flow = TwoLevelFlow(UserId(other, "Admin")) });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode); // pessoa de outra organização
    }

    [Fact]
    public async Task A_custom_flow_routes_through_each_level_and_in_flight_contracts_keep_their_flow()
    {
        var t = await TeamAsync();
        var lawyer = await TestAccounts.InviteAndAcceptAsync(factory, t.Admin, "Leitor");
        var (workflow, etag) = await WorkflowAsync(t.Admin);
        var lawyerId = UserId(workflow, "Leitor");
        Assert.Equal(HttpStatusCode.OK, (await t.Admin.Client.PutAsync("/api/v1/approval-workflow",
            new { active = true, flow = TwoLevelFlow(lawyerId) }, etag)).StatusCode);

        // O Admin cria: não há "aprovar direto" neste fluxo, então nem ele envia sem passar pelos níveis.
        var id = await ReadyDraftAsync(t.Admin, t.TemplateId);
        Assert.False((await GetAsync(t.Admin, id)).GetProperty("permissions").GetProperty("canSend").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(t.Admin, id, "pedir")).StatusCode);
        await factory.ProcessBackgroundAsync();
        Assert.Contains(factory.Emails.To(lawyer.Email), m => m.Subject.Contains("aguarda sua aprovação"));
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(lawyer, id, "ok-juridico")).StatusCode);

        // Mudar o fluxo agora não mexe em quem já está em análise.
        var (_, etag2) = await WorkflowAsync(t.Admin);
        var (defaults, _) = await WorkflowAsync(t.Admin);
        Assert.Equal(HttpStatusCode.OK, (await t.Admin.Client.PutAsync("/api/v1/approval-workflow",
            new { active = true, flow = defaults.GetProperty("defaultFlow") }, etag2)).StatusCode);
        var atBoard = await GetAsync(t.Admin, id);
        Assert.Equal("diretoria", atBoard.GetProperty("approval").GetProperty("stage").GetProperty("id").GetString());

        // Quem criou não libera o próprio contrato, mas pode devolvê-lo.
        var self = await MoveAsync(t.Admin, id, "liberar");
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.Equal(new[] { "voltar" }, Actions(atBoard));
        var otherAdmin = await TestAccounts.InviteAndAcceptAsync(factory, t.Admin, "Admin");
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(otherAdmin, id, "liberar")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await t.Admin.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);
    }

    [Fact]
    public async Task Turning_the_flow_off_releases_contracts_in_review_and_editors_send_directly()
    {
        var t = await TeamAsync();
        var id = await ReadyDraftAsync(t.Editor, t.TemplateId);
        await MoveAsync(t.Editor, id, "pedir-aprovacao");

        var (workflow, etag) = await WorkflowAsync(t.Admin);
        Assert.Equal(1, workflow.GetProperty("contractsInApproval").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await t.Admin.Client.PutAsync("/api/v1/approval-workflow",
            new { active = false, flow = workflow.GetProperty("flow") }, etag)).StatusCode);

        var released = await GetAsync(t.Editor, id);
        Assert.Equal(JsonValueKind.Null, released.GetProperty("approval").ValueKind);
        Assert.True(released.GetProperty("permissions").GetProperty("canEdit").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await t.Editor.Client.PostAsync($"/api/v1/contracts/{id}/send")).StatusCode);
        var events = (await (await t.Admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync()).EnumerateArray()
            .Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.Contains("ApprovalReset", events);
    }
}
