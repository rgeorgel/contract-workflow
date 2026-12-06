using System.Globalization;
using System.Text;
using Contratos.Domain.Templates;

namespace Contratos.Domain.Contracts;

/// <summary>Tipo de um campo personalizado. Não muda depois de criado (os valores gravados seguem o tipo).</summary>
public enum ContractFieldType { Text, Number, Date, Choice }

/// <summary>
/// Campo personalizado da organização (centro de custo, filial, responsável comercial...). Vale para todos os contratos,
/// é preenchido a qualquer momento (antes ou depois do envio) e não entra no documento: serve para organizar e filtrar.
/// <see cref="Key"/> nasce do nome e não muda, para a API e os filtros salvos continuarem valendo depois de renomear.
/// </summary>
public sealed class ContractField
{
    public const int LabelMaxLength = 60;
    public const int KeyMaxLength = 40;
    public const int MaxPerOrganization = 20;
    public const int MaxOptions = 50;
    public const int OptionMaxLength = 80;
    public const int ValueMaxLength = 500;

    private ContractField() { } // EF Core

    public ContractField(Guid organizationId, string key, string label, ContractFieldType type, IReadOnlyList<string> options, int position)
    {
        Id = Guid.CreateVersion7();
        OrganizationId = organizationId;
        Key = key;
        Type = type;
        Position = position;
        CreatedAt = DateTimeOffset.UtcNow;
        Update(label, options);
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Key { get; private set; } = null!;
    public string Label { get; private set; } = null!;
    public ContractFieldType Type { get; private set; }
    /// <summary>Só no tipo <see cref="ContractFieldType.Choice"/>: as opções, na ordem.</summary>
    public List<string> Options { get; private set; } = [];
    public int Position { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Update(string label, IReadOnlyList<string> options)
    {
        Label = label.Trim();
        Options = Type == ContractFieldType.Choice ? options.Select(o => o.Trim()).ToList() : [];
    }

    public void MoveTo(int position) => Position = position;

    /// <summary>
    /// Erro, ou null se o valor serve para o campo. Vazio sempre serve (o campo fica sem valor).
    /// <paramref name="canonical"/> é como ele é gravado: número com ponto (1500.5), data AAAA-MM-DD e a opção com a
    /// grafia cadastrada. Assim o filtro compara valores iguais, não jeitos de escrever.
    /// </summary>
    public string? Validate(string? value, out string canonical)
    {
        canonical = value?.Trim() ?? "";
        if (canonical.Length == 0)
            return null;
        switch (Type)
        {
            case ContractFieldType.Text:
                return canonical.Length > ValueMaxLength ? $"Use no máximo {ValueMaxLength} caracteres." : null;
            case ContractFieldType.Number:
                if (!VariableValues.TryNumber(canonical, out var n))
                    return "Informe um número.";
                canonical = n.ToString("0.##########", CultureInfo.InvariantCulture);
                return null;
            case ContractFieldType.Date:
                if (!DateOnly.TryParseExact(canonical, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    && !DateOnly.TryParseExact(canonical, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                    return "Informe uma data (AAAA-MM-DD).";
                canonical = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return null;
            case ContractFieldType.Choice:
                var folded = ContractTags.Comparable(canonical);
                var option = Options.FirstOrDefault(o => ContractTags.Comparable(o) == folded);
                if (option is null)
                    return $"Escolha uma das opções: {string.Join(", ", Options)}.";
                canonical = option;
                return null;
            default:
                return null;
        }
    }

    /// <summary>"Centro de custo" → "centro_de_custo". Só letras sem acento, números e "_", começando por letra.</summary>
    public static string KeyFrom(string label)
    {
        var sb = new StringBuilder();
        foreach (var ch in ContractTags.Comparable(label))
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
                sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '_')
                sb.Append('_');
        }
        var key = sb.ToString().Trim('_');
        if (key.Length == 0 || !char.IsAsciiLetter(key[0]))
            key = "campo_" + key;
        return key.Length > KeyMaxLength - 3 ? key[..(KeyMaxLength - 3)].TrimEnd('_') : key;
    }
}

/// <summary>
/// Etiquetas livres dos contratos ("urgente", "Cliente X", "Unidade Centro"). Não têm cadastro: a lista da organização
/// é a de todas as etiquetas em uso. A mesma etiqueta escrita de outro jeito ("urgente", "Urgente", "URGENTE") vira a
/// grafia que já existe, para o filtro não se dividir em três.
/// </summary>
public static class ContractTags
{
    public const int MaxLength = 40;
    public const int MaxPerContract = 20;

    /// <summary>Espaços simples nas pontas e no meio; null se ficou vazia.</summary>
    public static string? Clean(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;
        var clean = string.Join(' ', tag.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? null : clean;
    }

    /// <summary>Para comparar: sem acento, minúsculas e espaços simples.</summary>
    public static string Comparable(string text)
    {
        var decomposed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return new string(decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }
}
