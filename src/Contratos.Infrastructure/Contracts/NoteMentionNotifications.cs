using Contratos.Application.Email;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contratos.Infrastructure.Contracts;

/// <summary>
/// E-mail para quem foi mencionado numa nota interna (pela outbox, depois da nota gravada). Quem escreveu não
/// recebe aviso da própria menção; nota apagada ou contrato na lixeira antes do aviso sair: ninguém recebe.
/// </summary>
internal static class NoteMentionNotifications
{
    public static async Task SendAsync(IServiceProvider services, AppDbContext db, NoteMentionMessage msg, CancellationToken ct)
    {
        // Sem tenant no worker: lê sem os filtros e confere a organização da nota em tudo.
        var note = await db.ContractNotes.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(n => n.Id == msg.NoteId, ct);
        if (note is null)
            return;
        var contract = await db.Contracts.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == note.ContractId && c.OrganizationId == note.OrganizationId, ct);
        if (contract is null || contract.IsInTrash)
            return;

        var recipients = await db.Users
            .Where(u => note.MentionedUserIds.Contains(u.Id) && u.Id != note.AuthorId
                && u.OrganizationId == note.OrganizationId && u.DeactivatedAt == null
                && u.PasswordHash != null && u.EmailConfirmed && u.Email != null)
            .Select(u => new { u.Email, u.Name })
            .ToListAsync(ct);
        if (recipients.Count == 0)
            return;
        var authorName = await db.Users.Where(u => u.Id == note.AuthorId).Select(u => u.Name).SingleOrDefaultAsync(ct);

        var app = services.GetRequiredService<IOptions<AppOptions>>().Value;
        var email = services.GetRequiredService<IEmailSender>();
        var link = $"{app.PublicBaseUrl.TrimEnd('/')}/contract.html?id={contract.Id}#nota-{note.Id}";
        foreach (var u in recipients)
            await email.SendAsync(NoteEmails.Mentioned(app.ProductName, u.Email!, u.Name, contract.Number, contract.Title,
                authorName, note.Text, link), ct);
    }
}
