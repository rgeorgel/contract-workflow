using System.Text;
using Contratos.Application.Signatures;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Contratos.Infrastructure.Signatures;

/// <summary>
/// Acha as marcas de <see cref="SignatureMarkers"/> no texto do PDF (PdfPig) e devolve onde cada uma está, em
/// porcentagem da página, a partir do canto superior esquerdo. As coordenadas do PDF partem do canto inferior
/// esquerdo, daí o <c>altura − topo</c>.
/// </summary>
internal sealed class PdfSignatureFieldReader(ILogger<PdfSignatureFieldReader> logger) : ISignatureFieldReader
{
    public IReadOnlyList<SignatureFieldLocation> Read(byte[] pdf)
    {
        var fields = new List<SignatureFieldLocation>();
        try
        {
            using var document = PdfDocument.Open(pdf);
            foreach (var page in document.GetPages())
                fields.AddRange(Find(page));
        }
        catch (Exception e)
        {
            // Sem as posições o contrato sai do mesmo jeito (assinaturas na página de auditoria do provedor).
            logger.LogWarning(e, "Não foi possível ler os campos de assinatura do PDF");
            return [];
        }
        return fields;
    }

    private static IEnumerable<SignatureFieldLocation> Find(Page page)
    {
        var letters = page.Letters;
        if (letters.Count == 0 || page.Width <= 0 || page.Height <= 0)
            yield break;

        // Texto da página letra a letra, guardando de qual letra veio cada caractere.
        var text = new StringBuilder(letters.Count);
        var owner = new List<int>(letters.Count);
        for (var i = 0; i < letters.Count; i++)
        {
            foreach (var c in letters[i].Value)
            {
                text.Append(c);
                owner.Add(i);
            }
        }

        foreach (System.Text.RegularExpressions.Match m in SignatureMarkers.TokenPattern().Matches(text.ToString()))
        {
            string role;
            try { role = SignatureMarkers.Decode(m.Groups[1].Value); }
            catch (FormatException) { continue; }

            var first = letters[owner[m.Index]].BoundingBox;
            var x = Percent(first.Left / page.Width);
            var y = Percent((page.Height - first.Top) / page.Height);
            yield return new SignatureFieldLocation(role, page.Number, x, y);
        }
    }

    private static double Percent(double fraction) => Math.Round(Math.Clamp(fraction, 0, 1) * 100, 2);
}
