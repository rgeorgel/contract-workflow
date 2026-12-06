using System.Runtime.CompilerServices;
using Contratos.Infrastructure.Storage;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;

namespace Contratos.Tests.Pdf;

/// <summary>
/// Gotenberg de verdade (o mesmo de produção, com as mesmas opções do docker-compose.yml) num container com o
/// pdftoppm: o PDF sai pelo <see cref="GotenbergPdfRenderer"/> da app e vira imagens lá dentro, então as páginas
/// são iguais no Mac e no Linux do CI.
/// </summary>
public sealed class PdfRenderingFixture : IAsyncLifetime
{
    /// <summary>Resolução das imagens: 72 dpi dá uma página A4 de 595 × 842 pixels.</summary>
    public const int Dpi = 72;

    private const uint GotenbergUser = 1001;

    /// <summary>As mesmas opções do serviço gotenberg do docker-compose.yml (conferido em <see cref="GotenbergVersionTests"/>).</summary>
    public static readonly string[] Command =
        ["gotenberg", "--chromium-allow-list=^file:///tmp/.*", "--chromium-disable-javascript=true"];

    private readonly IFutureDockerImage _image = new ImageFromDockerfileBuilder()
        .WithDockerfileDirectory(SourceDirectory())
        .WithDockerfile("Dockerfile")
        .WithName("contratos-tests/pdf-visual:8.40.0")
        .WithDeleteIfExists(false)
        .WithCleanUp(false)
        .Build();

    private IContainer? _container;
    private GotenbergPdfRenderer? _renderer;

    /// <summary>A pasta deste arquivo no repositório (Dockerfile e imagens de referência ficam aqui).</summary>
    public static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    public async Task InitializeAsync()
    {
        await _image.CreateAsync();
        _container = new ContainerBuilder(_image)
            .WithCommand(Command)
            .WithPortBinding(3000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(3000).ForPath("/health")))
            .Build();
        await _container.StartAsync();
        var http = new HttpClient
        {
            BaseAddress = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(3000)}"),
            Timeout = TimeSpan.FromMinutes(1),
        };
        _renderer = new GotenbergPdfRenderer(http);
    }

    /// <summary>HTML → PDF pelo renderizador da app → uma imagem por página, na ordem.</summary>
    public async Task<IReadOnlyList<GrayImage>> RenderPagesAsync(string html)
    {
        var pdf = await _renderer!.RenderAsync(html, CancellationToken.None);
        // O PDF entra como o usuário do Gotenberg (1001), que cria a pasta das páginas e apaga tudo no fim.
        var dir = $"/tmp/visual-{Guid.NewGuid():N}";
        await _container!.CopyAsync(pdf, $"{dir}.pdf", GotenbergUser, GotenbergUser);
        try
        {
            var run = await _container.ExecAsync(["sh", "-c", $"mkdir {dir} && cd {dir} && pdftoppm -r {Dpi} -gray {dir}.pdf page && ls page-*.pgm"]);
            if (run.ExitCode != 0)
                throw new InvalidOperationException($"pdftoppm falhou: {run.Stderr}");
            // page-1.pgm … ou page-01.pgm com 10 páginas ou mais: o número vem depois do último hífen.
            var files = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .OrderBy(f => int.Parse(f[(f.LastIndexOf('-') + 1)..^4]));
            var pages = new List<GrayImage>();
            foreach (var file in files)
                pages.Add(GrayImage.FromPgm(await _container.ReadFileAsync($"{dir}/{file}")));
            return pages;
        }
        finally
        {
            await _container.ExecAsync(["rm", "-rf", dir, $"{dir}.pdf"]);
        }
    }

    public async Task DisposeAsync()
    {
        // A imagem fica no Docker (WithCleanUp(false)): da próxima vez o build sai do cache.
        if (_container is not null)
            await _container.DisposeAsync();
    }
}
