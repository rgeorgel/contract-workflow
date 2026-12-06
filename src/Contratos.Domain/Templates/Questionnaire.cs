namespace Contratos.Domain.Templates;

/// <summary>
/// Questionário guiado de um template (ou de um envelope): as perguntas na ordem, cada uma com as variáveis que pede
/// e, se quiser, uma condição para aparecer. Variável de pergunta que não aparece não faz parte do contrato: não é
/// exigida, não é validada e o valor dela é descartado ao salvar.
/// </summary>
public sealed class Questionnaire(IReadOnlyList<TemplateQuestion> questions)
{
    public IReadOnlyList<TemplateQuestion> Questions { get; } = questions;

    /// <summary>
    /// Perguntas que aparecem com estas respostas, na ordem. Uma condição só vale quando a variável dela foi perguntada
    /// antes (numa pergunta que também aparece): se "Tem fiador?" sumiu, "Fiador tem imóvel?" some junto.
    /// </summary>
    public IReadOnlyList<TemplateQuestion> Visible(IReadOnlyList<TemplateVariable> variables, IReadOnlyDictionary<string, string> values)
    {
        var byKey = ByKey(variables);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var visible = new List<TemplateQuestion>();
        foreach (var q in Questions)
        {
            if (q.ShowIf is { } c && !(asked.Contains(c.Key)
                && Conditions.Matches(byKey.GetValueOrDefault(c.Key), values.GetValueOrDefault(c.Key), c.Answer)))
                continue;
            visible.Add(q);
            asked.UnionWith(q.Keys);
        }
        return visible;
    }

    /// <summary>
    /// Variáveis que fazem parte do contrato com estas respostas: as das perguntas visíveis e as que não estão em
    /// pergunta nenhuma (essas sempre valem).
    /// </summary>
    public IReadOnlySet<string> ActiveKeys(IReadOnlyList<TemplateVariable> variables, IReadOnlyDictionary<string, string> values)
    {
        var inQuestions = Questions.SelectMany(q => q.Keys).ToHashSet(StringComparer.Ordinal);
        var active = Visible(variables, values).SelectMany(q => q.Keys).ToHashSet(StringComparer.Ordinal);
        foreach (var v in variables)
        {
            if (!inQuestions.Contains(v.Key))
                active.Add(v.Key);
        }
        return active;
    }

    /// <summary>Só os valores das variáveis que fazem parte do contrato.</summary>
    public Dictionary<string, string> KeepActive(IReadOnlyList<TemplateVariable> variables, IReadOnlyDictionary<string, string> values)
    {
        var active = ActiveKeys(variables, values);
        return values.Where(kv => active.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    private static Dictionary<string, TemplateVariable> ByKey(IReadOnlyList<TemplateVariable> variables)
    {
        var byKey = new Dictionary<string, TemplateVariable>(StringComparer.Ordinal);
        foreach (var v in variables)
            byKey.TryAdd(v.Key, v);
        return byKey;
    }
}

/// <summary>
/// O teste de <c>{{#se chave}}</c>, <c>{{#se chave = valor}}</c> e das condições das perguntas: a mesma regra no
/// documento e no questionário.
/// </summary>
public static class Conditions
{
    /// <param name="variable">A variável testada; null se não está cadastrada (vale a regra de "preenchida").</param>
    /// <param name="value">O valor dela no contrato.</param>
    /// <param name="expected">
    /// Com valor: a resposta precisa ser essa (sem diferença de maiúsculas, acentos e espaços extras: "não" = "Nao").
    /// Sem valor: basta estar preenchida; num Sim/Não, precisa ser Sim.
    /// </param>
    public static bool Matches(TemplateVariable? variable, string? value, string? expected)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (string.IsNullOrWhiteSpace(expected))
            return variable?.Type != VariableType.YesNo || VariableValues.ParseYesNo(value) == true;
        if (variable?.Type == VariableType.YesNo)
            return VariableValues.ParseYesNo(value) is { } answer && VariableValues.ParseYesNo(expected) == answer;
        return VariableValues.Fold(value) == VariableValues.Fold(expected);
    }
}
