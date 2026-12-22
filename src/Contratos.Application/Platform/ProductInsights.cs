using Contratos.Application.Common;

namespace Contratos.Application.Platform;

/// <summary>Uma funcionalidade cujo uso é contado (por organização e por dia, sem saber quem usou).</summary>
/// <param name="Key">Chave gravada em <c>feature_usage.feature</c>. Não mude depois de publicada: o histórico some.</param>
/// <param name="ClientReported">Só a tela sabe que foi usada (ex.: a busca rápida): chega por <c>POST /api/v1/usage</c>.</param>
/// <param name="Baseline">Uso básico (criar, enviar): serve de régua para comparar as outras, não é novidade.</param>
public sealed record Feature(string Key, string Name, string Area, string Description, bool ClientReported = false, bool Baseline = false);

/// <summary>
/// As funcionalidades acompanhadas no portal (Funcionalidades). Para contar uma nova: acrescente aqui e marque a rota
/// com <c>.TrackFeature(...)</c> (ou chame <c>trackFeature</c> na tela, se for só da tela).
/// </summary>
public static class FeatureCatalog
{
    public const string Contracts = "Contratos";
    public const string Templates = "Templates";
    public const string Team = "Equipe";
    public const string Integrations = "Integrações";
    public const string Interface = "Interface";

    // Contratos
    public const string ContractCreate = "contract.create";
    public const string ContractSend = "contract.send";
    public const string ContractResend = "contract.resend";
    public const string BulkCreate = "contract.bulk_create";
    public const string Envelope = "contract.envelope";
    public const string UploadedPdf = "contract.uploaded_pdf";
    public const string SignaturePlaces = "contract.signature_places";
    public const string Contacts = "contract.contacts";
    public const string Notes = "contract.notes";
    public const string Trash = "contract.trash";
    public const string BulkActions = "contract.bulk_actions";
    public const string Approval = "contract.approval";
    public const string ToSign = "contract.to_sign";
    public const string Tags = "contract.tags";
    public const string CustomFields = "contract.custom_fields";
    // Templates
    public const string TemplatePublish = "template.publish";
    public const string TemplateStarter = "template.starter";
    public const string Guided = "template.guided";
    public const string Conditional = "template.conditional";
    public const string ChoiceVariable = "template.choice";
    public const string AmountInWords = "template.amount_in_words";
    public const string SignatureFields = "template.signature_fields";
    public const string Initials = "template.initials";
    // Equipe
    public const string Invite = "team.invite";
    public const string Departments = "team.departments";
    public const string DepartmentVisibility = "team.department_visibility";
    public const string ApprovalWorkflow = "team.approval_workflow";
    // Integrações
    public const string PublicApi = "integrations.public_api";
    public const string ApiTestMode = "integrations.api_test";
    public const string Webhooks = "integrations.webhooks";
    public const string Embed = "integrations.embed";
    // Interface
    public const string QuickSearch = "ui.quick_search";
    public const string DarkTheme = "ui.dark_theme";

    public static IReadOnlyList<Feature> All { get; } =
    [
        new(ContractCreate, "Criar contrato", Contracts, "Rascunho criado pela tela (um ou vários documentos).", Baseline: true),
        new(ContractSend, "Enviar para assinatura", Contracts, "Contrato enviado ao provedor pela tela.", Baseline: true),
        new(ContractResend, "Reenviar link", Contracts, "Link reenviado a um signatário."),
        new(BulkCreate, "Envio em lote", Contracts, "Rascunhos criados a partir de uma planilha (sem contar a validação)."),
        new(Envelope, "Envelope", Contracts, "Contrato com mais de um documento, criado ou montado no rascunho."),
        new(UploadedPdf, "PDF pronto", Contracts, "Contrato criado a partir de um PDF enviado, pela tela ou pela API."),
        new(SignaturePlaces, "Lugar da assinatura no PDF", Contracts, "Lugares de assinatura ou rubrica marcados num PDF enviado."),
        new(Contacts, "Agenda de contatos", Contracts, "Contato criado, editado ou importado, ou signatário escolhido da agenda."),
        new(Notes, "Notas internas", Contracts, "Nota escrita num contrato."),
        new(Trash, "Lixeira", Contracts, "Contrato restaurado ou apagado de vez pela lixeira."),
        new(BulkActions, "Ações em massa", Contracts, "Reenviar, cancelar, mandar para a lixeira, exportar CSV ou baixar PDFs de vários contratos."),
        new(Approval, "Aprovação de contratos", Contracts, "Pedir aprovação, aprovar ou devolver um contrato."),
        new(ToSign, "Para assinar", Contracts, "Tela com os contratos que esperam a assinatura de quem está logado.", ClientReported: true),
        new(Tags, "Etiquetas", Contracts, "Etiquetas postas ou tiradas de um contrato (um a um ou em massa), renomeadas ou excluídas."),
        new(CustomFields, "Campos personalizados", Contracts, "Campo personalizado criado ou editado, ou preenchido num contrato."),

        new(TemplatePublish, "Publicar template", Templates, "Nova versão publicada.", Baseline: true),
        new(TemplateStarter, "Galeria de modelos", Templates, "Template criado a partir de um modelo pronto."),
        new(Guided, "Questionário guiado", Templates, "Template salvo no modo de perguntas."),
        new(Conditional, "Trechos condicionais", Templates, "Template salvo com {{#se}}."),
        new(ChoiceVariable, "Variável de escolha", Templates, "Template salvo com variável de opções."),
        new(AmountInWords, "Valor por extenso", Templates, "Template salvo com {{chave | extenso}}."),
        new(SignatureFields, "Lugar da assinatura", Templates, "Template salvo com {{assinatura Papel}}."),
        new(Initials, "Rubrica em todas as páginas", Templates, "Template salvo pedindo rubrica em todas as páginas."),

        new(Invite, "Convidar usuário", Team, "Convite enviado por um Admin.", Baseline: true),
        new(Departments, "Departamentos", Team, "Departamento criado ou editado, ou pessoas colocadas num departamento."),
        new(DepartmentVisibility, "Visibilidade por departamento", Team, "Contrato ou template posto num departamento, ou a visibilidade ligada."),
        new(ApprovalWorkflow, "Editor do fluxo de aprovação", Team, "Fluxo de aprovação salvo."),

        new(PublicApi, "API pública", Integrations, "Chamada à API com chave de produção."),
        new(ApiTestMode, "Modo de teste da API", Integrations, "Chamada à API com chave de teste (ctr_test_)."),
        new(Webhooks, "Webhooks", Integrations, "Webhook cadastrado, editado ou testado."),
        new(Embed, "Embed de templates", Integrations, "Tela de templates usada dentro do sistema do cliente."),

        new(QuickSearch, "Busca rápida (Ctrl+K)", Interface, "Busca rápida aberta.", ClientReported: true),
        new(DarkTheme, "Tema escuro", Interface, "Tema escuro ligado pelo botão do menu.", ClientReported: true),
    ];

    private static readonly Dictionary<string, Feature> ByKey = All.ToDictionary(f => f.Key, StringComparer.Ordinal);

    public static Feature? Find(string? key) => key is not null && ByKey.TryGetValue(key, out var f) ? f : null;

    public static IReadOnlyList<string> Areas { get; } = [Contracts, Templates, Team, Integrations, Interface];
}

// ---------- Portal: Funcionalidades ----------

/// <param name="Organizations">Organizações que usaram no período.</param>
/// <param name="PreviousOrganizations">As do período anterior, do mesmo tamanho (para a tendência).</param>
/// <param name="Uses">Quantas vezes foi usada no período, somando todas as organizações.</param>
/// <param name="LastUsedOn">Último dia de uso, em qualquer época; null = nunca.</param>
public sealed record FeatureUsageItem(
    string Key, string Name, string Area, string Description, bool Baseline,
    int Organizations, int PreviousOrganizations, int Uses, DateOnly? LastUsedOn);

/// <param name="ActiveOrganizations">Organizações com algum uso contado no período: a base do percentual.</param>
/// <param name="TrackingSince">Primeiro dia com algum registro; antes disso não há dados.</param>
public sealed record FeatureUsageOverview(
    int Days, DateOnly From, DateOnly To, int ActiveOrganizations, int PreviousActiveOrganizations,
    DateOnly? TrackingSince, IReadOnlyList<FeatureUsageItem> Items);

public sealed record FeatureOrganizationUsage(Guid OrganizationId, string Name, string PlanId, string PlanName, int Uses, DateOnly LastUsedOn);

public sealed record FeatureUsageDetail(FeatureUsageItem Feature, IReadOnlyList<FeatureOrganizationUsage> Organizations);

// ---------- Portal: Voz do cliente ----------

public static class SuggestionStatus
{
    public const string New = "new";
    public const string Reviewed = "reviewed";
    public const string Planned = "planned";
    public const string Done = "done";
    public const string Archived = "archived";

    public static IReadOnlyList<string> All { get; } = [New, Reviewed, Planned, Done, Archived];
    /// <summary>Ainda pedem alguma ação da equipe.</summary>
    public static IReadOnlyList<string> Open { get; } = [New, Reviewed, Planned];
}

/// <param name="Score">NPS: % de promotores (9–10) menos % de detratores (0–6), de −100 a 100; null sem respostas.</param>
/// <param name="Distribution">Quantas respostas para cada nota, de 0 a 10 (11 posições).</param>
/// <param name="Dismissed">Quantas vezes alguém fechou a pesquisa sem responder ("Agora não").</param>
public sealed record NpsSummary(
    int Responses, int? Score, int Promoters, int Passives, int Detractors, int Dismissed,
    IReadOnlyList<int> Distribution, int? PreviousScore, int PreviousResponses);

public sealed record FeedbackPerson(Guid UserId, string Name, string Email, string Role);

public sealed record NpsResponseItem(
    long Id, int Score, string? Comment, DateTimeOffset At, Guid OrganizationId, string OrganizationName, FeedbackPerson Person);

public sealed record SuggestionItem(
    Guid Id, string Text, string? Page, string Status, DateTimeOffset At, DateTimeOffset UpdatedAt,
    Guid OrganizationId, string OrganizationName, string PlanId, string PlanName, FeedbackPerson Person);

public sealed record VoiceOfCustomerDto(int Days, NpsSummary Nps, IReadOnlyList<NpsResponseItem> Responses);

/// <param name="Counts">Quantas sugestões há em cada situação (todas as épocas).</param>
public sealed record SuggestionListDto(IReadOnlyDictionary<string, int> Counts, IReadOnlyList<SuggestionItem> Items);

public sealed record SuggestionStatusRequest(string? Status);

// ---------- Portal: o produto numa organização ----------

/// <param name="Uses">No período pedido.</param>
public sealed record TenantFeatureUse(string Key, string Name, string Area, bool Baseline, int Uses, DateOnly? LastUsedOn);

public sealed record TenantProductDto(
    int Days, IReadOnlyList<TenantFeatureUse> Features, IReadOnlyList<NpsResponseItem> Nps, IReadOnlyList<SuggestionItem> Suggestions);

public interface IProductInsightsService
{
    Task<FeatureUsageOverview> FeaturesAsync(int days, CancellationToken ct);
    Task<Result<FeatureUsageDetail>> FeatureAsync(string key, int days, CancellationToken ct);
    Task<Result<TenantProductDto>> TenantAsync(Guid organizationId, int days, CancellationToken ct);
    Task<VoiceOfCustomerDto> VoiceAsync(int days, CancellationToken ct);
    Task<SuggestionListDto> SuggestionsAsync(string? status, CancellationToken ct);
    Task<Result<SuggestionItem>> SetSuggestionStatusAsync(Guid id, SuggestionStatusRequest req, CancellationToken ct);
}
