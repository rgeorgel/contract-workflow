using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Contratos.Infrastructure.Contracts;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contratos.Tests.Contracts;

/// <summary>Ações em massa na lista: cada contrato segue as regras da tela dele, e o que não der volta com o motivo.</summary>
public sealed partial class ContractsApiTests
{
    /// <summary>Uma organização com um rascunho, um contrato esperando assinatura e um concluído.</summary>
    private async Task<(TestAccount Admin, Guid Draft, Guid Open, Guid Done)> MixedAsync()
    {
        var (admin, done, _) = await CompletedAsync();
        var templateId = (await (await admin.Client.GetAsync($"/api/v1/contracts/{done}")).JsonAsync())
            .GetProperty("template").GetProperty("id").GetGuid();

        async Task<Guid> Create(string title)
        {
            var res = await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title });
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            return (await res.JsonAsync()).GetProperty("id").GetGuid();
        }

        var draft = await Create("Rascunho sem PDF");
        var open = await Create("Esperando assinatura");
        await ReadyToSendAsync(admin, open, "Esperando assinatura");
        Assert.Equal(HttpStatusCode.Accepted, (await admin.Client.PostAsync($"/api/v1/contracts/{open}/send")).StatusCode);
        await factory.ProcessBackgroundAsync();
        return (admin, draft, open, done);
    }

    private static async Task<JsonElement> BulkAsync(TestAccount account, string action, params Guid[] ids)
    {
        var res = await account.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action, ids });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.JsonAsync();
    }

    private static JsonElement Item(JsonElement result, Guid id) =>
        result.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);

    [Fact]
    public async Task Bulk_cancel_and_trash_apply_the_same_rules_as_one_contract()
    {
        var (admin, draft, open, done) = await MixedAsync();

        // Lixeira: quem espera assinatura precisa ser cancelado antes; os outros vão.
        var trash = await BulkAsync(admin, "trash", draft, open, done);
        Assert.Equal(3, trash.GetProperty("total").GetInt32());
        Assert.Equal(2, trash.GetProperty("succeeded").GetInt32());
        var blocked = Item(trash, open);
        Assert.False(blocked.GetProperty("ok").GetBoolean());
        Assert.Equal("cancel_first", blocked.GetProperty("code").GetString());
        Assert.Equal("Esperando assinatura", blocked.GetProperty("title").GetString());
        Assert.Equal(2, (await TrashAsync(admin)).GetArrayLength());

        // Cancelar: o que já saiu da lista é "não encontrado"; o aberto cancela e sai do provedor.
        var cancel = await BulkAsync(admin, "cancel", open, done);
        Assert.Equal(1, cancel.GetProperty("succeeded").GetInt32());
        Assert.True(Item(cancel, open).GetProperty("ok").GetBoolean());
        Assert.Equal("not_found", Item(cancel, done).GetProperty("code").GetString());
        Assert.Equal("Cancelled", (await GetAsync(admin, open)).GetProperty("status").GetString());
        var events = (await (await admin.Client.GetAsync($"/api/v1/contracts/{open}/events")).JsonAsync())
            .EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.Contains("Cancelled", events);

        // Já finalizado: volta com o motivo e não muda nada.
        var again = await BulkAsync(admin, "cancel", open);
        Assert.Equal("already_final", Item(again, open).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Bulk_resend_queues_the_link_for_whoever_has_not_signed()
    {
        var (admin, draft, open, done) = await MixedAsync();
        var sent = await GetAsync(admin, open);
        await SimulateAsync(admin, open, SignerId(sent, 0), "sign");

        var result = await BulkAsync(admin, "resend", draft, open, done);

        Assert.Equal(1, result.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, Item(result, open).GetProperty("signers").GetInt32()); // o primeiro já assinou
        Assert.Equal("not_open", Item(result, draft).GetProperty("code").GetString());
        Assert.Equal("not_open", Item(result, done).GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var queued = await db.OutboxMessages
            .FromSql($"SELECT * FROM outbox_messages WHERE type = {OutboxTypes.ResendSignature} AND payload->>'contractId' = {open.ToString()}")
            .CountAsync();
        Assert.Equal(1, queued);
        var resent = (await (await admin.Client.GetAsync($"/api/v1/contracts/{open}/events")).JsonAsync())
            .EnumerateArray().Single(e => e.GetProperty("type").GetString() == "LinkResent");
        Assert.Equal("João Pereira", resent.GetProperty("signerName").GetString());
        Assert.Equal("true", resent.GetProperty("payload").GetProperty("bulk").GetString());

        await factory.ProcessBackgroundAsync(); // o reenvio sai pela outbox sem erro
    }

    [Fact]
    public async Task Bulk_actions_check_the_profile_the_limit_and_the_organization()
    {
        var (admin, draft, open, _) = await MixedAsync();
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reader.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "cancel", ids = new[] { open } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reader.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "resend", ids = new[] { open } })).StatusCode);
        // Lixeira: Leitor não criou nada, então cada contrato volta como "sem permissão".
        var trash = await BulkAsync(reader, "trash", draft);
        Assert.Equal("forbidden", Item(trash, draft).GetProperty("code").GetString());
        // Planilha e PDFs: quem só consulta também pode.
        Assert.Equal(HttpStatusCode.OK, (await reader.Client.PostAsync("/api/v1/contracts/export", new { ids = new[] { open } })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "apagar", ids = new[] { open } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "cancel", ids = Array.Empty<Guid>() })).StatusCode);
        var tooMany = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToArray();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "cancel", ids = tooMany })).StatusCode);

        // Contrato de outra organização: como se não existisse, e nada muda nele.
        var other = await BulkAsync(await TestAccounts.CreateAdminAsync(factory), "cancel", open);
        Assert.Equal("not_found", Item(other, open).GetProperty("code").GetString());
        Assert.Equal("Sent", (await GetAsync(admin, open)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Select_all_returns_the_ids_of_the_whole_filter()
    {
        var (admin, draft, open, done) = await MixedAsync();

        var all = await (await admin.Client.GetAsync("/api/v1/contracts/ids")).JsonAsync();
        Assert.Equal(3, all.GetProperty("total").GetInt32());
        Assert.False(all.GetProperty("truncated").GetBoolean());
        Assert.Equal([open, draft, done], all.GetProperty("ids").EnumerateArray().Select(i => i.GetGuid()).ToArray());

        var drafts = await (await admin.Client.GetAsync("/api/v1/contracts/ids?status=Draft")).JsonAsync();
        Assert.Equal([draft], drafts.GetProperty("ids").EnumerateArray().Select(i => i.GetGuid()).ToArray());
    }

    [Fact]
    public async Task Export_builds_a_spreadsheet_for_excel()
    {
        var (admin, draft, open, done) = await MixedAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{draft}",
            new { title = "=HYPERLINK(\"http://mal.example\")" })).StatusCode);

        var res = await admin.Client.PostAsync("/api/v1/contracts/export", new { ids = new[] { draft, open, done } });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/csv", res.Content.Headers.ContentType?.MediaType);
        Assert.EndsWith(".csv", res.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // BOM: o Excel abre com acentos
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("Número;Título;Status;Templates;Criado por", lines[0]);
        var completed = lines.Single(l => l.Contains("Consultoria de marketing"));
        Assert.Contains(";Concluído;", completed);
        Assert.Contains(";2/2;", completed);
        Assert.Contains("Marina Costa <marina@cliente.com.br> — assinou", completed);
        Assert.Contains(";Admin Teste;", completed);
        // Fórmula no título não roda no Excel.
        Assert.Contains("\"'=HYPERLINK(\"\"http://mal.example\"\")\"", lines.Single(l => l.Contains("HYPERLINK")));
    }

    [Fact]
    public async Task Download_zips_the_signed_or_original_pdf_and_lists_what_was_left_out()
    {
        var (admin, draft, open, done) = await MixedAsync();

        var res = await admin.Client.PostAsync("/api/v1/contracts/download", new { ids = new[] { draft, open, done } });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/zip", res.Content.Headers.ContentType?.MediaType);
        using var zip = new ZipArchive(await res.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Equal(3, names.Count);
        Assert.Contains(names, n => n.EndsWith(" - Consultoria de marketing (assinado).pdf"));
        Assert.Contains(names, n => n.EndsWith(" - Esperando assinatura.pdf"));
        using var readme = new StreamReader(zip.GetEntry("LEIA-ME.txt")!.Open());
        Assert.Contains("Rascunho sem PDF: rascunho", await readme.ReadToEndAsync());

        // Só rascunhos: não há o que baixar.
        var none = await admin.Client.PostAsync("/api/v1/contracts/download", new { ids = new[] { draft } });
        Assert.Equal(HttpStatusCode.Conflict, none.StatusCode);
        Assert.Equal("no_documents", (await none.JsonAsync()).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("Contrato: João/Maria", "Contrato João Maria")]
    [InlineData("  ...  ", "contrato")]
    [InlineData("Aluguel \"Centro\" <2027>", "Aluguel Centro 2027")]
    public void File_names_in_the_zip_are_safe(string title, string expected) =>
        Assert.Equal(expected, ContractBulkService.SafeFileName(title));
}
