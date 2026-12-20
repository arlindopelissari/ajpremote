namespace Ajp.Remote.Capture.Windows.Video;

/// <summary>
/// BGRA ↔ NV12 with BT.601 limited-range integers. Both sides of a session use this same matrix, so colours
/// survive the round trip; the codec itself never sees RGB.
/// </summary>
public static class Nv12
{
    public static int GetLength(int width, int height) => width * height * 3 / 2;

    /// <summary>Width and height must be even; <paramref name="destination"/> holds the Y plane then interleaved UV.</summary>
    public static void FromBgra(ReadOnlySpan<byte> source, int sourceStride, int width, int height, Span<byte> destination)
    {
        Validate(width, height);
        if (source.Length < sourceStride * (height - 1) + width * 4 || destination.Length < GetLength(width, height))
        {
            throw new ArgumentException("Buffer menor que a imagem.");
        }

        unsafe
        {
            fixed (byte* sourcePointer = source)
            fixed (byte* destinationPointer = destination)
            {
                var src = sourcePointer;
                var dst = destinationPointer;
                Parallel.For(0, height / 2, pair =>
                {
                    var row0 = src + (pair * 2 * sourceStride);
                    var row1 = row0 + sourceStride;
                    var y0 = dst + (pair * 2 * width);
                    var y1 = y0 + width;
                    var uv = dst + (width * height) + (pair * width);
                    for (var x = 0; x < width; x += 2)
                    {
                        int r = 0, g = 0, b = 0;
                        Luma(row0 + (x * 4), y0 + x, ref r, ref g, ref b);
                        Luma(row0 + (x * 4) + 4, y0 + x + 1, ref r, ref g, ref b);
                        Luma(row1 + (x * 4), y1 + x, ref r, ref g, ref b);
                        Luma(row1 + (x * 4) + 4, y1 + x + 1, ref r, ref g, ref b);
                        r = (r + 2) >> 2;
                        g = (g + 2) >> 2;
                        b = (b + 2) >> 2;
                        uv[x] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                        uv[x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                    }
                });
            }
        }
    }

    /// <summary>
    /// Converts the visible <paramref name="width"/>×<paramref name="height"/> area of an NV12 picture whose planes use
    /// <paramref name="stride"/> and <paramref name="planeHeight"/> (a decoder may pad both).
    /// </summary>
    public static void ToBgra(ReadOnlySpan<byte> source, int stride, int planeHeight, int width, int height, Span<byte> destination)
    {
        Validate(width, height);
        if (stride < width || planeHeight < height || source.Length < stride * planeHeight * 3 / 2 || destination.Length < width * height * 4)
        {
            throw new ArgumentException("Buffer menor que a imagem.");
        }

        unsafe
        {
            fixed (byte* sourcePointer = source)
            fixed (byte* destinationPointer = destination)
            {
                var src = sourcePointer;
                var dst = destinationPointer;
                Parallel.For(0, height, y =>
                {
                    var luma = src + (y * stride);
                    var chroma = src + (stride * planeHeight) + ((y / 2) * stride);
                    var output = dst + (y * width * 4);
                    for (var x = 0; x < width; x++)
                    {
                        var c = 298 * (luma[x] - 16);
                        var d = chroma[x & ~1] - 128;
                        var e = chroma[(x & ~1) + 1] - 128;
                        output[(x * 4) + 0] = Clamp((c + (516 * d) + 128) >> 8);
                        output[(x * 4) + 1] = Clamp((c - (100 * d) - (208 * e) + 128) >> 8);
                        output[(x * 4) + 2] = Clamp((c + (409 * e) + 128) >> 8);
                        output[(x * 4) + 3] = 255;
                    }
                });
            }
        }
    }

    private static unsafe void Luma(byte* pixel, byte* luma, ref int r, ref int g, ref int b)
    {
        int blue = pixel[0], green = pixel[1], red = pixel[2];
        *luma = (byte)(((66 * red + 129 * green + 25 * blue + 128) >> 8) + 16);
        r += red;
        g += green;
        b += blue;
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    private static void Validate(int width, int height)
    {
        if (width < 2 || height < 2 || (width & 1) != 0 || (height & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Largura e altura devem ser pares.");
        }
    }
}
