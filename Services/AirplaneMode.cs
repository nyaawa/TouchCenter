using System;
using System.Runtime.InteropServices;

namespace TouchCenter.Services;

/// <summary>
/// Optional Windows RadioManagement COM compatibility adapter used to read / toggle the
/// real "Airplane mode" system state. This is not a public SDK contract; when unavailable
/// or denied the caller falls back to toggling the individual radios via the public Radio API.
/// </summary>
internal static class AirplaneMode
{
    [ComImport, Guid("581333F6-28DB-41BE-BC7A-FF201F12F3F6")]
    private class RadioManagementApi { }

    [ComImport, Guid("DB3AFBFB-08E6-46C6-AA70-BF9A34C30AB7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRadioManager
    {
        [PreserveSig] int IsRMSupported(out int supported);
        [PreserveSig] int GetUIRadioInstances(out IntPtr instances);
        [PreserveSig] int GetSystemRadioState(out int radiosEnabled, out int hardwareState, out int reason);
        [PreserveSig] int SetSystemRadioState(int radiosEnabled);
    }

    private static T Use<T>(Func<IRadioManager, T> action)
    {
        var manager = (IRadioManager)new RadioManagementApi();
        try
        {
            Marshal.ThrowExceptionForHR(manager.IsRMSupported(out int supported));
            if (supported == 0) throw new NotSupportedException("RadioManagement not supported");
            return action(manager);
        }
        finally
        {
            Marshal.ReleaseComObject(manager);
        }
    }

    private static bool _comFailed;

    /// <summary>True = airplane mode on, False = off, null = cannot tell through this adapter.</summary>
    public static bool? Read()
    {
        try
        {
            return Use<bool?>(m =>
            {
                Marshal.ThrowExceptionForHR(m.GetSystemRadioState(out int radios, out _, out _));
                return radios is 0 or 1 ? radios == 0 : null;
            });
        }
        catch (Exception ex)
        {
            if (!_comFailed) { _comFailed = true; AppLog.Info("AirplaneMode read unavailable: " + ex.Message); }
            return null;
        }
    }

    /// <summary>Flip the real system airplane-mode state. Returns true when the call was accepted.</summary>
    public static bool Toggle()
    {
        try
        {
            return Use(m =>
            {
                Marshal.ThrowExceptionForHR(m.GetSystemRadioState(out int radios, out _, out _));
                if (radios is not (0 or 1)) return false;
                Marshal.ThrowExceptionForHR(m.SetSystemRadioState(radios == 0 ? 1 : 0));
                return true;
            });
        }
        catch (Exception ex)
        {
            if (!_comFailed) { _comFailed = true; AppLog.Info("AirplaneMode toggle unavailable: " + ex.Message); }
            return false;
        }
    }
}
