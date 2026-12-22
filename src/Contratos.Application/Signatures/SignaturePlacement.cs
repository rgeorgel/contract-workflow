using System.Text;
using System.Text.RegularExpressions;
using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;

namespace Contratos.Application.Signatures;

public enum PositionElement { Signature, Initials }

/// <summary>
/// Onde um elemento do signatário vai no PDF. <see cref="X"/> e <see cref="Y"/> são porcentagens (0 a 100) da
/// largura e da altura da página, medidas do canto superior esquerdo da página até o canto superior esquerdo do
/// elemento. <see cref="Page"/> começa em 1; null é "todas as páginas".
/// </summary>
public sealed record SignaturePosition(PositionElement Element, double X, double Y, int? Page);

/// <summary>Um campo <c>{{assinatura Papel}}</c> achado no PDF, com o canto superior esquerdo do espaço reservado.</summary>
public sealed record SignatureFieldLocation(string Role, int Page, double X, double Y);

/// <summary>
/// Marca invisível que o <c>DocumentRenderer</c> escreve no canto do espaço de cada campo de assinatura
/// (texto branco de 1pt). Depois do PDF pronto, achar a marca dá a página e a posição exatas, mesmo com o texto
/// mudando de tamanho a cada contrato. O papel vai em hexadecimal para a marca ser uma palavra só, sem acento.
/// </summary>
public static partial class SignatureMarkers
{
    public const string Prefix = "ctrsig";
    private const char End = 'z';

    public static string Token(string role) =>
        Prefix + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(role.Trim())) + End;

    [GeneratedRegex("ctrsig((?:[0-9a-f]{2})+)z")]
    public static partial Regex TokenPattern();

    public static string Decode(string hex) => Encoding.UTF8.GetString(Convert.FromHexString(hex));
}

/// <summary>Lê os campos de assinatura de um PDF gerado pelo sistema.</summary>
public interface ISignatureFieldReader
{
    /// <summary>Campos na ordem do documento. PDF sem campos (ou ilegível) devolve lista vazia.</summary>
    IReadOnlyList<SignatureFieldLocation> Read(byte[] pdf);
}

/// <summary>
/// Liga os campos do PDF aos signatários do contrato e monta as rubricas.
/// <list type="bullet">
/// <item>Cada campo vai para quem tem aquele papel. Com mais de uma pessoa no mesmo papel (dois Locatários), os
/// campos se revezam na ordem de assinatura: o 1º campo para a 1ª pessoa, o 2º para a 2ª, o 3º de novo para a 1ª
/// (num envelope, cada documento costuma ter um campo por pessoa).</item>
/// <item>Quem não tem campo fica sem posição: o provedor mostra a assinatura só na página de auditoria.</item>
/// <item>Rubrica: quem assina (não testemunhas, aprovadores nem quem só reconhece) rubrica o rodapé de todas as
/// páginas, lado a lado da direita para a esquerda.</item>
/// </list>
/// </summary>
public static class SignaturePlacement
{
    public sealed record Signer(string? Role, SignerAction Action);

    /// <summary>Altura do topo das rubricas: dentro da margem de baixo do A4 (25 mm de 297 mm ≈ 8,4%).</summary>
    public const double InitialsY = 92.5;
    /// <summary>Rubrica mais à direita (o rodapé termina na margem de 20 mm, ≈ 90,5% da largura).</summary>
    public const double InitialsRightX = 80;
    public const double InitialsMinX = 10;
    public const double InitialsSpacing = 9;

    /// <returns>Uma lista de posições por signatário, na mesma ordem de <paramref name="signers"/>.</returns>
    public static IReadOnlyList<IReadOnlyList<SignaturePosition>> Assign(
        IReadOnlyList<Signer> signers, IReadOnlyList<SignatureFieldLocation> fields, bool initialsOnEveryPage)
    {
        var result = signers.Select(_ => new List<SignaturePosition>()).ToList();

        var byRole = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < signers.Count; i++)
        {
            var role = Placeholders.NormalizeRole(signers[i].Role);
            if (role.Length == 0)
                continue;
            if (!byRole.TryGetValue(role, out var list))
                byRole[role] = list = [];
            list.Add(i);
        }

        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var role = Placeholders.NormalizeRole(field.Role);
            if (!byRole.TryGetValue(role, out var holders))
                continue;
            var turn = used.GetValueOrDefault(role);
            used[role] = turn + 1;
            result[holders[turn % holders.Count]].Add(new SignaturePosition(PositionElement.Signature, field.X, field.Y, field.Page));
        }

        if (initialsOnEveryPage)
            AddInitials(signers, result);
        return result;
    }

    /// <summary>PDF enviado: os lugares foram escolhidos na tela, por pessoa, em vez de achados no arquivo.</summary>
    /// <returns>Uma lista de posições por signatário, na mesma ordem de <paramref name="signers"/>.</returns>
    public static IReadOnlyList<IReadOnlyList<SignaturePosition>> FromPlaces(
        IReadOnlyList<ContractSigner> signers, IReadOnlyList<SignaturePlace> places, bool initialsOnEveryPage)
    {
        var result = signers.Select(s => places.Where(p => p.SignerId == s.Id)
            .OrderBy(p => p.Page).ThenBy(p => p.Y)
            .Select(p => new SignaturePosition(PositionElement.Signature, p.X, p.Y, p.Page)).ToList()).ToList();
        if (initialsOnEveryPage)
            AddInitials(signers.Select(s => new Signer(s.Role, s.Action)).ToList(), result);
        return result;
    }

    private static void AddInitials(IReadOnlyList<Signer> signers, List<List<SignaturePosition>> result)
    {
        var initialing = Enumerable.Range(0, signers.Count).Where(i => signers[i].Action == SignerAction.Sign).ToList();
        var spacing = initialing.Count <= 1
            ? InitialsSpacing
            : Math.Min(InitialsSpacing, (InitialsRightX - InitialsMinX) / (initialing.Count - 1));
        for (var j = 0; j < initialing.Count; j++)
            result[initialing[j]].Add(new SignaturePosition(PositionElement.Initials, Math.Round(InitialsRightX - j * spacing, 2), InitialsY, null));
    }
}
