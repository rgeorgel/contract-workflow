using System.Net;
using Contratos.Tests.Infrastructure;

namespace Contratos.Tests.Contracts;

/// <summary>Notas internas: só a equipe vê, @Nome avisa por e-mail.</summary>
public sealed partial class ContractsApiTests
{
    [Fact]
    public async Task Notes_mention_teammates_and_email_them()
    {
        var (admin, id) = await DraftAsync();
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");

        var res = await admin.Client.PostAsync($"/api/v1/contracts/{id}/notes",
            new { text = "@editor teste, o cliente pediu 15 dias de carência. Confere? (cópia: @Admin Teste)" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var note = await res.JsonAsync();
        // Sem diferença de maiúsculas; a própria menção conta, mas não gera e-mail.
        var mentioned = note.GetProperty("mentions").EnumerateArray().Select(m => m.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Editor Teste", "Admin Teste"], mentioned);
        Assert.True(note.GetProperty("canDelete").GetBoolean());

        await factory.ProcessBackgroundAsync();
        var email = Assert.Single(factory.Emails.To(editor.Email), m => m.Subject.Contains("mencionou você", StringComparison.Ordinal));
        Assert.Contains("Admin Teste mencionou você no contrato nº", email.Subject);
        Assert.Contains("15 dias de carência", email.TextBody);
        Assert.Contains($"/contract.html?id={id}#nota-{note.GetProperty("id").GetGuid()}", email.TextBody);
        Assert.DoesNotContain(factory.Emails.To(admin.Email), m => m.Subject.Contains("mencionou você", StringComparison.Ordinal));

        // A equipe toda vê a nota e a lista de quem pode ser mencionado.
        var notes = await (await editor.Client.GetAsync($"/api/v1/contracts/{id}/notes")).JsonAsync();
        var seen = Assert.Single(notes.GetProperty("notes").EnumerateArray());
        Assert.Equal("Admin Teste", seen.GetProperty("authorName").GetString());
        Assert.False(seen.GetProperty("canDelete").GetBoolean());
        var team = notes.GetProperty("mentionable").EnumerateArray().Select(m => m.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Admin Teste", "Editor Teste"], team);

        // Nota nunca entra na linha do tempo (que vai para a API pública).
        var events = await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/events")).JsonAsync();
        Assert.DoesNotContain("carência", events.GetRawText());
    }

    [Fact]
    public async Task Readers_can_write_notes_and_only_the_author_or_an_admin_deletes_them()
    {
        var (admin, id) = await DraftAsync();
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");

        var fromReader = await reader.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "Esse valor está certo?" });
        Assert.Equal(HttpStatusCode.Created, fromReader.StatusCode);
        var readerNote = (await fromReader.JsonAsync()).GetProperty("id").GetGuid();
        var adminNote = (await (await admin.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "Está." })).JsonAsync())
            .GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.BadRequest, (await reader.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "   " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await reader.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = new string('a', 2001) })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.DeleteAsync($"/api/v1/contracts/{id}/notes/{adminNote}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.DeleteAsync($"/api/v1/contracts/{id}/notes/{readerNote}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}/notes/{readerNote}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}/notes/{readerNote}")).StatusCode);

        var left = (await (await reader.Client.GetAsync($"/api/v1/contracts/{id}/notes")).JsonAsync()).GetProperty("notes");
        Assert.Equal(adminNote, Assert.Single(left.EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Notes_of_another_organization_or_in_the_trash_are_invisible()
    {
        var (admin, id) = await DraftAsync();
        var other = await TestAccounts.CreateAdminAsync(factory);
        var noteId = (await (await admin.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "Interno." })).JsonAsync())
            .GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/v1/contracts/{id}/notes")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "Oi" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.DeleteAsync($"/api/v1/contracts/{id}/notes/{noteId}")).StatusCode);

        // Mencionar alguém de outra organização não avisa ninguém.
        await admin.Client.PostAsync($"/api/v1/contracts/{id}/notes", new { text = "@Admin Teste" });
        await factory.ProcessBackgroundAsync();
        Assert.DoesNotContain(factory.Emails.To(other.Email), m => m.Subject.Contains("mencionou você", StringComparison.Ordinal));

        await admin.Client.DeleteAsync($"/api/v1/contracts/{id}");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/v1/contracts/{id}/notes")).StatusCode);
        await admin.Client.PostAsync($"/api/v1/contracts/trash/{id}/restore");
        Assert.Equal(2, (await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/notes")).JsonAsync()).GetProperty("notes").GetArrayLength());
    }
}
