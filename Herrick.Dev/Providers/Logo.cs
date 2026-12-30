using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;

namespace Herrick.Dev.Providers;

/// <summary>The logos of the icons the stores have. Each is cut out once.</summary>
public sealed class Logos(Api api)
{
    // By the icon's address, which is another one once the icon changes.
    readonly ConcurrentDictionary<string, string> logos = [];

    /// <summary>What <see cref="Logo.From"/> makes of the icon at an address. Null when it can't be read, too.</summary>
    public async Task<string> Of(string icon, CancellationToken ct)
    {
        if (logos.TryGetValue(icon, out var logo))
        {
            return logo;
        }
        try
        {
            return logos[icon] = Logo.From(await api.Download(icon, ct));
        }
        // The releases matter more, and there's still the icon itself.
        catch (Exception e) when (e is ProviderException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Takes the background off an app's icon, which leaves its logo.</summary>
public static class Logo
{
    // In pixels. It's shown at about 20, on screens that can be three times as sharp as usual.
    const int Size = 64;
    // How far a color can be from the background's and still be part of it, of 255.
    const float Slight = 10;
    // How bright a logo has to be to stand out from a dark card, of 255.
    const float Bright = 60;

    /// <summary>The logo, as an address with the picture in it. Null when the background isn't plain, or the logo needs it.</summary>
    public static string From(byte[] icon)
    {
        using var image = new Bitmap(new MemoryStream(icon));
        // The outermost pixels of Apple's icons can be see-through.
        const int Rim = 2;
        var (width, height) = (image.Width - 2 * Rim, image.Height - 2 * Rim);
        int[] all = [.. Enumerable.Range(0, width * height)];
        Vector3[] colors = [.. all.Select(at => image.GetPixel(at % width + Rim, at / width + Rim))
            .Select(color => new Vector3(color.R, color.G, color.B))];

        // A plain background has one color, or changes evenly from corner to corner.
        Vector3[] back = [.. all.Select(at => (Right: at % width / (width - 1f), Down: at / width / (height - 1f))).Select(at => Vector3.Lerp(
            Vector3.Lerp(colors[0], colors[width - 1], at.Right), Vector3.Lerp(colors[^width], colors[^1], at.Right), at.Down))];
        float[] off = [.. all.Select(at => Vector3.Abs(colors[at] - back[at])).Select(by => Math.Max(by.X, Math.Max(by.Y, by.Z)))];
        bool IsEdge(int at) => at < width || at >= width * (height - 1) || at % width == 0 || at % width == width - 1;
        if (all.Any(at => IsEdge(at) && off[at] > Slight))
        {
            return null;
        }

        IEnumerable<int> Around(int at, int distance) =>
            from y in Enumerable.Range(at / width - distance, 2 * distance + 1)
            from x in Enumerable.Range(at % width - distance, 2 * distance + 1)
            where x >= 0 && x < width && y >= 0 && y < height
            select y * width + x;

        // What looks like the background is part of it when it reaches the edge. So are small gaps, such as in a cup's handle.
        var (isSeen, isGone) = (new bool[all.Length], new bool[all.Length]);
        foreach (var start in all.Where(at => !isSeen[at] && off[at] <= Slight))
        {
            isSeen[start] = true;
            List<int> area = [start];
            for (var i = 0; i < area.Count; i++)
            {
                foreach (var next in Around(area[i], 1).Where(at => !isSeen[at] && off[at] <= Slight))
                {
                    isSeen[next] = true;
                    area.Add(next);
                }
            }
            if (area.Count < all.Length / 100 || area.Exists(IsEdge))
            {
                area.ForEach(at => isGone[at] = true);
            }
        }
        int[] left = [.. all.Where(at => !isGone[at])];
        if (left.Length == 0 || left.Average(at => Vector3.Dot(colors[at], new(.3f, .6f, .1f))) < Bright)
        {
            return null;
        }

        using var cut = new Bitmap(width, height);
        foreach (var at in left)
        {
            // Where the logo ends, its color is mixed with the background's. The purest one close by tells how much.
            var share = Around(at, 1).Any(near => isGone[near]) ? off[at] / Around(at, 2).Max(near => off[near]) : 1;
            var color = Vector3.Clamp(back[at] + (colors[at] - back[at]) / share, Vector3.Zero, new(255));
            cut.SetPixel(at % width, at / width, Color.FromArgb((int)(255 * share), (int)color.X, (int)color.Y, (int)color.Z));
        }

        var part = Rectangle.FromLTRB(left.Min(at => at % width), left.Min(at => at / width),
            left.Max(at => at % width) + 1, left.Max(at => at / width) + 1);
        var scale = (float)Size / Math.Max(part.Width, part.Height);
        using var logo = new Bitmap(Size, Size);
        using (var graphics = Graphics.FromImage(logo))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var (across, down) = (part.Width * scale, part.Height * scale);
            graphics.DrawImage(cut, new RectangleF((Size - across) / 2, (Size - down) / 2, across, down), part, GraphicsUnit.Pixel);
        }
        using var file = new MemoryStream();
        logo.Save(file, ImageFormat.Png);
        return $"data:image/png;base64,{Convert.ToBase64String(file.ToArray())}";
    }
}
