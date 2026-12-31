using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using ZXing;

namespace TouchCenter.Services;

/// <summary>QR code decoding (camera frame / image file / screen) with ZXing, all local.</summary>
internal static class QrDecoder
{
    public static string? Decode(byte[] bgra, int width, int height)
    {
        try
        {
            if (bgra == null || width <= 0 || height <= 0 || bgra.Length < width * height * 4) return null;
            var reader = new BarcodeReaderGeneric
            {
                AutoRotate = true,
                Options = new ZXing.Common.DecodingOptions
                {
                    TryHarder = true,
                    TryInverted = true,
                    PossibleFormats = new[] { BarcodeFormat.QR_CODE }
                }
            };
            return reader.Decode(bgra, width, height, RGBLuminanceSource.BitmapFormat.BGRA32)?.Text;
        }
        catch
        {
            return null;
        }
    }

    public static string? DecodeBitmap(Bitmap bitmap)
    {
        if (bitmap == null) return null;
        using var converted = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(converted))
        {
            graphics.DrawImageUnscaled(bitmap, 0, 0);
        }
        var data = converted.LockBits(new Rectangle(0, 0, converted.Width, converted.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int w = converted.Width, h = converted.Height;
            var pixels = new byte[checked(w * h * 4)];
            for (int row = 0; row < h; row++)
            {
                Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * w * 4, w * 4);
            }
            return Decode(pixels, w, h);
        }
        finally
        {
            converted.UnlockBits(data);
        }
    }

    public static string? DecodeFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var bitmap = new Bitmap(stream);
        return DecodeBitmap(bitmap);
    }

    /// <summary>Capture the primary screen and look for a QR code in it.</summary>
    public static string? DecodeScreen()
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        using var bitmap = new Bitmap(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height), PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }
        return DecodeBitmap(bitmap);
    }
}
