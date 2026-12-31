using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using TouchCenter.Services;

namespace TouchCenter.Interop;

/// <summary>
/// Turns on the real, live Windows backdrop blur ("acrylic") for a window through the undocumented
/// SetWindowCompositionAttribute (WCA_ACCENT_POLICY).
/// The window is non-layered (AllowsTransparency=False) with WindowChrome GlassFrameThickness=-1
/// and a rounded window region (see MainWindow.UpdateWindowRegion). In that setup the accent blur
/// is painted by DWM only inside the region, so it follows the rounded silhouette, updates in real
/// time with whatever is behind the panel, and is captured normally by screen shots - no screen
/// scraping, no capture exclusion.
/// </summary>
internal static class AcrylicService
{
    private const int WcaAccentPolicy = 19;

    /// <summary>ACCENT_ENABLE_BLURBEHIND - gaussian blur behind (fallback).</summary>
    public const int AccentBlurBehind = 3;

    /// <summary>ACCENT_ENABLE_ACRYLICBLURBEHIND - Win10 acrylic (blur + tint + noise).</summary>
    public const int AccentAcrylic = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    /// <summary>
    /// Apply an accent state with a tint. GradientColor is AABBGGRR.
    /// Returns true when the system accepted the composition attribute.
    /// </summary>
    public static bool Enable(IntPtr hwnd, byte alpha, byte r, byte g, byte b, int state = AccentAcrylic)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var accent = new AccentPolicy
            {
                AccentState = state,
                AccentFlags = 0,
                GradientColor = (alpha << 24) | (b << 16) | (g << 8) | r,
                AnimationId = 0
            };

            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = ptr,
                    SizeOfData = size
                };
                int hr = SetWindowCompositionAttribute(hwnd, ref data);
                return hr != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Acrylic enable failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>Disable any accent state on the window (normal rendering).</summary>
    public static void Disable(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var accent = new AccentPolicy { AccentState = 0, AccentFlags = 0, GradientColor = 0, AnimationId = 0 };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData { Attribute = WcaAccentPolicy, Data = ptr, SizeOfData = size };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }
}
