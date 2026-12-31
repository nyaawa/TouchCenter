using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TouchCenter.Interop;

namespace TouchCenter.Services;

internal static class IconLoader
{
    private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    /// <summary>Extracts a 48px shell icon for a file, shortcut or folder. Returns null for shell: URIs / non filesystem targets.</summary>
    public static ImageSource? LoadIcon(string? target, int size = 48)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(target)) return null;
            string path = target.Trim().Trim('"');
            if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return null;
            if (path.Contains("://") || path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase)) return null;
            if (!File.Exists(path) && !Directory.Exists(path)) return null;

            // Preferred: 48px icon from the system image list.
            var info = new NativeMethods.SHFILEINFO();
            uint cb = (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>();
            IntPtr res = NativeMethods.SHGetFileInfo(path, NativeMethods.FILE_ATTRIBUTE_NORMAL, ref info, cb, NativeMethods.SHGFI_SYSICONINDEX);
            if (res != IntPtr.Zero && info.iIcon >= 0)
            {
                var iid = IID_IImageList;
                if (NativeMethods.SHGetImageList(NativeMethods.SHIL_EXTRALARGE, ref iid, out var imageList) == 0 && imageList != null)
                {
                    try
                    {
                        IntPtr hIcon = IntPtr.Zero;
                        if (imageList.GetIcon(info.iIcon, NativeMethods.ILD_TRANSPARENT, ref hIcon) == 0 && hIcon != IntPtr.Zero)
                        {
                            try { return BitmapFromHIcon(hIcon); }
                            finally { NativeMethods.DestroyIcon(hIcon); }
                        }
                    }
                    finally
                    {
                        try { Marshal.ReleaseComObject(imageList); } catch { }
                    }
                }
            }

            // Fallback: classic 32px icon.
            info = new NativeMethods.SHFILEINFO();
            res = NativeMethods.SHGetFileInfo(path, 0, ref info, cb, NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);
            if (res != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                try { return BitmapFromHIcon(info.hIcon); }
                finally { NativeMethods.DestroyIcon(info.hIcon); }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Icon load failed: " + ex.Message);
        }
        return null;
    }

    private static BitmapSource? BitmapFromHIcon(IntPtr hIcon)
    {
        var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        src.Freeze();
        return src;
    }
}
