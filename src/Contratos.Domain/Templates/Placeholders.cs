using System.Text;
using System.Text.RegularExpressions;

namespace Contratos.Domain.Templates;

public static partial class Placeholders
{
    /// <summary>
    /// <c>{{ contratante.nome }}</c> → chave "contratante.nome" (grupo 1). Aceita um filtro depois da barra,
    /// <c>{{ valor | extenso }}</c> (grupo 2), que muda só a forma de mostrar: a variável é a mesma.
    /// </summary>
    [GeneratedRegex(@"\{\{\s*([a-zA-Z][a-zA-Z0-9_]*(?:\.[a-zA-Z][a-zA-Z0-9_]*)*)\s*(?:\|\s*([a-zA-Z_]+)\s*)?\}\}")]
    public static partial Regex Pattern();

    /// <summary><c>{{valor | extenso}}</c>: número, moeda ou data por extenso.</summary>
    public const string ExtensoFilter = "extenso";

    /// <summary>Filtros conhecidos. Outro nome depois da barra é recusado ao publicar.</summary>
    public static IReadOnlySet<string> Filters { get; } = new HashSet<string>(StringComparer.Ordinal) { ExtensoFilter };

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_]*(\.[a-zA-Z][a-zA-Z0-9_]*)*$")]
    public static partial Regex KeyPattern();

    /// <summary>
    /// Abertura (<c>{{#se chave}}</c> ou <c>{{#se chave = valor}}</c>) ou fechamento (<c>{{/se}}</c>) de um trecho condicional.
    /// Quando a marca está sozinha num parágrafo (o editor visual faz isso), o parágrafo vai junto,
    /// para não sobrar um &lt;p&gt; vazio no documento.
    /// </summary>
    [GeneratedRegex(@"<p\b[^>]*>\s*(?:<br\s*/?>\s*)*" + Tag + @"(?:\s*<br\s*/?>)*\s*</p>|" + Tag, RegexOptions.IgnoreCase)]
    private static partial Regex ConditionalTag();

    // {{#se chave}}, {{#se chave = valor}} ou {{/se}}. O valor vai até o "}}" (sem chaves nem < >) e é aparado.
    private const string Tag = @"\{\{\s*(?:(?<open>#se)\s+(?<key>[a-zA-Z][a-zA-Z0-9_]*(?:\.[a-zA-Z][a-zA-Z0-9_]*)*)(?:\s*=\s*(?<value>[^{}<>]*?))?|(?<close>/se))\s*\}\}";

    /// <summary>Chaves usadas no texto, nas variáveis e nos <c>{{#se chave}}</c>, na ordem em que aparecem.</summary>
    public static IReadOnlyList<string> Extract(string html)
    {
        var keys = Pattern().Matches(html).Select(m => (m.Index, Key: m.Groups[1].Value))
            .Concat(ConditionalTag().Matches(html).Where(m => m.Groups["open"].Success).Select(m => (m.Index, Key: m.Groups["key"].Value)))
            .OrderBy(k => k.Index);
        return keys.Select(k => k.Key).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Pares (chave, filtro) usados com filtro no texto, sem repetição, na ordem em que aparecem.</summary>
    public static IReadOnlyList<(string Key, string Filter)> ExtractFilters(string html) =>
        Pattern().Matches(html).Where(m => m.Groups[2].Success)
            .Select(m => (m.Groups[1].Value, m.Groups[2].Value)).Distinct().ToList();

    public static string Replace(string html, Func<string, string> valueFor) =>
        Pattern().Replace(html, m => valueFor(m.Groups[1].Value));

    /// <summary>Como <see cref="Replace(string, Func{string, string})"/>, com o filtro (ou null) de cada ocorrência.</summary>
    public static string Replace(string html, Func<string, string?, string> valueFor) =>
        Pattern().Replace(html, m => valueFor(m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : null));

    /// <summary>
    /// Resolve os trechos <c>{{#se chave}} … {{/se}}</c> e <c>{{#se chave = valor}} … {{/se}}</c>: o conteúdo fica
    /// quando <paramref name="test"/> (chave, valor esperado ou null) diz que sim, e some (com as marcas) quando não.
    /// Aceita trechos dentro de trechos. Marcas sem par são descartadas; a publicação já recusa esse caso
    /// (<see cref="CheckConditionals"/>).
    /// </summary>
    public static string ApplyConditionals(string html, Func<string, string?, bool> test)
    {
        var output = new StringBuilder(html.Length);
        var visible = new Stack<bool>();
        var showing = true;
        var last = 0;
        foreach (Match m in ConditionalTag().Matches(html))
        {
            if (showing)
                output.Append(html, last, m.Index - last);
            last = m.Index + m.Length;

            if (m.Groups["open"].Success)
            {
                visible.Push(showing);
                showing = showing && test(m.Groups["key"].Value, ConditionValue(m));
            }
            else if (visible.Count > 0)
                showing = visible.Pop();
        }
        if (showing)
            output.Append(html, last, html.Length - last);
        return output.ToString();
    }

    /// <summary>Condições dos trechos <c>{{#se}}</c>: a chave e o valor esperado (null em <c>{{#se chave}}</c>), sem repetição.</summary>
    public static IReadOnlyList<(string Key, string? Value)> ExtractConditions(string html) =>
        ConditionalTag().Matches(html).Where(m => m.Groups["open"].Success)
            .Select(m => (m.Groups["key"].Value, ConditionValue(m))).Distinct().ToList();

    /// <summary>
    /// O valor de <c>{{#se chave = valor}}</c>, aparado; "" quando o "=" veio sem valor; null sem "=". O texto vem do
    /// HTML, então entidades (<c>&amp;amp;</c>, <c>&amp;nbsp;</c>) voltam a ser o caractere.
    /// </summary>
    private static string? ConditionValue(Match m) =>
        m.Groups["value"].Success ? System.Net.WebUtility.HtmlDecode(m.Groups["value"].Value).Replace('\u00a0', ' ').Trim() : null;

    /// <summary>
    /// <c>{{assinatura Locador}}</c>: lugar onde quem tem o papel "Locador" assina (grupo 1). Não é variável: no PDF
    /// vira um espaço em branco, e o provedor de assinatura põe a assinatura ali. O papel não pode começar com
    /// <c>|</c>, para <c>{{assinatura | extenso}}</c> continuar sendo uma variável chamada "assinatura".
    /// </summary>
    [GeneratedRegex(@"\{\{\s*assinatura\s+([^{}<>|\s][^{}<>]*?)\s*\}\}", RegexOptions.IgnoreCase)]
    public static partial Regex SignatureField();

    /// <summary>Papéis dos campos de assinatura, na ordem em que aparecem (com repetição).</summary>
    public static IReadOnlyList<string> ExtractSignatureFields(string html) =>
        SignatureField().Matches(html).Select(m => m.Groups[1].Value.Trim()).ToList();

    /// <summary>
    /// Papel para comparar: sem acento, sem diferença de maiúsculas e com espaços simples. "Testemunha  1" e
    /// "testemunha 1" são o mesmo papel, assim como "Usuário" e "usuario".
    /// </summary>
    public static string NormalizeRole(string? role)
    {
        var decomposed = (role ?? "").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var space = false;
        foreach (var c in decomposed)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
                sb.Append(' ');
            space = false;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>Mensagem de erro se algum <c>{{#se}}</c> ficou sem <c>{{/se}}</c> (ou o contrário); null se está tudo fechado.</summary>
    public static string? CheckConditionals(string html)
    {
        var open = new Stack<string>();
        foreach (Match m in ConditionalTag().Matches(html))
        {
            if (m.Groups["open"].Success)
                open.Push(m.Groups["key"].Value);
            else if (open.Count == 0)
                return "Há um {{/se}} sem o {{#se …}} correspondente.";
            else
                open.Pop();
        }
        return open.Count == 0 ? null : $"Feche o trecho {{{{#se {open.Peek()}}}}} com {{{{/se}}}}.";
    }
}
