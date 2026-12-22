using Contratos.Application.Common;
using Contratos.Domain.Approvals;
using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;

namespace Contratos.Application.Contracts;

/// <param name="DateField">"created" (padrão), "sent" ou "completed": a qual data From/To se aplicam.</param>
/// <param name="Tags">Contratos com todas estas etiquetas (sem diferença de maiúsculas e acentos).</param>
/// <param name="Fields">Contratos com estes valores nos campos personalizados (todos ao mesmo tempo).</param>
public sealed record ContractListQuery(
    string? Q, ContractStatus? Status, Guid? TemplateId, DateOnly? From, DateOnly? To,
    int Page = 1, int PageSize = 20, string? Sort = null, string? DateField = null, Guid? CreatedBy = null,
    string? ExternalReference = null, DateTimeOffset? UpdatedFrom = null, Guid? ContactId = null, string? Approval = null,
    IReadOnlyList<string>? Tags = null, IReadOnlyList<ContractFieldFilter>? Fields = null, string? Department = null)
{
    /// <summary>Valor de <see cref="Department"/> para os contratos de toda a empresa (sem departamento).</summary>
    public const string NoDepartment = "none";
}

/// <summary>
/// Filtro por campo personalizado. Texto: o valor contém o trecho (sem diferença de maiúsculas e acentos).
/// Número, data e lista de opções: valor igual.
/// </summary>
public sealed record ContractFieldFilter(string Key, string Value)
{
    /// <summary>"centro_custo:Vendas" (formato da URL e da API) → filtro; null se não tiver os dois lados.</summary>
    public static ContractFieldFilter? Parse(string? raw)
    {
        var i = raw?.IndexOf(':') ?? -1;
        if (i <= 0 || raw!.Length == i + 1)
            return null;
        var key = raw[..i].Trim();
        var value = raw[(i + 1)..].Trim();
        return key.Length == 0 || value.Length == 0 ? null : new ContractFieldFilter(key, value);
    }
}

/// <summary>Filtros de aprovação da lista: em análise, aprovados (prontos para enviar) ou esperando quem está vendo.</summary>
public static class ApprovalFilters
{
    public const string Review = "review";
    public const string Approved = "approved";
    public const string Mine = "mine";
}

public sealed record ContractListItem(
    Guid Id, int Number, string Title, ContractStatus Status, string TemplateName,
    int SignersTotal, int SignersSigned, DateTimeOffset CreatedAt, DateTimeOffset? SentAt,
    DateTimeOffset? CompletedAt, bool SendError, int? PendingDays, string? ExternalReference = null,
    DateTimeOffset UpdatedAt = default, bool HasSignedDocument = false, DateTimeOffset? ExpiresAt = null,
    string? ApprovalStage = null, ApprovalStageKind? ApprovalKind = null, string? ApprovalStageId = null,
    IReadOnlyList<string>? Tags = null, IReadOnlyDictionary<string, string>? CustomFields = null,
    Guid? DepartmentId = null, string? DepartmentName = null, ContractSource Source = ContractSource.Template);

public sealed record SignerDto(
    Guid Id, string Name, string? Email, string? Phone, string? Cpf, DeliveryMethod DeliveryMethod,
    string? Role, SignerAction Action, int SignOrder, SignerStatus Status, string? ShortLink,
    DateTimeOffset? ViewedAt, DateTimeOffset? SignedAt, DateTimeOffset? DeclinedAt, string? DeclineReason, bool CanResend,
    Guid? ContactId = null);

/// <summary>
/// O documento principal. Num envelope, <paramref name="Variables"/> e <paramref name="SuggestedRoles"/> já são
/// os de todos os documentos juntos (cada variável uma vez só), e a lista dos documentos vem em ContractDetail.Documents.
/// </summary>
/// <param name="Questionnaire">
/// Questionário guiado do template (ou do envelope, juntando os documentos); null quando os dados são preenchidos pelo
/// formulário de sempre.
/// </param>
public sealed record ContractTemplateInfo(Guid Id, string Name, Guid VersionId, int Version,
    IReadOnlyList<TemplateVariable> Variables, IReadOnlyList<SignerRoleSuggestion> SuggestedRoles,
    ContractQuestionnaire? Questionnaire = null);

/// <summary>As perguntas, na ordem. Uma pergunta com <c>showIf</c> só aparece quando a resposta bate.</summary>
public sealed record ContractQuestionnaire(IReadOnlyList<TemplateQuestion> Questions);

/// <summary>Um documento do contrato (template e versão usada), na ordem do PDF.</summary>
public sealed record ContractDocumentInfo(Guid TemplateId, string Name, Guid VersionId, int Version);

/// <param name="CanEditLabels">Pode mudar etiquetas e campos personalizados (em qualquer status).</param>
/// <param name="CanChangeDepartment">Pode mudar o departamento do contrato (em qualquer status).</param>
public sealed record ContractPermissions(bool CanEdit, bool CanSend, bool CanCancel, bool CanDelete, bool CanResend, bool CanSimulate, bool CanReturnToDraft,
    bool CanEditLabels = false, bool CanChangeDepartment = false);

/// <param name="Template">Null quando o documento é um PDF enviado (<paramref name="Pdf"/>).</param>
/// <param name="MySignerId">Signatário que é quem está vendo e já pode assinar ("Para eu assinar"); nulo se não houver.</param>
/// <param name="ApprovalStage">
/// Onde o rascunho está no fluxo de aprovação (em análise ou aprovado), para qualquer um que veja, inclusive a API pública.
/// Nulo no rascunho comum e depois do envio. <paramref name="Approval"/> traz o resto, só para quem está na tela.
/// </param>
public sealed record ContractDetail(
    Guid Id, int Number, string Title, ContractStatus Status, SigningMode SigningMode,
    DateTimeOffset? ExpiresAt, string? Message, IReadOnlyDictionary<string, string> VariableValues,
    ContractTemplateInfo? Template, IReadOnlyList<SignerDto> Signers,
    bool HasDocument, bool HasSignedDocument, string? DocumentSha256, string? SendError,
    string? CreatedByName, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt, DateTimeOffset? CompletedAt, DateTimeOffset? CancelledAt,
    ContractPermissions Permissions, uint RowVersion, string? ExternalReference = null,
    ContractApproval? Approval = null, IReadOnlyList<ContractDocumentInfo>? Documents = null, bool IsTest = false,
    Guid? MySignerId = null, ApprovalStageDto? ApprovalStage = null,
    IReadOnlyList<string>? Tags = null, IReadOnlyDictionary<string, string>? CustomFields = null,
    ContractDepartmentDto? Department = null, ContractPdfInfo? Pdf = null)
{
    public ContractSource Source => Pdf is null ? ContractSource.Template : ContractSource.Upload;
}

/// <summary>O arquivo de um contrato de PDF enviado, onde cada pessoa assina nele e se todos rubricam.</summary>
public sealed record ContractPdfInfo(string FileName, int Pages, long SizeBytes, bool HasDigitalSignature,
    IReadOnlyList<SignaturePlace> SignaturePlaces, bool InitialsOnEveryPage)
{
    public static ContractPdfInfo? From(Contract c) => c.UploadedPdf is { } file
        ? new(file.FileName, file.Pages, file.SizeBytes, file.HasDigitalSignature, c.SignaturePlaces, c.InitialsOnEveryPage)
        : null;
}

/// <summary>Departamento dono do contrato (null no contrato: toda a empresa).</summary>
public sealed record ContractDepartmentDto(Guid Id, string Name);

/// <summary>Novo departamento do contrato; null = toda a empresa.</summary>
public sealed record SetContractDepartmentRequest(Guid? DepartmentId);

public sealed record ApprovalStageDto(string Id, string Name, ApprovalStageKind Kind);

/// <summary>Uma ação do fluxo que quem está vendo pode fazer agora.</summary>
public sealed record ApprovalActionDto(string Id, string Name, ApprovalStageDto To, bool RequiresComment);

/// <summary>
/// Onde o contrato está no fluxo de aprovação (só em rascunhos, com o fluxo ligado).
/// <paramref name="Stages"/>: o caminho do fluxo, na ordem, para a tela mostrar o andamento.
/// <paramref name="WaitingOn"/>: quem pode agir no status atual (perfis, pessoas ou "quem criou o contrato").
/// <paramref name="LastComment"/>: comentário da última ação (ex.: o motivo da devolução).
/// </summary>
public sealed record ContractApproval(
    ApprovalStageDto Stage, IReadOnlyList<ApprovalStageDto> Stages, IReadOnlyList<ApprovalActionDto> Actions,
    IReadOnlyList<string> WaitingOn, ApprovalComment? LastComment);

public sealed record ApprovalComment(string Text, string? AuthorName, string Action, DateTimeOffset At);

public sealed record MoveApprovalRequest(string? TransitionId, string? Comment);

public sealed record ContractEventDto(
    long Id, string Type, DateTimeOffset OccurredAt, string? SignerName, string? ActorName,
    IReadOnlyDictionary<string, string?> Payload);

/// <param name="AdditionalTemplateIds">Envelope: outros templates que vão juntos, na ordem, depois do principal.</param>
/// <param name="DepartmentId">Departamento dono do contrato; null = toda a empresa (a tela já sugere o padrão).</param>
public sealed record CreateContractRequest(Guid TemplateId, string? Title, List<Guid>? AdditionalTemplateIds = null, Guid? DepartmentId = null);

/// <summary>Arquivo recebido, ainda não conferido.</summary>
public sealed record PdfFile(string FileName, byte[] Content);

/// <summary>Rascunho a partir de um PDF pronto. Sem título, vale o nome do arquivo.</summary>
public sealed record CreatePdfContractRequest(PdfFile File, string? Title, Guid? DepartmentId = null);

/// <summary>Onde cada pessoa assina no PDF enviado (a lista inteira) e se quem assina rubrica todas as páginas.</summary>
public sealed record SignaturePlacesRequest(List<SignaturePlace>? Places, bool InitialsOnEveryPage);

/// <summary>
/// Etiquetas e campos personalizados do contrato. O que não vier fica como está: <paramref name="Tags"/> troca a lista
/// inteira; <paramref name="CustomFields"/> muda só as chaves enviadas (vazio ou null apaga o valor daquela chave).
/// </summary>
public sealed record UpdateLabelsRequest(List<string>? Tags, Dictionary<string, string?>? CustomFields);

/// <summary>Os documentos do rascunho, na ordem; o primeiro é o principal. Quem já estava mantém a versão usada.</summary>
public sealed record SetDocumentsRequest(List<Guid>? TemplateIds);
public sealed record UpdateContractRequest(
    string? Title, Dictionary<string, string>? VariableValues, DateOnly? ExpiresAt, SigningMode? SigningMode, string? Message);
/// <param name="ContactId">Pessoa da agenda escolhida para este signatário.</param>
/// <param name="SaveContact">Guarda (ou atualiza) a pessoa na agenda com estes dados.</param>
public sealed record SignerRequest(
    string? Name, string? Email, string? Phone, string? Cpf, DeliveryMethod? DeliveryMethod,
    string? Role, SignerAction? Action, int? SignOrder, Guid? ContactId = null, bool? SaveContact = null);

/// <param name="PurgeAt">Quando será apagado de vez, se ninguém restaurar.</param>
/// <param name="DeleteInProvider">Ao apagar de vez, o documento também sai do provedor de assinatura.</param>
/// <param name="CanManage">Quem está vendo pode restaurar ou apagar de vez (Admin ou quem criou).</param>
public sealed record TrashItem(
    Guid Id, int Number, string Title, ContractStatus Status, DateTimeOffset DeletedAt, string? DeletedByName,
    string? CreatedByName, DateTimeOffset PurgeAt, bool DeleteInProvider, bool WasSent, bool CanManage);

public sealed record FileResult(Stream Content, string FileName);

/// <summary>Uma linha da planilha do envio em lote: um contrato com seus signatários.</summary>
public sealed record BulkContractRow(
    string? Title, Dictionary<string, string>? VariableValues, DateOnly? ExpiresAt, string? Message,
    SigningMode? SigningMode, List<SignerRequest>? Signers);

/// <param name="DryRun">Só valida (prévia); sem ele, cria os rascunhos se todas as linhas estiverem certas.</param>
public sealed record BulkContractsRequest(Guid TemplateId, List<BulkContractRow>? Rows, bool DryRun);

/// <param name="Row">Posição na lista enviada, a partir de 1.</param>
/// <param name="Errors">Por campo: title, expiresAt, variableValues.chave, signers, signers[0].email...</param>
public sealed record BulkRowResult(int Row, Guid? ContractId, int? Number, IDictionary<string, string[]> Errors);

public sealed record BulkContractsResult(int Total, int Valid, bool Created, IReadOnlyList<BulkRowResult> Rows);

/// <summary>Contrato completo numa chamada só (API pública): dados, signatários e referência externa.</summary>
/// <param name="DepartmentId">Departamento dono do contrato; sem ele, vale o do template (ou toda a empresa).</param>
/// <param name="Pdf">PDF pronto no lugar do template (aí <paramref name="TemplateId"/> fica vazio).</param>
public sealed record CompleteContractRequest(Guid TemplateId, BulkContractRow Row, string? ExternalReference,
    List<Guid>? AdditionalTemplateIds = null, List<string>? Tags = null, Dictionary<string, string?>? CustomFields = null,
    Guid? DepartmentId = null, PdfFile? Pdf = null);

/// <param name="Replayed">Mesma Idempotency-Key de antes: é o contrato criado na primeira chamada.</param>
public sealed record CreatedContract(ContractDetail Contract, bool Replayed);

public interface IContractService
{
    /// <summary>Valida e cria rascunhos em lote (planos com envio em lote). Tudo ou nada: com uma linha errada, nada é criado.</summary>
    Task<Result<BulkContractsResult>> CreateBulkAsync(BulkContractsRequest request, CancellationToken ct);

    /// <summary>Cria o rascunho já preenchido, validando tudo antes (como uma linha do lote). Aceita Idempotency-Key.</summary>
    Task<Result<CreatedContract>> CreateCompleteAsync(CompleteContractRequest request, string? idempotencyKey, CancellationToken ct);

    Task<Paged<ContractListItem>> ListAsync(ContractListQuery query, CancellationToken ct);
    /// <summary>Ids de todos os contratos do filtro, na ordem da lista, até <paramref name="max"/>.</summary>
    Task<ContractIdList> ListIdsAsync(ContractListQuery query, int max, CancellationToken ct);
    Task<Result<ContractDetail>> GetAsync(Guid id, CancellationToken ct);
    Task<Result<IReadOnlyList<ContractEventDto>>> GetEventsAsync(Guid id, CancellationToken ct);
    Task<Result<ContractDetail>> CreateAsync(CreateContractRequest req, CancellationToken ct);
    /// <summary>Cria um rascunho com um PDF pronto no lugar do template.</summary>
    Task<Result<ContractDetail>> CreateFromPdfAsync(CreatePdfContractRequest req, CancellationToken ct);
    /// <summary>Troca o arquivo do rascunho; os lugares de assinatura saem, porque eram do arquivo antigo.</summary>
    Task<Result<ContractDetail>> ReplacePdfAsync(Guid id, PdfFile file, CancellationToken ct);
    /// <summary>O PDF enviado, em qualquer status.</summary>
    Task<Result<FileResult>> GetPdfAsync(Guid id, CancellationToken ct);
    /// <summary>Onde cada pessoa assina no PDF enviado (rascunho editável).</summary>
    Task<Result<ContractDetail>> SetSignaturePlacesAsync(Guid id, SignaturePlacesRequest req, CancellationToken ct);
    Task<Result<ContractDetail>> UpdateAsync(Guid id, UpdateContractRequest req, uint? expectedRowVersion, CancellationToken ct);
    /// <summary>Etiquetas e campos personalizados, em qualquer status (Admin e Editor).</summary>
    Task<Result<ContractDetail>> UpdateLabelsAsync(Guid id, UpdateLabelsRequest req, CancellationToken ct);
    /// <summary>Muda o departamento do contrato (null: toda a empresa). Editor só escolhe um dos departamentos dele.</summary>
    Task<Result<ContractDetail>> SetDepartmentAsync(Guid id, SetContractDepartmentRequest req, CancellationToken ct);
    /// <summary>Troca os documentos do envelope (rascunho editável).</summary>
    Task<Result<ContractDetail>> SetDocumentsAsync(Guid id, SetDocumentsRequest req, CancellationToken ct);
    Task<Result<ContractDetail>> AddSignerAsync(Guid id, SignerRequest req, CancellationToken ct);
    Task<Result<ContractDetail>> UpdateSignerAsync(Guid id, Guid signerId, SignerRequest req, CancellationToken ct);
    Task<Result<ContractDetail>> RemoveSignerAsync(Guid id, Guid signerId, CancellationToken ct);
    Task<Result<ContractDetail>> SendAsync(Guid id, string? idempotencyKey, CancellationToken ct);
    /// <summary>Faz uma ação do fluxo de aprovação (pedir aprovação, aprovar, devolver...).</summary>
    Task<Result<ContractDetail>> MoveApprovalAsync(Guid id, MoveApprovalRequest request, CancellationToken ct);
    Task<Result<ContractDetail>> RetrySendAsync(Guid id, CancellationToken ct);
    /// <summary>Envio que falhou antes de chegar ao provedor volta a rascunho, para corrigir e enviar de novo.</summary>
    Task<Result<ContractDetail>> ReturnToDraftAsync(Guid id, CancellationToken ct);
    Task<Result<ContractDetail>> CancelAsync(Guid id, CancellationToken ct);
    Task<Result<ContractDetail>> ResendAsync(Guid id, Guid signerId, CancellationToken ct);
    /// <summary>Manda para a lixeira (Admin ou quem criou). Contrato esperando assinatura precisa ser cancelado antes.</summary>
    Task<Result> DeleteAsync(Guid id, bool alsoInProvider, CancellationToken ct);
    Task<IReadOnlyList<TrashItem>> ListTrashAsync(CancellationToken ct);
    Task<Result<ContractDetail>> RestoreAsync(Guid id, CancellationToken ct);
    /// <summary>Apaga de vez um contrato da lixeira; <paramref name="confirmNumber"/> é o número do contrato.</summary>
    Task<Result> PurgeAsync(Guid id, int confirmNumber, CancellationToken ct);
    Task<Result<FileResult>> GetDocumentAsync(Guid id, bool signed, CancellationToken ct);
    Task<Result<string>> PreviewAsync(Guid id, CancellationToken ct);
}
