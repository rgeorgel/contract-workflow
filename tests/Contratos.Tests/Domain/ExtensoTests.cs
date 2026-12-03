using Contratos.Application.Templates;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Security;

namespace Contratos.Tests.Domain;

public sealed class ExtensoTests
{
    [Theory]
    [InlineData(0, "zero")]
    [InlineData(1, "um")]
    [InlineData(14, "quatorze")]
    [InlineData(21, "vinte e um")]
    [InlineData(100, "cem")]
    [InlineData(101, "cento e um")]
    [InlineData(110, "cento e dez")]
    [InlineData(999, "novecentos e noventa e nove")]
    [InlineData(1000, "mil")]
    [InlineData(1001, "mil e um")]
    [InlineData(1100, "mil e cem")]
    [InlineData(1120, "mil cento e vinte")]
    [InlineData(1500, "mil e quinhentos")]
    [InlineData(2001, "dois mil e um")]
    [InlineData(21000, "vinte e um mil")]
    [InlineData(100_000, "cem mil")]
    [InlineData(101_000, "cento e um mil")]
    [InlineData(1_000_000, "um milhão")]
    [InlineData(1_000_001, "um milhão e um")]
    [InlineData(1_200_000, "um milhão e duzentos mil")]
    [InlineData(1_250_000, "um milhão, duzentos e cinquenta mil")]
    [InlineData(1_234_567, "um milhão, duzentos e trinta e quatro mil quinhentos e sessenta e sete")]
    [InlineData(2_000_000_000, "dois bilhões")]
    public void Integers_in_words(long value, string expected) =>
        Assert.Equal(expected, Extenso.Integer(value));

    [Theory]
    [InlineData("0", "zero reais")]
    [InlineData("1", "um real")]
    [InlineData("2", "dois reais")]
    [InlineData("0.01", "um centavo")]
    [InlineData("0.99", "noventa e nove centavos")]
    [InlineData("1.01", "um real e um centavo")]
    [InlineData("1500", "mil e quinhentos reais")]
    [InlineData("1500.50", "mil e quinhentos reais e cinquenta centavos")]
    [InlineData("1000000", "um milhão de reais")]
    [InlineData("2000000", "dois milhões de reais")]
    [InlineData("1500000", "um milhão e quinhentos mil reais")]
    [InlineData("1250000.50", "um milhão, duzentos e cinquenta mil reais e cinquenta centavos")]
    [InlineData("10.005", "dez reais e um centavo")]
    [InlineData("-50", "menos cinquenta reais")]
    public void Money_in_words(string value, string expected) =>
        Assert.Equal(expected, Extenso.Reais(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("12", "doze")]
    [InlineData("2.5", "dois vírgula cinco")]
    [InlineData("0.75", "zero vírgula setenta e cinco")]
    [InlineData("12.05", "doze vírgula zero cinco")]
    [InlineData("3.50", "três vírgula cinco")]
    public void Numbers_in_words(string value, string expected) =>
        Assert.Equal(expected, Extenso.Number(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Values_too_large_have_no_words() =>
        Assert.Null(Extenso.Reais(1_000_000_000_000_000m));

    [Theory]
    [InlineData(VariableType.Money, "1.500,00", "mil e quinhentos reais")]
    [InlineData(VariableType.Number, "12,5", "doze vírgula cinco")]
    [InlineData(VariableType.Date, "2026-12-02", "2 de dezembro de 2026")]
    [InlineData(VariableType.Date, "2027-03-01", "1º de março de 2027")]
    // Valor que não dá para ler fica como o formato normal (ou como digitado).
    [InlineData(VariableType.Money, "abc", "abc")]
    [InlineData(VariableType.Text, "1500", "1500")]
    public void Format_with_the_extenso_filter(VariableType type, string raw, string expected) =>
        Assert.Equal(expected, VariableValues.Format(type, raw, Placeholders.ExtensoFilter));

    [Fact]
    public void The_filter_does_not_create_another_variable()
    {
        Assert.Equal(["valor"], Placeholders.Extract("<p>{{valor}} ({{ valor | extenso }})</p>"));
        Assert.Equal([("valor", "extenso")], Placeholders.ExtractFilters("<p>{{valor}} ({{valor|extenso}}) {{valor | extenso}}</p>"));
    }

    [Fact]
    public void Renderer_writes_the_value_and_its_words()
    {
        var renderer = new DocumentRenderer(new TemplateHtmlSanitizer());
        TemplateVariable[] vars =
        [
            new("valor", "Valor", VariableType.Money, true),
            new("inicio", "Início", VariableType.Date, false),
        ];
        const string body = "<p>Pagará {{valor}} ({{valor | extenso}}) a partir de {{inicio | extenso}}.</p>";

        var html = renderer.Render("T", body, vars, new Dictionary<string, string> { ["valor"] = "1500", ["inicio"] = "2026-12-02" });
        Assert.Contains("1.500,00 (mil e quinhentos reais) a partir de 2 de dezembro de 2026.</p>", html);

        var missing = renderer.Render("T", body, vars, new Dictionary<string, string>());
        Assert.Contains("[Valor (por extenso)]", missing);
    }

    [Fact]
    public void Publishing_refuses_extenso_on_text_and_unknown_filters()
    {
        TemplateVariable[] vars =
        [
            new("nome", "Nome", VariableType.Text, true),
            new("valor", "Valor", VariableType.Money, true),
        ];

        Assert.True(TemplateValidator.ValidatePublish("<p>{{valor | extenso}}</p>", vars).IsEmpty);

        var text = TemplateValidator.ValidatePublish("<p>{{nome | extenso}}</p>", vars).ToDictionary();
        Assert.Contains("Moeda, Número ou Data", Assert.Single(text["bodyHtml"]));

        var unknown = TemplateValidator.ValidatePublish("<p>{{valor | maiusculas}}</p>", vars).ToDictionary();
        Assert.Contains("\"maiusculas\" não existe", Assert.Single(unknown["bodyHtml"]));
    }
}
