namespace Contratos.Domain.Contracts;

public enum ContractStatus { Draft, Sent, PartiallySigned, Completed, Declined, Expired, Cancelled }
public enum SigningMode { Parallel, Sequential }
public enum DeliveryMethod { Email, WhatsApp, Sms }
public enum SignerStatus { Pending, Viewed, Signed, Declined, DeliveryFailed }

/// <summary>Tipos de evento da linha do tempo (contract_events.type).</summary>
public static class ContractEventTypes
{
    public const string Created = "Created";
    public const string SignerAdded = "SignerAdded";
    public const string SignerRemoved = "SignerRemoved";
    /// <summary>Documentos do envelope mudaram no rascunho (payload "documents": nomes, na ordem).</summary>
    public const string DocumentsChanged = "DocumentsChanged";
    public const string Sent = "ContractSent";
    public const string SentToProvider = "SentToProvider";
    public const string SendFailed = "SendFailed";
    public const string SendRetried = "SendRetried";
    public const string ReturnedToDraft = "ReturnedToDraft";
    public const string SignerViewed = "SignerViewed";
    public const string SignerSigned = "SignerSigned";
    public const string SignerDeclined = "SignerDeclined";
    public const string DeliveryFailed = "DeliveryFailed";
    public const string LinkResent = "LinkResent";
    public const string Completed = "Completed";
    public const string SignedDocumentStored = "SignedDocumentStored";
    public const string Cancelled = "Cancelled";
    public const string Expired = "Expired";
    public const string ProviderDocumentDeleted = "ProviderDocumentDeleted";
    public const string MovedToTrash = "MovedToTrash";
    public const string RestoredFromTrash = "RestoredFromTrash";
    /// <summary>Ação do fluxo de aprovação (payload: transition, from, to, toKind, comment).</summary>
    public const string ApprovalMoved = "ApprovalMoved";
    /// <summary>O fluxo foi desligado com o contrato em análise: voltou a ser um rascunho comum.</summary>
    public const string ApprovalReset = "ApprovalReset";
    /// <summary>
    /// Etiquetas ou campos personalizados mudaram (payload: added e removed, etiquetas separadas por vírgula;
    /// fields, os nomes dos campos alterados). Não vira webhook: a API vê pelo updatedAt.
    /// </summary>
    public const string LabelsChanged = "LabelsChanged";
    /// <summary>O contrato mudou de departamento (payload: from e to, os nomes; vazio = toda a empresa). Não vira webhook.</summary>
    public const string DepartmentChanged = "DepartmentChanged";
}
