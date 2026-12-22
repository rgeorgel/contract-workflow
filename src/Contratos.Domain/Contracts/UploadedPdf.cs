namespace Contratos.Domain.Contracts;

/// <summary>De onde vem o documento do contrato: de um template ou de um PDF que já estava pronto.</summary>
public enum ContractSource { Template, Upload }

/// <summary>
/// PDF pronto enviado no lugar de um template. O arquivo fica guardado à parte do PDF congelado no envio
/// (<see cref="Contract.DocumentKey"/>): desfazer um envio apaga o congelado, nunca o arquivo do cliente.
/// </summary>
/// <param name="HasDigitalSignature">O arquivo já traz assinatura digital, que o novo processo pode invalidar.</param>
public sealed record UploadedPdf(string Key, string FileName, int Pages, long SizeBytes, string Sha256, bool HasDigitalSignature)
{
    public const int FileNameMaxLength = 200;
}

/// <summary>
/// Lugar escolhido na tela para a assinatura de uma pessoa, em contratos de PDF enviado. X e Y são porcentagens
/// (0 a 100) da página, do canto superior esquerdo dela até o canto superior esquerdo da assinatura.
/// </summary>
public sealed record SignaturePlace(Guid SignerId, int Page, double X, double Y);
