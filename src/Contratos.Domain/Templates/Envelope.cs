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
