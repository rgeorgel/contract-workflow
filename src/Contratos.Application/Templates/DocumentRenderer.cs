using System.Net;
using Contratos.Application.Common;
using Contratos.Application.Signatures;
using Contratos.Domain.Templates;

namespace Contratos.Application.Templates;

/// <summary>Monta o HTML final do contrato: corpo do template + valores, dentro de uma página A4.</summary>
public sealed class DocumentRenderer(IHtmlSanitizer sanitizer)
{
    /// <param name="values">Valores por chave; o que faltar aparece destacado como <c>[rótulo]</c>.</param>
    public string Render(string title, string bodyHtml, IReadOnlyList<TemplateVariable> variables,
        IReadOnlyDictionary<string, string> values) =>
        Page(title, Fill(bodyHtml, variables, values));

    /// <summary>
    /// Envelope: vários documentos num HTML só (e num PDF só), cada um começando numa página nova.
    /// <paramref name="variables"/> são as do envelope inteiro (ver <see cref="Envelope.Variables"/>).
    /// </summary>
    public string Render(string title, IReadOnlyList<string> bodies, IReadOnlyList<TemplateVariable> variables,
        IReadOnlyDictionary<string, string> values) =>
        bodies.Count == 1
            ? Render(title, bodies[0], variables, values)
            : Page(title, string.Concat(bodies.Select(b => $"<section class=\"doc\">{Fill(b, variables, values)}</section>")));

    private string Fill(string bodyHtml, IReadOnlyList<TemplateVariable> variables, IReadOnlyDictionary<string, string> values)
    {
        var byKey = new Dictionary<string, TemplateVariable>(StringComparer.Ordinal);
        foreach (var v in variables)
            byKey.TryAdd(v.Key, v);
        // {{#se chave}} … {{/se}} aparece com a variável preenchida (num Sim/Não, com Sim);
        // {{#se chave = valor}} … {{/se}}, quando a resposta é aquela.
        var resolved = Placeholders.ApplyConditionals(bodyHtml,
            (key, expected) => Conditions.Matches(byKey.GetValueOrDefault(key), values.GetValueOrDefault(key), expected));
        var filled = Placeholders.Replace(resolved, (key, filter) =>
        {
            byKey.TryGetValue(key, out var variable);
            if (values.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                var formatted = variable is null ? raw : VariableValues.Format(variable.Type, raw, filter);
                return WebUtility.HtmlEncode(formatted).Replace("\n", "<br>", StringComparison.Ordinal);
            }
            var label = Label(variable?.Label ?? key, filter);
            return $"<span class=\"missing\">[{WebUtility.HtmlEncode(label)}]</span>";
        });
        return SignatureFields(sanitizer.Sanitize(filled));
    }

    /// <summary>
    /// Troca cada <c>{{assinatura Papel}}</c> pelo espaço onde a assinatura vai. No PDF (mídia print) o espaço fica
    /// em branco, com a marca invisível de <see cref="SignatureMarkers"/> no canto superior esquerdo; na tela aparece
    /// uma caixa tracejada com o papel. Roda depois da sanitização: o HTML é nosso, e o papel vem codificado.
    /// </summary>
    private static string SignatureFields(string sanitizedHtml) =>
        Placeholders.SignatureField().Replace(sanitizedHtml, m =>
        {
            var role = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            return "<span class=\"sign-field\">"
                + $"<span class=\"sign-field__mark\">{SignatureMarkers.Token(role)}</span>"
                + $"<span class=\"sign-field__label\">Assinatura: {WebUtility.HtmlEncode(role)}</span></span>";
        });

    /// <summary>Pré-visualização com valores de exemplo.</summary>
    public string RenderSample(string title, string bodyHtml, IReadOnlyList<TemplateVariable> variables) =>
        Render(title, bodyHtml, variables, variables.ToDictionary(v => v.Key, VariableValues.Sample, StringComparer.Ordinal));

    /// <summary>
    /// Só o corpo, para mostrar um modelo antes de existir: cada variável vira o rótulo em destaque
    /// (<c>&lt;span class="var"&gt;</c>) e os trechos opcionais aparecem todos.
    /// </summary>
    public string RenderOutline(string bodyHtml, IReadOnlyList<TemplateVariable> variables)
    {
        var labels = variables.ToDictionary(v => v.Key, v => v.Label, StringComparer.Ordinal);
        var all = Placeholders.ApplyConditionals(bodyHtml, (_, _) => true);
        var marked = Placeholders.Replace(all, (key, filter) =>
            $"<span class=\"var\">{WebUtility.HtmlEncode(Label(labels.GetValueOrDefault(key, key), filter))}</span>");
        return SignatureFields(sanitizer.Sanitize(marked));
    }

    /// <summary>Rótulo mostrado no lugar da variável: "Valor total (por extenso)" quando tem o filtro.</summary>
    private static string Label(string label, string? filter) =>
        filter == Placeholders.ExtensoFilter ? $"{label} (por extenso)" : label;

    private static string Page(string title, string body) => $$"""
        <!doctype html>
        <html lang="pt-BR">
        <head>
        <meta charset="utf-8">
        <title>{{WebUtility.HtmlEncode(title)}}</title>
        <style>
          @page { size: A4; margin: 25mm 20mm; }
          html { background: #fff; }
          body { margin: 0; font-family: "Helvetica Neue", Arial, sans-serif; font-size: 11pt; line-height: 1.55; color: #111; }
          /* Título nunca fica sozinho no pé da página: vai para a próxima junto com o que vem depois dele. */
          h1, h2, h3 { line-height: 1.25; break-after: avoid; }
          h1 { font-size: 16pt; text-align: center; margin: 0 0 18pt; }
          h2 { font-size: 12.5pt; margin: 16pt 0 6pt; }
          p { margin: 0 0 8pt; text-align: justify; }
          table { border-collapse: collapse; width: 100%; }
          td, th { border: 1px solid #999; padding: 4pt 6pt; vertical-align: top; }
          img { max-width: 100%; }
          .missing { background: #fff3cd; color: #8f5300; padding: 0 2pt; border-radius: 2pt; }
          .doc + .doc { break-before: page; }
          .sign-field { display: inline-block; position: relative; width: 62mm; height: 20mm; vertical-align: bottom; }
          .sign-field__mark { position: absolute; top: 0; left: 0; font-size: 1pt; line-height: 1; color: #fff; white-space: nowrap; }
          .sign-field__label { display: none; }
          @media screen {
            body { padding: 32px 40px; max-width: 760px; margin: 0 auto; }
            .doc + .doc { border-top: 1px dashed #bbb; margin-top: 40px; padding-top: 40px; }
            .sign-field { border: 1px dashed #7d9cc4; border-radius: 4px; background: #f2f6fb; }
            .sign-field__mark { display: none; }
            .sign-field__label { display: flex; height: 100%; align-items: center; justify-content: center; font-size: 9pt; color: #3f5f88; text-align: center; }
          }
        </style>
        </head>
        <body>
        {{body}}
        </body>
        </html>
        """;
}
