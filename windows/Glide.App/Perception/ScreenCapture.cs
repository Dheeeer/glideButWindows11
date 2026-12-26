using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using Glide.Core;

namespace Glide.App.Perception;

/// Takes a screenshot of one region and scales it to the canvas. Glide's own windows are excluded from capture.
internal static class ScreenCapture
{
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public static byte[]? Capture(Canvas canvas)
    {
        try
        {
            var f = canvas.DisplayFrame;
            int w = (int)Math.Round(f.Width), h = (int)Math.Round(f.Height), cw = (int)canvas.Size.Width, ch = (int)canvas.Size.Height;
            using var full = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(full)) g.CopyFromScreen((int)Math.Round(f.X), (int)Math.Round(f.Y), 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            Bitmap picture = full;
            if (cw != w || ch != h)
            {
                picture = new Bitmap(cw, ch, PixelFormat.Format24bppRgb);
                using var g = Graphics.FromImage(picture);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingMode = CompositingMode.SourceCopy;
                using var edges = new ImageAttributes();
                edges.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe at the borders
                g.DrawImage(full, new Rectangle(0, 0, cw, ch), 0, 0, w, h, GraphicsUnit.Pixel, edges);
            }
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(Encoder.Quality, 60L);
            using var s = new MemoryStream();
            picture.Save(s, Jpeg, quality);
            if (picture != full) picture.Dispose();
            return s.ToArray();
        }
        catch (Exception e) // a locked screen, a UAC prompt, or no display
        {
            Log.Info("capture", e.Message);
            return null;
        }
    }
}
