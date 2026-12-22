using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Persistence;
using Contratos.Infrastructure.Signatures;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Contracts;

/// <summary>
/// "Para eu assinar": contratos em aberto em que um signatário tem o e-mail de quem está logado (sem diferenciar
/// maiúsculas). A assinatura continua no provedor, pelo link exclusivo daquele signatário; aqui só se junta a fila.
/// </summary>
internal sealed class MySignaturesService(AppDbContext db, ICurrentTenant tenant, SignatureProviders providers) : IMySignaturesService
{
    /// <summary>Limite de contratos lidos por consulta: ninguém tem centenas de assinaturas pendentes ao mesmo tempo.</summary>
    private const int MaxContracts = 200;

    public async Task<MySignatures> ListAsync(bool impersonating, CancellationToken ct)
    {
        var canEdit = tenant.CanEditContracts();
        var items = new List<MySignatureItem>();
        foreach (var (contract, signer) in await PendingAsync(ct))
        {
            var ahead = contract.SignersAhead(signer).Select(s => s.Name).ToList();
            var myTurn = contract.IsTurnOf(signer);
            items.Add(new MySignatureItem(
                contract.Id, contract.Number, contract.Title, signer.Id, signer.Name, signer.Role, signer.Action,
                signer.Status, signer.DeliveryMethod,
                SignLink: impersonating || !myTurn ? null : signer.ShortLink,
                myTurn, ahead, contract.SentAt, contract.ExpiresAt,
                contract.Signers.Count(s => s.Status == SignerStatus.Signed), contract.Signers.Count,
                CanSimulate: canEdit && myTurn && !impersonating && contract.AutentiqueDocumentId is not null && signer.AutentiquePublicId is not null
                    && providers.For(contract).Name == FakeSignatureProvider.ProviderName,
                CanResend: canEdit && myTurn && signer.CanResend,
                Pdf: ContractPdfInfo.From(contract),
                Signers: contract.UploadedPdf is null ? null : contract.SignersInSendOrder().Select(s => new SignerPlaceName(s.Id, s.Name)).ToList()));
        }
        var ordered = items
            .OrderByDescending(i => i.MyTurn)
            .ThenBy(i => i.ExpiresAt ?? DateTimeOffset.MaxValue)
            .ThenBy(i => i.SentAt)
            .ToList();
        return new MySignatures(ordered, impersonating);
    }

    public async Task<int> CountMyTurnAsync(CancellationToken ct) =>
        (await PendingAsync(ct)).Count(p => p.Contract.IsTurnOf(p.Signer));

    /// <summary>Signatários desta pessoa que ainda não assinaram nem recusaram, nos contratos em aberto.</summary>
    private async Task<List<(Contract Contract, ContractSigner Signer)>> PendingAsync(CancellationToken ct)
    {
        if (await MyEmailAsync(ct) is not { } email)
            return [];

        var contracts = await db.Contracts
            .Include(c => c.Signers)
            .Where(c => c.Status == ContractStatus.Sent || c.Status == ContractStatus.PartiallySigned)
            .Where(c => c.Signers.Any(s => s.Email != null && s.Email.ToLower() == email))
            .OrderBy(c => c.SentAt)
            .Take(MaxContracts)
            .ToListAsync(ct);

        return contracts
            .SelectMany(c => c.Signers
                .Where(s => string.Equals(s.Email, email, StringComparison.OrdinalIgnoreCase)
                    && s.Status is SignerStatus.Pending or SignerStatus.Viewed or SignerStatus.DeliveryFailed)
                .Select(s => (c, s)))
            .ToList();
    }

    private async Task<string?> MyEmailAsync(CancellationToken ct)
    {
        if (tenant.UserId is not { } me || tenant.IsTestMode)
            return null;
        var email = await db.Users.Where(u => u.Id == me).Select(u => u.Email).SingleOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
    }
}
