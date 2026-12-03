using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Contratos.Domain.Users;

namespace Contratos.Domain.Approvals;

/// <summary>Papel do status no fluxo: onde o contrato nasce, onde espera alguém agir e de onde pode ser enviado.</summary>
public enum ApprovalStageKind
{
    /// <summary>O rascunho: dá para editar. Só um por fluxo.</summary>
    Start,
    /// <summary>Em análise: travado para edição, esperando alguém agir.</summary>
    Review,
    /// <summary>Aprovado: travado para edição e liberado para enviar para assinatura.</summary>
    Approved,
}

/// <summary>Um status do fluxo, com a posição no desenho do editor.</summary>
public sealed record ApprovalStage(string Id, string Name, ApprovalStageKind Kind, double X, double Y);

/// <summary>
/// Uma ação que leva o contrato de um status a outro. Pode fazer quem tiver um dos perfis, quem for de um dos
/// departamentos, quem estiver na lista de pessoas ou, com <see cref="Creator"/>, quem criou o contrato.
/// <see cref="BlockCreator"/> tira de quem criou o direito de fazer (ninguém aprova o próprio contrato), mesmo que
/// o perfil ou o departamento permita. <see cref="DepartmentIds"/> pode faltar em fluxos salvos antes dos departamentos.
/// </summary>
public sealed record ApprovalTransition(
    string Id, string From, string To, string Name,
    IReadOnlyList<UserRole> Roles, IReadOnlyList<Guid> UserIds,
    bool Creator = false, bool BlockCreator = false, bool RequiresComment = false,
    IReadOnlyList<Guid>? DepartmentIds = null)
{
    /// <summary>Departamentos que podem fazer a ação (vazio quando o fluxo não usa departamentos).</summary>
    [JsonIgnore]
    public IReadOnlyList<Guid> Departments => DepartmentIds ?? [];

    /// <param name="departments">Departamentos de quem quer agir.</param>
    public bool CanBePerformedBy(Guid userId, UserRole role, Guid contractCreator, IReadOnlyCollection<Guid>? departments = null)
    {
        var isCreator = userId == contractCreator;
        if (BlockCreator && isCreator)
            return false;
        return Roles.Contains(role) || UserIds.Contains(userId) || (Creator && isCreator)
            || (departments is { Count: > 0 } && Departments.Any(departments.Contains));
    }

    [JsonIgnore]
    public bool HasActor => Roles.Count > 0 || UserIds.Count > 0 || Departments.Count > 0 || Creator;
}

/// <summary>
/// O fluxo de aprovação da organização: status (nós) e ações (setas) do editor visual. O contrato fica com o status
/// <see cref="Contracts.ContractStatus.Draft"/> enquanto passa pelo fluxo; o status de assinatura só muda no envio.
/// </summary>
public sealed partial record ApprovalFlow(IReadOnlyList<ApprovalStage> Stages, IReadOnlyList<ApprovalTransition> Transitions)
{
    public const int MaxStages = 20;
    public const int MaxTransitions = 60;
    public const int NameMaxLength = 40;
    public const int IdMaxLength = 40;
    public const double MaxCoordinate = 5000;

    public ApprovalStage Start => Stages.First(s => s.Kind == ApprovalStageKind.Start);

    public ApprovalStage? Stage(string? id) => id is null ? null : Stages.FirstOrDefault(s => s.Id == id);

    public ApprovalTransition? Transition(string id) => Transitions.FirstOrDefault(t => t.Id == id);

    public IEnumerable<ApprovalTransition> From(string stageId) => Transitions.Where(t => t.From == stageId);

    /// <summary>Status na ordem em que aparecem a partir do rascunho (busca em largura), depois os que sobrarem.</summary>
    public IReadOnlyList<ApprovalStage> InFlowOrder()
    {
        var order = new List<ApprovalStage>();
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(Start.Id);
        seen.Add(Start.Id);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            order.Add(Stage(id)!);
            foreach (var t in From(id).OrderBy(t => Stage(t.To)?.Kind == ApprovalStageKind.Start ? 1 : 0))
                if (Stage(t.To) is not null && seen.Add(t.To))
                    queue.Enqueue(t.To);
        }
        order.AddRange(Stages.Where(s => !seen.Contains(s.Id)));
        return order;
    }

    /// <summary>
    /// O fluxo padrão: Editor pede aprovação, Admin aprova ou devolve com um comentário. O Admin pode aprovar o próprio
    /// rascunho direto (é o que acontece quando ele clica em Enviar), e um contrato aprovado pode ser reaberto para edição.
    /// </summary>
    public static ApprovalFlow Default { get; } = new(
        [
            new("rascunho", "Rascunho", ApprovalStageKind.Start, 80, 220),
            new("em-aprovacao", "Em aprovação", ApprovalStageKind.Review, 520, 220),
            new("aprovado", "Aprovado", ApprovalStageKind.Approved, 960, 220),
        ],
        [
            new("pedir-aprovacao", "rascunho", "em-aprovacao", "Enviar para aprovação", [UserRole.Admin, UserRole.Editor], []),
            new("aprovar", "em-aprovacao", "aprovado", "Aprovar", [UserRole.Admin], []),
            new("devolver", "em-aprovacao", "rascunho", "Devolver para ajustes", [UserRole.Admin], [], RequiresComment: true),
            new("aprovar-direto", "rascunho", "aprovado", "Aprovar direto", [UserRole.Admin], []),
            new("reabrir", "aprovado", "rascunho", "Reabrir para edição", [UserRole.Admin, UserRole.Editor], []),
        ]);

    /// <summary>Confere o desenho inteiro. Devolve as mensagens de erro (vazio: dá para salvar).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Stages.Count < 2)
            errors.Add("O fluxo precisa de pelo menos dois status: o rascunho e um aprovado.");
        if (Stages.Count > MaxStages)
            errors.Add($"Use no máximo {MaxStages} status.");
        if (Transitions.Count > MaxTransitions)
            errors.Add($"Use no máximo {MaxTransitions} ações.");

        foreach (var s in Stages)
        {
            if (!ValidId(s.Id))
                errors.Add($"O status “{s.Name}” tem um identificador inválido.");
            if (string.IsNullOrWhiteSpace(s.Name))
                errors.Add("Todo status precisa de um nome.");
            else if (s.Name.Trim().Length > NameMaxLength)
                errors.Add($"O nome do status “{s.Name}” passa de {NameMaxLength} caracteres.");
            if (!Enum.IsDefined(s.Kind))
                errors.Add($"O status “{s.Name}” tem um tipo inválido.");
            if (!double.IsFinite(s.X) || !double.IsFinite(s.Y) || Math.Abs(s.X) > MaxCoordinate || Math.Abs(s.Y) > MaxCoordinate)
                errors.Add($"O status “{s.Name}” está fora da área do desenho.");
        }
        foreach (var dup in Stages.GroupBy(s => s.Id).Where(g => g.Count() > 1))
            errors.Add($"Há mais de um status com o identificador “{dup.Key}”.");
        foreach (var dup in Stages.Where(s => !string.IsNullOrWhiteSpace(s.Name))
                     .GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Há mais de um status chamado “{dup.Key}”.");

        var starts = Stages.Count(s => s.Kind == ApprovalStageKind.Start);
        if (starts != 1)
            errors.Add(starts == 0 ? "Marque um status como Rascunho (onde o contrato começa)." : "Só um status pode ser o Rascunho.");
        if (!Stages.Any(s => s.Kind == ApprovalStageKind.Approved))
            errors.Add("Marque pelo menos um status como Aprovado (de onde o contrato pode ser enviado).");

        var ids = Stages.Select(s => s.Id).ToHashSet();
        foreach (var t in Transitions)
        {
            var label = string.IsNullOrWhiteSpace(t.Name) ? "sem nome" : t.Name.Trim();
            if (!ValidId(t.Id))
                errors.Add($"A ação “{label}” tem um identificador inválido.");
            if (string.IsNullOrWhiteSpace(t.Name))
                errors.Add($"Dê um nome à ação de “{Stage(t.From)?.Name}” para “{Stage(t.To)?.Name}”.");
            else if (t.Name.Trim().Length > NameMaxLength)
                errors.Add($"O nome da ação “{label}” passa de {NameMaxLength} caracteres.");
            if (!ids.Contains(t.From) || !ids.Contains(t.To))
                errors.Add($"A ação “{label}” liga um status que não existe.");
            else if (t.From == t.To)
                errors.Add($"A ação “{label}” sai e chega no mesmo status.");
            if (!t.HasActor)
                errors.Add($"Escolha quem pode fazer a ação “{label}”.");
            else if (t.BlockCreator && t.Creator && t.Roles.Count == 0 && t.UserIds.Count == 0 && t.Departments.Count == 0)
                errors.Add($"Na ação “{label}”, só quem criou o contrato poderia agir, mas quem criou está bloqueado.");
            if (t.Roles.Any(r => !Enum.IsDefined(r)))
                errors.Add($"A ação “{label}” tem um perfil inválido.");
        }
        foreach (var dup in Transitions.GroupBy(t => t.Id).Where(g => g.Count() > 1))
            errors.Add($"Há mais de uma ação com o identificador “{dup.Key}”.");
        foreach (var dup in Transitions.GroupBy(t => (t.From, t.To)).Where(g => g.Count() > 1))
            errors.Add($"Há mais de uma ação de “{Stage(dup.Key.From)?.Name}” para “{Stage(dup.Key.To)?.Name}”.");

        if (errors.Count > 0)
            return errors;

        // O desenho está bem formado: agora o caminho. Do rascunho tem que dar para chegar a um aprovado,
        // todo status tem que ser alcançável, e ninguém pode ficar preso num status de análise.
        var fromStart = Reach(Start.Id);
        if (!Stages.Any(s => s.Kind == ApprovalStageKind.Approved && fromStart.Contains(s.Id)))
            errors.Add("Não há caminho do Rascunho até um status Aprovado.");
        foreach (var s in Stages.Where(s => s.Kind != ApprovalStageKind.Start && !fromStart.Contains(s.Id)))
            errors.Add($"Nenhuma ação leva o contrato até “{s.Name}”.");
        foreach (var s in Stages.Where(s => s.Kind == ApprovalStageKind.Review && !From(s.Id).Any()))
            errors.Add($"O contrato ficaria preso em “{s.Name}”: adicione uma ação que saia dele.");
        return errors;
    }

    private HashSet<string> Reach(string from)
    {
        var seen = new HashSet<string> { from };
        var stack = new Stack<string>([from]);
        while (stack.Count > 0)
            foreach (var t in From(stack.Pop()))
                if (seen.Add(t.To))
                    stack.Push(t.To);
        return seen;
    }

    /// <summary>Nomes sem espaços sobrando e posições arredondadas, para gravar.</summary>
    public ApprovalFlow Normalized() => new(
        Stages.Select(s => s with { Name = s.Name.Trim(), X = Math.Round(s.X), Y = Math.Round(s.Y) }).ToList(),
        Transitions.Select(t => t with
        {
            Name = t.Name.Trim(),
            Roles = t.Roles.Distinct().OrderBy(r => r).ToList(),
            UserIds = t.UserIds.Distinct().ToList(),
            DepartmentIds = t.Departments.Distinct().ToList(),
        }).ToList());

    private static bool ValidId(string? id) => id is { Length: > 0 and <= IdMaxLength } && IdPattern().IsMatch(id);

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")]
    private static partial Regex IdPattern();
}
