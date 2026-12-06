using System.Text.RegularExpressions;

namespace Contratos.Tests.Pdf;

/// <summary>
/// Os testes visuais só valem se o Gotenberg deles for o de produção: mesma versão e mesmas opções do
/// docker-compose.yml. Atualizar o Gotenberg passa, então, por gerar de novo as imagens de referência.
/// </summary>
public sealed class GotenbergVersionTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(PdfRenderingFixture.SourceDirectory(), "..", "..", ".."));

    [Fact]
    public void Visual_tests_use_the_same_gotenberg_as_docker_compose()
    {
        var compose = File.ReadAllText(Path.Combine(Root, "docker-compose.yml"));
        var dockerfile = File.ReadAllText(Path.Combine(PdfRenderingFixture.SourceDirectory(), "Dockerfile"));

        var composeTag = Regex.Match(compose, @"image:\s*gotenberg/gotenberg:(\S+)").Groups[1].Value;
        var testTag = Regex.Match(dockerfile, @"FROM\s+gotenberg/gotenberg:(\S+)").Groups[1].Value;

        Assert.Matches(@"^\d+\.\d+\.\d+$", composeTag); // versão fixa, não "8" nem "latest"
        Assert.Equal(composeTag, testTag);

        var command = Regex.Match(compose, @"gotenberg:\s*\n(?:\s+#.*\n)*\s+image:.*\n(?:\s+#.*\n)*\s+command:\s*(\[.*\])").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(command), "Não achei o command do serviço gotenberg no docker-compose.yml.");
        foreach (var option in PdfRenderingFixture.Command)
            Assert.Contains($"\"{option}\"", command);
    }
}
