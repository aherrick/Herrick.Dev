using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Herrick.Dev.Providers;

namespace Herrick.Dev.Tests;

public sealed class LogoTests
{
    static readonly Rectangle Whole = new(0, 0, 120, 120);

    /// <summary>An icon as the App Store has them: a blue square on white, unless the test draws something else.</summary>
    public static byte[] Icon(Action<Graphics> draw = null)
    {
        using var image = new Bitmap(Whole.Width, Whole.Height);
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.White);
            (draw ?? (on => on.FillRectangle(Brushes.SteelBlue, 30, 30, 60, 60)))(graphics);
        }
        using var file = new MemoryStream();
        image.Save(file, ImageFormat.Png);
        return file.ToArray();
    }

    static Bitmap Cut(Action<Graphics> draw) => new(new MemoryStream(Convert.FromBase64String(Logo.From(Icon(draw)).Split(',')[1])));

    [Fact]
    public void TheBackgroundGoesAndTheLogoFillsTheSquare()
    {
        using var logo = Cut(graphics =>
        {
            // Many icons get slightly darker towards the bottom.
            using var back = new LinearGradientBrush(Whole, Color.White, Color.FromArgb(220, 230, 245), LinearGradientMode.Vertical);
            graphics.FillRectangle(back, Whole);
            graphics.FillEllipse(Brushes.SteelBlue, 40, 40, 40, 40);
        });
        Assert.Equal((64, 64), (logo.Width, logo.Height));
        Assert.Equal(Color.SteelBlue.ToArgb(), logo.GetPixel(32, 32).ToArgb());
        int Solid(int x, int y) => logo.GetPixel(x, y).A;
        Assert.Equal([255, 255, 255, 255], [Solid(32, 3), Solid(3, 32), Solid(60, 32), Solid(32, 60)]);
        Assert.Equal([0, 0, 0, 0], [Solid(1, 1), Solid(62, 1), Solid(1, 62), Solid(62, 62)]);
    }

    [Fact]
    public void GapsInALogoGoButItsLargeAreasStay()
    {
        using var logo = Cut(graphics =>
        {
            graphics.FillRectangle(Brushes.SteelBlue, 30, 30, 60, 60);
            graphics.FillRectangle(Brushes.White, 34, 34, 8, 8);
            graphics.FillRectangle(Brushes.White, 50, 50, 30, 30);
        });
        Assert.Equal(0, logo.GetPixel(8, 8).A);
        Assert.Equal(Color.White.ToArgb(), logo.GetPixel(37, 37).ToArgb());
    }

    [Fact]
    public void AnIconThatNeedsItsBackgroundKeepsIt()
    {
        // Nobody would see it on a dark card.
        Assert.Null(Logo.From(Icon(graphics => graphics.FillEllipse(Brushes.Black, 40, 40, 40, 40))));
        // The picture goes on to the edge.
        Assert.Null(Logo.From(Icon(graphics => graphics.FillRectangle(Brushes.SteelBlue, 0, 60, 120, 60))));
        // There's nothing on it.
        Assert.Null(Logo.From(Icon(_ => { })));
    }
}
