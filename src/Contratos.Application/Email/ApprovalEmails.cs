using System.Net;

namespace Contratos.Application.Email;

/// <summary>Avisos do fluxo de aprovação para a equipe.</summary>
public static class ApprovalEmails
{
    private const string Footer = "Você recebe este aviso pelo fluxo de aprovação da sua empresa. Quem pode agir em cada etapa é definido pelo Admin em \"Aprovação\".";

    /// <summary>Um contrato chegou a uma etapa em que a pessoa pode agir (aprovar, devolver...).</summary>
    public static EmailMessage Requested(string productName, string to, string name, int number, string title,
        string? actorName, string stageName, string? comment, string link)
    {
        var who = actorName ?? "Alguém da equipe";
        var subject = $"Contrato nº {number:0000} aguarda sua aprovação";
        var intro = $"{Enc(who)} colocou o contrato <strong>nº {number:0000} · {Enc(title)}</strong> em <strong>{Enc(stageName)}</strong>. Ele espera uma ação sua antes de seguir.";
        var introText = $"{who} colocou o contrato nº {number:0000} · {title} em {stageName}. Ele espera uma ação sua antes de seguir.";
        return AccountEmails.Build(productName, to, name, subject, intro, introText, "Abrir o contrato", link, Footer,
            CommentHtml(comment), CommentText(comment));
    }

    /// <summary>O contrato de quem criou foi aprovado: já pode ser enviado para assinatura.</summary>
    public static EmailMessage Approved(string productName, string to, string name, int number, string title,
        string? actorName, string stageName, string? comment, string link)
    {
        var who = actorName ?? "Alguém da equipe";
        var subject = $"Contrato nº {number:0000} aprovado";
        var intro = $"{Enc(who)} aprovou o contrato <strong>nº {number:0000} · {Enc(title)}</strong> ({Enc(stageName)}). Ele já pode ser enviado para assinatura.";
        var introText = $"{who} aprovou o contrato nº {number:0000} · {title} ({stageName}). Ele já pode ser enviado para assinatura.";
        return AccountEmails.Build(productName, to, name, subject, intro, introText, "Abrir e enviar", link, Footer,
            CommentHtml(comment), CommentText(comment));
    }

    /// <summary>O contrato voltou para o rascunho (devolvido ou reaberto), em geral com o que ajustar.</summary>
    public static EmailMessage Returned(string productName, string to, string name, int number, string title,
        string? actorName, string actionName, string? comment, string link)
    {
        var who = actorName ?? "Alguém da equipe";
        var subject = $"Contrato nº {number:0000} voltou para o rascunho";
        var intro = $"{Enc(who)} fez “{Enc(actionName)}” no contrato <strong>nº {number:0000} · {Enc(title)}</strong>. Ele voltou para o rascunho e pode ser editado.";
        var introText = $"{who} fez “{actionName}” no contrato nº {number:0000} · {title}. Ele voltou para o rascunho e pode ser editado.";
        return AccountEmails.Build(productName, to, name, subject, intro, introText, "Abrir o contrato", link, Footer,
            CommentHtml(comment), CommentText(comment));
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    private static string? CommentHtml(string? comment) => string.IsNullOrWhiteSpace(comment)
        ? null
        : $"<div style=\"border-left:3px solid #2747d6;background:#f4f5f7;padding:12px 16px;font-size:14px;line-height:1.5;white-space:pre-wrap\">{Enc(comment)}</div>";

    private static string? CommentText(string? comment) => string.IsNullOrWhiteSpace(comment) ? null : $"Comentário: {comment}\n";
}
