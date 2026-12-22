using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;

namespace Contratos.Application.Contracts;

/// <summary>
/// Uma assinatura que espera quem está logado: o contrato está aberto e um signatário tem o e-mail desta pessoa.
/// <paramref name="MyTurn"/> é falso quando a assinatura é em ordem e ainda falta alguém antes
/// (<paramref name="WaitingFor"/> diz quem). <paramref name="SignLink"/> é o link exclusivo deste signatário no
/// provedor; vem nulo quando ele não foi gerado ou numa sessão de suporte ("Entrar como"), em que só a própria
/// pessoa pode assinar. <paramref name="Pdf"/> e <paramref name="Signers"/> só vêm nos contratos de PDF enviado.
/// </summary>
public sealed record MySignatureItem(
    Guid ContractId, int Number, string Title, Guid SignerId, string SignerName, string? Role, SignerAction Action,
    SignerStatus Status, DeliveryMethod DeliveryMethod, string? SignLink, bool MyTurn, IReadOnlyList<string> WaitingFor,
    DateTimeOffset? SentAt, DateTimeOffset? ExpiresAt, int SignersSigned, int SignersTotal, bool CanSimulate, bool CanResend,
    ContractPdfInfo? Pdf = null, IReadOnlyList<SignerPlaceName>? Signers = null);

/// <summary>De quem é cada lugar de assinatura mostrado no PDF.</summary>
public sealed record SignerPlaceName(Guid Id, string Name);

/// <param name="Impersonating">Sessão de suporte: a tela mostra a fila, mas não deixa assinar.</param>
public sealed record MySignatures(IReadOnlyList<MySignatureItem> Items, bool Impersonating);

public interface IMySignaturesService
{
    /// <summary>Tudo o que espera a assinatura de quem está logado: primeiro o que já é a sua vez, os mais antigos antes.</summary>
    Task<MySignatures> ListAsync(bool impersonating, CancellationToken ct);

    /// <summary>Quantas já são a sua vez (o número do menu e do painel).</summary>
    Task<int> CountMyTurnAsync(CancellationToken ct);
}
