using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Contratos.Tests.Pdf;

/// <summary>
/// Página do PDF em tons de cinza (8 bits por pixel). Lê o PGM que o pdftoppm gera e lê e grava PNG, o formato das
/// imagens de referência, sem biblioteca de imagem: só o que os testes visuais precisam.
/// </summary>
public sealed class GrayImage(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels;

    public byte this[int x, int y] => Pixels[y * Width + x];

    /// <summary>PGM binário (P5, 8 bits), a saída do <c>pdftoppm -gray</c>.</summary>
    public static GrayImage FromPgm(byte[] data)
    {
        var pos = 0;
        string Token()
        {
            while (pos < data.Length)
            {
                if (data[pos] == '#')
                    while (pos < data.Length && data[pos] != '\n') pos++;
                else if (char.IsWhiteSpace((char)data[pos])) pos++;
                else break;
            }
            var start = pos;
            while (pos < data.Length && !char.IsWhiteSpace((char)data[pos])) pos++;
            return Encoding.ASCII.GetString(data, start, pos - start);
        }

        if (Token() != "P5") throw new InvalidDataException("Não é um PGM binário (P5).");
        var width = int.Parse(Token());
        var height = int.Parse(Token());
        if (int.Parse(Token()) != 255) throw new InvalidDataException("PGM com mais de 8 bits por pixel.");
        pos++; // um espaço separa o cabeçalho dos pixels
        if (data.Length - pos < width * height) throw new InvalidDataException("PGM incompleto.");
        return new GrayImage(width, height, data.AsSpan(pos, width * height).ToArray());
    }

    // ---------- PNG ----------

    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>PNG em tons de cinza, 8 bits.</summary>
    public byte[] ToPng() => EncodePng(Width, Height, colorType: 0, channels: 1, Pixels);

    /// <summary>
    /// Imagem da diferença: a página de referência clarinha ao fundo e, em vermelho, os pixels que mudaram.
    /// </summary>
    public static byte[] DiffPng(GrayImage expected, GrayImage actual, Func<byte, byte, bool> differs)
    {
        var width = Math.Max(expected.Width, actual.Width);
        var height = Math.Max(expected.Height, actual.Height);
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var inExpected = x < expected.Width && y < expected.Height;
            var inActual = x < actual.Width && y < actual.Height;
            var e = inExpected ? expected[x, y] : (byte)255;
            var a = inActual ? actual[x, y] : (byte)255;
            var i = (y * width + x) * 3;
            if (inExpected != inActual || differs(e, a))
            {
                rgb[i] = 220; rgb[i + 1] = 0; rgb[i + 2] = 0;
            }
            else
            {
                var faded = (byte)(255 - (255 - e) / 4);
                rgb[i] = rgb[i + 1] = rgb[i + 2] = faded;
            }
        }
        return EncodePng(width, height, colorType: 2, channels: 3, rgb);
    }

    private static byte[] EncodePng(int width, int height, byte colorType, int channels, byte[] pixels)
    {
        var stride = width * channels;
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            // Filtro "Up" em toda linha: comprime bem páginas de texto e é simples de desfazer.
            var previous = new byte[stride];
            var line = new byte[stride + 1];
            for (var y = 0; y < height; y++)
            {
                var row = pixels.AsSpan(y * stride, stride);
                line[0] = 2;
                for (var i = 0; i < stride; i++)
                    line[i + 1] = (byte)(row[i] - previous[i]);
                z.Write(line);
                row.CopyTo(previous);
            }
        }

        using var png = new MemoryStream();
        png.Write(Signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bits por canal
        header[9] = colorType;
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", raw.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        png.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        png.Write(typeBytes);
        png.Write(data);
        var crc = Crc32(Crc32(0xFFFFFFFFu, typeBytes), data) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        png.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Lê um PNG em tons de cinza de 8 bits, sem entrelaçamento (o que <see cref="ToPng"/> grava).</summary>
    public static GrayImage FromPng(byte[] data)
    {
        if (!data.AsSpan(0, 8).SequenceEqual(Signature)) throw new InvalidDataException("Não é um PNG.");
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        var pos = 8;
        while (pos < data.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
            var type = Encoding.ASCII.GetString(data, pos + 4, 4);
            var body = data.AsSpan(pos + 8, length);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(body);
                height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                if (body[8] != 8 || body[9] != 0 || body[12] != 0)
                    throw new InvalidDataException("A imagem de referência precisa ser PNG cinza, 8 bits, sem entrelaçamento.");
            }
            else if (type == "IDAT") idat.Write(body);
            else if (type == "IEND") break;
            pos += 12 + length;
        }

        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        var pixels = new byte[width * height];
        var line = new byte[width + 1];
        var previous = new byte[width];
        for (var y = 0; y < height; y++)
        {
            z.ReadExactly(line);
            var row = pixels.AsSpan(y * width, width);
            var filter = line[0];
            for (var x = 0; x < width; x++)
            {
                var raw = line[x + 1];
                int left = x > 0 ? row[x - 1] : 0, up = previous[x], upLeft = x > 0 ? previous[x - 1] : 0;
                row[x] = (byte)(filter switch
                {
                    0 => raw,
                    1 => raw + left,
                    2 => raw + up,
                    3 => raw + (left + up) / 2,
                    4 => raw + Paeth(left, up, upLeft),
                    _ => throw new InvalidDataException($"Filtro PNG desconhecido: {filter}."),
                });
            }
            row.CopyTo(previous);
        }
        return new GrayImage(width, height, pixels);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
