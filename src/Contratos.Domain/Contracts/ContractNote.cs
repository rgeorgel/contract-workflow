namespace Contratos.Domain.Contracts;

/// <summary>
/// Nota interna da equipe num contrato ("@Maria, confere o valor?"). Nunca sai do sistema: não vai para o
/// signatário, para o PDF, para a API pública nem para os webhooks. Quem é mencionado recebe um e-mail.
/// </summary>
public sealed class ContractNote
{
    public const int TextMaxLength = 2000;
    public const int MaxMentions = 20;

    private ContractNote() { } // EF Core

    public ContractNote(Guid organizationId, Guid contractId, Guid authorId, string text, IReadOnlyCollection<Guid> mentions, DateTimeOffset at)
    {
        text = text.Trim();
        if (text.Length == 0)
            throw new DomainException("Escreva a nota.");
        if (text.Length > TextMaxLength)
            throw new DomainException($"Use no máximo {TextMaxLength} caracteres.");
        Id = Guid.CreateVersion7();
        OrganizationId = organizationId;
        ContractId = contractId;
        AuthorId = authorId;
        Text = text;
        MentionedUserIds = mentions.Distinct().Take(MaxMentions).ToList();
        CreatedAt = at;
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid ContractId { get; private set; }
    public Guid AuthorId { get; private set; }
    public string Text { get; private set; } = null!;
    /// <summary>Pessoas da equipe mencionadas com @Nome no texto (reconhecidas no servidor).</summary>
    public List<Guid> MentionedUserIds { get; private set; } = [];
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>
    /// Acha as menções no texto: "@" seguido do nome de alguém da equipe, inteiro, sem letra ou número logo depois.
    /// Com nomes que começam igual ("Ana" e "Ana Paula"), vale o mais longo que casar.
    /// </summary>
    public static IReadOnlyList<Guid> FindMentions(string text, IEnumerable<(Guid Id, string Name)> members)
    {
        var candidates = members
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .Select(m => (m.Id, Name: m.Name.Trim()))
            .OrderByDescending(m => m.Name.Length)
            .ToList();
        var found = new List<Guid>();
        for (var i = text.IndexOf('@'); i >= 0; i = text.IndexOf('@', i + 1))
        {
            // "fulano@empresa.com" não é menção.
            if (i > 0 && char.IsLetterOrDigit(text[i - 1]))
                continue;
            foreach (var (id, name) in candidates)
            {
                var end = i + 1 + name.Length;
                if (end > text.Length
                    || string.Compare(text, i + 1, name, 0, name.Length, StringComparison.CurrentCultureIgnoreCase) != 0
                    || (end < text.Length && char.IsLetterOrDigit(text[end])))
                    continue;
                if (!found.Contains(id))
                    found.Add(id);
                break;
            }
        }
        return found;
    }
}
