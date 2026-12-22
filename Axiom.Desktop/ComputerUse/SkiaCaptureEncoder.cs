using System.Runtime.InteropServices;
using Axiom.Core.ComputerUse;
using SkiaSharp;

namespace Axiom.Desktop.ComputerUse;

/// <summary>Scales a screenshot, draws the coordinate guides of the Windows app and makes it a JPEG.</summary>
internal sealed class SkiaCaptureEncoder : ICaptureEncoder
{
    public byte[] Encode(Picture picture, int width, int height, long quality)
    {
        using SKBitmap scaled = Scale(picture, width, height, guides: true);
        using SKData data = scaled.Encode(SKEncodedImageFormat.Jpeg, (int)quality);
        return data.ToArray();
    }

    public byte[] Png(Picture picture, int width, int height)
    {
        using SKBitmap scaled = Scale(picture, width, height, guides: false);
        using SKData data = scaled.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SKBitmap Scale(Picture picture, int width, int height, bool guides)
    {
        using var source = new SKBitmap(new SKImageInfo(picture.Width, picture.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        Marshal.Copy(picture.Bgra, 0, source.GetPixels(), picture.Width * picture.Height * 4);
        var scaled = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(scaled))
        using (SKImage image = SKImage.FromBitmap(source))
        {
            canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
            if (guides)
                DrawGuides(canvas, width, height);
        }
        return scaled;
    }

    private static void DrawGuides(SKCanvas canvas, int width, int height)
    {
        CoordinateGuides.Layout guides = CoordinateGuides.For(width, height);
        using var line = new SKPaint { Color = new SKColor(255, 200, 70, 55), StrokeWidth = 1 };
        using var back = new SKPaint { Color = new SKColor(28, 22, 18, 170) };
        using var ink = new SKPaint { Color = new SKColor(255, 214, 90, 235), IsAntialias = true };
        using SKTypeface face = SKTypeface.FromFamilyName(null, SKFontStyle.Bold);
        using var font = new SKFont(face, 10);
        foreach (int x in guides.Columns.Prepend(0))
            canvas.DrawLine(x + 0.5f, 0, x + 0.5f, guides.LineBottom, line);
        foreach (int y in guides.Rows.Prepend(0))
            canvas.DrawLine(0, y + 0.5f, width, y + 0.5f, line);
        foreach (CoordinateGuides.Label label in guides.Labels)
        {
            canvas.DrawRect(label.X, label.Y, font.MeasureText(label.Text) + 4, 12, back);
            canvas.DrawText(label.Text, label.X + 2, label.Y + 9.5f, SKTextAlign.Left, font, ink);
        }
    }
}
