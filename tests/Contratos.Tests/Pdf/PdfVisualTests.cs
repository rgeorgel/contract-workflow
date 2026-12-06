using Contratos.Application.Templates;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Security;

namespace Contratos.Tests.Pdf;

/// <summary>
/// Testes visuais do PDF: cada caso vira PDF no Gotenberg, cada página vira imagem e é comparada com a imagem de
/// referência em <c>Pdf/Snapshots/&lt;caso&gt;/</c>. Pega o que os outros testes não veem: CSS da página, o
/// renderizador, a sanitização ou o Gotenberg mudando a cara do contrato.
///
/// Mudou de propósito (texto de um modelo, CSS do documento)? Gere as referências de novo e confira as imagens no
/// diff do commit:  <c>PDF_SNAPSHOTS=update dotnet test --filter PdfVisualTests</c>.
/// Quando falha, a página gerada e a diferença (em vermelho) ficam em <c>TestResults/pdf-visual/&lt;caso&gt;/</c>.
/// </summary>
[Trait("Category", "PdfVisual")]
public sealed class PdfVisualTests(PdfRenderingFixture pdf) : IClassFixture<PdfRenderingFixture>
{
    /// <summary>Um pixel só conta como diferente se mudar mais que isto (0–255): ignora variação de antisserrilhado.</summary>
    private const int PixelTolerance = 16;
    /// <summary>Quantos pixels diferentes uma página aceita. O render é determinístico, então fica bem baixo.</summary>
    private const int MaxDifferentPixels = 20;

    private static readonly bool Update =
        string.Equals(Environment.GetEnvironmentVariable("PDF_SNAPSHOTS"), "update", StringComparison.OrdinalIgnoreCase);

    private static readonly string SnapshotsRoot = Path.Combine(PdfRenderingFixture.SourceDirectory(), "Snapshots");
    private static readonly string ResultsRoot = Path.GetFullPath(
        Path.Combine(PdfRenderingFixture.SourceDirectory(), "..", "..", "..", "TestResults", "pdf-visual"));

    private static readonly DocumentRenderer Renderer = new(new TemplateHtmlSanitizer());

    // ---------- Casos ----------

    /// <summary>Data fixa no lugar da de hoje (a do exemplo padrão), para a imagem não mudar a cada dia.</summary>
    private static string SampleValue(TemplateVariable v) =>
        v.Type == VariableType.Date ? "2026-03-15" : VariableValues.Sample(v);

    private static Dictionary<string, string> SampleValues(IEnumerable<TemplateVariable> variables) =>
        variables.DistinctBy(v => v.Key).ToDictionary(v => v.Key, SampleValue, StringComparer.Ordinal);

    private static readonly Dictionary<string, Func<string>> Cases = BuildCases();

    private static Dictionary<string, Func<string>> BuildCases()
    {
        var cases = new Dictionary<string, Func<string>>(StringComparer.Ordinal);

        // Todo modelo da galeria, preenchido com os valores de exemplo (Sim nas perguntas, então os trechos opcionais aparecem).
        foreach (var s in TemplateStarters.All)
            cases[$"modelo-{s.Id}"] = () => Renderer.Render(s.Name, s.BodyHtml, s.Variables, SampleValues(s.Variables));

        // Nada preenchido: cada variável aparece como [rótulo] destacado.
        var first = TemplateStarters.All[0];
        cases["sem-dados"] = () => Renderer.Render(first.Name, first.BodyHtml, first.Variables, new Dictionary<string, string>());

        // Envelope: dois documentos no mesmo PDF, o segundo começando numa página nova.
        var (a, b) = (TemplateStarters.All[0], TemplateStarters.All[1]);
        cases["envelope"] = () =>
        {
            var variables = a.Variables.Concat(b.Variables).DistinctBy(v => v.Key).ToList();
            return Renderer.Render($"{a.Name} + {b.Name}", [a.BodyHtml, b.BodyHtml], variables, SampleValues(variables));
        };

        cases["elementos"] = () => Renderer.Render("Elementos", ElementsBody, ElementsVariables, ElementsValues);
        return cases;
    }

    /// <summary>O que o editor permite num template, num documento só: títulos, listas, tabela, formatação e assinaturas.</summary>
    private const string ElementsBody = """
        <h1>Documento com todos os elementos</h1>
        <h2>1. Texto e formatação</h2>
        <p>Parágrafo justificado com <strong>negrito</strong>, <em>itálico</em>, <u>sublinhado</u> e acentos: ação, coração,
        pão, órgão, ênfase, à vista. Contratante: {{contratante.nome}}, CPF {{contratante.cpf}}.</p>
        <p>Valor de {{valor}} ({{valor | extenso}}), em {{parcelas}} parcelas, a partir de {{inicio}}.</p>
        <p>Endereço informado em várias linhas:<br>{{endereco}}</p>
        <p>Referência longa sem espaços: {{referencia}}</p>
        <h3>1.1. Subtítulo</h3>
        <ul><li>Item de lista com marcador</li><li>Outro item, com texto bem mais comprido para quebrar a linha e mostrar o recuo da segunda linha do item</li></ul>
        <ol><li>Primeiro passo</li><li>Segundo passo</li></ol>
        <blockquote>Citação destacada de uma cláusula.</blockquote>
        <h2>2. Tabela</h2>
        <table>
          <thead><tr><th>Parcela</th><th>Vencimento</th><th>Valor</th></tr></thead>
          <tbody>
            <tr><td>1</td><td>15/03/2026</td><td>R$ 500,00</td></tr>
            <tr><td>2</td><td>15/04/2026</td><td>R$ 500,00</td></tr>
            <tr><td>3</td><td>15/05/2026 — com observação longa que quebra em mais de uma linha dentro da célula</td><td>R$ 500,00</td></tr>
          </tbody>
        </table>
        {{#se testemunhas}}<p>Trecho condicional: aparece porque a resposta foi Sim.</p>{{/se}}
        <h2>3. Assinaturas</h2>
        <p>{{assinatura Contratante}}</p>
        <p>{{assinatura Contratada}} {{assinatura Testemunha}}</p>
        """;

    private static readonly TemplateVariable[] ElementsVariables =
    [
        new("contratante.nome", "Nome do contratante", VariableType.Text, true),
        new("contratante.cpf", "CPF do contratante", VariableType.CpfCnpj, true),
        new("valor", "Valor total", VariableType.Money, true),
        new("parcelas", "Número de parcelas", VariableType.Number, true),
        new("inicio", "Início", VariableType.Date, true),
        new("endereco", "Endereço", VariableType.Text, true),
        new("referencia", "Referência", VariableType.Text, true),
        new("testemunhas", "Tem testemunhas?", VariableType.YesNo, false),
    ];

    private static readonly Dictionary<string, string> ElementsValues = new(StringComparer.Ordinal)
    {
        ["contratante.nome"] = "Maria Aparecida dos Santos Oliveira",
        ["contratante.cpf"] = "52998224725",
        ["valor"] = "1500.00",
        ["parcelas"] = "3",
        ["inicio"] = "2026-03-15",
        ["endereco"] = "Rua das Flores, 123, apto. 45\nJardim Primavera\nSão Paulo – SP, 01234-567",
        ["referencia"] = "PEDIDO-2026-000123-ABCDEFGHIJKLMNOPQRSTUVWXYZ-0123456789-ABCDEFGHIJKLMNOPQRSTUVWXYZ-0123456789",
        ["testemunhas"] = VariableValues.Yes,
    };

    public static TheoryData<string> CaseNames => [.. Cases.Keys.Order(StringComparer.Ordinal)];

    // ---------- Testes ----------

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Pdf_pages_match_the_reference_images(string name)
    {
        var pages = await pdf.RenderPagesAsync(Cases[name]());
        var expectedDir = Path.Combine(SnapshotsRoot, name);
        var resultsDir = Path.Combine(ResultsRoot, name);
        if (Directory.Exists(resultsDir))
            Directory.Delete(resultsDir, recursive: true);

        if (Update)
        {
            if (Directory.Exists(expectedDir))
                Directory.Delete(expectedDir, recursive: true);
            Directory.CreateDirectory(expectedDir);
            for (var i = 0; i < pages.Count; i++)
                await File.WriteAllBytesAsync(Path.Combine(expectedDir, PageFile(i)), pages[i].ToPng());
            return;
        }

        if (!Directory.Exists(expectedDir))
        {
            await SaveActualAsync(resultsDir, pages);
            Assert.Fail($"Caso \"{name}\" sem imagem de referência. Confira as páginas em {resultsDir} e gere as "
                + "referências com: PDF_SNAPSHOTS=update dotnet test --filter PdfVisualTests");
        }

        var expected = Directory.GetFiles(expectedDir, "page-*.png")
            .OrderBy(f => int.Parse(Path.GetFileNameWithoutExtension(f)["page-".Length..]))
            .Select(f => GrayImage.FromPng(File.ReadAllBytes(f)))
            .ToList();

        var problems = new List<string>();
        if (expected.Count != pages.Count)
            problems.Add($"o PDF tem {pages.Count} página(s) e a referência tem {expected.Count}");

        for (var i = 0; i < Math.Min(expected.Count, pages.Count); i++)
        {
            var (e, a) = (expected[i], pages[i]);
            if (e.Width != a.Width || e.Height != a.Height)
            {
                problems.Add($"página {i + 1}: tamanho {a.Width}×{a.Height}, a referência tem {e.Width}×{e.Height}");
                await WriteDiffAsync(resultsDir, i, e, a);
                continue;
            }
            var different = 0;
            for (var p = 0; p < e.Pixels.Length; p++)
                if (Differs(e.Pixels[p], a.Pixels[p]))
                    different++;
            if (different > MaxDifferentPixels)
            {
                problems.Add($"página {i + 1}: {different} pixels diferentes ({100.0 * different / e.Pixels.Length:0.###}% da página)");
                await WriteDiffAsync(resultsDir, i, e, a);
            }
        }

        if (problems.Count > 0)
        {
            await SaveActualAsync(resultsDir, pages);
            Assert.Fail($"O PDF de \"{name}\" mudou: {string.Join("; ", problems)}.\n"
                + $"Páginas geradas e diferenças (em vermelho) em {resultsDir}.\n"
                + "Se a mudança é intencional, gere as referências de novo: PDF_SNAPSHOTS=update dotnet test --filter PdfVisualTests");
        }
    }

    [Fact]
    public void Every_reference_folder_belongs_to_a_case()
    {
        if (!Directory.Exists(SnapshotsRoot))
            return;
        var orphans = Directory.GetDirectories(SnapshotsRoot).Select(Path.GetFileName)
            .Where(d => !Cases.ContainsKey(d!)).ToList();
        if (Update)
        {
            foreach (var orphan in orphans)
                Directory.Delete(Path.Combine(SnapshotsRoot, orphan!), recursive: true);
            return;
        }
        Assert.True(orphans.Count == 0,
            $"Imagens de referência sem caso (modelo removido ou renomeado?): {string.Join(", ", orphans)}. "
            + "Apague as pastas ou rode PDF_SNAPSHOTS=update dotnet test --filter PdfVisualTests");
    }

    private static bool Differs(byte expected, byte actual) => Math.Abs(expected - actual) > PixelTolerance;

    private static string PageFile(int index) => $"page-{index + 1}.png";

    private static async Task SaveActualAsync(string dir, IReadOnlyList<GrayImage> pages)
    {
        Directory.CreateDirectory(dir);
        for (var i = 0; i < pages.Count; i++)
            await File.WriteAllBytesAsync(Path.Combine(dir, $"actual-{PageFile(i)}"), pages[i].ToPng());
    }

    private static async Task WriteDiffAsync(string dir, int index, GrayImage expected, GrayImage actual)
    {
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, $"diff-{PageFile(index)}"), GrayImage.DiffPng(expected, actual, Differs));
    }
}
