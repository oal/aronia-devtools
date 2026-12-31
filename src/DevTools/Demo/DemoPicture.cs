using System.Buffers.Binary;

namespace Aronia.DevTools.Demo;

/// <summary>A made-up picture for a made-up file: a sky, a sun, hills and the sea, in colours that come from its hash. It is a BMP, which needs no encoder.</summary>
public static class DemoPicture
{
    private const int Width = 480, Height = 320, Head = 54;

    public static byte[] Of(string sha256)
    {
        var seed = Convert.FromHexString(sha256);
        var (hue, sunX, sunY) = (seed[0] / 255.0, 60 + seed[1] % 360, 50 + seed[2] % 80);
        var file = new byte[Head + Width * Height * 4];
        var to = file.AsSpan();
        "BM"u8.CopyTo(to);
        BinaryPrimitives.WriteInt32LittleEndian(to[2..], file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(to[10..], Head);
        BinaryPrimitives.WriteInt32LittleEndian(to[14..], 40);
        BinaryPrimitives.WriteInt32LittleEndian(to[18..], Width);
        // Below zero, so that the first row is the top one.
        BinaryPrimitives.WriteInt32LittleEndian(to[22..], -Height);
        BinaryPrimitives.WriteInt16LittleEndian(to[26..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(to[28..], 32);
        for (var x = 0; x < Width; x++)
        {
            var far = 175 + 22 * Math.Sin(x / 61.0 + seed[3]) + 9 * Math.Sin(x / 23.0 + seed[4]);
            var near = 215 + 26 * Math.Sin(x / 83.0 + seed[5]) + 6 * Math.Sin(x / 17.0 + seed[6]);
            for (var y = 0; y < Height; y++)
            {
                var sun = Math.Sqrt((x - sunX) * (x - sunX) + (y - sunY) * (y - sunY));
                var (h, s, l) = y > 262 ? (hue + .02, .45, .34 + .03 * Math.Sin(y * 1.3 + Math.Sin(x / 19.0))) : y > near ? (hue + .1, .38, .24) : y > far ? (hue + .06, .32, .42)
                    : sun < 24 ? (.12, .9, .82) : (hue + .5 * y / Height * .3, .55, .62 + .2 * y / Height + Math.Max(0, .1 - sun / 900));
                Put(to[(Head + (y * Width + x) * 4)..], h, s, l);
            }
        }
        return file;
    }

    private static void Put(Span<byte> to, double hue, double saturation, double light)
    {
        var reach = saturation * Math.Min(light, 1 - light);
        (to[0], to[1], to[2], to[3]) = (Part(4), Part(8), Part(0), 255);
        byte Part(int n) { var k = (n + hue * 12) % 12; return (byte)(255 * Math.Clamp(light - reach * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1)), 0, 1)); }
    }
}
