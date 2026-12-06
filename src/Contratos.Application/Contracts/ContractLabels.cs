using Contratos.Application.Common;
using Contratos.Domain.Contracts;

namespace Contratos.Application.Contracts;

/// <param name="Key">Identificador estável, usado na API e nos filtros (<c>field=chave:valor</c>). Não muda ao renomear.</param>
/// <param name="Options">Só no tipo <c>Choice</c>.</param>
/// <param name="ContractCount">Contratos com algum valor neste campo (inclusive na lixeira).</param>
public sealed record ContractFieldDto(Guid Id, string Key, string Label, ContractFieldType Type, IReadOnlyList<string> Options, int ContractCount);

/// <param name="Type">Só na criação: o tipo não muda depois.</param>
public sealed record SaveContractFieldRequest(string? Label, ContractFieldType? Type, List<string>? Options);

/// <summary>A ordem dos campos na tela, do primeiro ao último.</summary>
public sealed record ReorderContractFieldsRequest(List<Guid>? Ids);

/// <summary>Uma etiqueta em uso e em quantos contratos (fora da lixeira).</summary>
public sealed record TagUsage(string Name, int ContractCount);

/// <summary>Renomeia a etiqueta em todos os contratos. Se o nome novo já existe, as duas viram uma só.</summary>
public sealed record RenameTagRequest(string? Name, string? NewName);

public sealed record DeleteTagRequest(string? Name);

/// <param name="Contracts">Quantos contratos mudaram.</param>
public sealed record TagChangeResult(string Name, int Contracts);

/// <summary>
/// Campos personalizados (o cadastro, por um Admin) e etiquetas da organização (a lista das que estão em uso,
/// renomear e excluir em todos os contratos, também por um Admin).
/// </summary>
public interface IContractFieldService
{
    Task<IReadOnlyList<ContractFieldDto>> ListAsync(CancellationToken ct);
    Task<Result<ContractFieldDto>> CreateAsync(SaveContractFieldRequest request, CancellationToken ct);
    /// <summary>Renomeia e troca as opções. Valores já gravados com uma opção que saiu continuam nos contratos.</summary>
    Task<Result<ContractFieldDto>> UpdateAsync(Guid id, SaveContractFieldRequest request, CancellationToken ct);
    /// <summary>Exclui o campo e apaga o valor dele em todos os contratos.</summary>
    Task<Result> DeleteAsync(Guid id, CancellationToken ct);
    Task<Result<IReadOnlyList<ContractFieldDto>>> ReorderAsync(ReorderContractFieldsRequest request, CancellationToken ct);

    Task<IReadOnlyList<TagUsage>> ListTagsAsync(CancellationToken ct);
    Task<Result<TagChangeResult>> RenameTagAsync(RenameTagRequest request, CancellationToken ct);
    Task<Result<TagChangeResult>> DeleteTagAsync(DeleteTagRequest request, CancellationToken ct);
}
