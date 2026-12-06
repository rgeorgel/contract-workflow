using Contratos.Application.Contracts;
using Contratos.Application.Templates;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Security;

namespace Contratos.Tests.Domain;

public sealed class QuestionnaireTests
{
    private static readonly TemplateVariable[] Vars =
    [
        new("tem_fiador", "Tem fiador?", VariableType.YesNo, true),
        new("fiador.nome", "Nome do fiador", VariableType.Text, true),
        new("fiador.tem_imovel", "O fiador tem imóvel?", VariableType.YesNo, true),
        new("fiador.matricula", "Matrícula do imóvel do fiador", VariableType.Text, true),
        new("pagamento", "Forma de pagamento", VariableType.Choice, true, ["À vista", "Parcelado"]),
        new("parcelas", "Número de parcelas", VariableType.Number, true),
    ];

    private static readonly TemplateQuestion[] Questions =
    [
        new("q1", "Tem fiador?", null, ["tem_fiador"]),
        new("q2", "Dados do fiador", "Quem garante o contrato.", ["fiador.nome", "fiador.tem_imovel"], new("tem_fiador")),
        new("q3", "Imóvel do fiador", null, ["fiador.matricula"], new("fiador.tem_imovel", "Sim")),
        new("q4", "Como vai ser o pagamento?", null, ["pagamento"]),
        new("q5", "Em quantas parcelas?", null, ["parcelas"], new("pagamento", "parcelado")),
    ];

    private static Dictionary<string, string> Values(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    [Fact]
    public void Questions_follow_the_answers_and_hide_their_whole_branch()
    {
        var q = new Questionnaire(Questions);

        Assert.Equal(["q1", "q4"], q.Visible(Vars, Values()).Select(x => x.Id));
        Assert.Equal(["q1", "q2", "q3", "q4", "q5"], q.Visible(Vars,
            Values(("tem_fiador", "Sim"), ("fiador.tem_imovel", "sim"), ("pagamento", "Parcelado"))).Select(x => x.Id));

        // "Tem fiador?" virou Não: "Imóvel do fiador" some junto com "Dados do fiador", mesmo com a resposta antiga.
        Assert.Equal(["q1", "q4"], q.Visible(Vars,
            Values(("tem_fiador", "Não"), ("fiador.tem_imovel", "Sim"), ("pagamento", "À vista"))).Select(x => x.Id));
    }

    [Fact]
    public void Saving_keeps_only_the_answers_of_visible_questions_in_the_standard_spelling()
    {
        var q = new Questionnaire(Questions);
        var clean = ContractValidator.CleanValues(
            Values(("tem_fiador", "nao"), ("fiador.nome", "Rui"), ("pagamento", " a vista "), ("parcelas", "3"), ("outra", "x")),
            Vars, q);

        Assert.Equal(Values(("tem_fiador", "Não"), ("pagamento", "À vista")), clean);
    }

    [Fact]
    public void Hidden_required_variables_are_not_required_to_send()
    {
        var q = new Questionnaire(Questions);
        var errors = ContractValidator.ValidateDraft(
            new UpdateContractRequest("Locação", Values(("tem_fiador", "Não"), ("parcelas", "muitas")), null, null, null),
            Vars, new DateOnly(2026, 1, 1), q);
        // "parcelas" está numa pergunta escondida: o valor inválido dela não importa.
        Assert.True(errors.IsEmpty);

        var invalid = ContractValidator.ValidateDraft(
            new UpdateContractRequest("Locação", Values(("tem_fiador", "talvez"), ("pagamento", "Boleto")), null, null, null),
            Vars, new DateOnly(2026, 1, 1), q).ToDictionary();
        Assert.Contains("Sim ou Não", Assert.Single(invalid["variableValues.tem_fiador"]));
        Assert.Contains("À vista, Parcelado", Assert.Single(invalid["variableValues.pagamento"]));
    }

    [Theory]
    [InlineData("Sim", "<p>A</p><p>F</p>")]
    [InlineData("Não", "<p>A</p><p>N</p>")]
    [InlineData("", "<p>A</p>")]
    public void Yes_no_conditionals_test_the_answer_not_just_that_it_was_filled(string answer, string expected)
    {
        var body = "<p>A</p>{{#se tem_fiador}}<p>F</p>{{/se}}{{#se tem_fiador = não}}<p>N</p>{{/se}}";
        var html = new DocumentRenderer(new TemplateHtmlSanitizer())
            .Render("t", body, Vars, Values(("tem_fiador", answer)));
        Assert.Contains(expected, html.Replace("\n", ""));
    }

    [Fact]
    public void Choice_conditionals_compare_without_case_or_accents()
    {
        var body = "{{#se pagamento = À VISTA}}<p>avista</p>{{/se}}{{#se pagamento = Parcelado}}<p>{{parcelas}}x</p>{{/se}}";
        var renderer = new DocumentRenderer(new TemplateHtmlSanitizer());
        Assert.Contains("<p>avista</p>", renderer.Render("t", body, Vars, Values(("pagamento", "À vista"))));
        var parcelado = renderer.Render("t", body, Vars, Values(("pagamento", "Parcelado"), ("parcelas", "3")));
        Assert.Contains("<p>3x</p>", parcelado);
        Assert.DoesNotContain("avista", parcelado);
    }

    [Fact]
    public void Publishing_a_guided_template_checks_questions_and_conditions()
    {
        const string body = "<p>{{tem_fiador}} {{fiador.nome}} {{fiador.tem_imovel}} {{fiador.matricula}} {{pagamento}} {{parcelas}}</p>";
        Assert.True(TemplateValidator.ValidatePublish(body, Vars, null, FillMode.Guided, Questions).IsEmpty);

        var empty = TemplateValidator.ValidatePublish(body, Vars, null, FillMode.Guided, []).ToDictionary();
        Assert.Contains("ao menos uma pergunta", Assert.Single(empty["questions"]));

        // Sem as perguntas 3 e 5: os dados delas ficam soltos.
        var loose = TemplateValidator.ValidatePublish(body, Vars, null, FillMode.Guided, [Questions[0], Questions[1], Questions[3]]).ToDictionary();
        Assert.Contains("“Matrícula do imóvel do fiador”, “Número de parcelas”", Assert.Single(loose["questions"]));

        // Condição sobre uma pergunta que vem depois, resposta que não é opção e variável em duas perguntas.
        TemplateQuestion[] wrong =
        [
            new("q1", "Tem fiador?", null, ["tem_fiador"], new("pagamento", "À vista")),
            new("q2", "Fiador", null, ["fiador.nome", "fiador.tem_imovel", "fiador.matricula"], new("tem_fiador", "Talvez")),
            new("q3", "Pagamento", null, ["pagamento", "parcelas"], new("tem_fiador", "Sim")),
            new("q4", "De novo", null, ["parcelas"], new("pagamento", "Boleto")),
        ];
        var errors = TemplateValidator.ValidatePublish(body, Vars, null, FillMode.Guided, wrong).ToDictionary();
        Assert.Contains("pergunta anterior", Assert.Single(errors["questions[0].showIf"]));
        Assert.Contains("“Sim” ou “Não”", Assert.Single(errors["questions[1].showIf"]));
        Assert.Contains("não é uma das opções", Assert.Single(errors["questions[3].showIf"]));
        Assert.Contains("já está em outra pergunta", Assert.Single(errors["questions[3].keys"]));

        // No modo formulário as perguntas guardadas não são conferidas.
        Assert.True(TemplateValidator.ValidatePublish(body, Vars, null, FillMode.Form, wrong).IsEmpty);
    }

    [Fact]
    public void Conditions_in_the_text_must_use_possible_answers()
    {
        var errors = TemplateValidator.ValidatePublish(
            "<p>{{#se pagamento = Boleto}}x{{/se}}{{#se tem_fiador = talvez}}y{{/se}}{{#se parcelas = }}z{{/se}}</p>", Vars).ToDictionary();
        var messages = errors["bodyHtml"];
        Assert.Contains(messages, m => m.Contains("“Boleto” não é uma das opções"));
        Assert.Contains(messages, m => m.Contains("use “Sim” ou “Não”"));
        Assert.Contains(messages, m => m.Contains("falta a resposta"));
    }

    [Fact]
    public void Choice_variables_need_distinct_options()
    {
        var errors = TemplateValidator.ValidateSave(new SaveTemplateRequest("T", null, "", [
            new("a", "A", VariableType.Choice, false, ["Só uma"]),
            new("b", "B", VariableType.Choice, false, ["Sim", "sim"]),
            new("c", "C", VariableType.Choice, false, ["X", "Y"]),
        ], [])).ToDictionary();
        Assert.Contains("ao menos duas", Assert.Single(errors["variables[0].options"]));
        Assert.Contains("repetidas", Assert.Single(errors["variables[1].options"]));
        Assert.False(errors.ContainsKey("variables[2].options"));
    }

    [Fact]
    public void Envelope_asks_each_variable_once_and_keeps_form_documents_as_other_data()
    {
        var guided = new TemplateVersion(Guid.NewGuid(), 1, Guid.NewGuid());
        guided.Update("<p/>", Vars, [], fillMode: FillMode.Guided, questions: Questions);
        var form = new TemplateVersion(Guid.NewGuid(), 1, Guid.NewGuid());
        form.Update("<p/>", [new("tem_fiador", "Tem fiador?", VariableType.YesNo, true), new("lgpd.aceite", "Aceite", VariableType.Text, true)], []);

        Assert.Null(Envelope.Questionnaire([form]));

        var merged = Envelope.Questionnaire([guided, form])!;
        Assert.Equal(["1:q1", "1:q2", "1:q3", "1:q4", "1:q5", "2:outros"], merged.Questions.Select(q => q.Id));
        Assert.Equal(["lgpd.aceite"], merged.Questions[^1].Keys);
        Assert.Equal(Envelope.OtherDataTitle, merged.Questions[^1].Title);

        // Documento do formulário primeiro: o dado em comum é perguntado ali, e a pergunta do guiado fica sem ele.
        var reversed = Envelope.Questionnaire([form, guided])!;
        Assert.Equal(["tem_fiador", "lgpd.aceite"], reversed.Questions[0].Keys);
        Assert.DoesNotContain(reversed.Questions, q => q.Id == "2:q1");
    }
}
