using Contratos.Application.Common;

namespace Contratos.Application.Contracts;

/// <summary>Ids de todos os contratos de um filtro ("selecionar todos"); <paramref name="Truncated"/>: havia mais que o limite.</summary>
public sealed record ContractIdList(IReadOnlyList<Guid> Ids, int Total, bool Truncated);

/// <summary>Ações em massa na lista de contratos.</summary>
public static class BulkContractActions
{
    /// <summary>Reenvia o link a quem ainda não assinou, em cada contrato esperando assinatura.</summary>
    public const string Resend = "resend";
    public const string Cancel = "cancel";
    /// <summary>Manda para a lixeira (Admin ou quem criou; contratos esperando assinatura precisam ser cancelados antes).</summary>
    public const string Trash = "trash";
    /// <summary>Põe uma etiqueta (em qualquer status).</summary>
    public const string Tag = "tag";
    /// <summary>Tira uma etiqueta.</summary>
    public const string Untag = "untag";
    /// <summary>Muda o departamento (em qualquer status); sem departamento = toda a empresa.</summary>
    public const string Department = "department";

    /// <summary>Contratos por chamada: o mesmo limite do "selecionar todos" da tela.</summary>
    public const int MaxContracts = 200;

    public static IReadOnlyList<string> All { get; } = [Resend, Cancel, Trash, Tag, Untag, Department];
}

/// <param name="AlsoInProvider">Só na lixeira: ao apagar de vez, tira o documento do provedor também.</param>
/// <param name="Tag">Só em tag e untag: a etiqueta.</param>
/// <param name="DepartmentId">Só em department: o departamento novo (null: toda a empresa).</param>
public sealed record BulkActionRequest(string? Action, List<Guid>? Ids, bool AlsoInProvider = false, string? Tag = null,
    Guid? DepartmentId = null);

/// <param name="Code">Por que não foi feito (ex.: <c>already_final</c>, <c>cancel_first</c>, <c>nothing_to_resend</c>); nulo se foi.</param>
/// <param name="Signers">No reenvio: para quantas pessoas o link vai de novo.</param>
public sealed record BulkActionItem(Guid Id, int? Number, string? Title, bool Ok, string? Code, string? Message, int Signers = 0);

/// <param name="Succeeded">Quantos contratos a ação alcançou; os outros vêm em <paramref name="Items"/> com o motivo.</param>
public sealed record BulkActionResult(string Action, int Total, int Succeeded, IReadOnlyList<BulkActionItem> Items);

/// <summary>Contratos escolhidos para exportar ou baixar.</summary>
public sealed record BulkSelectionRequest(List<Guid>? Ids);

public interface IContractBulkService
{
    /// <summary>
    /// Faz a ação em cada contrato, um por um: o que não der (já finalizado, sem permissão...) volta com o motivo
    /// e não impede os outros.
    /// </summary>
    Task<Result<BulkActionResult>> RunAsync(BulkActionRequest request, CancellationToken ct);

    /// <summary>Planilha (CSV para o Excel em português) com um contrato por linha.</summary>
    Task<Result<FileResult>> ExportCsvAsync(BulkSelectionRequest request, CancellationToken ct);

    /// <summary>
    /// Os PDFs num .zip: o assinado quando existe, senão o original. Rascunhos (sem PDF ainda) ficam de fora e
    /// aparecem no LEIA-ME.txt.
    /// </summary>
    Task<Result<FileResult>> DownloadZipAsync(BulkSelectionRequest request, CancellationToken ct);
}
