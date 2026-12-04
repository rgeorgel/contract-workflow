using Contratos.Application.Storage;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Billing;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Contratos.Infrastructure.Contracts;

/// <summary>
/// Apagar de vez um contrato da lixeira: na hora ("Apagar de vez") ou pelo worker, depois de
/// <see cref="Contract.TrashRetentionDays"/> dias. Some tudo (signatários, linha do tempo, notas e PDFs) e fica
/// só o registro mínimo em <c>deletion_log</c>.
/// </summary>
internal sealed class ContractTrash(IFileStorage storage, UsageMeter meter, TimeProvider clock, ILogger<ContractTrash> logger)
{
    private const int PurgeBatch = 20;

    public static DateTimeOffset PurgeAt(DateTimeOffset deletedAt) => deletedAt.AddDays(Contract.TrashRetentionDays);

    /// <param name="deletedBy">Quem apagou de vez; na limpeza automática, quem mandou para a lixeira.</param>
    public async Task PurgeAsync(AppDbContext db, Contract contract, Guid deletedBy, CancellationToken ct)
    {
        await storage.DeletePrefixAsync(StorageKeys.ContractPrefix(contract.OrganizationId, contract.Id), ct);

        var deleteRemote = contract.DeleteInProviderOnPurge && contract.AutentiqueDocumentId is not null;
        if (deleteRemote)
            db.Enqueue(OutboxTypes.DeleteProviderDocument, new ProviderDocumentMessage(contract.AutentiqueDocumentId!));
        db.DeletionLog.Add(new DeletionLogEntry
        {
            OrganizationId = contract.OrganizationId,
            ContractNumber = contract.Number,
            ContractTitle = contract.Title,
            DeletedBy = deletedBy,
            DeletedAt = clock.GetUtcNow(),
            DeletedInAutentique = deleteRemote,
            SentAt = contract.SentAt,
        });
        db.Contracts.Remove(contract); // signatários, eventos e notas vão em cascata
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Nunca chegou ao provedor: o envio, se houve, não conta.
            if (contract.AutentiqueDocumentId is null)
                await meter.RefundAsync(contract.Id, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        logger.LogInformation("Contrato {ContractId} apagado de vez", contract.Id);
    }

    /// <summary>Worker (sem tenant): apaga um lote dos que passaram do prazo na lixeira. Devolve quantos apagou.</summary>
    public async Task<int> PurgeExpiredAsync(AppDbContext db, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddDays(-Contract.TrashRetentionDays);
        var due = await db.Contracts.IgnoreQueryFilters().Include(c => c.Signers)
            .Where(c => c.DeletedAt != null && c.DeletedAt <= cutoff)
            .OrderBy(c => c.DeletedAt)
            .Take(PurgeBatch)
            .ToListAsync(ct);
        foreach (var contract in due)
            await PurgeAsync(db, contract, contract.DeletedBy ?? contract.CreatedBy, ct);
        return due.Count;
    }
}
