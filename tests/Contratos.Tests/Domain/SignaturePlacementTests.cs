using Contratos.Application.Integrations;
using Contratos.Application.Signatures;
using Contratos.Application.Templates;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Security;
using Contratos.Infrastructure.Signatures;
using Microsoft.Extensions.Logging.Abstractions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Contratos.Tests.Domain;

/// <summary>Campos {{assinatura Papel}}: do texto do template até a posição de cada signatário no PDF.</summary>
public sealed class SignaturePlacementTests
{
    private static List<SignerRoleSuggestion> Roles(params (string Role, SignerAction Action)[] roles) =>
        roles.Select((r, i) => new SignerRoleSuggestion(r.Role, r.Action, i + 1)).ToList();

    [Fact]
    public void Finds_signature_fields_without_confusing_them_with_variables()
    {
        const string html = "<p>{{assinatura Locador}}</p><p>{{ Assinatura  Testemunha 1 }} {{assinatura}} {{assinatura | extenso}} {{assinatura.data}}</p>";

        Assert.Equal(["Locador", "Testemunha 1"], Placeholders.ExtractSignatureFields(html));
        // As variáveis continuam variáveis.
        Assert.Equal(["assinatura", "assinatura.data"], Placeholders.Extract(html));
    }

    [Theory]
    [InlineData("Locatário", "locatario")]
    [InlineData("  Testemunha   1 ", "testemunha 1")]
    [InlineData("FIADOR", "fiador")]
    [InlineData(null, "")]
    public void Compares_roles_without_accents_case_or_extra_spaces(string? role, string expected) =>
        Assert.Equal(expected, Placeholders.NormalizeRole(role));

    [Fact]
    public void Publishing_requires_each_signature_field_to_match_a_suggested_role()
    {
        var roles = Roles(("Locatário", SignerAction.Sign), ("Locador", SignerAction.Sign));

        Assert.True(TemplateValidator.ValidatePublish("<p>{{assinatura locatario}} {{assinatura LOCADOR}}</p>", [], roles).IsEmpty);

        var errors = TemplateValidator.ValidatePublish("<p>{{assinatura Fiador}} {{assinatura fiador}}</p>", [], roles).ToDictionary();
        var message = Assert.Single(errors["bodyHtml"]);
        Assert.Contains("{{assinatura Fiador}}", message);
        Assert.Contains("Cadastre o papel “Fiador”", message);
    }

    [Fact]
    public void Renders_a_blank_space_with_a_hidden_marker_and_a_label_for_the_screen()
    {
        var renderer = new DocumentRenderer(new TemplateHtmlSanitizer());
        var html = renderer.Render("Contrato", "<p>{{assinatura P&D}}</p>", [], new Dictionary<string, string>());

        Assert.DoesNotContain("{{assinatura", html);
        Assert.Contains($"<span class=\"sign-field__mark\">{SignatureMarkers.Token("P&D")}</span>", html);
        Assert.Contains("<span class=\"sign-field__label\">Assinatura: P&amp;D</span>", html);
        // No PDF (print) só fica o espaço; o rótulo é para a tela.
        Assert.Contains(".sign-field__label { display: none; }", html);
    }

    [Fact]
    public void Markers_round_trip_the_role_including_accents()
    {
        var token = SignatureMarkers.Token(" Locatário ");
        var match = SignatureMarkers.TokenPattern().Match($"texto {token} mais texto");

        Assert.True(match.Success);
        Assert.Equal("Locatário", SignatureMarkers.Decode(match.Groups[1].Value));
        Assert.Matches("^ctrsig[0-9a-f]+z$", token);
    }

    [Fact]
    public void Each_field_goes_to_the_signer_with_that_role_taking_turns_when_the_role_repeats()
    {
        var signers = new List<SignaturePlacement.Signer>
        {
            new("Locador", SignerAction.Sign),
            new("Locatário", SignerAction.Sign),
            new("locatario", SignerAction.Sign),
            new("Testemunha", SignerAction.SignAsWitness),
            new(null, SignerAction.Sign),
        };
        // Envelope: o Locador assina nos dois documentos; os dois Locatários se revezam.
        var fields = new List<SignatureFieldLocation>
        {
            new("Locador", 2, 10, 40), new("Locatário", 2, 10, 60), new("Locatário", 2, 50, 60),
            new("Locador", 4, 10, 30), new("LOCATARIO", 4, 10, 50), new("Locatário", 4, 50, 50),
            new("Fiador", 4, 10, 70),
        };

        var positions = SignaturePlacement.Assign(signers, fields, initialsOnEveryPage: false);

        Assert.Equal([new(PositionElement.Signature, 10, 40, 2), new(PositionElement.Signature, 10, 30, 4)], positions[0]);
        Assert.Equal([new(PositionElement.Signature, 10, 60, 2), new(PositionElement.Signature, 10, 50, 4)], positions[1]);
        Assert.Equal([new(PositionElement.Signature, 50, 60, 2), new(PositionElement.Signature, 50, 50, 4)], positions[2]);
        Assert.Empty(positions[3]); // testemunha sem campo
        Assert.Empty(positions[4]); // sem papel
    }

    [Fact]
    public void Initials_go_on_every_page_only_for_who_signs_side_by_side()
    {
        var signers = new List<SignaturePlacement.Signer>
        {
            new("Contratante", SignerAction.Sign),
            new("Testemunha", SignerAction.SignAsWitness),
            new("Contratado", SignerAction.Sign),
            new("Gestor", SignerAction.Approve),
        };

        var positions = SignaturePlacement.Assign(signers, [], initialsOnEveryPage: true);

        Assert.Equal([new(PositionElement.Initials, SignaturePlacement.InitialsRightX, SignaturePlacement.InitialsY, null)], positions[0]);
        Assert.Empty(positions[1]);
        Assert.Equal([new(PositionElement.Initials, SignaturePlacement.InitialsRightX - SignaturePlacement.InitialsSpacing, SignaturePlacement.InitialsY, null)], positions[2]);
        Assert.Empty(positions[3]);
    }

    [Fact]
    public void Many_initials_still_fit_in_the_footer()
    {
        var signers = Enumerable.Range(0, 20).Select(i => new SignaturePlacement.Signer($"Sócio {i}", SignerAction.Sign)).ToList();

        var xs = SignaturePlacement.Assign(signers, [], initialsOnEveryPage: true).Select(p => Assert.Single(p).X).ToList();

        Assert.Equal(SignaturePlacement.InitialsRightX, xs[0]);
        Assert.All(xs, x => Assert.InRange(x, SignaturePlacement.InitialsMinX, SignaturePlacement.InitialsRightX));
        Assert.Equal(xs.Count, xs.Distinct().Count());
    }

    [Fact]
    public void Autentique_gets_percentages_as_text_the_page_in_z_and_mode_all_for_every_page()
    {
        var signature = AutentiqueSignatureProvider.Position(new SignaturePosition(PositionElement.Signature, 9.59, 51.3, 3));
        Assert.Equal("""{"x":"9.59","y":"51.3","angle":0,"scale":1,"element":"SIGNATURE","z":3}""", signature.ToJsonString());

        var initials = AutentiqueSignatureProvider.Position(new SignaturePosition(PositionElement.Initials, 80, 92.5, null));
        Assert.Equal("""{"x":"80","y":"92.5","angle":0,"scale":1,"element":"SQUARE_INITIALS","mode":"ALL"}""", initials.ToJsonString());
    }

    [Fact]
    public void Reads_the_markers_from_a_real_pdf_with_page_and_top_left_position()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Primeira página, sem campos.", 11, new PdfPoint(57, 780), font);
        var second = builder.AddPage(PageSize.A4);
        second.AddText("Cláusula final.", 11, new PdfPoint(57, 500), font);
        second.AddText(SignatureMarkers.Token("Locador"), 1, new PdfPoint(57, 400), font);
        second.AddText(SignatureMarkers.Token("Testemunha 2"), 1, new PdfPoint(297.5, 200), font);
        var pdf = builder.Build();

        var fields = new PdfSignatureFieldReader(NullLogger<PdfSignatureFieldReader>.Instance).Read(pdf);

        Assert.Equal(2, fields.Count);
        Assert.Equal("Locador", fields[0].Role);
        Assert.Equal(2, fields[0].Page);
        Assert.InRange(fields[0].X, 9.5, 9.7);                       // 57 de 595 pontos
        Assert.InRange(fields[0].Y, 52.3, 52.6);                     // (842 − ~401) / 842
        Assert.Equal("Testemunha 2", fields[1].Role);
        Assert.InRange(fields[1].X, 49.9, 50.1);
        Assert.InRange(fields[1].Y, 76.0, 76.3);
    }

    [Fact]
    public void An_unreadable_pdf_just_has_no_fields()
    {
        var reader = new PdfSignatureFieldReader(NullLogger<PdfSignatureFieldReader>.Instance);
        Assert.Empty(reader.Read("%PDF-1.4\n%fake\n<p>nada</p>"u8.ToArray()));
    }

    [Fact]
    public void The_public_api_lists_each_role_with_a_field_once()
    {
        Assert.Equal(["Locador", "Locatário"],
            PublicMapper.SignatureFieldRoles("<p>{{assinatura Locador}} {{assinatura Locatário}} {{assinatura locatario}} {{assinatura LOCADOR}}</p>"));
    }
}
