namespace Contratos.Domain.Templates;

/// <summary>
/// Junta os documentos de um envelope: variáveis e papéis de signatário de vários templates, sem repetir.
/// Variável de mesma chave é uma só (preenchida uma vez, vale em todos os documentos); o rótulo e o tipo
/// vêm do primeiro documento que a declara, e ela é obrigatória se algum documento a exigir.
/// </summary>
public static class Envelope
{
    public static IReadOnlyList<TemplateVariable> Variables(IEnumerable<TemplateVersion> versions)
    {
        var merged = new List<TemplateVariable>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var v in versions.SelectMany(x => x.Variables))
        {
            if (index.TryGetValue(v.Key, out var i))
            {
                if (v.Required && !merged[i].Required)
                    merged[i] = merged[i] with { Required = true };
                continue;
            }
            index[v.Key] = merged.Count;
            merged.Add(v);
        }
        return merged;
    }

    /// <summary>
    /// O questionário do envelope, ou null quando nenhum documento usa questionário guiado (aí é o formulário de
    /// sempre). As perguntas vêm na ordem dos documentos; variável já perguntada num documento anterior não é
    /// perguntada de novo, e pergunta que fica sem variável some. As variáveis de um documento preenchido por
    /// formulário (ou que não estão em pergunta nenhuma) entram numa pergunta "Outros dados" no fim dele.
    /// </summary>
    public static Questionnaire? Questionnaire(IReadOnlyList<TemplateVersion> versions)
    {
        if (versions.All(v => v.FillMode != FillMode.Guided))
            return null;
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var questions = new List<TemplateQuestion>();
        for (var i = 0; i < versions.Count; i++)
        {
            var version = versions[i];
            if (version.FillMode == FillMode.Guided)
            {
                foreach (var q in version.Questions)
                {
                    var keys = q.Keys.Where(asked.Add).ToList();
                    if (keys.Count > 0)
                        questions.Add(q with { Id = versions.Count > 1 ? $"{i + 1}:{q.Id}" : q.Id, Keys = keys });
                }
            }
            var rest = version.Variables.Select(v => v.Key).Where(asked.Add).ToList();
            if (rest.Count > 0)
                questions.Add(new TemplateQuestion($"{i + 1}:outros", OtherDataTitle, null, rest));
        }
        return new Questionnaire(questions);
    }

    /// <summary>Título da pergunta com as variáveis que não estão em pergunta nenhuma.</summary>
    public const string OtherDataTitle = "Outros dados";

    /// <summary>Papéis sugeridos de todos os documentos, sem repetir o mesmo papel, na ordem de cada um.</summary>
    public static IReadOnlyList<SignerRoleSuggestion> SignerRoles(IEnumerable<TemplateVersion> versions)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roles = new List<SignerRoleSuggestion>();
        foreach (var r in versions.SelectMany(v => v.DefaultSignerRoles.OrderBy(x => x.Order)))
        {
            if (seen.Add(r.Role.Trim()))
                roles.Add(r);
        }
        return roles;
    }
}
