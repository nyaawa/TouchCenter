using System;
using System.Management;

namespace TouchCenter.Services;

/// <summary>Internal display brightness through WMI (root\WMI, WmiMonitorBrightness / WmiMonitorBrightnessMethods).</summary>
internal static class BrightnessService
{
    public static bool TryGet(out int brightness)
    {
        brightness = -1;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    var value = mo["CurrentBrightness"];
                    if (value != null)
                    {
                        brightness = Math.Clamp(Convert.ToInt32(value), 0, 100);
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Brightness.Get failed: " + ex.Message);
        }
        return false;
    }

    public static bool TrySet(int brightness)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            bool any = false;
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    var args = new object[] { (uint)1, (byte)Math.Clamp(brightness, 0, 100) };
                    _ = mo.InvokeMethod("WmiSetBrightness", args);
                    any = true;
                }
            }
            if (!any) AppLog.Info("Brightness.Set: no WmiMonitorBrightnessMethods instance");
            return any;
        }
        catch (Exception ex)
        {
            AppLog.Info("Brightness.Set failed: " + ex.Message);
            return false;
        }
    }
}
