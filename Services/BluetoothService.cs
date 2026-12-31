using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace TouchCenter.Services;

internal sealed class BluetoothDeviceInfo
{
    public string Name { get; set; } = "";
    public ulong Address { get; set; }
    public bool Connected { get; set; }
    public bool IsClassic { get; set; }
    public bool IsBle { get; set; }
    public bool IsAudio { get; set; }
    public string ClassicDeviceId { get; set; } = "";
    public string BleDeviceId { get; set; } = "";

    public string AddressText
    {
        get
        {
            string hex = Address.ToString("X12");
            return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
        }
    }

    /// <summary>Audio headsets/speakers reconnect through the classic audio services; other devices use BLE GATT.</summary>
    public string Transport => IsAudio || (IsClassic && string.IsNullOrEmpty(BleDeviceId)) ? "classic"
        : IsBle && !string.IsNullOrEmpty(BleDeviceId) ? "ble" : "settings";

    public bool CanConnectHere => Transport != "settings";

    public string KindText => IsAudio ? global::TouchCenter.Services.Loc.T("蓝牙音频") : Transport == "ble" ? global::TouchCenter.Services.Loc.T("低功耗蓝牙（BLE）") : global::TouchCenter.Services.Loc.T("经典蓝牙");

    /// <summary>Stable UI key for list rows / busy state.</summary>
    public string Key => Address.ToString("X12");
}

internal readonly record struct BluetoothActionResult(bool Ok, string Message);

/// <summary>
/// Real paired-device chooser backend: WinRT BluetoothDevice / BluetoothLEDevice for live pairing and
/// connection status, BluetoothSetServiceState for classic audio reconnect, GattSession for BLE.
/// No cached fake state: every call reports what Windows actually returned.
/// </summary>
internal static class BluetoothService
{
    private const uint BLUETOOTH_SERVICE_DISABLE = 0;
    private const uint BLUETOOTH_SERVICE_ENABLE = 1;

    // A2DP Sink (0x110B) and Handsfree (0x111E): the audio profiles used by headsets / earbuds.
    private static readonly Guid[] AudioServiceGuids =
    {
        new("0000110b-0000-1000-8000-00805f9b34fb"),
        new("0000111e-0000-1000-8000-00805f9b34fb")
    };

    private sealed class BleLease
    {
        public BluetoothLEDevice? Device;
        public GattSession? Session;
    }

    private static readonly object LeaseGate = new();
    private static readonly Dictionary<ulong, BleLease> BleLeases = new();

    // ------------------------------------------------------------------ enumeration

    /// <summary>List paired classic and BLE devices (deduplicated by address) with real connection status.</summary>
    public static async Task<List<BluetoothDeviceInfo>> GetPairedDevicesAsync()
    {
        var map = new Dictionary<ulong, BluetoothDeviceInfo>();

        // Classic paired devices (A2DP / HFP headsets, HID, etc.).
        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            DeviceInformationCollection infos = await DeviceInformation.FindAllAsync(selector).AsTask().ConfigureAwait(false);
            foreach (DeviceInformation di in infos)
            {
                try
                {
                    using BluetoothDevice? bt = await BluetoothDevice.FromIdAsync(di.Id).AsTask().ConfigureAwait(false);
                    if (bt == null) continue;
                    ulong addr = bt.BluetoothAddress;
                    if (addr == 0) continue;
                    string name = FirstNonEmpty(bt.Name, di.Name, global::TouchCenter.Services.Loc.T("蓝牙设备"));
                    bool connected = bt.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    uint classOfDevice = 0;
                    try { classOfDevice = bt.ClassOfDevice.RawValue; } catch { }
                    bool audio = ((classOfDevice >> 8) & 0x1F) == 4 || IsAudioName(name);
                    Merge(map, addr, name, connected, classic: true, ble: false, audio: audio, classicId: di.Id, bleId: "");
                }
                catch (Exception ex)
                {
                    // Windows often returns two AEP entries per device; one can be stale / invalid.
                    AppLog.Info($"Bluetooth classic entry '{di.Name}' skipped: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Bluetooth classic enumeration failed: " + ex.Message);
        }

        // BLE paired devices (mice, keyboards, dongles, ...).
        try
        {
            string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            DeviceInformationCollection infos = await DeviceInformation.FindAllAsync(selector).AsTask().ConfigureAwait(false);
            foreach (DeviceInformation di in infos)
            {
                try
                {
                    using BluetoothLEDevice? ble = await BluetoothLEDevice.FromIdAsync(di.Id).AsTask().ConfigureAwait(false);
                    if (ble == null) continue;
                    ulong addr = ble.BluetoothAddress;
                    if (addr == 0) continue;
                    string name = FirstNonEmpty(ble.Name, di.Name, global::TouchCenter.Services.Loc.T("蓝牙设备"));
                    bool connected = ble.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    Merge(map, addr, name, connected, classic: false, ble: true, audio: false, classicId: "", bleId: di.Id);
                }
                catch (Exception ex)
                {
                    AppLog.Info($"Bluetooth LE entry '{di.Name}' skipped: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Bluetooth LE enumeration failed: " + ex.Message);
        }

        // Confirm audio capability for classic entries whose ClassOfDevice was not usable.
        foreach (var d in map.Values.Where(x => x.IsClassic && !x.IsAudio))
        {
            try { d.IsAudio = HasInstalledAudioService(d.Address); } catch { }
        }

        return map.Values
            .OrderByDescending(d => d.Connected)
            .ThenByDescending(d => d.IsAudio)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void Merge(Dictionary<ulong, BluetoothDeviceInfo> map, ulong addr, string name, bool connected,
        bool classic, bool ble, bool audio, string classicId, string bleId)
    {
        if (!map.TryGetValue(addr, out var d))
        {
            d = new BluetoothDeviceInfo { Address = addr, Name = name };
            map[addr] = d;
        }
        else if (string.IsNullOrWhiteSpace(d.Name) || d.Name == global::TouchCenter.Services.Loc.T("蓝牙设备") || d.Name == "蓝牙设备")
        {
            d.Name = name;
        }

        d.IsClassic |= classic;
        d.IsBle |= ble;
        d.IsAudio |= audio;
        d.Connected |= connected;
        if (classic && string.IsNullOrEmpty(d.ClassicDeviceId)) d.ClassicDeviceId = classicId;
        if (ble && string.IsNullOrEmpty(d.BleDeviceId)) d.BleDeviceId = bleId;
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private static bool IsAudioName(string name)
    {
        string n = name.ToLowerInvariant();
        return n.Contains("airdot") || n.Contains("buds") || n.Contains("headphone") || n.Contains("headset")
            || n.Contains("earphone") || n.Contains("speaker") || n.Contains("freebuds") || n.Contains("耳机");
    }

    // ------------------------------------------------------------------ connect / disconnect

    public static async Task<BluetoothActionResult> ConnectAsync(BluetoothDeviceInfo device)
    {
        if (device.Transport == "ble" && !string.IsNullOrEmpty(device.BleDeviceId))
            return await ConnectBleAsync(device).ConfigureAwait(false);
        if (device.Transport == "classic" && (device.IsAudio || device.IsClassic))
            return await Task.Run(() => ConnectClassic(device)).ConfigureAwait(false);
        return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("该设备请在系统蓝牙设置中连接"));
    }

    public static async Task<BluetoothActionResult> DisconnectAsync(BluetoothDeviceInfo device)
    {
        if (device.Transport == "ble" && !string.IsNullOrEmpty(device.BleDeviceId))
            return await DisconnectBleAsync(device).ConfigureAwait(false);
        if (device.Transport == "classic" && (device.IsAudio || device.IsClassic))
            return await Task.Run(() => DisconnectClassic(device)).ConfigureAwait(false);
        return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("请在系统蓝牙设置中断开该设备"));
    }

    /// <summary>Free all BLE GATT sessions on exit so the radio is not kept connected by this process.</summary>
    public static void Shutdown()
    {
        lock (LeaseGate)
        {
            foreach (var lease in BleLeases.Values) DisposeLease(lease, maintain: false);
            BleLeases.Clear();
        }
    }

    // ------------------------------------------------------------------ BLE (GATT session)

    private static async Task<BluetoothActionResult> ConnectBleAsync(BluetoothDeviceInfo device)
    {
        BluetoothLEDevice? ble = null;
        GattSession? session = null;
        try
        {
            ble = await BluetoothLEDevice.FromIdAsync(device.BleDeviceId).AsTask().ConfigureAwait(false);
            if (ble == null) return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("找不到该蓝牙设备，请刷新后重试"));
            if (ble.ConnectionStatus == BluetoothConnectionStatus.Connected)
            {
                ble.Dispose();
                return new BluetoothActionResult(true, device.Name + global::TouchCenter.Services.Loc.T(" 已连接"));
            }

            session = await GattSession.FromDeviceIdAsync(ble.BluetoothDeviceId).AsTask().ConfigureAwait(false);
            if (session == null)
            {
                ble.Dispose();
                return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("无法建立蓝牙连接会话"));
            }

            // Keeping a GATT session alive makes Windows initiate and hold the BLE connection.
            session.MaintainConnection = true;
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(400).ConfigureAwait(false);
                if (ble.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    SaveLease(device.Address, ble, session);
                    AppLog.Info($"BLE connected '{device.Name}' ({device.AddressText})");
                    return new BluetoothActionResult(true, device.Name + global::TouchCenter.Services.Loc.T(" 已连接"));
                }
            }

            AppLog.Info($"BLE connect timeout '{device.Name}' ({device.AddressText})");
            try { session.MaintainConnection = false; } catch { }
            session.Dispose();
            ble.Dispose();
            return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("未能连接：请确认设备已开机、在范围内后重试"));
        }
        catch (Exception ex)
        {
            AppLog.Info($"BLE connect '{device.Name}' failed: {ex.Message}");
            try { if (session != null) { session.MaintainConnection = false; session.Dispose(); } } catch { }
            try { ble?.Dispose(); } catch { }
            return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("连接失败：请确认设备已开机、在范围内"));
        }
    }

    private static async Task<BluetoothActionResult> DisconnectBleAsync(BluetoothDeviceInfo device)
    {
        BleLease? lease = null;
        lock (LeaseGate)
        {
            if (BleLeases.TryGetValue(device.Address, out lease)) BleLeases.Remove(device.Address);
        }
        if (lease == null)
            return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("该连接由系统或其他应用保持，请在系统蓝牙设置中断开"));

        DisposeLease(lease, maintain: false);
        await Task.Delay(450).ConfigureAwait(false);
        AppLog.Info($"BLE disconnect requested '{device.Name}' ({device.AddressText})");
        return new BluetoothActionResult(true, global::TouchCenter.Services.Loc.T("已断开 ") + device.Name);
    }

    private static void SaveLease(ulong address, BluetoothLEDevice ble, GattSession session)
    {
        BleLease? old = null;
        lock (LeaseGate)
        {
            if (BleLeases.TryGetValue(address, out old)) BleLeases.Remove(address);
            BleLeases[address] = new BleLease { Device = ble, Session = session };
        }
        if (old != null) DisposeLease(old, maintain: false);
    }

    private static void DisposeLease(BleLease lease, bool maintain)
    {
        try { if (lease.Session != null) { lease.Session.MaintainConnection = maintain; lease.Session.Dispose(); } } catch { }
        try { lease.Device?.Dispose(); } catch { }
        lease.Device = null;
        lease.Session = null;
    }

    // ------------------------------------------------------------------ classic audio (service state cycle)

    private static BluetoothActionResult ConnectClassic(BluetoothDeviceInfo device)
    {
        IntPtr hFind = IntPtr.Zero, hRadio = IntPtr.Zero;
        try
        {
            if (!OpenRadio(out hFind, out hRadio))
                return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("未找到蓝牙适配器"));
            var info = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(), Address = device.Address, szName = "" };
            uint gr = BluetoothGetDeviceInfo(hRadio, ref info);
            if (gr != 0) return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.F("未找到已配对的设备（{0}）",gr));
            if (info.fConnected) return new BluetoothActionResult(true, device.Name + global::TouchCenter.Services.Loc.T(" 已连接"));

            var installed = EnumerateInstalledServices(hRadio, ref info);
            // Windows' own reconnect is triggered by cycling the audio profile services: disable an
            // installed profile, then enable it again. Missing profiles are simply enabled (installed).
            foreach (Guid g in AudioServiceGuids)
            {
                Guid guid = g;
                if (installed.Contains(guid))
                {
                    uint dr = BluetoothSetServiceState(hRadio, ref info, ref guid, BLUETOOTH_SERVICE_DISABLE);
                    AppLog.Info($"BT classic disable {guid.ToString()[..8]} -> {dr}");
                    Thread.Sleep(140);
                }
                Guid ge = g;
                uint er = BluetoothSetServiceState(hRadio, ref info, ref ge, BLUETOOTH_SERVICE_ENABLE);
                AppLog.Info($"BT classic enable {ge.ToString()[..8]} -> {er}");
                Thread.Sleep(140);
            }

            for (int i = 0; i < 15; i++)
            {
                Thread.Sleep(400);
                var cur = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(), Address = device.Address, szName = "" };
                if (BluetoothGetDeviceInfo(hRadio, ref cur) == 0 && cur.fConnected)
                {
                    AppLog.Info($"BT classic connected '{device.Name}' after {(i + 1) * 400}ms");
                    return new BluetoothActionResult(true, device.Name + global::TouchCenter.Services.Loc.T(" 已连接"));
                }
            }

            AppLog.Info($"BT classic connect timeout '{device.Name}' ({device.AddressText})");
            return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("连接请求已发送，但设备未响应：请确认设备已开机并在范围内"));
        }
        catch (Exception ex)
        {
            AppLog.Info($"BT classic connect '{device.Name}' failed: {ex.Message}");
            return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("连接失败：请确认蓝牙已开启后重试"));
        }
        finally
        {
            CloseRadio(hFind, hRadio);
        }
    }

    private static BluetoothActionResult DisconnectClassic(BluetoothDeviceInfo device)
    {
        IntPtr hFind = IntPtr.Zero, hRadio = IntPtr.Zero;
        try
        {
            if (!OpenRadio(out hFind, out hRadio))
                return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("未找到蓝牙适配器"));
            var info = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(), Address = device.Address, szName = "" };
            uint gr = BluetoothGetDeviceInfo(hRadio, ref info);
            if (gr != 0) return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.F("未找到已配对的设备（{0}）",gr));

            var installed = EnumerateInstalledServices(hRadio, ref info);
            int changed = 0;
            foreach (Guid g in AudioServiceGuids)
            {
                if (!installed.Contains(g)) continue;
                Guid guid = g;
                uint dr = BluetoothSetServiceState(hRadio, ref info, ref guid, BLUETOOTH_SERVICE_DISABLE);
                AppLog.Info($"BT classic disconnect {guid.ToString()[..8]} -> {dr}");
                if (dr == 0) changed++;
                Thread.Sleep(160);
            }
            if (changed == 0) return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("该设备当前没有已连接的音频服务"));
            Thread.Sleep(500);
            return new BluetoothActionResult(true, global::TouchCenter.Services.Loc.T("已断开 ") + device.Name);
        }
        catch (Exception ex)
        {
            AppLog.Info($"BT classic disconnect '{device.Name}' failed: {ex.Message}");
            return new BluetoothActionResult(false, global::TouchCenter.Services.Loc.T("断开失败，请在系统蓝牙设置中操作"));
        }
        finally
        {
            CloseRadio(hFind, hRadio);
        }
    }

    private static bool HasInstalledAudioService(ulong address)
    {
        IntPtr hFind = IntPtr.Zero, hRadio = IntPtr.Zero;
        try
        {
            if (!OpenRadio(out hFind, out hRadio)) return false;
            var info = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(), Address = address, szName = "" };
            if (BluetoothGetDeviceInfo(hRadio, ref info) != 0) return false;
            var installed = EnumerateInstalledServices(hRadio, ref info);
            return AudioServiceGuids.Any(installed.Contains);
        }
        catch { return false; }
        finally { CloseRadio(hFind, hRadio); }
    }

    // ------------------------------------------------------------------ native helpers

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public uint dwSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS p, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothGetDeviceInfo(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtbi);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothEnumerateInstalledServices(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtbi,
        ref ushort pcServiceInout, [Out] Guid[]? pGuidServices);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtdi,
        ref Guid pGuidService, uint dwServiceFlags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr CloseHandle(IntPtr h);

    private static bool OpenRadio(out IntPtr hFind, out IntPtr hRadio)
    {
        var rp = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
        hFind = BluetoothFindFirstRadio(ref rp, out hRadio);
        if (hFind != IntPtr.Zero) return true;
        hRadio = IntPtr.Zero;
        return false;
    }

    private static void CloseRadio(IntPtr hFind, IntPtr hRadio)
    {
        if (hRadio != IntPtr.Zero) try { CloseHandle(hRadio); } catch { }
        if (hFind != IntPtr.Zero) try { BluetoothFindRadioClose(hFind); } catch { }
    }

    private static List<Guid> EnumerateInstalledServices(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO info)
    {
        var result = new List<Guid>();
        ushort count = 0;
        BluetoothEnumerateInstalledServices(hRadio, ref info, ref count, null);
        if (count == 0) return result;
        var arr = new Guid[count];
        ushort count2 = count;
        uint r = BluetoothEnumerateInstalledServices(hRadio, ref info, ref count2, arr);
        if (r == 0)
            for (int i = 0; i < Math.Min(count, count2); i++) result.Add(arr[i]);
        return result;
    }
}
