namespace Contratos.Infrastructure.Persistence;

/// <summary>Termos de busca digitados pelo usuário, prontos para ILIKE.</summary>
internal static class SearchText
{
    /// <summary>"%termo%" sem acento e com os curingas do LIKE escapados.</summary>
    public static string Contains(string term) => $"%{EscapeLike(RemoveDiacritics(term))}%";

    /// <summary>"termo%" sem acento e com os curingas do LIKE escapados.</summary>
    public static string StartsWith(string term) => $"{EscapeLike(RemoveDiacritics(term))}%";

    public static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public static string RemoveDiacritics(string s)
    {
        var normalized = s.Normalize(System.Text.NormalizationForm.FormD);
        return new string(normalized.Where(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch)
            != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray()).Normalize(System.Text.NormalizationForm.FormC);
    }
}
