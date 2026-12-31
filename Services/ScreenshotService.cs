using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TouchCenter.Services;

/// <summary>
/// Screen capture (full screen, a window or a freeform region, physical pixels) saved as PNG to
/// Pictures\Screenshots and copied to the clipboard.
/// </summary>
internal static class ScreenshotService
{
    public static string SaveFullScreen(out int width, out int height)
    {
        Rectangle bounds = SystemInformation.VirtualScreen;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException(global::TouchCenter.Services.Loc.T("无法获取屏幕尺寸"));
        return SaveRegion(bounds, global::TouchCenter.Services.Loc.T("全屏截图"), out width, out height);
    }

    /// <summary>Capture the given physical-pixel screen rectangle (must lie on a visible monitor).</summary>
    public static string SaveRegion(Rectangle bounds, string namePrefix, out int width, out int height)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException(global::TouchCenter.Services.Loc.T("截图区域无效"));

        using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        // Same folder Windows itself uses for Win+PrtScn ("图片\Screenshots").
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
        Directory.CreateDirectory(dir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string path = Path.Combine(dir, $"{namePrefix}_{stamp}.png");
        for (int i = 2; File.Exists(path) && i < 100; i++)
            path = Path.Combine(dir, $"{namePrefix}_{stamp}_{i}.png");

        bmp.Save(path, ImageFormat.Png);
        width = bounds.Width;
        height = bounds.Height;

        try
        {
            // Do NOT use System.Windows.Forms.Clipboard.SetImage: on .NET 8 it leaks one HBITMAP
            // (~10 MB for a 2000x1200 screen) on every call, so repeated screenshots balloon the
            // process to hundreds of MB. Handing a CF_DIB global block to the clipboard directly
            // transfers ownership cleanly and keeps memory flat.
            if (!TrySetClipboardDib(bmp))
                AppLog.Info("Screenshot clipboard copy failed: clipboard busy or allocation failed");
        }
        catch (Exception ex)
        {
            AppLog.Info("Screenshot clipboard copy failed: " + ex.Message);
        }

        return path;
    }

    // ---- Win32 clipboard: CF_DIB (BITMAPINFOHEADER + bottom-up 24bpp pixels) ----
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private static bool TrySetClipboardDib(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        int rowBytes = ((w * 3 + 3) / 4) * 4;
        long imageBytes = (long)rowBytes * h;
        long totalBytes = 40 + imageBytes;
        if (imageBytes <= 0 || totalBytes > uint.MaxValue) return false;

        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        IntPtr hMem = IntPtr.Zero;
        try
        {
            hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)totalBytes);
            if (hMem == IntPtr.Zero) return false;
            IntPtr dst = GlobalLock(hMem);
            if (dst == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            try
            {
                var header = new byte[40];
                BitConverter.GetBytes(40).CopyTo(header, 0);                    // biSize
                BitConverter.GetBytes(w).CopyTo(header, 4);                     // biWidth
                BitConverter.GetBytes(h).CopyTo(header, 8);                     // biHeight (positive: bottom-up)
                BitConverter.GetBytes((short)1).CopyTo(header, 12);             // biPlanes
                BitConverter.GetBytes((short)24).CopyTo(header, 14);            // biBitCount
                BitConverter.GetBytes(0).CopyTo(header, 16);                    // biCompression = BI_RGB
                BitConverter.GetBytes((int)imageBytes).CopyTo(header, 20);      // biSizeImage
                Marshal.Copy(header, 0, dst, header.Length);

                var row = new byte[rowBytes]; // padding stays zero
                int stride = Math.Abs(data.Stride);
                int copyBytes = w * 3;
                for (int y = 0; y < h; y++)
                {
                    int srcRow = data.Stride > 0 ? h - 1 - y : y; // DIB rows are bottom-up
                    Marshal.Copy(data.Scan0 + srcRow * stride, row, 0, copyBytes);
                    Marshal.Copy(row, 0, dst + 40 + y * rowBytes, rowBytes);
                }
            }
            finally
            {
                GlobalUnlock(hMem);
            }

            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (!OpenClipboard(IntPtr.Zero))
                {
                    Thread.Sleep(30);
                    continue;
                }
                try
                {
                    EmptyClipboard();
                    if (SetClipboardData(CF_DIB, hMem) != IntPtr.Zero)
                    {
                        hMem = IntPtr.Zero; // ownership passed to the clipboard
                        return true;
                    }
                    return false;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            return false;
        }
        finally
        {
            bmp.UnlockBits(data);
            if (hMem != IntPtr.Zero) GlobalFree(hMem);
        }
    }
}
