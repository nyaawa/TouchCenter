using System;
using System.Runtime.InteropServices;

namespace TouchCenter.Services;

/// <summary>
/// Screen rotation lock (Windows "旋转锁定"). Reading uses the documented AR_STATE flags from
/// GetAutoRotationState; writing uses the same user32 export the shell's rotation-lock toggle calls
/// (ordinal #2507, SetAutoRotationOrdinal(enableAutoRotation)). When that export is missing or Windows
/// refuses the change, callers fall back to the Display settings page instead of faking a local state.
/// </summary>
internal static class RotationLockService
{
    // AR_STATE flags: AR_ENABLED = 0, AR_DISABLED = 1, AR_SUPPRESSED = 2, AR_REMOTESESSION = 4,
    // AR_MULTIMON = 8, AR_NOSENSOR = 16, AR_NOT_SUPPORTED = 32, AR_DOCKED = 64, AR_LAPTOP = 128.
    private const uint Disabled = 0x1;
    private const uint NotAvailableMask = 0xFC; // any flag besides enabled / disabled

    [DllImport("user32.dll")]
    private static extern bool GetAutoRotationState(out uint state);

    [DllImport("user32.dll", EntryPoint = "#2507")]
    private static extern bool SetAutoRotationOrdinal([MarshalAs(UnmanagedType.Bool)] bool enableAutoRotation);

    /// <summary>Current rotation-lock state: Supported is false when this device cannot auto-rotate.</summary>
    public static (bool Supported, bool Locked) GetState()
    {
        try
        {
            if (!GetAutoRotationState(out uint state)) return (false, false);
            return ((state & NotAvailableMask) == 0, (state & Disabled) != 0);
        }
        catch
        {
            return (false, false);
        }
    }

    /// <summary>Lock or unlock rotation. Returns false when the system does not expose the setter.</summary>
    public static bool SetLocked(bool locked)
    {
        try
        {
            return SetAutoRotationOrdinal(!locked); // the export takes "auto-rotation enabled"
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }
}
