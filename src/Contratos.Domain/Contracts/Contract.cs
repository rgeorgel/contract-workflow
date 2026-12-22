using Contratos.Domain.Approvals;
using Contratos.Domain.Templates;

namespace Contratos.Domain.Contracts;

public sealed class Contract
{
    public const int TitleMaxLength = 200;
    public const int MessageMaxLength = 500;
    public const int MaxSigners = 30;
    /// <summary>Documentos num envelope (o principal mais os adicionais).</summary>
    public const int MaxDocuments = 10;
    public const int ExternalReferenceMaxLength = 100;

    private readonly List<ContractSigner> _signers = [];

    private Contract() { } // EF Core

    public Contract(Guid organizationId, int number, string title, Guid templateVersionId, string? message, Guid createdBy)
    {
        Id = Guid.CreateVersion7();
        OrganizationId = organizationId;
        Number = number;
        Title = title.Trim();
        TemplateVersionId = templateVersionId;
        Message = message;
        CreatedBy = createdBy;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Contrato de um PDF pronto, sem template. O id vem de fora porque o arquivo é guardado antes de o contrato existir.
    /// </summary>
    public static Contract FromPdf(Guid id, Guid organizationId, int number, string title, UploadedPdf pdf, string? message, Guid createdBy)
    {
        var contract = new Contract(organizationId, number, title, Guid.Empty, message, createdBy) { Id = id };
        contract.TemplateVersionId = null;
        contract.UploadedPdf = pdf;
        return contract;
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public int Number { get; private set; }
    public string Title { get; private set; } = null!;
    /// <summary>O documento principal: o primeiro do PDF e o que dá nome ao contrato. Null quando o PDF foi enviado pronto.</summary>
    public Guid? TemplateVersionId { get; private set; }
    /// <summary>
    /// Envelope: os outros documentos, na ordem, depois do principal. Todos viram um PDF só, com um link para cada
    /// signatário; as variáveis de mesma chave são preenchidas uma vez e valem em todos.
    /// </summary>
    public List<Guid> AdditionalTemplateVersionIds { get; private set; } = [];
    public Dictionary<string, string> VariableValues { get; private set; } = [];
    public ContractStatus Status { get; private set; }
    public SigningMode SigningMode { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public string? Message { get; private set; }

    /// <summary>O PDF pronto que vai para assinatura; null nos contratos de template (sempre um ou outro).</summary>
    public UploadedPdf? UploadedPdf { get; private set; }
    public ContractSource Source => UploadedPdf is null ? ContractSource.Template : ContractSource.Upload;
    /// <summary>PDF enviado: onde cada pessoa assina (no template, quem diz é o campo {{assinatura Papel}}).</summary>
    public List<SignaturePlace> SignaturePlaces { get; private set; } = [];
    /// <summary>PDF enviado: quem assina rubrica todas as páginas (no template, a opção é da versão).</summary>
    public bool InitialsOnEveryPage { get; private set; }
    /// <summary>Lugares de assinatura num contrato.</summary>
    public const int MaxSignaturePlaces = 200;

    public string? DocumentKey { get; private set; }
    public string? DocumentSha256 { get; private set; }
    public string? SignedDocumentKey { get; private set; }
    public string? AutentiqueDocumentId { get; private set; }

    /// <summary>Última falha ao entregar ao provedor, depois de esgotar as tentativas ("Erro no envio").</summary>
    public string? SendError { get; private set; }
    public string? SendIdempotencyKey { get; private set; }

    /// <summary>Identificador do contrato no sistema do cliente (CRM, ERP), informado pela API.</summary>
    public string? ExternalReference { get; private set; }
    /// <summary>
    /// Criado por uma chave de API de teste: vai para o provedor fake (ninguém recebe nada), não gasta cota,
    /// tem numeração própria e não aparece na tela nem para as chaves de produção.
    /// </summary>
    public bool IsTest { get; private set; }
    /// <summary>Idempotency-Key da criação pela API: repetir a chamada devolve este contrato em vez de criar outro.</summary>
    public string? ApiIdempotencyKey { get; private set; }

    /// <summary>
    /// Cópia do fluxo de aprovação de quando o contrato saiu do rascunho: mudar o fluxo depois não mexe em quem já
    /// está em análise. Nulo no rascunho (vale o fluxo atual da organização).
    /// </summary>
    public ApprovalFlow? ApprovalFlow { get; private set; }
    /// <summary>Status do fluxo em que o contrato está; nulo = no rascunho do fluxo.</summary>
    public string? ApprovalStageId { get; private set; }
    /// <summary>Nome do status, para a lista e os filtros sem abrir o fluxo.</summary>
    public string? ApprovalStageName { get; private set; }
    public ApprovalStageKind? ApprovalStageKind { get; private set; }

    public DateTimeOffset? SentAt { get; private set; }
    /// <summary>Última consulta do documento no provedor (reconciliação de webhooks perdidos).</summary>
    public DateTimeOffset? ProviderCheckedAt { get; private set; }
    /// <summary>Quando a equipe foi avisada de que o contrato está parado (uma vez por envio).</summary>
    public DateTimeOffset? StaleAlertedAt { get; private set; }
    /// <summary>Quando a equipe foi avisada de que o prazo está perto (uma vez por envio).</summary>
    public DateTimeOffset? ExpiryAlertedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

    /// <summary>
    /// Na lixeira desde quando. Some de todas as telas, listas e da API (filtro global), mas continua recebendo os
    /// eventos do provedor; depois de <see cref="TrashRetentionDays"/> dias é apagado de vez.
    /// </summary>
    public DateTimeOffset? DeletedAt { get; private set; }
    public Guid? DeletedBy { get; private set; }
    /// <summary>Ao apagar de vez, excluir também o documento no provedor de assinatura.</summary>
    public bool DeleteInProviderOnPurge { get; private set; }
    public bool IsInTrash => DeletedAt is not null;
    public const int TrashRetentionDays = 30;

    /// <summary>Etiquetas livres da equipe, na ordem em que foram postas (ver <see cref="ContractTags"/>).</summary>
    public List<string> Tags { get; private set; } = [];
    /// <summary>Valores dos campos personalizados da organização, pela chave do campo (ver <see cref="ContractField"/>).</summary>
    public Dictionary<string, string> CustomFields { get; private set; } = [];

    /// <summary>
    /// Departamento dono do contrato; null = toda a empresa. Com a visibilidade por departamento ligada, só quem é
    /// do departamento (mais Admins, quem criou, signatários e quem aprova) vê o contrato.
    /// </summary>
    public Guid? DepartmentId { get; private set; }

    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public uint RowVersion { get; private set; }

    public IReadOnlyList<ContractSigner> Signers => _signers;

    public bool IsDraft => Status == ContractStatus.Draft;
    public bool IsOpen => Status is ContractStatus.Sent or ContractStatus.PartiallySigned;
    public bool IsFinal => Status is ContractStatus.Completed or ContractStatus.Declined or ContractStatus.Expired or ContractStatus.Cancelled;

    /// <summary>Versões de todos os documentos, na ordem do PDF: o principal e depois os do envelope. Vazio no PDF enviado.</summary>
    public IReadOnlyList<Guid> DocumentVersionIds =>
        TemplateVersionId is { } main ? [main, .. AdditionalTemplateVersionIds] : [];
    public bool IsEnvelope => AdditionalTemplateVersionIds.Count > 0;

    // ---------- Rascunho ----------

    /// <summary>Troca os documentos do envelope (o primeiro passa a ser o principal). Só no rascunho.</summary>
    public void SetDocuments(IReadOnlyList<Guid> versionIds)
    {
        EnsureDraft();
        if (UploadedPdf is not null)
            throw new DomainException("Um contrato de PDF enviado não usa templates.");
        if (versionIds.Count == 0)
            throw new DomainException("O contrato precisa de ao menos um documento.");
        if (versionIds.Count > MaxDocuments)
            throw new DomainException($"Um envelope tem no máximo {MaxDocuments} documentos.");
        if (versionIds.Distinct().Count() != versionIds.Count)
            throw new DomainException("O mesmo documento entrou duas vezes no envelope.");
        TemplateVersionId = versionIds[0];
        AdditionalTemplateVersionIds = versionIds.Skip(1).ToList();
        Touch();
    }

    /// <summary>Troca o arquivo de um contrato de PDF. Os lugares de assinatura eram do arquivo antigo e saem.</summary>
    public void ReplacePdf(UploadedPdf pdf)
    {
        EnsureDraft();
        if (UploadedPdf is null)
            throw new DomainException("Este contrato usa um template, não um PDF enviado.");
        UploadedPdf = pdf;
        SignaturePlaces = [];
        Touch();
    }

    /// <summary>Onde cada pessoa assina no PDF enviado e se todos rubricam. Os dados já chegam validados pelo serviço.</summary>
    public void SetSignaturePlaces(IReadOnlyList<SignaturePlace> places, bool initialsOnEveryPage)
    {
        EnsureDraft();
        if (UploadedPdf is not { } pdf)
            throw new DomainException("No contrato de template, o lugar da assinatura é definido no template.");
        if (places.Any(p => p.Page < 1 || p.Page > pdf.Pages || _signers.All(s => s.Id != p.SignerId)))
            throw new DomainException("Lugar de assinatura fora do documento ou de quem não assina.");
        SignaturePlaces = places.ToList();
        InitialsOnEveryPage = initialsOnEveryPage;
        Touch();
    }

    /// <summary>Descarta os valores de variáveis que os documentos atuais não usam.</summary>
    public void KeepValuesFor(IReadOnlySet<string> keys)
    {
        EnsureDraft();
        VariableValues = VariableValues.Where(kv => keys.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    public void UpdateDraft(string title, IReadOnlyDictionary<string, string> values, DateTimeOffset? expiresAt, SigningMode mode, string? message)
    {
        EnsureDraft();
        Title = title.Trim();
        VariableValues = values.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        ExpiresAt = expiresAt;
        SigningMode = mode;
        Message = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        Touch();
    }

    public ContractSigner AddSigner(SignerData data)
    {
        EnsureDraft();
        if (_signers.Count >= MaxSigners)
            throw new DomainException($"Um contrato tem no máximo {MaxSigners} signatários.");
        var signer = new ContractSigner(Id, data);
        _signers.Add(signer);
        Touch();
        return signer;
    }

    public void UpdateSigner(Guid signerId, SignerData data)
    {
        EnsureDraft();
        FindSigner(signerId).Update(data);
        Touch();
    }

    public ContractSigner RemoveSigner(Guid signerId)
    {
        EnsureDraft();
        var signer = FindSigner(signerId);
        _signers.Remove(signer);
        if (SignaturePlaces.Any(p => p.SignerId == signerId))
            SignaturePlaces = SignaturePlaces.Where(p => p.SignerId != signerId).ToList();
        Touch();
        return signer;
    }

    public void MarkAsTest()
    {
        EnsureDraft();
        IsTest = true;
    }

    public void SetIntegration(string? externalReference, string? apiIdempotencyKey)
    {
        EnsureDraft();
        ExternalReference = string.IsNullOrWhiteSpace(externalReference) ? null : externalReference.Trim();
        ApiIdempotencyKey = apiIdempotencyKey;
    }

    // ---------- Aprovação ----------

    /// <summary>Saiu do rascunho do fluxo (em análise ou aprovado): não dá para editar enquanto a aprovação valer.</summary>
    public bool IsInApproval => ApprovalStageKind is not null;

    /// <summary>O fluxo que vale para este contrato: o copiado quando ele saiu do rascunho, ou o atual da organização.</summary>
    public ApprovalFlow FlowFor(ApprovalFlow organizationFlow) => ApprovalFlow ?? organizationFlow;

    /// <summary>Status atual dentro do fluxo (o rascunho, se ainda não saiu dele ou o status sumiu do desenho).</summary>
    public ApprovalStage CurrentStage(ApprovalFlow flow) => flow.Stage(ApprovalStageId) ?? flow.Start;

    /// <summary>Faz a ação do fluxo. Voltar ao rascunho solta a cópia do fluxo: o próximo pedido usa o fluxo da época.</summary>
    public void MoveInApproval(ApprovalFlow flow, ApprovalTransition transition)
    {
        EnsureDraft();
        if (transition.From != CurrentStage(flow).Id)
            throw new DomainException("Esta ação não sai do status atual do contrato.");
        var target = flow.Stage(transition.To) ?? throw new DomainException("O status de destino não existe no fluxo.");
        if (target.Kind == Approvals.ApprovalStageKind.Start)
            ClearApproval();
        else
        {
            ApprovalFlow = flow;
            ApprovalStageId = target.Id;
            ApprovalStageName = target.Name;
            ApprovalStageKind = target.Kind;
        }
        Touch();
    }

    /// <summary>O fluxo foi desligado: quem estava em análise volta a ser um rascunho comum.</summary>
    public bool ResetApproval()
    {
        if (!IsDraft || !IsInApproval)
            return false;
        ClearApproval();
        Touch();
        return true;
    }

    private void ClearApproval()
    {
        ApprovalFlow = null;
        ApprovalStageId = null;
        ApprovalStageName = null;
        ApprovalStageKind = null;
    }

    // ---------- Envio ----------

    public void MarkSent(string documentKey, string sha256, string? idempotencyKey)
    {
        EnsureDraft();
        if (_signers.Count == 0)
            throw new DomainException("Adicione ao menos um signatário antes de enviar.");
        DocumentKey = documentKey;
        DocumentSha256 = sha256;
        SendIdempotencyKey = idempotencyKey;
        Status = ContractStatus.Sent;
        SentAt = DateTimeOffset.UtcNow;
        StaleAlertedAt = null;
        ExpiryAlertedAt = null;
        Touch();
    }

    public void MarkStaleAlerted(DateTimeOffset at) => StaleAlertedAt = at;
    public void MarkExpiryAlerted(DateTimeOffset at) => ExpiryAlertedAt = at;

    /// <summary>Signatários que ainda podem receber o link de novo (não assinaram nem recusaram).</summary>
    public IEnumerable<ContractSigner> PendingSigners() => _signers.Where(s => s.CanResend);

    /// <summary>O provedor aceitou o documento. <paramref name="signatures"/> vem na ordem de <see cref="SignersInSendOrder"/>.</summary>
    public void AttachProviderDocument(string documentId, IReadOnlyList<(string PublicId, string? ShortLink)> signatures)
    {
        var ordered = SignersInSendOrder();
        if (signatures.Count != ordered.Count)
            throw new DomainException("O provedor devolveu um número diferente de assinaturas.");
        AutentiqueDocumentId = documentId;
        SendError = null;
        for (var i = 0; i < ordered.Count; i++)
            ordered[i].AttachProvider(signatures[i].PublicId, signatures[i].ShortLink);
        Touch();
    }

    /// <summary>Marca a consulta ao provedor. Não mexe em UpdatedAt: não é uma mudança do contrato.</summary>
    public void MarkProviderChecked(DateTimeOffset at) => ProviderCheckedAt = at;

    public void RecordSendFailure(string error)
    {
        SendError = error.Length > 500 ? error[..500] : error;
        Touch();
    }

    /// <summary>
    /// O envio falhou antes de chegar ao provedor (dados recusados ou tentativas esgotadas): volta a rascunho para
    /// corrigir signatários ou dados e enviar de novo. O PDF congelado é descartado e gerado outra vez no envio.
    /// </summary>
    public bool CanReturnToDraft => Status == ContractStatus.Sent && AutentiqueDocumentId is null && SendError is not null;

    public bool ReturnToDraft()
    {
        if (!CanReturnToDraft)
            return false;
        Status = ContractStatus.Draft;
        // Volta para corrigir: o que for mudado passa pela aprovação de novo.
        ClearApproval();
        DocumentKey = null;
        DocumentSha256 = null;
        SendIdempotencyKey = null;
        SendError = null;
        SentAt = null;
        Touch();
        return true;
    }

    public void ClearSendFailure()
    {
        SendError = null;
        Touch();
    }

    /// <summary>
    /// A pessoa pode assinar agora: contrato aberto, ela sem assinar nem recusar e, na assinatura em ordem,
    /// todos antes dela já assinaram (o provedor só libera o link para quem é a vez).
    /// </summary>
    public bool IsTurnOf(ContractSigner signer) =>
        IsOpen && signer.Status is SignerStatus.Pending or SignerStatus.Viewed or SignerStatus.DeliveryFailed
        && !SignersAhead(signer).Any();

    /// <summary>Na assinatura em ordem, quem vem antes e ainda não assinou; vazio na assinatura em paralelo.</summary>
    public IEnumerable<ContractSigner> SignersAhead(ContractSigner signer) =>
        SigningMode == SigningMode.Sequential
            ? SignersInSendOrder().Where(s => s.SignOrder < signer.SignOrder && s.Status != SignerStatus.Signed)
            : [];

    public IReadOnlyList<ContractSigner> SignersInSendOrder() =>
        _signers.OrderBy(s => s.SignOrder).ThenBy(s => s.Id).ToList();

    // ---------- Eventos do provedor ----------

    public bool SignerViewed(ContractSigner signer, DateTimeOffset at) => IsOpen && signer.MarkViewed(at) && Touched();

    public bool SignerSigned(ContractSigner signer, DateTimeOffset at)
    {
        if (!IsOpen || !signer.MarkSigned(at))
            return false;
        Status = ContractStatus.PartiallySigned;
        return Touched();
    }

    public bool SignerDeclined(ContractSigner signer, DateTimeOffset at, string? reason)
    {
        if (!IsOpen || !signer.MarkDeclined(at, reason))
            return false;
        Status = ContractStatus.Declined;
        return Touched();
    }

    public bool SignerDeliveryFailed(ContractSigner signer) => IsOpen && signer.MarkDeliveryFailed() && Touched();

    public bool Complete(DateTimeOffset at)
    {
        if (!IsOpen)
            return false;
        foreach (var s in _signers.Where(s => s.Status != SignerStatus.Signed))
            s.MarkSigned(at);
        Status = ContractStatus.Completed;
        CompletedAt = at;
        return Touched();
    }

    public void AttachSignedDocument(string key)
    {
        SignedDocumentKey = key;
        Touch();
    }

    public bool Cancel()
    {
        if (IsFinal)
            return false;
        Status = ContractStatus.Cancelled;
        CancelledAt = DateTimeOffset.UtcNow;
        return Touched();
    }

    public bool Expire(DateTimeOffset now)
    {
        if (!IsOpen || ExpiresAt is null || ExpiresAt > now)
            return false;
        Status = ContractStatus.Expired;
        return Touched();
    }

    // ---------- Lixeira ----------

    /// <summary>
    /// Contrato esperando assinatura não vai para a lixeira: os links continuariam valendo sem ninguém ver.
    /// Precisa ser cancelado antes.
    /// </summary>
    public bool CanMoveToTrash => !IsInTrash && !IsOpen;

    public void MoveToTrash(Guid userId, DateTimeOffset at, bool deleteInProvider)
    {
        if (IsInTrash)
            throw new DomainException("O contrato já está na lixeira.");
        if (IsOpen)
            throw new DomainException("Cancele o contrato antes de mandá-lo para a lixeira: os links de assinatura ainda valem.");
        DeletedAt = at;
        DeletedBy = userId;
        // Cancelado já saiu do provedor (cancelar remove o documento lá).
        DeleteInProviderOnPurge = deleteInProvider && AutentiqueDocumentId is not null && Status != ContractStatus.Cancelled;
    }

    public void Restore()
    {
        if (!IsInTrash)
            throw new DomainException("O contrato não está na lixeira.");
        DeletedAt = null;
        DeletedBy = null;
        DeleteInProviderOnPurge = false;
        // Volta a aparecer na conferência da API pública por alteração (updatedFrom).
        Touch();
    }

    // ---------- Etiquetas e campos personalizados ----------

    /// <summary>
    /// Troca as etiquetas e os campos personalizados. Vale em qualquer status, inclusive depois do envio e em
    /// aprovação: é organização da equipe, não muda o documento. Os valores já chegam limpos e validados pelo serviço.
    /// Devolve false quando nada mudou.
    /// </summary>
    public bool SetLabels(IReadOnlyList<string> tags, IReadOnlyDictionary<string, string> customFields)
    {
        if (tags.Count > ContractTags.MaxPerContract)
            throw new DomainException($"Um contrato tem no máximo {ContractTags.MaxPerContract} etiquetas.");
        var sameTags = tags.SequenceEqual(Tags, StringComparer.Ordinal);
        var sameFields = customFields.Count == CustomFields.Count
            && customFields.All(kv => CustomFields.TryGetValue(kv.Key, out var v) && v == kv.Value);
        if (sameTags && sameFields)
            return false;
        Tags = tags.ToList();
        CustomFields = customFields.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        Touch();
        return true;
    }

    /// <summary>Muda o departamento (em qualquer status, como as etiquetas). Devolve false quando nada mudou.</summary>
    public bool SetDepartment(Guid? departmentId)
    {
        if (DepartmentId == departmentId)
            return false;
        DepartmentId = departmentId;
        Touch();
        return true;
    }

    public ContractSigner FindSigner(Guid signerId) =>
        _signers.SingleOrDefault(s => s.Id == signerId) ?? throw new DomainException("Signatário não encontrado.");

    private void EnsureDraft()
    {
        if (!IsDraft)
            throw new DomainException("Só é possível alterar o contrato enquanto ele é rascunho.");
    }

    private void Touch() => UpdatedAt = DateTimeOffset.UtcNow;
    private bool Touched() { Touch(); return true; }
}

public sealed record SignerData(
    string Name, string? Email, string? Phone, string? Cpf, DeliveryMethod DeliveryMethod,
    string? Role, SignerAction Action, int SignOrder);

public sealed class ContractSigner
{
    private ContractSigner() { } // EF Core

    internal ContractSigner(Guid contractId, SignerData data)
    {
        Id = Guid.CreateVersion7();
        ContractId = contractId;
        Update(data);
    }

    public Guid Id { get; private set; }
    public Guid ContractId { get; private set; }
    public string Name { get; private set; } = null!;
    public string? Email { get; private set; }
    public string? Phone { get; private set; }
    public string? Cpf { get; private set; }
    public DeliveryMethod DeliveryMethod { get; private set; }
    public string? Role { get; private set; }
    public SignerAction Action { get; private set; }
    public int SignOrder { get; private set; }
    public SignerStatus Status { get; private set; }
    public string? AutentiquePublicId { get; private set; }
    public string? ShortLink { get; private set; }
    public DateTimeOffset? ViewedAt { get; private set; }
    public DateTimeOffset? SignedAt { get; private set; }
    public DateTimeOffset? DeclinedAt { get; private set; }
    public string? DeclineReason { get; private set; }
    /// <summary>Pessoa da agenda que este signatário representa (nulo quando não está na agenda).</summary>
    public Guid? ContactId { get; private set; }

    /// <summary>Liga (ou desliga) o signatário à agenda. Vale em qualquer status: não muda o que foi enviado.</summary>
    public void LinkContact(Guid? contactId) => ContactId = contactId;

    internal void Update(SignerData d)
    {
        Name = d.Name.Trim();
        Email = string.IsNullOrWhiteSpace(d.Email) ? null : d.Email.Trim();
        Phone = string.IsNullOrWhiteSpace(d.Phone) ? null : d.Phone.Trim();
        Cpf = string.IsNullOrWhiteSpace(d.Cpf) ? null : Documents.Digits(d.Cpf);
        DeliveryMethod = d.DeliveryMethod;
        Role = string.IsNullOrWhiteSpace(d.Role) ? null : d.Role.Trim();
        Action = d.Action;
        SignOrder = d.SignOrder;
    }

    internal void AttachProvider(string publicId, string? shortLink)
    {
        AutentiquePublicId = publicId;
        ShortLink = shortLink;
    }

    internal bool MarkViewed(DateTimeOffset at)
    {
        if (Status is not (SignerStatus.Pending or SignerStatus.DeliveryFailed))
            return false;
        Status = SignerStatus.Viewed;
        ViewedAt ??= at;
        return true;
    }

    internal bool MarkSigned(DateTimeOffset at)
    {
        if (Status is SignerStatus.Signed or SignerStatus.Declined)
            return false;
        Status = SignerStatus.Signed;
        SignedAt = at;
        ViewedAt ??= at;
        return true;
    }

    internal bool MarkDeclined(DateTimeOffset at, string? reason)
    {
        if (Status is SignerStatus.Signed or SignerStatus.Declined)
            return false;
        Status = SignerStatus.Declined;
        DeclinedAt = at;
        DeclineReason = reason is { Length: > 500 } ? reason[..500] : reason;
        return true;
    }

    internal bool MarkDeliveryFailed()
    {
        if (Status != SignerStatus.Pending)
            return false;
        Status = SignerStatus.DeliveryFailed;
        return true;
    }

    public bool CanResend => Status is SignerStatus.Pending or SignerStatus.Viewed or SignerStatus.DeliveryFailed && AutentiquePublicId is not null;
}

public sealed class ContractEvent
{
    private ContractEvent() { } // EF Core

    public ContractEvent(Guid contractId, string type, Guid? signerId = null, Guid? actorUserId = null,
        Dictionary<string, string?>? payload = null, DateTimeOffset? occurredAt = null)
    {
        ContractId = contractId;
        Type = type;
        SignerId = signerId;
        ActorUserId = actorUserId;
        Payload = payload ?? [];
        OccurredAt = occurredAt ?? DateTimeOffset.UtcNow;
    }

    public long Id { get; private set; }
    public Guid ContractId { get; private set; }
    public Guid? SignerId { get; private set; }
    public string Type { get; private set; } = null!;
    public Dictionary<string, string?> Payload { get; private set; } = [];
    public Guid? ActorUserId { get; private set; }
    public DateTimeOffset OccurredAt { get; private set; }
}

public sealed class DomainException(string message) : Exception(message);
