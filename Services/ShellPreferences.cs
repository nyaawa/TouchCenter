using System;
using System.Runtime.InteropServices;

namespace TouchCenter.Services;

/// <summary>
/// Windows Explorer "single-click to open an item" shell preference (Folder Options).
/// Persisted by the shell itself; toggled through SHGetSetSettings.
/// </summary>
internal static class ShellPreferences
{
    // SHELLSTATE is persisted as eight 32-bit fields, including its two bitfields.
    [StructLayout(LayoutKind.Sequential)]
    private struct ShellState
    {
        public uint Flags, Unused1, Unused2;
        public int Sort, Direction;
        public uint Version, Unused3, Flags2;
    }

    private const uint Mask = 0x80;                  // SSF_DOUBLECLICKINWEBVIEW (mask selects the same-named bit in fFlags)
    private const uint FlagDoubleClick = 0x20;       // fDoubleClickInWebView: set = double-click to open

    [DllImport("shell32.dll")]
    private static extern void SHGetSetSettings(ref ShellState state, uint mask, [MarshalAs(UnmanagedType.Bool)] bool set);

    public static bool SingleClick
    {
        get
        {
            try
            {
                var state = new ShellState();
                SHGetSetSettings(ref state, Mask, false);
                return (state.Flags & FlagDoubleClick) == 0;
            }
            catch (Exception ex)
            {
                AppLog.Info("ShellPreferences read failed: " + ex.Message);
                return false;
            }
        }
        set
        {
            try
            {
                var state = new ShellState();
                SHGetSetSettings(ref state, Mask, false);
                state.Flags = value
                    ? state.Flags & ~FlagDoubleClick
                    : state.Flags | FlagDoubleClick;
                SHGetSetSettings(ref state, Mask, true);
            }
            catch (Exception ex)
            {
                AppLog.Info("ShellPreferences write failed: " + ex.Message);
            }
        }
    }
}
