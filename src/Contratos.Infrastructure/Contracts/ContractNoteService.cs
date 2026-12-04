using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Contracts;

internal sealed class ContractNoteService(AppDbContext db, ICurrentTenant tenant, TimeProvider clock) : IContractNoteService
{
    private static readonly Error ContractNotFound = Error.NotFound("Contrato não encontrado.");

    public async Task<Result<ContractNotes>> ListAsync(Guid contractId, CancellationToken ct)
    {
        if (!await ContractExistsAsync(contractId, ct))
            return ContractNotFound;

        var notes = await db.ContractNotes.AsNoTracking()
            .Where(n => n.ContractId == contractId)
            .OrderBy(n => n.CreatedAt).ThenBy(n => n.Id)
            .ToListAsync(ct);
        var userIds = notes.Select(n => n.AuthorId).Concat(notes.SelectMany(n => n.MentionedUserIds)).Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
        var mentionable = (await MentionableAsync(ct)).Select(m => new NoteMention(m.Id, m.Name)).ToList();
        return new ContractNotes(notes.Select(n => ToDto(n, names)).ToList(), mentionable);
    }

    public async Task<Result<ContractNoteDto>> AddAsync(Guid contractId, AddNoteRequest request, CancellationToken ct)
    {
        if (!await ContractExistsAsync(contractId, ct))
            return ContractNotFound;
        var text = request.Text?.Trim() ?? "";
        if (text.Length == 0)
            return Error.Validation("text", "Escreva a nota.");
        if (text.Length > ContractNote.TextMaxLength)
            return Error.Validation("text", $"Use no máximo {ContractNote.TextMaxLength} caracteres.");

        var me = tenant.RequireUserId();
        // As menções saem do texto, contra a equipe ativa: o navegador não decide quem recebe e-mail.
        var members = await MentionableAsync(ct);
        var mentions = ContractNote.FindMentions(text, members.Select(m => (m.Id, m.Name)));
        var note = new ContractNote(tenant.RequireOrganizationId(), contractId, me, text, mentions, clock.GetUtcNow());
        db.ContractNotes.Add(note);
        if (note.MentionedUserIds.Any(id => id != me))
            db.Enqueue(OutboxTypes.NoteMentionNotify, new NoteMentionMessage(note.Id));
        await db.SaveChangesAsync(ct);

        var names = members.ToDictionary(m => m.Id, m => m.Name);
        names[me] = await db.Users.Where(u => u.Id == me).Select(u => u.Name).SingleAsync(ct);
        return ToDto(note, names);
    }

    public async Task<Result> DeleteAsync(Guid contractId, Guid noteId, CancellationToken ct)
    {
        if (!await ContractExistsAsync(contractId, ct))
            return ContractNotFound;
        var note = await db.ContractNotes.SingleOrDefaultAsync(n => n.Id == noteId && n.ContractId == contractId, ct);
        if (note is null)
            return Error.NotFound("Nota não encontrada.");
        if (!CanDelete(note))
            return Error.Forbidden("Só quem escreveu a nota ou um Admin pode apagá-la.");
        db.ContractNotes.Remove(note);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }

    // Pelo filtro global: de outra organização, de teste ou na lixeira é "não encontrado".
    private Task<bool> ContractExistsAsync(Guid contractId, CancellationToken ct) =>
        db.Contracts.AnyAsync(c => c.Id == contractId, ct);

    private async Task<List<(Guid Id, string Name)>> MentionableAsync(CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        return (await db.Users
                .Where(u => u.OrganizationId == orgId && u.DeactivatedAt == null && u.PasswordHash != null)
                .OrderBy(u => u.Name)
                .Select(u => new { u.Id, u.Name })
                .ToListAsync(ct))
            .Select(u => (u.Id, u.Name)).ToList();
    }

    private bool CanDelete(ContractNote n) => n.AuthorId == tenant.UserId || tenant.IsAdmin();

    private ContractNoteDto ToDto(ContractNote n, IReadOnlyDictionary<Guid, string> names) => new(
        n.Id, n.Text, n.AuthorId, names.GetValueOrDefault(n.AuthorId), n.CreatedAt,
        n.MentionedUserIds.Where(names.ContainsKey).Select(id => new NoteMention(id, names[id])).ToList(),
        CanDelete(n));
}
