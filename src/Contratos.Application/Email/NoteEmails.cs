using System.Net;

namespace Contratos.Application.Email;

/// <summary>Avisos das notas internas dos contratos.</summary>
public static class NoteEmails
{
    private const string Footer = "Você recebe este aviso porque alguém da sua equipe mencionou você numa nota interna. As notas só aparecem para a equipe, nunca para quem assina.";

    public static EmailMessage Mentioned(string productName, string to, string name, int number, string title,
        string? authorName, string text, string link)
    {
        var who = authorName ?? "Alguém da equipe";
        var subject = $"{who} mencionou você no contrato nº {number:0000}";
        var intro = $"{Enc(who)} mencionou você numa nota interna do contrato <strong>nº {number:0000} · {Enc(title)}</strong>.";
        var introText = $"{who} mencionou você numa nota interna do contrato nº {number:0000} · {title}.";
        var html = $"<div style=\"border-left:3px solid #2747d6;background:#f4f5f7;padding:12px 16px;font-size:14px;line-height:1.5;white-space:pre-wrap\">{Enc(text)}</div>";
        return AccountEmails.Build(productName, to, name, subject, intro, introText, "Abrir o contrato", link, Footer,
            html, $"Nota: {text}\n");
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);
}
