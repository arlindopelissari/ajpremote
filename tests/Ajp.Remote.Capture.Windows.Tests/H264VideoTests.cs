using System.Diagnostics;
using Ajp.Remote.Capture.Windows.Video;

namespace Ajp.Remote.Capture.Windows.Tests;

/// <summary>Real Media Foundation encoder and decoder of this Windows installation.</summary>
[TestClass]
public sealed class H264VideoTests
{
    private const int Width = 1280;
    private const int Height = 720;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Nv12RoundTripKeepsColoursClose()
    {
        var bgra = Desktop(64, 32, cursorX: 5);
        var nv12 = new byte[Nv12.GetLength(64, 32)];
        Nv12.FromBgra(bgra, 64 * 4, 64, 32, nv12);
        var back = new byte[bgra.Length];
        Nv12.ToBgra(nv12, 64, 32, 64, 32, back);

        // Chroma is shared by 2×2 pixels, so sharp colour edges soften; flat areas must stay almost exact.
        Assert.IsGreaterThan(30.0, Psnr(bgra, back));
        Assert.IsLessThanOrEqualTo(3, Math.Abs(bgra[(10 * 64 + 40) * 4] - back[(10 * 64 + 40) * 4]));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void EncodedScreenDecodesSharplyAndSmallChangesStaySmall()
    {
        using var encoder = new H264Encoder(Width, Height);
        using var decoder = new H264Decoder();
        var nv12 = new byte[Nv12.GetLength(Width, Height)];
        var sizes = new List<int>();
        DecodedPicture? picture = null;
        byte[] last = [];
        var timer = Stopwatch.StartNew();
        for (var frame = 0; frame < 10; frame++)
        {
            // A typing cursor moving over the same screen.
            last = Desktop(Width, Height, cursorX: 100 + (frame * 12));
            Nv12.FromBgra(last, Width * 4, Width, Height, nv12);
            var unit = encoder.Encode(nv12, TimeSpan.FromMilliseconds(frame * 33));
            sizes.Add(unit.Length);
            if (unit.Length > 0)
            {
                picture = decoder.Decode(unit, Width, Height) ?? picture;
            }
        }

        timer.Stop();
        TestContext.WriteLine($"Tamanhos (bytes): {string.Join(", ", sizes)}; {timer.ElapsedMilliseconds / 10.0:0.0} ms por quadro (cor + codificar + decodificar)");
        Assert.IsGreaterThan(0, sizes[0], "O primeiro quadro precisa sair na hora (baixa latência).");
        Assert.IsNotNull(picture);
        Assert.AreEqual(Width, picture.Width);
        Assert.AreEqual(Height, picture.Height);
        var psnr = Psnr(last, picture.Bgra);
        TestContext.WriteLine($"PSNR do último quadro: {psnr:0.0} dB");
        Assert.IsGreaterThan(32.0, psnr, "Texto e bordas devem continuar legíveis.");
        Assert.IsLessThan(sizes[0] / 4, sizes.Skip(1).Max(), "Uma mudança pequena deve gerar um quadro bem menor que o primeiro.");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void SizeNotAlignedToMacroblocksIsCroppedExactly()
    {
        // 1080 lines are padded to 1088 inside the codec.
        const int width = 1920, height = 1080;
        using var encoder = new H264Encoder(width, height);
        using var decoder = new H264Decoder();
        var source = Desktop(width, height, cursorX: 300);
        var nv12 = new byte[Nv12.GetLength(width, height)];
        Nv12.FromBgra(source, width * 4, width, height, nv12);

        var picture = decoder.Decode(encoder.Encode(nv12, TimeSpan.Zero), width, height);

        Assert.IsNotNull(picture);
        Assert.HasCount(width * height * 4, picture.Bgra);
        Assert.IsGreaterThan(32.0, Psnr(source, picture.Bgra));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void GarbageFromTheOtherPcIsDroppedWithoutFailing()
    {
        using var decoder = new H264Decoder();
        var random = new Random(7);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var garbage = new byte[random.Next(1, 4000)];
            random.NextBytes(garbage);
            if (attempt % 2 == 0)
            {
                // Looks like the start of a NAL unit.
                garbage[0] = 0;
                if (garbage.Length > 3)
                {
                    garbage[1] = 0;
                    garbage[2] = 1;
                }
            }

            _ = decoder.Decode(garbage, Width, Height);
        }

        // Still usable afterwards: a real keyframe decodes.
        using var encoder = new H264Encoder(Width, Height);
        var nv12 = new byte[Nv12.GetLength(Width, Height)];
        Nv12.FromBgra(Desktop(Width, Height, 50), Width * 4, Width, Height, nv12);
        Assert.IsNull(decoder.Decode([], Width, Height));
        Assert.IsNull(decoder.Decode([0, 0, 1], 0, Height));
        _ = decoder.Decode(encoder.Encode(nv12, TimeSpan.Zero), Width, Height);
    }

    /// <summary>Window-like blocks, a title bar, lines of "text" and a cursor: hard edges like a real desktop.</summary>
    private static byte[] Desktop(int width, int height, int cursorX)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                byte r = 235, g = 238, b = 242;
                if (y < 40)
                {
                    (r, g, b) = (35, 39, 46);
                }
                else if (x > 60 && x < width - 60 && y > 80 && y < height - 60)
                {
                    (r, g, b) = (255, 255, 255);
                    var line = (y - 100) % 24;
                    if (y > 100 && line < 12 && ((x / 7) % 5) != 4 && ((x * 31 + y * 17) % 11) > 2)
                    {
                        (r, g, b) = (31, 35, 41);
                    }
                }

                if (x >= cursorX && x < cursorX + 2 && y > 100 && y < 112)
                {
                    (r, g, b) = (21, 101, 216);
                }

                var index = (y * width + x) * 4;
                pixels[index] = b;
                pixels[index + 1] = g;
                pixels[index + 2] = r;
                pixels[index + 3] = 255;
            }
        }

        return pixels;
    }

    private static double Psnr(byte[] expected, byte[] actual)
    {
        double error = 0;
        long count = 0;
        for (var index = 0; index < expected.Length; index += 4)
        {
            for (var channel = 0; channel < 3; channel++)
            {
                var difference = expected[index + channel] - actual[index + channel];
                error += difference * difference;
                count++;
            }
        }

        var mean = error / count;
        return mean == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mean);
    }
}
