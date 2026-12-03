using Contratos.Application.Signatures;
using Contratos.Domain.Contracts;

namespace Contratos.Infrastructure.Signatures;

/// <summary>
/// Escolhe o provedor de cada operação. Contratos de teste (chave de API de teste) vão sempre para o
/// <see cref="FakeSignatureProvider"/>, mesmo com a Autentique configurada: ninguém recebe nada e nada é cobrado lá.
/// O resto vai para o provedor configurado (<see cref="Live"/>).
/// </summary>
public sealed class SignatureProviders(ISignatureProvider live, FakeSignatureProvider fake)
{
    /// <summary>O provedor configurado em <c>Signature__Provider</c> (que pode ser o próprio fake, em desenvolvimento).</summary>
    public ISignatureProvider Live => live;
    public FakeSignatureProvider Fake => fake;

    public ISignatureProvider For(Contract contract) => For(contract.IsTest);

    public ISignatureProvider For(bool isTest) => isTest ? fake : live;

    /// <summary>Pelo id do documento (exclusão pela outbox, que só guarda o id): os do fake têm prefixo próprio.</summary>
    public ISignatureProvider ForDocument(string documentId) =>
        documentId.StartsWith(FakeSignatureProvider.DocumentIdPrefix, StringComparison.Ordinal) ? fake : live;

    /// <summary>Pelo nome gravado no <c>webhook_inbox</c>.</summary>
    public ISignatureProvider ByName(string name) =>
        string.Equals(name, FakeSignatureProvider.ProviderName, StringComparison.Ordinal) ? fake : live;
}
