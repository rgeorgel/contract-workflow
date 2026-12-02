using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Domain.Contracts;

namespace Contratos.Application.Contacts;

/// <param name="Sort">"recent" (usados por último primeiro, para o autocompletar) ou nome (padrão).</param>
public sealed record ContactListQuery(string? Q, int Page = 1, int PageSize = 20, string? Sort = null);

public sealed record ContactDto(
    Guid Id, string Name, string? Email, string? Phone, string? Cpf, DeliveryMethod DeliveryMethod,
    int ContractCount, DateTimeOffset? LastUsedAt, DateTimeOffset CreatedAt);

public sealed record ContactRequest(string? Name, string? Email, string? Phone, string? Cpf, DeliveryMethod? DeliveryMethod);

/// <param name="Created">Contatos novos na agenda.</param>
/// <param name="Linked">Signatários de contratos que passaram a apontar para um contato.</param>
public sealed record ContactImportResult(int Created, int Linked);

public interface IContactService
{
    Task<Paged<ContactDto>> ListAsync(ContactListQuery query, CancellationToken ct);
    Task<Result<ContactDto>> GetAsync(Guid id, CancellationToken ct);
    Task<Result<ContactDto>> CreateAsync(ContactRequest req, CancellationToken ct);
    Task<Result<ContactDto>> UpdateAsync(Guid id, ContactRequest req, CancellationToken ct);
    /// <summary>Tira da agenda. Os contratos continuam iguais; os signatários só perdem o vínculo.</summary>
    Task<Result> DeleteAsync(Guid id, CancellationToken ct);
    /// <summary>Monta a agenda a partir dos signatários dos contratos que ainda não estão nela.</summary>
    Task<Result<ContactImportResult>> ImportFromContractsAsync(CancellationToken ct);
}

public static class ContactValidator
{
    /// <summary>Mesmas regras do signatário: o contato vira signatário sem precisar de ajuste.</summary>
    public static ValidationErrors Validate(ContactRequest req) =>
        ContractValidator.ValidateSigner(
            new SignerRequest(req.Name, req.Email, req.Phone, req.Cpf, req.DeliveryMethod, null, null, null), []);
}
