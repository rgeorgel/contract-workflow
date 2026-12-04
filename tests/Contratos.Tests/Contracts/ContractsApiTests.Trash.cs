using System.Net;
using System.Text.Json;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contratos.Tests.Contracts;

/// <summary>Lixeira: excluir esconde, dá para restaurar em 30 dias e só então (ou no "Apagar de vez") some de verdade.</summary>
public sealed partial class ContractsApiTests
{
    private async Task<JsonElement> TrashAsync(TestAccount account) =>
        await (await account.Client.GetAsync("/api/v1/contracts/trash")).JsonAsync();

    /// <summary>Enviado e assinado pelos dois signatários (provedor fake), com o PDF assinado guardado.</summary>
    private async Task<(TestAccount Admin, Guid Id, int Number)> CompletedAsync()
    {
        var (admin, id) = await DraftAsync();
        await ReadyToSendAsync(admin, id);
        await admin.Client.PostAsync($"/api/v1/contracts/{id}/send");
        await factory.ProcessBackgroundAsync();
        var sent = await GetAsync(admin, id);
        await SimulateAsync(admin, id, SignerId(sent, 0), "sign");
        await SimulateAsync(admin, id, SignerId(sent, 1), "sign");
        await factory.ProcessBackgroundAsync();
        var done = await GetAsync(admin, id);
        Assert.Equal("Completed", done.GetProperty("status").GetString());
        return (admin, id, done.GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task Contracts_waiting_for_signatures_must_be_cancelled_before_the_trash()
    {
        var (admin, id) = await DraftAsync();
        await ReadyToSendAsync(admin, id);
        await admin.Client.PostAsync($"/api/v1/contracts/{id}/send");
        await factory.ProcessBackgroundAsync();
        Assert.False((await GetAsync(admin, id)).GetProperty("permissions").GetProperty("canDelete").GetBoolean());

        var open = await admin.Client.DeleteAsync($"/api/v1/contracts/{id}");
        Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
        Assert.Equal("cancel_first", (await open.JsonAsync()).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{id}/cancel")).StatusCode);
        Assert.True((await GetAsync(admin, id)).GetProperty("permissions").GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}?alsoInAutentique=true")).StatusCode);

        // Cancelar já tirou o documento do provedor: apagar de vez não repete.
        Assert.False((await TrashAsync(admin)).EnumerateArray().Single().GetProperty("deleteInProvider").GetBoolean());
    }

    [Fact]
    public async Task Trash_hides_the_contract_and_restore_brings_it_back()
    {
        var (admin, id, number) = await CompletedAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}?alsoInAutentique=true")).StatusCode);

        // Some do detalhe, da lista, da busca e do painel; os PDFs continuam guardados.
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/v1/contracts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/v1/contracts/{id}/signed-document")).StatusCode);
        await AssertListIsOnlyMineAsync(admin, expected: 0);
        Assert.Equal(0, (await (await admin.Client.GetAsync($"/api/v1/contracts?q={number}")).JsonAsync()).GetProperty("total").GetInt32());
        Assert.Contains(factory.Files.Keys, k => k.Contains(id.ToString()));
        // Já está na lixeira: de novo é "não encontrado".
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}")).StatusCode);

        var item = (await TrashAsync(admin)).EnumerateArray().Single();
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal("Completed", item.GetProperty("status").GetString());
        Assert.Equal("Admin Teste", item.GetProperty("deletedByName").GetString());
        Assert.True(item.GetProperty("deleteInProvider").GetBoolean());
        Assert.True(item.GetProperty("canManage").GetBoolean());
        var purgeIn = item.GetProperty("purgeAt").GetDateTimeOffset() - item.GetProperty("deletedAt").GetDateTimeOffset();
        Assert.Equal(30, purgeIn.TotalDays);

        var restored = await admin.Client.PostAsync($"/api/v1/contracts/trash/{id}/restore");
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal("Completed", (await restored.JsonAsync()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync($"/api/v1/contracts/{id}/signed-document")).StatusCode);
        await AssertListIsOnlyMineAsync(admin, expected: 1);
        Assert.Empty((await TrashAsync(admin)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.PostAsync($"/api/v1/contracts/trash/{id}/restore")).StatusCode);

        var events = (await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync())
            .EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.Contains("MovedToTrash", events);
        Assert.Contains("RestoredFromTrash", events);
    }

    [Fact]
    public async Task Purging_requires_the_number_and_keeps_a_minimal_log()
    {
        var (admin, id, number) = await CompletedAsync();
        await admin.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "Conferir a cláusula 3." });
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}?alsoInAutentique=true")).StatusCode);

        // Fora da lixeira não dá para apagar de vez.
        var (_, other) = await DraftAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.DeleteAsync($"/api/v1/contracts/trash/{other}?confirmNumber=1")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.DeleteAsync($"/api/v1/contracts/trash/{id}?confirmNumber={number + 1}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/trash/{id}?confirmNumber={number}")).StatusCode);

        Assert.Empty((await TrashAsync(admin)).EnumerateArray());
        Assert.DoesNotContain(factory.Files.Keys, k => k.Contains(id.ToString()));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var log = await db.DeletionLog.SingleAsync(d => d.ContractNumber == number && d.ContractTitle == "Consultoria de marketing" && d.DeletedInAutentique);
        Assert.NotNull(log.SentAt);
        Assert.False(await db.Contracts.IgnoreQueryFilters().AnyAsync(c => c.Id == id));
        Assert.False(await db.ContractNotes.IgnoreQueryFilters().AnyAsync(n => n.ContractId == id));
        // O envio continua contando no uso do mês.
        var usage = (await (await admin.Client.GetAsync("/api/v1/organization/settings")).JsonAsync()).GetProperty("usage");
        Assert.Equal(1, usage.GetProperty("contractsSent").GetInt32());
    }

    [Fact]
    public async Task Trash_is_emptied_by_the_worker_after_30_days()
    {
        var (admin, id) = await DraftAsync();
        var (_, recent) = await DraftAsync();
        var number = (await GetAsync(admin, id)).GetProperty("number").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}")).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE contracts SET deleted_at = now() - interval '31 days' WHERE id = {id}");
        }

        await factory.ProcessBackgroundAsync();

        Assert.Empty((await TrashAsync(admin)).EnumerateArray());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Contracts.IgnoreQueryFilters().AnyAsync(c => c.Id == id));
            Assert.True(await db.Contracts.IgnoreQueryFilters().AnyAsync(c => c.Id == recent));
            Assert.True(await db.DeletionLog.AnyAsync(d => d.ContractNumber == number && d.ContractTitle == "Consultoria de marketing" && d.SentAt == null));
        }
    }

    [Fact]
    public async Task Only_admins_and_the_creator_manage_the_trash()
    {
        var (admin, adminContract) = await DraftAsync();
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var templateId = (await GetAsync(admin, adminContract)).GetProperty("template").GetProperty("id").GetGuid();
        var editorContract = (await (await editor.Client.PostAsync("/api/v1/contracts", new { templateId })).JsonAsync()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.DeleteAsync($"/api/v1/contracts/{adminContract}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.DeleteAsync($"/api/v1/contracts/{editorContract}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{adminContract}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.Client.DeleteAsync($"/api/v1/contracts/{editorContract}")).StatusCode);

        // O Admin vê a lixeira inteira; os outros, só o que criaram ou excluíram.
        Assert.Equal(2, (await TrashAsync(admin)).GetArrayLength());
        Assert.Equal(editorContract, (await TrashAsync(editor)).EnumerateArray().Single().GetProperty("id").GetGuid());
        Assert.Empty((await TrashAsync(reader)).EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.PostAsync($"/api/v1/contracts/trash/{adminContract}/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.PostAsync($"/api/v1/contracts/trash/{editorContract}/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/trash/{editorContract}/restore")).StatusCode);

        // Outra organização não enxerga nada.
        var other = await TestAccounts.CreateAdminAsync(factory);
        Assert.Empty((await TrashAsync(other)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsync($"/api/v1/contracts/trash/{adminContract}/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.DeleteAsync($"/api/v1/contracts/trash/{adminContract}?confirmNumber=1")).StatusCode);
    }
}
