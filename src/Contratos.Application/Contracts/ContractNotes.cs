using Contratos.Application.Common;

namespace Contratos.Application.Contracts;

public sealed record NoteMention(Guid Id, string Name);

/// <param name="CanDelete">Quem escreveu, ou um Admin.</param>
public sealed record ContractNoteDto(
    Guid Id, string Text, Guid AuthorId, string? AuthorName, DateTimeOffset CreatedAt,
    IReadOnlyList<NoteMention> Mentions, bool CanDelete);

/// <param name="Mentionable">Quem pode ser mencionado com @ (pessoas ativas da equipe), para o autocompletar.</param>
public sealed record ContractNotes(IReadOnlyList<ContractNoteDto> Notes, IReadOnlyList<NoteMention> Mentionable);

public sealed record AddNoteRequest(string? Text);

/// <summary>
/// Notas internas da equipe num contrato. Qualquer pessoa da organização que vê o contrato pode escrever
/// (inclusive o Leitor: comentar não altera o contrato). Apagar: quem escreveu ou um Admin.
/// </summary>
public interface IContractNoteService
{
    Task<Result<ContractNotes>> ListAsync(Guid contractId, CancellationToken ct);
    Task<Result<ContractNoteDto>> AddAsync(Guid contractId, AddNoteRequest request, CancellationToken ct);
    Task<Result> DeleteAsync(Guid contractId, Guid noteId, CancellationToken ct);
}
