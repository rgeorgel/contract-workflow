using System.Globalization;
using System.Text;

namespace Contratos.Domain.Templates;

/// <summary>
/// Números, valores em reais e datas por extenso, como se escreve em contrato:
/// "mil e quinhentos reais", "um milhão de reais", "doze vírgula cinco", "1º de março de 2027".
/// </summary>
public static class Extenso
{
    /// <summary>Até 999 trilhões; acima disso o valor fica em algarismos.</summary>
    private const decimal Limit = 1_000_000_000_000_000m;

    private static readonly string[] Units =
    [
        "zero", "um", "dois", "três", "quatro", "cinco", "seis", "sete", "oito", "nove",
        "dez", "onze", "doze", "treze", "quatorze", "quinze", "dezesseis", "dezessete", "dezoito", "dezenove",
    ];

    private static readonly string[] Tens =
        ["", "", "vinte", "trinta", "quarenta", "cinquenta", "sessenta", "setenta", "oitenta", "noventa"];

    private static readonly string[] Hundreds =
        ["", "cento", "duzentos", "trezentos", "quatrocentos", "quinhentos", "seiscentos", "setecentos", "oitocentos", "novecentos"];

    /// <summary>Nome de cada grupo de três dígitos (singular, plural), do menor para o maior.</summary>
    private static readonly (string One, string Many)[] Scales =
        [("", ""), ("mil", "mil"), ("milhão", "milhões"), ("bilhão", "bilhões"), ("trilhão", "trilhões")];

    private static readonly string[] Months =
    [
        "janeiro", "fevereiro", "março", "abril", "maio", "junho",
        "julho", "agosto", "setembro", "outubro", "novembro", "dezembro",
    ];

    /// <summary>"mil e quinhentos reais e cinquenta centavos". Arredonda para centavos; null fora do limite.</summary>
    public static string? Reais(decimal value)
    {
        value = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(value) >= Limit)
            return null;

        var sign = value < 0 ? "menos " : "";
        value = Math.Abs(value);
        var reais = (long)decimal.Truncate(value);
        var centavos = (int)((value - reais) * 100);

        if (reais == 0 && centavos == 0)
            return "zero reais";

        var parts = new List<string>(2);
        if (reais > 0)
        {
            // "um milhão de reais", mas "um milhão e quinhentos mil reais".
            var de = reais % 1_000_000 == 0 ? "de " : "";
            parts.Add($"{Integer(reais)} {de}{(reais == 1 ? "real" : "reais")}");
        }
        if (centavos > 0)
            parts.Add($"{Integer(centavos)} {(centavos == 1 ? "centavo" : "centavos")}");

        return sign + string.Join(" e ", parts);
    }

    /// <summary>"doze", "dois vírgula cinco", "zero vírgula zero cinco". Até duas casas decimais; null fora do limite.</summary>
    public static string? Number(decimal value)
    {
        value = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(value) >= Limit)
            return null;

        var sign = value < 0 ? "menos " : "";
        value = Math.Abs(value);
        var integer = (long)decimal.Truncate(value);
        var text = sign + Integer(integer);

        // Casas decimais lidas como número, com os zeros à esquerda: 2,05 → "dois vírgula zero cinco".
        var decimals = (value - integer).ToString("0.##", CultureInfo.InvariantCulture);
        if (decimals.Length > 2)
        {
            var digits = decimals[2..];
            var zeros = digits.TakeWhile(c => c == '0').Count();
            var rest = digits[zeros..];
            var spoken = Enumerable.Repeat("zero", zeros).ToList();
            if (rest.Length > 0)
                spoken.Add(Integer(long.Parse(rest, CultureInfo.InvariantCulture)));
            text += " vírgula " + string.Join(" ", spoken);
        }
        return text;
    }

    /// <summary>"2 de dezembro de 2026"; o primeiro dia do mês é "1º".</summary>
    public static string Date(DateOnly date)
    {
        var day = date.Day == 1 ? "1º" : date.Day.ToString(CultureInfo.InvariantCulture);
        return $"{day} de {Months[date.Month - 1]} de {date.Year.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>Inteiro não negativo por extenso ("mil e cem", "um milhão, duzentos e trinta mil").</summary>
    public static string Integer(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        if (value == 0)
            return Units[0];

        // Grupos de três dígitos com valor, do maior para o menor: 1.250.000 → [(1, milhão), (250, mil)].
        var groups = new List<(int Value, int Scale)>();
        for (var scale = 0; value > 0; scale++, value /= 1000)
        {
            var group = (int)(value % 1000);
            if (group > 0)
                groups.Insert(0, (group, scale));
        }

        var text = new StringBuilder();
        for (var i = 0; i < groups.Count; i++)
        {
            var (group, scale) = groups[i];
            if (i > 0)
                text.Append(Separator(group, isLast: i == groups.Count - 1, afterThousand: groups[i - 1].Scale == 1));

            // "mil", não "um mil"; mas "um milhão".
            if (!(scale == 1 && group == 1))
                text.Append(UpTo999(group));
            if (scale > 0)
            {
                var (one, many) = Scales[scale];
                text.Append(scale == 1 && group == 1 ? "" : " ").Append(group == 1 ? one : many);
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// O "e" entra só antes do último grupo, quando ele é menor que cem ou uma centena redonda
    /// ("mil e cem", "dois mil e um", "um milhão e duzentos mil"); senão, espaço depois de "mil"
    /// ("mil cento e vinte") e vírgula depois de milhão ou maior ("um milhão, duzentos e cinquenta mil").
    /// </summary>
    private static string Separator(int group, bool isLast, bool afterThousand) =>
        isLast && (group < 100 || group % 100 == 0) ? " e "
        : afterThousand ? " "
        : ", ";

    private static string UpTo999(int n)
    {
        if (n == 100)
            return "cem";

        var parts = new List<string>(3);
        if (n >= 100)
            parts.Add(Hundreds[n / 100]);
        var rest = n % 100;
        if (rest >= 20)
        {
            parts.Add(Tens[rest / 10]);
            if (rest % 10 > 0)
                parts.Add(Units[rest % 10]);
        }
        else if (rest > 0)
            parts.Add(Units[rest]);
        return string.Join(" e ", parts);
    }
}
