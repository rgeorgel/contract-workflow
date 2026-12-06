using Contratos.Application.Email;
using Contratos.Infrastructure.Email;
using MimeKit;

namespace Contratos.Tests.Email;

/// <summary>
/// A mensagem do SMTP não depende do nome da máquina: o MimeKit montava o Message-Id com ele e, num nome como
/// "d6:c8:b1:15:36:7b" (Mac com o nome dado pela rede), recusava o próprio valor e nenhum e-mail saía.
/// </summary>
public sealed class SmtpEmailSenderTests
{
    private static readonly EmailMessage Message = new(
        "ana@cliente.com.br", "Ana", "Confirme seu e-mail", "<p>Olá</p>", "Olá");

    private static readonly EmailOptions From = new() { FromAddress = "nao-responda@exemplo.com.br", FromName = "Contratos" };

    [Fact]
    public void Message_id_uses_the_sender_domain_and_the_headers_are_complete()
    {
        var mime = SmtpEmailSender.Build(Message, From, DateTimeOffset.Parse("2026-12-06T21:00:00-03:00"));

        Assert.EndsWith("@exemplo.com.br", mime.MessageId);
        Assert.NotEqual(mime.MessageId, SmtpEmailSender.Build(Message, From, DateTimeOffset.UtcNow).MessageId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-06T21:00:00-03:00"), mime.Date);
        Assert.Equal("nao-responda@exemplo.com.br", Assert.Single(mime.From.Mailboxes).Address);
        Assert.Equal("ana@cliente.com.br", Assert.Single(mime.To.Mailboxes).Address);
        Assert.Equal("Confirme seu e-mail", mime.Subject);
        Assert.Equal("<p>Olá</p>", mime.HtmlBody);
        Assert.Equal("Olá", mime.TextBody);

        using var raw = new MemoryStream();
        mime.WriteTo(raw);
        var text = System.Text.Encoding.UTF8.GetString(raw.ToArray());
        Assert.Contains("MIME-Version: 1.0", text);
        Assert.Contains($"Message-Id: <{mime.MessageId}>", text);
    }
}
