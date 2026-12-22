using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Contratos.Application.Contracts;
using Contratos.Domain.Approvals;
using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;

namespace Contratos.Application.Integrations;

/// <summary>
/// JSON da API pública e dos webhooks: propriedades em camelCase e enums em snake_case
/// (<c>partially_signed</c>, <c>sign_as_witness</c>). A API interna da tela continua com o formato dela.
/// </summary>
public static class PublicJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            // O canal antes do conversor genérico, que faria "WhatsApp" virar "whats_app".
            Converters = { new DeliveryMethodConverter(), new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        };
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>"SignerSigned" → "signer_signed" (tipos da linha do tempo na API pública).</summary>
    public static string Snake(string pascal) => JsonNamingPolicy.SnakeCaseLower.ConvertName(pascal);
}

/// <summary>
/// Canal de entrega na API pública: <c>email</c>, <c>whatsapp</c>, <c>sms</c>. Até 16/11/2026 a resposta saía como
/// <c>whats_app</c>; a entrada continua aceitando esse valor para quem já se adaptou a ele.
/// </summary>
public sealed class DeliveryMethodConverter : JsonConverter<DeliveryMethod>
{
    public override DeliveryMethod Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            switch (reader.GetString()?.Trim().ToLowerInvariant())
            {
                case "email": return DeliveryMethod.Email;
                case "whatsapp" or "whats_app": return DeliveryMethod.WhatsApp;
                case "sms": return DeliveryMethod.Sms;
            }
        }
        throw new JsonException("Canal inválido: use email, whatsapp ou sms.");
    }

    public override void Write(Utf8JsonWriter writer, DeliveryMethod value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Name(value));

    public static string Name(DeliveryMethod value) => value switch
    {
        DeliveryMethod.Email => "email",
        DeliveryMethod.WhatsApp => "whatsapp",
        DeliveryMethod.Sms => "sms",
        _ => throw new JsonException($"Canal desconhecido: {value}."),
    };
}

/// <summary>
/// Assinatura dos webhooks, no mesmo esquema do Stripe: <c>t={unix},v1={hex(HMAC-SHA256(segredo, "{t}.{corpo}"))}</c>.
/// O timestamp no texto assinado impede reaproveitar uma entrega antiga.
/// </summary>
public static class WebhookSignature
{
    public const string Header = "X-Contratos-Signature";

    public static string Compute(string secret, long timestamp, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));
        return $"t={timestamp},v1={Convert.ToHexStringLower(mac)}";
    }
}

public sealed record PublicTemplateRef(Guid Id, string Name, int Version);

public sealed record PublicSigner(
    Guid Id, string Name, string? Email, string? Phone, string? Cpf, DeliveryMethod DeliveryMethod,
    string? Role, SignerAction Action, int SignOrder, SignerStatus Status, string? SignLink,
    DateTimeOffset? ViewedAt, DateTimeOffset? SignedAt, DateTimeOffset? DeclinedAt, string? DeclineReason);

/// <summary>
/// Onde um rascunho está no fluxo de aprovação da organização. <paramref name="Stage"/> é o identificador do status no
/// fluxo (estável, mesmo que o nome mude); <paramref name="Kind"/> diz o que ele significa: <c>review</c> (esperando
/// alguém aprovar na tela) ou <c>approved</c> (liberado para enviar).
/// </summary>
public sealed record PublicApproval(string Stage, string StageName, ApprovalStageKind Kind);

/// <param name="Template">Null quando o documento é um PDF enviado (<paramref name="Source"/> = upload); aí <paramref name="Documents"/> vem vazio.</param>
/// <param name="Approval">Só em rascunhos que estão no fluxo de aprovação; nulo no rascunho comum e depois do envio.</param>
/// <param name="Tags">Etiquetas da equipe (lista vazia quando não há).</param>
/// <param name="CustomFields">Campos personalizados preenchidos, pela chave do campo (ver GET /contract-fields).
/// Número com ponto (1500.5) e data AAAA-MM-DD.</param>
/// <param name="Department">Departamento dono do contrato; null = toda a empresa (ver GET /departments).</param>
public sealed record PublicContract(
    Guid Id, int Number, string Title, ContractStatus Status, string? ExternalReference, PublicTemplateRef? Template,
    SigningMode SigningMode, DateTimeOffset? ExpiresAt, string? Message, IReadOnlyDictionary<string, string> Variables,
    IReadOnlyList<PublicSigner> Signers, string? DocumentSha256, bool HasDocument, bool HasSignedDocument,
    string? SendError, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt, DateTimeOffset? CompletedAt, DateTimeOffset? CancelledAt,
    IReadOnlyList<PublicTemplateRef>? Documents = null, bool Livemode = true, PublicApproval? Approval = null,
    IReadOnlyList<string>? Tags = null, IReadOnlyDictionary<string, string>? CustomFields = null,
    PublicDepartment? Department = null, ContractSource Source = ContractSource.Template);

/// <summary>Departamento da organização (Jurídico, Comercial...), cadastrado na tela de Usuários.</summary>
public sealed record PublicDepartment(Guid Id, string Name);

/// <param name="UpdatedAt">Muda em toda alteração que gera evento (envio, visualização, assinatura, recusa, PDF pronto...).</param>
/// <param name="Signers">Só com <c>include=signers</c>; fora disso, o campo não vem.</param>
public sealed record PublicContractListItem(
    Guid Id, int Number, string Title, ContractStatus Status, string? ExternalReference, string? TemplateName,
    int SignersTotal, int SignersSigned, bool SendError, DateTimeOffset CreatedAt, DateTimeOffset? SentAt, DateTimeOffset? CompletedAt,
    DateTimeOffset UpdatedAt, bool HasSignedDocument, DateTimeOffset? ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PublicSigner>? Signers = null,
    PublicApproval? Approval = null, IReadOnlyList<string>? Tags = null, IReadOnlyDictionary<string, string>? CustomFields = null,
    PublicDepartment? Department = null, ContractSource Source = ContractSource.Template);

public sealed record PublicPage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total, bool HasMore);

/// <param name="Options">Só no tipo <c>Choice</c>: as respostas aceitas.</param>
public sealed record PublicVariable(string Key, string Label, VariableType Type, bool Required,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Options = null);

/// <summary>Uma pergunta do questionário guiado: as variáveis que ela pede e a condição para aparecer.</summary>
/// <param name="ShowIf">Null: sempre aparece. Com <c>answer</c>: quando a variável tem essa resposta; sem: quando foi respondida (num Sim/Não, com Sim).</param>
public sealed record PublicQuestion(string Id, string Title, string? Help, IReadOnlyList<string> Keys, PublicQuestionCondition? ShowIf);
public sealed record PublicQuestionCondition(string Key, string? Answer);
public sealed record PublicSignerRole(string Role, SignerAction Action, int Order);

public sealed record PublicTemplateListItem(Guid Id, string Name, string? Description, int Version, int VariableCount, DateTimeOffset UpdatedAt);

/// <param name="SignatureFields">Papéis com lugar marcado no documento ({{assinatura Papel}}), sem repetição.
/// Quem tiver um desses papéis assina ali; os outros assinam só na página de auditoria.</param>
/// <param name="InitialsOnEveryPage">Quem assina (ação Sign) rubrica o rodapé de todas as páginas.</param>
/// <param name="FillMode"><c>Form</c> (formulário) ou <c>Guided</c> (questionário guiado).</param>
/// <param name="Questions">No questionário guiado: as perguntas, na ordem. Variável de pergunta que não aparece com as
/// respostas enviadas não é exigida e o valor dela é descartado. Vazio no formulário.</param>
public sealed record PublicTemplate(
    Guid Id, string Name, string? Description, int Version, IReadOnlyList<PublicVariable> Variables,
    IReadOnlyList<PublicSignerRole> SuggestedSigners, DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? SignatureFields = null, bool InitialsOnEveryPage = false,
    FillMode FillMode = FillMode.Form, IReadOnlyList<PublicQuestion>? Questions = null);

/// <summary>Campo personalizado da organização (cadastrado na tela, em Etiquetas e campos).</summary>
/// <param name="Key">O que vai em <c>customFields</c> e no filtro <c>field=chave:valor</c>. Não muda ao renomear.</param>
/// <param name="Options">Só no tipo <c>choice</c>: os valores aceitos.</param>
public sealed record PublicContractField(string Key, string Label, ContractFieldType Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Options = null);

public sealed record PublicTag(string Name, int ContractCount);

public sealed record PublicEvent(
    long Id, string Type, DateTimeOffset OccurredAt, string? SignerName, string? ActorName, IReadOnlyDictionary<string, string?> Details);

/// <param name="Livemode">Falso com uma chave de teste: contratos simulados, sem cota e sem mensagem para ninguém.</param>
public sealed record PublicAccount(PublicOrganization Organization, PublicPlanUsage Usage, bool Livemode = true);
public sealed record PublicOrganization(string Name, string Slug, string PlanId, string PlanName);

/// <param name="AvailableSends">Envios que ainda cabem: cota do ciclo que sobra mais os créditos.</param>
public sealed record PublicPlanUsage(
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, int ContractsUsed, int ContractsLimit,
    int CreditsAvailable, int AvailableSends, bool PaymentOverdue);

// ---------- Corpo das requisições ----------

public sealed record PublicSignerInput(
    string? Name, string? Email, string? Phone, string? Cpf, DeliveryMethod? DeliveryMethod,
    string? Role, SignerAction? Action, int? SignOrder);

/// <param name="Send">Envia logo depois de criar. Sem ele, o contrato fica como rascunho.</param>
/// <param name="AdditionalTemplateIds">Envelope: outros templates que vão no mesmo PDF e no mesmo link, depois do principal.</param>
/// <param name="Tags">Etiquetas (até 20). A grafia de uma etiqueta que já existe é reaproveitada.</param>
/// <param name="CustomFields">Valores dos campos personalizados, pela chave.</param>
/// <param name="DepartmentId">Departamento dono do contrato (GET /departments). Sem ele, vale o do template; template
/// sem departamento deixa o contrato para toda a empresa.</param>
public sealed record PublicCreateContractRequest(
    Guid? TemplateId, string? Title, Dictionary<string, string>? Variables, List<PublicSignerInput>? Signers,
    SigningMode? SigningMode, DateOnly? ExpiresAt, string? Message, string? ExternalReference, bool Send,
    List<Guid>? AdditionalTemplateIds = null, List<string>? Tags = null, Dictionary<string, string?>? CustomFields = null,
    Guid? DepartmentId = null);

/// <summary>Novo departamento do contrato; null = toda a empresa.</summary>
public sealed record PublicDepartmentRequest(Guid? DepartmentId);

/// <summary>
/// Etiquetas e campos de um contrato, em qualquer status. O que não vier fica como está: <c>tags</c> troca a lista
/// inteira; em <c>customFields</c>, só as chaves enviadas mudam (null ou "" apaga o valor).
/// </summary>
public sealed record PublicLabelsRequest(List<string>? Tags, Dictionary<string, string?>? CustomFields);

/// <param name="Action">view, sign, decline ou delivery_failed.</param>
/// <param name="Reason">Motivo da recusa (só com decline).</param>
public sealed record PublicSimulateRequest(string? Action, string? Reason);

// ---------- Cadastro de webhooks e sites do embed pela API ----------

/// <param name="Events">Tipos assinados; vazio recebe todos, inclusive os que surgirem depois.</param>
public sealed record PublicWebhook(
    Guid Id, string Url, string? Description, IReadOnlyList<string> Events, bool Enabled, DateTimeOffset CreatedAt,
    DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt, int FailureStreak);

/// <param name="Secret">Segredo de assinatura (<c>whsec_…</c>). Só vem nesta resposta.</param>
public sealed record PublicCreatedWebhook(PublicWebhook Webhook, string Secret);

/// <param name="Events">Omitido ou vazio: todos os eventos.</param>
public sealed record PublicCreateWebhookRequest(string? Url, string? Description, List<string>? Events);

public sealed record PublicEmbedOrigin(Guid Id, string Origin, DateTimeOffset CreatedAt);

public sealed record PublicCreateEmbedOriginRequest(string? Origin);

// ---------- Webhooks ----------

/// <summary>
/// O que mudou no fluxo de aprovação (evento <c>contract.approval_changed</c>). <paramref name="Action"/> é o nome da
/// ação feita na tela ("Aprovar", "Devolver para ajustes"); <paramref name="From"/> e <paramref name="To"/>, os nomes
/// dos status. <paramref name="FlowTurnedOff"/>: um Admin desligou o fluxo e o contrato voltou a ser um rascunho comum
/// (sem ação e sem <paramref name="To"/>).
/// </summary>
public sealed record PublicApprovalChange(string? Action, string? From, string? To, string? Comment, bool FlowTurnedOff = false);

/// <param name="Reason">Motivo da recusa (contract.declined) ou do erro (contract.send_failed).</param>
/// <param name="Template">Nos eventos template.*: o template, com a versão publicada.</param>
/// <param name="ApprovalChange">No evento contract.approval_changed: a ação, de onde para onde e o comentário.</param>
public sealed record WebhookData(
    PublicContract? Contract, PublicSigner? Signer, string? Reason, string? Message = null, PublicTemplate? Template = null,
    PublicApprovalChange? ApprovalChange = null);

/// <param name="Livemode">Falso nos eventos de contratos de teste (só vão para os endpoints de teste).</param>
public sealed record WebhookPayload(Guid Id, string Type, DateTimeOffset CreatedAt, WebhookData Data, bool Livemode = true);

public static class PublicMapper
{
    public static PublicTemplate Template(Template t, TemplateVersion v) => new(
        t.Id, t.Name, t.Description, v.Version,
        v.Variables.Select(Variable).ToList(),
        v.DefaultSignerRoles.OrderBy(r => r.Order).Select(r => new PublicSignerRole(r.Role, r.Action, r.Order)).ToList(),
        t.UpdatedAt, SignatureFieldRoles(v.BodyHtml), v.InitialsOnEveryPage, v.FillMode,
        v.FillMode == FillMode.Guided ? v.Questions.Select(Question).ToList() : []);

    public static PublicVariable Variable(TemplateVariable x) =>
        new(x.Key, x.Label, x.Type, x.Required, x.Type == VariableType.Choice ? x.Options : null);

    public static PublicQuestion Question(TemplateQuestion q) =>
        new(q.Id, q.Title, q.Help, q.Keys, q.ShowIf is { } c ? new PublicQuestionCondition(c.Key, c.Answer) : null);

    /// <summary>Papéis dos campos de assinatura do texto, sem repetir (mesma regra de comparação dos signatários).</summary>
    public static IReadOnlyList<string> SignatureFieldRoles(string bodyHtml) =>
        Placeholders.ExtractSignatureFields(bodyHtml).DistinctBy(Placeholders.NormalizeRole).ToList();

    public static PublicContract Contract(ContractDetail c) => new(
        c.Id, c.Number, c.Title, c.Status, c.ExternalReference,
        c.Template is { } t ? new PublicTemplateRef(t.Id, t.Name, t.Version) : null,
        c.SigningMode, c.ExpiresAt, c.Message, c.VariableValues,
        c.Signers.Select(s => new PublicSigner(s.Id, s.Name, s.Email, s.Phone, s.Cpf, s.DeliveryMethod, s.Role, s.Action,
            s.SignOrder, s.Status, SignLink(c.Status, s.Status, s.ShortLink), s.ViewedAt, s.SignedAt, s.DeclinedAt, s.DeclineReason)).ToList(),
        c.DocumentSha256, c.HasDocument, c.HasSignedDocument, c.SendError,
        c.CreatedAt, c.UpdatedAt, c.SentAt, c.CompletedAt, c.CancelledAt,
        (c.Documents ?? []).Select(d => new PublicTemplateRef(d.TemplateId, d.Name, d.Version)).ToList(), !c.IsTest,
        c.ApprovalStage is { } stage ? new PublicApproval(stage.Id, stage.Name, stage.Kind) : null,
        c.Tags ?? [], c.CustomFields ?? new Dictionary<string, string>(),
        c.Department is { } d ? new PublicDepartment(d.Id, d.Name) : null, c.Source);

    /// <param name="documents">Todos os documentos, na ordem do PDF (o primeiro é <paramref name="template"/>).</param>
    /// <param name="department">O departamento do contrato, já com o nome (null: toda a empresa).</param>
    public static PublicContract Contract(Contract c, PublicTemplateRef? template, IReadOnlyList<PublicTemplateRef>? documents = null,
        PublicDepartment? department = null) => new(
        c.Id, c.Number, c.Title, c.Status, c.ExternalReference, template, c.SigningMode, c.ExpiresAt, c.Message,
        c.VariableValues, c.SignersInSendOrder().Select(s => Signer(s, c.Status)).ToList(), c.DocumentSha256,
        c.DocumentKey is not null, c.SignedDocumentKey is not null, c.SendError,
        c.CreatedAt, c.UpdatedAt, c.SentAt, c.CompletedAt, c.CancelledAt, documents ?? (template is null ? [] : [template]), !c.IsTest,
        c.IsDraft && c.ApprovalStageKind is { } kind ? new PublicApproval(c.ApprovalStageId!, c.ApprovalStageName!, kind) : null,
        c.Tags, c.CustomFields, department, c.Source);

    public static PublicSigner Signer(ContractSigner s, ContractStatus contractStatus) => new(
        s.Id, s.Name, s.Email, s.Phone, s.Cpf, s.DeliveryMethod, s.Role, s.Action, s.SignOrder, s.Status,
        SignLink(contractStatus, s.Status, s.ShortLink), s.ViewedAt, s.SignedAt, s.DeclinedAt, s.DeclineReason);

    /// <summary>
    /// O link só sai enquanto a pessoa ainda pode assinar: contrato aberto e ela sem assinar nem recusar.
    /// Com falha na entrega ele continua: é justamente quando o sistema do cliente pode entregar por outro canal.
    /// </summary>
    public static string? SignLink(ContractStatus contract, SignerStatus signer, string? link) =>
        contract is ContractStatus.Sent or ContractStatus.PartiallySigned
        && signer is SignerStatus.Pending or SignerStatus.Viewed or SignerStatus.DeliveryFailed
            ? link
            : null;

    public static PublicContractListItem ListItem(ContractListItem c) => new(
        c.Id, c.Number, c.Title, c.Status, c.ExternalReference,
        c.Source == ContractSource.Upload ? null : c.TemplateName, c.SignersTotal, c.SignersSigned,
        c.SendError, c.CreatedAt, c.SentAt, c.CompletedAt, c.UpdatedAt, c.HasSignedDocument, c.ExpiresAt,
        Approval: c.ApprovalKind is { } kind && c.ApprovalStageId is not null && c.ApprovalStage is not null
            ? new PublicApproval(c.ApprovalStageId, c.ApprovalStage, kind) : null,
        Tags: c.Tags ?? [], CustomFields: c.CustomFields ?? new Dictionary<string, string>(),
        Department: c.DepartmentId is { } d ? new PublicDepartment(d, c.DepartmentName ?? "") : null, Source: c.Source);

    public static PublicContractField Field(ContractFieldDto f) =>
        new(f.Key, f.Label, f.Type, f.Type == ContractFieldType.Choice ? f.Options : null);

    public static PublicWebhook Webhook(WebhookEndpointDto w) => new(
        w.Id, w.Url, w.Description, w.Events, w.Enabled, w.CreatedAt, w.LastSuccessAt, w.LastFailureAt, w.FailureStreak);

    public static PublicEmbedOrigin EmbedOrigin(EmbedOriginDto o) => new(o.Id, o.Origin, o.CreatedAt);
}

/// <summary>Eventos de webhook: nome público e de qual evento da linha do tempo cada um nasce.</summary>
public static class WebhookEventTypes
{
    public const string Test = "webhook.test";

    public static IReadOnlyList<WebhookEventTypeDto> All { get; } =
    [
        new("contract.created", "Contrato criado (pela tela, pela API ou em lote)."),
        new("contract.sent", "Contrato entregue ao provedor de assinatura; os links de assinatura já existem."),
        new("contract.send_failed", "O envio falhou depois das tentativas; o contrato precisa de correção."),
        new("signer.viewed", "Um signatário abriu o documento."),
        new("signer.signed", "Um signatário assinou."),
        new("signer.delivery_failed", "O link não chegou a um signatário (e-mail ou telefone inválido)."),
        new("contract.declined", "Um signatário recusou; o contrato não pode mais ser assinado."),
        new("contract.completed", "Todos assinaram."),
        new("contract.signed_document_ready", "O PDF assinado está disponível para download."),
        new("contract.expired", "O prazo para assinar terminou sem todas as assinaturas."),
        new("contract.cancelled", "O contrato foi cancelado."),
        new(ApprovalChanged, "Um rascunho mudou de status no fluxo de aprovação (pedido, aprovado, devolvido, reaberto)."),
        new(ContractTrashed, "O contrato foi para a lixeira; some das consultas e é apagado de vez em 30 dias se ninguém restaurar."),
        new(ContractRestored, "O contrato saiu da lixeira e voltou às consultas."),
        new(ContractDeleted, "O contrato foi apagado de vez (da lixeira, na hora ou depois de 30 dias); não existe mais."),
        new("template.published", "Uma versão nova de um template foi publicada (pela tela ou pelo embed)."),
        new("template.archived", "Um template foi arquivado e não aceita mais contratos novos."),
    ];

    public const string ApprovalChanged = "contract.approval_changed";
    public const string ContractTrashed = "contract.trashed";
    public const string ContractRestored = "contract.restored";
    /// <summary>Não nasce de um evento da linha do tempo (ela é apagada junto): vem do contrato removido.</summary>
    public const string ContractDeleted = "contract.deleted";
    public const string TemplatePublished = "template.published";
    public const string TemplateArchived = "template.archived";

    private static readonly Dictionary<string, string> FromTimeline = new(StringComparer.Ordinal)
    {
        [ContractEventTypes.Created] = "contract.created",
        [ContractEventTypes.SentToProvider] = "contract.sent",
        [ContractEventTypes.SendFailed] = "contract.send_failed",
        [ContractEventTypes.SignerViewed] = "signer.viewed",
        [ContractEventTypes.SignerSigned] = "signer.signed",
        [ContractEventTypes.DeliveryFailed] = "signer.delivery_failed",
        [ContractEventTypes.SignerDeclined] = "contract.declined",
        [ContractEventTypes.Completed] = "contract.completed",
        [ContractEventTypes.SignedDocumentStored] = "contract.signed_document_ready",
        [ContractEventTypes.Expired] = "contract.expired",
        [ContractEventTypes.Cancelled] = "contract.cancelled",
        [ContractEventTypes.ApprovalMoved] = ApprovalChanged,
        [ContractEventTypes.ApprovalReset] = ApprovalChanged,
        [ContractEventTypes.MovedToTrash] = ContractTrashed,
        [ContractEventTypes.RestoredFromTrash] = ContractRestored,
    };

    public static string? FromContractEvent(string timelineType) => FromTimeline.GetValueOrDefault(timelineType);

    public static bool IsKnown(string type) => All.Any(t => t.Type == type);
}
