using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TouchCenter.Services;

/// <summary>
/// The "省电" tile.
/// - Windows 11: the energy saver on / off switch (SUB_ENERGYSAVER / ESPOLICY: 0 = off, 1 = on),
///   written for AC + DC and re-applied with PowerSetActiveScheme.
/// - Windows 10: only two gears, 节电模式 (battery saver, the leaf / leftmost "最长续航" stop of the
///   battery flyout's 电池使用模式 slider) and 更好的性能 (power-mode overlay 00000000-…). 节电模式 is
///   switched the same way the flyout does it: an override (0 = force off, 1 = force on, 2 = automatic)
///   published to WNF_PO_ENERGY_SAVER_OVERRIDE, with the active state read from
///   SYSTEM_POWER_STATUS.SystemStatusFlag (bit 1 of WNF_PO_ENERGY_SAVER_STATE as fallback). Turning it on
///   or off also parks the power-mode overlay at 更好的性能, so switching 节电模式 off lands there. Any
///   other gear picked elsewhere (更长的续航 / 最佳性能) simply reads as "not in 节电模式" (tile unlit) and
///   is left alone until the tile is tapped again. Windows 10 keeps battery saver off while charging.
/// </summary>
internal static class PowerSaverService
{
    // Windows 11 energy saver (SUB_ENERGYSAVER).
    private static readonly Guid SubEnergySaver = new("de830923-a562-41af-a086-e3a2c6bad2da");
    private static readonly Guid EsPolicy = new("5c5bb349-ad29-4ee2-9d0b-2b25270f7a81");
    private const uint EnergySaverOff = 0;
    private const uint EnergySaverOn = 1;

    // Windows 10: battery saver (节电模式) + the "更好的性能" power-mode overlay.
    private static readonly Guid PowerModeBetterPerformance = Guid.Empty; // 更好的性能
    private static readonly Guid EnergySaverThreshold = new("e69653ca-cf7f-4f05-aa73-cb833fa90ad4"); // ESBATTTHRESHOLD
    private const ulong WnfPoEnergySaverOverride = 0x41C6013DA3BC3075;
    private const ulong WnfPoEnergySaverState = 0x41C6013DA3BC2075;
    private const int OverrideOff = 0;
    private const int OverrideOn = 1;
    private const int OverrideAutomatic = 2;
    private const int BatterySaverStateOnBit = 2; // WNF_PO_ENERGY_SAVER_STATE & 2 != 0 while saver is active
    private const byte BatteryFlagNoBattery = 0x80;
    private const uint DefaultBatterySaverThreshold = 20;

    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    // Note the nullable root key first argument on every Power* function: omitting it misaligns the stack.
    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerPolicy, ref Guid schemePersonalityGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint activeMinimum);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerPolicy, ref Guid schemePersonalityGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint activeMinimum);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr rootPowerPolicy, ref Guid schemePersonalityGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint activeMinimum);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerPolicy, ref Guid schemePersonalityGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint activeMinimum);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr rootPowerPolicy, ref Guid schemePersonalityGuid);

    // Windows 10 "电源模式" (overlay) API, used only to park the slider at 更好的性能 (00000000).
    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlaySchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

    // Windows 10 battery saver: an override published to WNF (the same state the battery flyout writes).
    [DllImport("ntdll.dll")]
    private static extern int RtlPublishWnfStateData(ulong stateName, IntPtr typeId, ref int buffer, int length, IntPtr explicitScope);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryWnfStateData(ref ulong stateName, IntPtr typeId, IntPtr explicitScope, ref uint changeStamp, [Out] int[] buffer, ref int bufferLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>True when the device is in the saving mode (Windows 10: 节电模式 only); null when it cannot be read.</summary>
    public static bool? IsOn()
    {
        try
        {
            if (IsWindows11) return ReadPlanIndex(SubEnergySaver, EsPolicy, EnergySaverOn);
            return ReadBatterySaver();
        }
        catch { return null; }
    }

    /// <summary>Switch the saving mode on / off; false when Windows refused or did not apply it.</summary>
    public static bool Set(bool on)
    {
        try
        {
            if (IsWindows11) return WritePlanIndex(SubEnergySaver, EsPolicy, on ? EnergySaverOn : EnergySaverOff);
            return SetBatterySaver(on);
        }
        catch { return false; }
    }

    /// <summary>
    /// True when turning the saver on cannot work right now only because the device is on AC power
    /// (Windows 10 keeps battery saver off while charging). The tile then explains instead of opening Settings.
    /// </summary>
    public static bool BlockedByAcPower(bool turningOn)
    {
        if (IsWindows11 || !turningOn) return false;
        return SystemParameters.TryGetStatus(out SystemPowerStatus status) && status.ACLineStatus != 0;
    }

    private static bool? ReadBatterySaver()
    {
        if (SystemParameters.TryGetStatus(out SystemPowerStatus status))
            return !SystemParameters.HasBattery(status) ? false : status.SystemStatusFlag != 0;
        return ReadBatterySaverWnf();
    }

    private static bool? ReadBatterySaverWnf()
    {
        try
        {
            ulong name = WnfPoEnergySaverState;
            uint stamp = 0;
            int[] buffer = new int[2];
            int length = buffer.Length * sizeof(int);
            int status = NtQueryWnfStateData(ref name, IntPtr.Zero, IntPtr.Zero, ref stamp, buffer, ref length);
            if (status == 0 && length >= sizeof(int)) return (buffer[0] & BatterySaverStateOnBit) != 0;
        }
        catch { }
        return null;
    }

    private static bool SetBatterySaver(bool on)
    {
        if (!SystemParameters.TryGetStatus(out SystemPowerStatus status)) return false;
        if (!SystemParameters.HasBattery(status)) return false;
        bool onBattery = status.ACLineStatus == 0; // 0 = offline (battery), 1 = online, 255 = unknown
        if (on && !onBattery) return false; // Windows 10 keeps battery saver off while charging

        // Park the 电源模式 overlay at 更好的性能 first, so leaving 节电模式 always lands on 更好的性能
        // (never back on 更长的续航 / 最佳性能 that happened to be selected before).
        if (PowerSetActiveOverlayScheme(PowerModeBetterPerformance) != 0) return false;

        // Windows would pick 节电模式 by itself at or below the threshold; only override when it would
        // choose otherwise, so auto-on at low charge keeps working (automatic clears our override).
        bool automatic = onBattery && status.BatteryLifePercent <= ReadBatterySaverThreshold();
        int value = on == automatic ? OverrideAutomatic : (on ? OverrideOn : OverrideOff);
        if (RtlPublishWnfStateData(WnfPoEnergySaverOverride, IntPtr.Zero, ref value, sizeof(int), IntPtr.Zero) != 0) return false;

        // Windows applies the override on its own power thread; give it a moment, then trust the real state.
        for (int i = 0; i < 14; i++)
        {
            Thread.Sleep(80);
            if (ReadBatterySaver() == on) break;
        }
        if (ReadBatterySaver() != on) return false;
        if (!on && TryGetPowerMode(out Guid mode) && mode != PowerModeBetterPerformance) return false;
        return true;
    }

    private static uint ReadBatterySaverThreshold()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr scheme) != 0 || scheme == IntPtr.Zero) return DefaultBatterySaverThreshold;
            try
            {
                Guid g = (Guid)Marshal.PtrToStructure(scheme, typeof(Guid))!;
                Guid s = SubEnergySaver, p = EnergySaverThreshold;
                if (PowerReadDCValueIndex(IntPtr.Zero, ref g, ref s, ref p, out uint value) == 0 && value <= 100) return value;
            }
            finally { LocalFree(scheme); }
        }
        catch { }
        return DefaultBatterySaverThreshold;
    }

    private static bool? ReadPlanIndex(Guid sub, Guid setting, uint saverIndex)
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr scheme) != 0 || scheme == IntPtr.Zero) return null;
        try
        {
            Guid g = (Guid)Marshal.PtrToStructure(scheme, typeof(Guid))!;
            Guid s = sub, p = setting;
            uint value;
            uint hr = SystemParameters.OnBattery
                ? PowerReadDCValueIndex(IntPtr.Zero, ref g, ref s, ref p, out value)
                : PowerReadACValueIndex(IntPtr.Zero, ref g, ref s, ref p, out value);
            if (hr != 0) return null;
            return value == saverIndex;
        }
        finally { LocalFree(scheme); }
    }

    private static bool WritePlanIndex(Guid sub, Guid setting, uint index)
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr scheme) != 0 || scheme == IntPtr.Zero) return false;
        try
        {
            Guid g = (Guid)Marshal.PtrToStructure(scheme, typeof(Guid))!;
            Guid s = sub, p = setting;
            if (PowerWriteACValueIndex(IntPtr.Zero, ref g, ref s, ref p, index) != 0) return false;
            PowerWriteDCValueIndex(IntPtr.Zero, ref g, ref s, ref p, index);
            return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
        }
        finally { LocalFree(scheme); }
    }

    private static bool TryGetPowerMode(out Guid mode)
    {
        mode = Guid.Empty;
        try { return PowerGetEffectiveOverlayScheme(out mode) == 0; }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag; // 1 while battery saver is on
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    private static class SystemParameters
    {
        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        public static bool TryGetStatus(out SystemPowerStatus status)
        {
            try { return GetSystemPowerStatus(out status); }
            catch { status = default; return false; }
        }

        public static bool HasBattery(SystemPowerStatus s) => (s.BatteryFlag & BatteryFlagNoBattery) == 0 && s.BatteryLifePercent <= 100;

        public static bool OnBattery
        {
            get { return TryGetStatus(out SystemPowerStatus s) && s.ACLineStatus == 0; }
        }
    }
}
