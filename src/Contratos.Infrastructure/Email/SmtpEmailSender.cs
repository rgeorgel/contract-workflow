using Contratos.Application.Email;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;

namespace Contratos.Infrastructure.Email;

public sealed class SmtpOptions
{
    public const string Section = "Smtp";

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>None, StartTls ou SslOnConnect. Mailpit em dev usa None.</summary>
    public SecureSocketOptions Security { get; set; } = SecureSocketOptions.StartTlsWhenAvailable;
}

internal sealed class SmtpEmailSender(
    IOptions<SmtpOptions> options,
    IOptions<EmailOptions> emailOptions,
    ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        var o = options.Value;
        var mime = Build(message, emailOptions.Value, DateTimeOffset.Now);

        using var client = new SmtpClient();
        await client.ConnectAsync(o.Host, o.Port, o.Security, ct);
        if (!string.IsNullOrEmpty(o.Username))
            await client.AuthenticateAsync(o.Username, o.Password ?? "", ct);
        await client.SendAsync(new SendRequest(mime), ct);
        await client.DisconnectAsync(true, ct);

        // LGPD: nem destinatário nem assunto (que traz nomes) vão para o log.
        logger.LogInformation("E-mail do sistema enviado");
    }

    /// <summary>
    /// A mensagem pronta para o SMTP. O Message-Id leva o domínio do remetente, e não o nome da máquina:
    /// <c>new MimeMessage()</c> monta o id com o nome dela e, num nome como "d6:c8:b1:15:36:7b" (Mac com o nome dado
    /// pela rede), recusa o próprio valor e nenhum e-mail sai. No Docker, o nome é o id do container, que também não
    /// diz nada a quem recebe. Por isso a mensagem nasce do construtor de cabeçalhos, que não gera o id sozinho.
    /// </summary>
    internal static MimeMessage Build(EmailMessage message, EmailOptions from, DateTimeOffset now)
    {
        var mime = new MimeMessage((IEnumerable<Header>)[])
        {
            MimeVersion = new Version(1, 0),
            Date = now,
            MessageId = MimeUtils.GenerateMessageId(Domain(from.FromAddress)),
            Subject = message.Subject,
            Body = new BodyBuilder { HtmlBody = message.HtmlBody, TextBody = message.TextBody }.ToMessageBody(),
        };
        mime.From.Add(new MailboxAddress(from.FromName, from.FromAddress));
        mime.To.Add(new MailboxAddress(message.ToName, message.To));
        return mime;
    }

    /// <summary>O domínio do remetente ("nao-responda@contratos.app" → "contratos.app").</summary>
    private static string Domain(string address)
    {
        var at = address.LastIndexOf('@');
        var domain = at >= 0 ? address[(at + 1)..].Trim() : "";
        return Uri.CheckHostName(domain) == UriHostNameType.Dns ? domain : "localhost.localdomain";
    }
}
