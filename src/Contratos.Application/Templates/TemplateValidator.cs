using Contratos.Application.Common;
using Contratos.Domain.Templates;

namespace Contratos.Application.Templates;

public static class TemplateValidator
{
    public const int BodyMaxLength = 200_000;
    public const int MaxVariables = 100;
    public const int MaxRoles = 20;
    public const int MaxSignatureFields = 60;
    public const int MaxOptions = 30;
    public const int OptionMaxLength = 200;
    public const int MaxQuestions = 100;
    public const int MaxKeysPerQuestion = 30;
    public const int QuestionTitleMaxLength = 200;
    public const int QuestionHelpMaxLength = 500;
    public const int QuestionIdMaxLength = 40;

    /// <summary>Regras para salvar (rascunho pode estar incompleto, mas não malformado).</summary>
    public static ValidationErrors ValidateSave(SaveTemplateRequest req)
    {
        var errors = new ValidationErrors();
        var name = req.Name?.Trim() ?? "";
        if (name.Length < 2)
            errors.Add("name", "Informe o nome do template.");
        else if (name.Length > Template.NameMaxLength)
            errors.Add("name", $"Use no máximo {Template.NameMaxLength} caracteres.");
        if ((req.Description?.Length ?? 0) > Template.DescriptionMaxLength)
            errors.Add("description", $"Use no máximo {Template.DescriptionMaxLength} caracteres.");
        if ((req.BodyHtml?.Length ?? 0) > BodyMaxLength)
            errors.Add("bodyHtml", "O texto do template está grande demais.");

        var variables = req.Variables ?? [];
        if (variables.Count > MaxVariables)
            errors.Add("variables", $"Use no máximo {MaxVariables} variáveis.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < variables.Count; i++)
        {
            var v = variables[i];
            if (string.IsNullOrWhiteSpace(v.Key) || !Placeholders.KeyPattern().IsMatch(v.Key))
                errors.Add($"variables[{i}].key", "Use letras, números, _ e pontos, começando por letra (ex.: contratante.nome).");
            else if (!seen.Add(v.Key))
                errors.Add($"variables[{i}].key", $"A variável {v.Key} aparece duas vezes.");
            if (string.IsNullOrWhiteSpace(v.Label) || v.Label.Length > 100)
                errors.Add($"variables[{i}].label", "Informe um rótulo de até 100 caracteres.");
            if (!Enum.IsDefined(v.Type))
                errors.Add($"variables[{i}].type", "Tipo inválido.");
            else if (v.Type == VariableType.Choice && OptionsError(v.Options) is { } optionsError)
                errors.Add($"variables[{i}].options", optionsError);
        }

        if (req.FillMode is { } fillMode && !Enum.IsDefined(fillMode))
            errors.Add("fillMode", "Modo de preenchimento inválido.");
        var questions = req.Questions ?? [];
        if (questions.Count > MaxQuestions)
            errors.Add("questions", $"Use no máximo {MaxQuestions} perguntas.");
        for (var i = 0; i < questions.Count && i < MaxQuestions; i++)
        {
            var q = questions[i];
            if (q is null)
            {
                errors.Add($"questions[{i}]", "Pergunta vazia.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(q.Id) || q.Id.Length > QuestionIdMaxLength)
                errors.Add($"questions[{i}].id", "Identificador da pergunta inválido.");
            if ((q.Title?.Length ?? 0) > QuestionTitleMaxLength)
                errors.Add($"questions[{i}].title", $"Use no máximo {QuestionTitleMaxLength} caracteres.");
            if ((q.Help?.Length ?? 0) > QuestionHelpMaxLength)
                errors.Add($"questions[{i}].help", $"Use no máximo {QuestionHelpMaxLength} caracteres.");
            var keys = q.Keys ?? [];
            if (keys.Count > MaxKeysPerQuestion)
                errors.Add($"questions[{i}].keys", $"Uma pergunta pede no máximo {MaxKeysPerQuestion} dados.");
            if (keys.Any(k => string.IsNullOrWhiteSpace(k) || !Placeholders.KeyPattern().IsMatch(k)))
                errors.Add($"questions[{i}].keys", "Há uma variável com chave inválida.");
            if (q.ShowIf is { } c && (string.IsNullOrWhiteSpace(c.Key) || !Placeholders.KeyPattern().IsMatch(c.Key)
                || (c.Answer?.Length ?? 0) > OptionMaxLength))
                errors.Add($"questions[{i}].showIf", "Condição inválida.");
        }

        var roles = req.DefaultSignerRoles ?? [];
        if (roles.Count > MaxRoles)
            errors.Add("defaultSignerRoles", $"Use no máximo {MaxRoles} papéis.");
        for (var i = 0; i < roles.Count; i++)
        {
            var r = roles[i];
            if (string.IsNullOrWhiteSpace(r.Role) || r.Role.Length > 60)
                errors.Add($"defaultSignerRoles[{i}].role", "Informe o papel (até 60 caracteres).");
            if (!Enum.IsDefined(r.Action))
                errors.Add($"defaultSignerRoles[{i}].action", "Ação inválida.");
            if (r.Order is < 1 or > 100)
                errors.Add($"defaultSignerRoles[{i}].order", "A ordem vai de 1 a 100.");
        }

        return errors;
    }

    /// <summary>
    /// Regras extras para publicar: corpo preenchido, toda variável usada declarada e todo campo de assinatura
    /// (<c>{{assinatura Papel}}</c>) ligado a um dos <paramref name="roles"/> do template.
    /// </summary>
    public static ValidationErrors ValidatePublish(string bodyHtml, IReadOnlyList<TemplateVariable> variables,
        IReadOnlyList<SignerRoleSuggestion>? roles = null, FillMode fillMode = FillMode.Form,
        IReadOnlyList<TemplateQuestion>? questions = null)
    {
        var errors = new ValidationErrors();
        if (string.IsNullOrWhiteSpace(bodyHtml))
        {
            errors.Add("bodyHtml", "Escreva o texto do contrato antes de publicar.");
            return errors;
        }

        if (Placeholders.CheckConditionals(bodyHtml) is { } unbalanced)
            errors.Add("bodyHtml", unbalanced);

        var declared = variables.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var missing = Placeholders.Extract(bodyHtml).Where(k => !declared.Contains(k)).ToList();
        if (missing.Count > 0)
            errors.Add("bodyHtml", $"Cadastre as variáveis usadas no texto: {string.Join(", ", missing)}.");

        var types = variables.ToDictionary(v => v.Key, v => v.Type, StringComparer.Ordinal);
        foreach (var (key, filter) in Placeholders.ExtractFilters(bodyHtml))
        {
            if (!Placeholders.Filters.Contains(filter))
                errors.Add("bodyHtml", $"Em {{{{{key} | {filter}}}}}, \"{filter}\" não existe. Use {{{{{key} | extenso}}}}.");
            else if (types.TryGetValue(key, out var type) && !VariableValues.SupportsExtenso(type))
                errors.Add("bodyHtml", $"{{{{{key} | extenso}}}} só vale para variáveis de Moeda, Número ou Data; mude o tipo de {key} ou tire o \"| extenso\".");
        }

        var byKey = variables.GroupBy(v => v.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var (key, value) in Placeholders.ExtractConditions(bodyHtml))
        {
            if (value is null || !byKey.TryGetValue(key, out var variable))
                continue;
            if (ConditionValueError(variable, value, $"{{{{#se {key} = {value}}}}}") is { } message)
                errors.Add("bodyHtml", message);
        }

        if (fillMode == FillMode.Guided)
            ValidateQuestions(questions ?? [], byKey, variables, errors);

        var fields = Placeholders.ExtractSignatureFields(bodyHtml);
        if (fields.Count > MaxSignatureFields)
            errors.Add("bodyHtml", $"Use no máximo {MaxSignatureFields} campos de assinatura.");
        if (roles is not null)
        {
            var known = roles.Select(r => Placeholders.NormalizeRole(r.Role)).ToHashSet(StringComparer.Ordinal);
            var unknown = fields.Where(f => !known.Contains(Placeholders.NormalizeRole(f)))
                .DistinctBy(Placeholders.NormalizeRole).ToList();
            if (unknown.Count > 0)
                errors.Add("bodyHtml", unknown.Count == 1
                    ? $"O campo {{{{assinatura {unknown[0]}}}}} não é de nenhum papel em “Signatários sugeridos”. Cadastre o papel “{unknown[0]}” ou corrija o nome."
                    : $"Os campos de assinatura de {string.Join(", ", unknown)} não são de nenhum papel em “Signatários sugeridos”. Cadastre esses papéis ou corrija os nomes.");
        }

        return errors;
    }

    /// <summary>
    /// Questionário guiado pronto para publicar: ao menos uma pergunta, toda pergunta com título e dados, cada variável
    /// em exatamente uma pergunta, e cada condição sobre uma variável de uma pergunta anterior, com resposta possível.
    /// </summary>
    private static void ValidateQuestions(IReadOnlyList<TemplateQuestion> questions, Dictionary<string, TemplateVariable> byKey,
        IReadOnlyList<TemplateVariable> variables, ValidationErrors errors)
    {
        if (questions.Count == 0)
        {
            errors.Add("questions", "O questionário guiado precisa de ao menos uma pergunta. Monte as perguntas ou volte para “Formulário”.");
            return;
        }

        var asked = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            var label = $"Pergunta {i + 1}";
            if (string.IsNullOrWhiteSpace(q.Title))
                errors.Add($"questions[{i}].title", "Escreva a pergunta.");
            if ((q.Keys ?? []).Count == 0)
                errors.Add($"questions[{i}].keys", "Escolha ao menos um dado para esta pergunta.");

            if (q.ShowIf is { } c)
            {
                if (!byKey.TryGetValue(c.Key, out var condVar))
                    errors.Add($"questions[{i}].showIf", $"{label}: a condição usa {c.Key}, que não está cadastrada.");
                else if (!asked.Contains(c.Key))
                    errors.Add($"questions[{i}].showIf", $"{label}: a condição precisa ser sobre um dado de uma pergunta anterior ({condVar.Label} vem depois).");
                else if (c.Answer is { } expected && ConditionValueError(condVar, expected, $"{label}") is { } message)
                    errors.Add($"questions[{i}].showIf", message);
            }

            foreach (var key in q.Keys ?? [])
            {
                if (!byKey.ContainsKey(key))
                    errors.Add($"questions[{i}].keys", $"{label}: a variável {key} não está cadastrada.");
                else if (!asked.Add(key))
                    errors.Add($"questions[{i}].keys", $"{label}: “{byKey[key].Label}” já está em outra pergunta.");
            }
        }

        var loose = variables.Where(v => !asked.Contains(v.Key)).Select(v => v.Label).ToList();
        if (loose.Count > 0)
            errors.Add("questions", loose.Count == 1
                ? $"“{loose[0]}” não está em nenhuma pergunta. Coloque em uma pergunta para ela ser preenchida."
                : $"Estes dados não estão em nenhuma pergunta: {string.Join(", ", loose.Select(l => $"“{l}”"))}. Coloque cada um em uma pergunta.");
    }

    /// <summary>A resposta esperada numa condição (do texto ou de uma pergunta) é possível para a variável?</summary>
    private static string? ConditionValueError(TemplateVariable variable, string expected, string where)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return $"{where}: falta a resposta depois do “=”.";
        return variable.Type switch
        {
            VariableType.YesNo when VariableValues.ParseYesNo(expected) is null
                => $"{where}: “{variable.Label}” é Sim/Não; use “Sim” ou “Não” na condição.",
            VariableType.Choice when VariableValues.MatchOption(variable, expected) is null
                => $"{where}: “{expected}” não é uma das opções de “{variable.Label}” ({string.Join(", ", variable.Options ?? [])}).",
            _ => null,
        };
    }

    private static string? OptionsError(IReadOnlyList<string>? options)
    {
        var list = options ?? [];
        if (list.Count < 2)
            return "Uma lista de opções precisa de ao menos duas opções.";
        if (list.Count > MaxOptions)
            return $"Use no máximo {MaxOptions} opções.";
        if (list.Any(o => string.IsNullOrWhiteSpace(o) || o.Trim().Length > OptionMaxLength))
            return $"Cada opção precisa ter de 1 a {OptionMaxLength} caracteres.";
        if (list.Select(VariableValues.Fold).Distinct().Count() != list.Count)
            return "Há opções repetidas.";
        return null;
    }
}
