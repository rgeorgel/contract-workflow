using Contratos.Application.Common;
using Contratos.Domain.Templates;

namespace Contratos.Application.Templates;

/// <param name="DepartmentId">Departamento do template; null = toda a empresa.</param>
public sealed record TemplateListItem(
    Guid Id, string Name, string? Description, int? CurrentVersion, bool HasDraft,
    int VariableCount, DateTimeOffset? ArchivedAt, DateTimeOffset UpdatedAt,
    Guid? DepartmentId = null, string? DepartmentName = null);

/// <param name="FillMode">Formulário (como sempre) ou questionário guiado.</param>
/// <param name="Questions">Perguntas do questionário; guardadas mesmo no modo formulário, mas só valem no guiado.</param>
public sealed record TemplateVersionDto(
    Guid Id, int Version, string BodyHtml, IReadOnlyList<TemplateVariable> Variables,
    IReadOnlyList<SignerRoleSuggestion> DefaultSignerRoles, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt,
    bool InitialsOnEveryPage = false, FillMode FillMode = FillMode.Form, IReadOnlyList<TemplateQuestion>? Questions = null);

public sealed record TemplateVersionSummary(Guid Id, int Version, DateTimeOffset? PublishedAt, string? CreatedByName);

public sealed record TemplateDetail(
    Guid Id, string Name, string? Description, DateTimeOffset? ArchivedAt, DateTimeOffset UpdatedAt,
    TemplateVersionDto? Current, TemplateVersionDto? Draft, IReadOnlyList<TemplateVersionSummary> Versions, uint RowVersion,
    Guid? DepartmentId = null, string? DepartmentName = null);

/// <summary>Departamento do template; null = toda a empresa.</summary>
public sealed record SetTemplateDepartmentRequest(Guid? DepartmentId);

/// <param name="StarterId">Modelo pronto de <see cref="TemplateStarters"/>; vazio começa em branco.</param>
/// <param name="DepartmentId">Departamento do template; null = toda a empresa.</param>
public sealed record CreateTemplateRequest(string? Name, string? Description, string? BodyHtml, string? StarterId = null,
    Guid? DepartmentId = null);

/// <summary>Conteúdo ainda não salvo do editor, para a pré-visualização ao vivo.</summary>
public sealed record PreviewTemplateRequest(string? Name, string? BodyHtml, List<TemplateVariable>? Variables);

/// <param name="InitialsOnEveryPage">Quem assina rubrica todas as páginas. Ausente (null) conta como não.</param>
/// <param name="FillMode">Ausente (null) conta como formulário.</param>
/// <param name="Questions">Perguntas do questionário guiado. Ausente (null) conta como nenhuma.</param>
public sealed record SaveTemplateRequest(
    string? Name, string? Description, string? BodyHtml,
    List<TemplateVariable>? Variables, List<SignerRoleSuggestion>? DefaultSignerRoles, bool? InitialsOnEveryPage = null,
    FillMode? FillMode = null, List<TemplateQuestion>? Questions = null);

public enum PreviewSource { Draft, Current }

public interface ITemplateService
{
    Task<IReadOnlyList<TemplateListItem>> ListAsync(bool archived, CancellationToken ct);
    Task<Result<TemplateDetail>> GetAsync(Guid id, CancellationToken ct);
    /// <summary>Admin: muda o departamento do template (contratos novos com ele nascem nesse departamento).</summary>
    Task<Result<TemplateDetail>> SetDepartmentAsync(Guid id, SetTemplateDepartmentRequest request, CancellationToken ct);
    Task<Result<TemplateVersionDto>> GetVersionAsync(Guid id, Guid versionId, CancellationToken ct);
    Task<Result<TemplateDetail>> CreateAsync(CreateTemplateRequest request, CancellationToken ct);
    Task<Result<TemplateDetail>> SaveDraftAsync(Guid id, SaveTemplateRequest request, uint? expectedRowVersion, CancellationToken ct);
    Task<Result<TemplateDetail>> PublishAsync(Guid id, CancellationToken ct);
    Task<Result<TemplateDetail>> DiscardDraftAsync(Guid id, CancellationToken ct);
    Task<Result<TemplateDetail>> DuplicateAsync(Guid id, CancellationToken ct);
    Task<Result<TemplateDetail>> SetArchivedAsync(Guid id, bool archived, CancellationToken ct);
    Task<Result<string>> PreviewAsync(Guid id, PreviewSource source, CancellationToken ct);
    /// <summary>Renderiza o que está no editor, sem salvar.</summary>
    Result<string> PreviewUnsaved(PreviewTemplateRequest request);
}
