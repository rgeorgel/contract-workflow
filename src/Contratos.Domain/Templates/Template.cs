namespace Contratos.Domain.Templates;

/// <summary>
/// Tipo da variável. <see cref="YesNo"/> guarda "Sim" ou "Não"; <see cref="Choice"/>, uma das
/// <see cref="TemplateVariable.Options"/>. Os dois servem para montar o contrato: <c>{{#se tem_fiador}}</c> e
/// <c>{{#se pagamento = Parcelado}}</c> incluem ou tiram trechos conforme a resposta.
/// </summary>
public enum VariableType { Text, Number, Date, Money, CpfCnpj, YesNo, Choice }

/// <summary>Uma variável do template, ex.: <c>{{contratante.nome}}</c>.</summary>
/// <param name="Options">Só no tipo <see cref="VariableType.Choice"/>: as respostas possíveis, na ordem em que aparecem.</param>
public sealed record TemplateVariable(string Key, string Label, VariableType Type, bool Required, IReadOnlyList<string>? Options = null);

/// <summary>Como quem cria o contrato preenche os dados do template.</summary>
public enum FillMode
{
    /// <summary>Formulário com todas as variáveis numa tela (o jeito de sempre).</summary>
    Form,
    /// <summary>
    /// Questionário guiado: as variáveis vêm agrupadas em perguntas, uma por vez, e uma pergunta pode depender da
    /// resposta de outra (ex.: "Dados do fiador" só aparece quando "Tem fiador?" é Sim). Ver <see cref="Questionnaire"/>.
    /// </summary>
    Guided,
}

/// <summary>
/// Uma pergunta do questionário guiado: um título, uma ajuda opcional e as variáveis que ela pede.
/// </summary>
/// <param name="Id">Identificador estável da pergunta (gerado pelo editor), para referência e mensagens de erro.</param>
/// <param name="ShowIf">Condição para a pergunta aparecer; null = sempre aparece.</param>
public sealed record TemplateQuestion(string Id, string Title, string? Help, IReadOnlyList<string> Keys, QuestionCondition? ShowIf = null);

/// <summary>
/// A pergunta só aparece quando a variável <paramref name="Key"/> (de uma pergunta anterior) tem a resposta
/// <paramref name="Answer"/>. Sem <paramref name="Answer"/>: quando foi respondida (e, se for Sim/Não, com Sim).
/// </summary>
public sealed record QuestionCondition(string Key, string? Answer = null);

/// <summary>Ação do signatário, no vocabulário da Autentique.</summary>
public enum SignerAction { Sign, SignAsWitness, Approve, Recognize }

/// <summary>Papel sugerido pelo template (ex.: Contratante, Testemunha) e ordem padrão.</summary>
public sealed record SignerRoleSuggestion(string Role, SignerAction Action, int Order);

/// <summary>Cabeçalho do template. O conteúdo fica nas versões.</summary>
public sealed class Template
{
    public const int NameMaxLength = 120;
    public const int DescriptionMaxLength = 500;

    private Template() { } // EF Core

    public Template(Guid organizationId, string name, string? description, Guid createdBy)
    {
        Id = Guid.CreateVersion7();
        OrganizationId = organizationId;
        CreatedBy = createdBy;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
        Rename(name, description);
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Name { get; private set; } = null!;
    public string? Description { get; private set; }

    /// <summary>Versão publicada que os contratos novos usam.</summary>
    public Guid? CurrentVersionId { get; private set; }

    public DateTimeOffset? ArchivedAt { get; private set; }

    /// <summary>
    /// Departamento do template; null = toda a empresa. Com a visibilidade por departamento ligada, Editores e Leitores
    /// de fora do departamento não veem o template nem criam contratos com ele. Contrato novo nasce neste departamento.
    /// </summary>
    public Guid? DepartmentId { get; private set; }

    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concorrência otimista (coluna <c>xmin</c> do Postgres).</summary>
    public uint RowVersion { get; private set; }

    public void SetDepartment(Guid? departmentId)
    {
        if (DepartmentId == departmentId)
            return;
        DepartmentId = departmentId;
        Touch();
    }

    public void Rename(string name, string? description)
    {
        Name = name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        Touch();
    }

    public void Publish(TemplateVersion version)
    {
        if (version.TemplateId != Id)
            throw new InvalidOperationException("A versão é de outro template.");
        version.MarkPublished();
        CurrentVersionId = version.Id;
        Touch();
    }

    public void Archive() { ArchivedAt ??= DateTimeOffset.UtcNow; Touch(); }
    public void Unarchive() { ArchivedAt = null; Touch(); }
    public void Touch() => UpdatedAt = DateTimeOffset.UtcNow;
}

/// <summary>
/// Conteúdo de um template. Sem <see cref="PublishedAt"/> é o rascunho (no máximo um por template);
/// depois de publicada é imutável, e os contratos guardam o Id da versão que usaram.
/// </summary>
public sealed class TemplateVersion
{
    private TemplateVersion() { } // EF Core

    public const int ExternalAuthorMaxLength = 120;

    /// <param name="createdByExternal">Pessoa do sistema do cliente que criou a versão pelo embed (não tem usuário aqui).</param>
    public TemplateVersion(Guid templateId, int version, Guid createdBy, string? createdByExternal = null)
    {
        Id = Guid.CreateVersion7();
        TemplateId = templateId;
        Version = version;
        CreatedBy = createdBy;
        CreatedByExternal = string.IsNullOrWhiteSpace(createdByExternal) ? null : createdByExternal.Trim();
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public Guid TemplateId { get; private set; }
    public int Version { get; private set; }
    public string BodyHtml { get; private set; } = "";
    public List<TemplateVariable> Variables { get; private set; } = [];
    public List<SignerRoleSuggestion> DefaultSignerRoles { get; private set; } = [];
    /// <summary>Quem assina (ação Assinar) rubrica todas as páginas do PDF, no rodapé.</summary>
    public bool InitialsOnEveryPage { get; private set; }
    /// <summary>Formulário (como sempre) ou questionário guiado com <see cref="Questions"/>.</summary>
    public FillMode FillMode { get; private set; }
    /// <summary>
    /// Perguntas do questionário guiado, na ordem. Ficam guardadas mesmo no modo formulário, para o autor poder
    /// voltar ao questionário sem perder o que montou; só valem com <see cref="FillMode.Guided"/>.
    /// </summary>
    public List<TemplateQuestion> Questions { get; private set; } = [];
    public Guid CreatedBy { get; private set; }
    /// <summary>Nome informado pelo sistema do cliente na sessão de embed; o <see cref="CreatedBy"/> é o dono da chave.</summary>
    public string? CreatedByExternal { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }

    public bool IsDraft => PublishedAt is null;

    public void Update(string bodyHtml, IEnumerable<TemplateVariable> variables, IEnumerable<SignerRoleSuggestion> roles,
        bool initialsOnEveryPage = false, FillMode fillMode = FillMode.Form, IEnumerable<TemplateQuestion>? questions = null)
    {
        if (!IsDraft)
            throw new InvalidOperationException("Versão publicada não pode ser alterada.");
        BodyHtml = bodyHtml;
        Variables = variables.ToList();
        DefaultSignerRoles = roles.OrderBy(r => r.Order).ToList();
        InitialsOnEveryPage = initialsOnEveryPage;
        FillMode = fillMode;
        Questions = questions?.ToList() ?? [];
    }

    /// <summary>O questionário desta versão, ou null quando ela é preenchida pelo formulário.</summary>
    public Questionnaire? Questionnaire => FillMode == FillMode.Guided ? new Questionnaire(Questions) : null;

    internal void MarkPublished() => PublishedAt ??= DateTimeOffset.UtcNow;
}
