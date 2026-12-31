using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TouchCenter.Services;

internal sealed class WifiNetworkInfo
{
    public string Ssid { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public bool Connected { get; set; }
    public bool HasProfile { get; set; }
    public bool Connectable { get; set; }
    public bool Secured { get; set; }
    public int SignalQuality { get; set; }
    public int BssType { get; set; }
    public uint AuthAlgorithm { get; set; }
    public uint CipherAlgorithm { get; set; }

    public bool Enterprise => AuthAlgorithm is 3 or 6 or 8 or 11 or 12;

    public bool UnsupportedLegacySecurity =>
        Secured && !Enterprise && (AuthAlgorithm is 2 or 5 || CipherAlgorithm is 1 or 5);

    // DOT11_AUTH_ALGORITHM: 1 open, 4 WPA-PSK, 7 WPA2-PSK, 9 WPA3-SAE. OWE (10), Enterprise and
    // legacy WEP/Shared remain Windows Settings only, so a guessed profile can never be written.
    public bool SupportedPersonalSecurity => AuthAlgorithm switch
    {
        1 => !Secured,
        4 or 7 => Secured && CipherAlgorithm is 2 or 4,
        9 => Secured && CipherAlgorithm == 4,
        _ => false
    };

    /// <summary>Saved profiles can always be used; new profiles only for open / WPA-PSK / WPA2-PSK / WPA3-SAE.</summary>
    public bool CanConnectHere => HasProfile || (!Enterprise && !UnsupportedLegacySecurity && SupportedPersonalSecurity);
}

internal readonly record struct WifiConnectResult(bool Ok, string Message);

/// <summary>
/// Real Wi-Fi scan / saved-network list / profile creation / connect, using the native WLAN API.
/// Passwords are only written into a temporary per-user WLAN profile; they are never logged.
/// </summary>
internal static class WifiService
{
    private const uint WLAN_AVAILABLE_NETWORK_INCLUDE_ALL_ADHOC_PROFILES = 0x1;
    private const uint WLAN_AVAILABLE_NETWORK_INCLUDE_ALL_MANUAL_PROFILES = 0x2;
    private const int AvailableNetworkSize = 628;

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanScan(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetAvailableNetworkList(IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint WlanSetProfile(IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags, string strProfileXml,
        IntPtr strAllUserProfileSecurity, [MarshalAs(UnmanagedType.Bool)] bool bOverwrite, out uint pdwReasonCode, IntPtr pReserved);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint WlanGetProfile(IntPtr hClientHandle, ref Guid pInterfaceGuid, string strProfileName, IntPtr pReserved,
        out IntPtr pstrProfileXml, ref uint pdwFlags, out uint pdwGrantedAccess);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint WlanDeleteProfile(IntPtr hClientHandle, ref Guid pInterfaceGuid, string strProfileName, IntPtr pReserved);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint WlanConnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, ref WLAN_CONNECTION_PARAMETERS pConnectionParameters, IntPtr pReserved);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_CONNECTION_PARAMETERS
    {
        public int wlanConnectionMode; // wlan_connection_mode_profile = 0
        public string? strProfile;
        public IntPtr pDot11Ssid;
        public IntPtr pDesiredBssidList;
        public int dot11BssType; // dot11_BSS_type_ess = 1, ibss = 2, any = 3
        public uint dwFlags;
    }

    /// <summary>Read the available Wi-Fi list. When scan is true a real WlanScan is started and the cached list is polled.</summary>
    public static Task<List<WifiNetworkInfo>> GetNetworksAsync(bool scan, int waitMs = 2600)
        => Task.Run(() => GetNetworksCore(scan, waitMs));

    private static List<WifiNetworkInfo> GetNetworksCore(bool scan, int waitMs)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            if (!OpenHandle(out handle, out Guid iface)) return new List<WifiNetworkInfo>();
            if (scan)
            {
                uint sr = WlanScan(handle, ref iface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (sr != 0) AppLog.Info("WlanScan -> " + sr);
            }

            var result = Enumerate(handle, iface);
            if (!scan || waitMs <= 0) return result;

            string lastSig = Signature(result);
            int elapsed = 0;
            int stable = 0;
            while (elapsed < waitMs)
            {
                Thread.Sleep(300);
                elapsed += 300;
                var current = Enumerate(handle, iface);
                string sig = Signature(current);
                if (sig != lastSig)
                {
                    lastSig = sig;
                    result = current;
                    stable = 0;
                }
                else
                {
                    stable += 300;
                    if (elapsed >= 900 && stable >= 450)
                    {
                        result = current;
                        break;
                    }
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            AppLog.Info("WifiService.GetNetworks failed: " + ex.Message);
            return new List<WifiNetworkInfo>();
        }
        finally
        {
            if (handle != IntPtr.Zero) try { WlanCloseHandle(handle, IntPtr.Zero); } catch { }
        }
    }

    /// <summary>Connect to the network, creating a real Windows WLAN profile first when none exists.</summary>
    public static Task<WifiConnectResult> ConnectAsync(WifiNetworkInfo network, string? password)
        => Task.Run(() => ConnectCore(network, password));

    private static WifiConnectResult ConnectCore(WifiNetworkInfo network, string? password)
    {
        IntPtr handle = IntPtr.Zero;
        bool createdProfile = false;
        string profileName = network.ProfileName;
        try
        {
            if (network.Connected) return new WifiConnectResult(true, network.Ssid + global::TouchCenter.Services.Loc.T(" 已连接"));
            if (string.IsNullOrWhiteSpace(network.Ssid)) return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("无效的网络名称"));
            if (!network.HasProfile)
            {
                if (!network.CanConnectHere)
                    return new WifiConnectResult(false, network.Enterprise
                        ? global::TouchCenter.Services.Loc.T("该网络需要登录认证，请使用系统设置连接")
                        : global::TouchCenter.Services.Loc.T("该网络的加密方式需在系统设置中连接"));
                if (network.Secured)
                {
                    if (password == null) return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("请输入 Wi-Fi 密码"));
                    if (!IsValidPassphrase(password))
                        return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("Wi-Fi 密码需为 8–63 位字母、数字或符号"));
                }
            }

            if (!OpenHandle(out handle, out Guid iface))
                return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("未找到可用的 Wi-Fi 适配器"));

            // If the cached list was stale, re-check whether a profile appeared meanwhile.
            profileName = string.IsNullOrWhiteSpace(profileName) ? network.Ssid : profileName;
            if (!HasProfile(handle, iface, profileName))
            {
                if (!network.CanConnectHere)
                    return new WifiConnectResult(false, network.Enterprise
                        ? global::TouchCenter.Services.Loc.T("该网络需要登录认证，请使用系统设置连接")
                        : global::TouchCenter.Services.Loc.T("该网络的加密方式需在系统设置中连接"));
                if (network.Secured && (password == null || !IsValidPassphrase(password)))
                    return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("Wi-Fi 密码需为 8–63 位字母、数字或符号"));

                bool open = !network.Secured && network.AuthAlgorithm == 1;
                string xml = BuildProfileXml(network.Ssid, open, password, network.AuthAlgorithm, network.CipherAlgorithm);
                uint flags = 0;
                uint reason = 0;
                uint setResult = WlanSetProfile(handle, ref iface, flags, xml, IntPtr.Zero, true, out reason, IntPtr.Zero);
                if (setResult == 0)
                {
                    createdProfile = true;
                    AppLog.Info($"WlanSetProfile ok for '{network.Ssid}'");
                }
                else
                {
                    AppLog.Info($"WlanSetProfile -> {setResult} reason={reason}; trying netsh add profile");
                    if (!NetshAddProfile(xml, out int netshExit))
                    {
                        // It may already exist from a concurrent Windows action; only fail if it truly is absent.
                        if (!HasProfile(handle, iface, profileName))
                        {
                            AppLog.Info($"netsh add profile failed exit={netshExit}");
                            return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("无法创建网络配置，请使用系统设置连接"));
                        }
                    }
                    else
                    {
                        createdProfile = true;
                        AppLog.Info($"netsh add profile ok for '{network.Ssid}'");
                    }
                }
            }

            var cp = new WLAN_CONNECTION_PARAMETERS
            {
                wlanConnectionMode = 0, // profile
                strProfile = profileName,
                pDot11Ssid = IntPtr.Zero,
                pDesiredBssidList = IntPtr.Zero,
                dot11BssType = network.BssType is 1 or 2 ? network.BssType : 1,
                dwFlags = 0
            };
            uint connectResult = WlanConnect(handle, ref iface, ref cp, IntPtr.Zero);
            AppLog.Info($"WlanConnect '{network.Ssid}' profile='{profileName}' -> {connectResult}");
            if (connectResult != 0)
            {
                if (createdProfile) DeleteProfile(handle, iface, profileName);
                return new WifiConnectResult(false, connectResult == 1168
                    ? global::TouchCenter.Services.Loc.T("找不到网络配置，请刷新后重试")
                    : global::TouchCenter.Services.Loc.F("发起连接失败（错误码 {0}）",connectResult));
            }

            // Wait for the real association to settle on the requested SSID.
            for (int i = 0; i < 26; i++)
            {
                Thread.Sleep(500);
                var nets = Enumerate(handle, iface);
                var hit = nets.FirstOrDefault(n => string.Equals(n.Ssid, network.Ssid, StringComparison.Ordinal));
                if (hit is { Connected: true })
                {
                    AppLog.Info($"WlanConnect '{network.Ssid}' settled connected=true after {(i + 1) * 500}ms");
                    return new WifiConnectResult(true, network.Ssid + global::TouchCenter.Services.Loc.T(" 已连接"));
                }
            }

            AppLog.Info($"WlanConnect '{network.Ssid}' timed out");
            if (createdProfile) DeleteProfile(handle, iface, profileName);
            return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("连接超时：请检查密码或信号强度后重试"));
        }
        catch (Exception ex)
        {
            AppLog.Info("WifiService.Connect failed: " + ex.Message);
            return new WifiConnectResult(false, global::TouchCenter.Services.Loc.T("连接失败：") + ex.Message);
        }
        finally
        {
            if (handle != IntPtr.Zero) try { WlanCloseHandle(handle, IntPtr.Zero); } catch { }
        }
    }

    // ------------------------------------------------------------------ native helpers

    private static bool OpenHandle(out IntPtr handle, out Guid iface)
    {
        handle = IntPtr.Zero;
        iface = Guid.Empty;
        uint open = WlanOpenHandle(2, IntPtr.Zero, out _, out handle);
        if (open != 0 || handle == IntPtr.Zero)
        {
            AppLog.Info("WlanOpenHandle -> " + open);
            handle = IntPtr.Zero;
            return false;
        }

        uint er = WlanEnumInterfaces(handle, IntPtr.Zero, out IntPtr list);
        if (er != 0 || list == IntPtr.Zero)
        {
            AppLog.Info("WlanEnumInterfaces -> " + er);
            return false;
        }
        try
        {
            int count = Marshal.ReadInt32(list, 0);
            if (count <= 0) return false;
            // WLAN_INTERFACE_INFO_LIST: dwNumberOfItems(4), dwIndex(4), WLAN_INTERFACE_INFO[] at +8.
            // Each item: GUID(16) + WCHAR strInterfaceDescription[256] + WLAN_INTERFACE_STATE(4) = 532 bytes.
            byte[] bytes = new byte[16];
            int fallback = -1;
            for (int i = 0; i < count; i++)
            {
                Marshal.Copy(IntPtr.Add(list, 8 + i * 532), bytes, 0, 16);
                Guid g = new(bytes);
                int state = Marshal.ReadInt32(list, 8 + i * 532 + 16 + 512);
                if (fallback < 0) fallback = i;
                if (g != Guid.Empty && state == 1) { iface = g; break; } // connected interface first
            }
            if (iface == Guid.Empty && fallback >= 0)
            {
                Marshal.Copy(IntPtr.Add(list, 8 + fallback * 532), bytes, 0, 16);
                iface = new Guid(bytes);
            }
            return iface != Guid.Empty;
        }
        finally
        {
            WlanFreeMemory(list);
        }
    }

    private static List<WifiNetworkInfo> Enumerate(IntPtr handle, Guid iface)
    {
        var map = new Dictionary<string, WifiNetworkInfo>(StringComparer.Ordinal);
        uint flags = WLAN_AVAILABLE_NETWORK_INCLUDE_ALL_ADHOC_PROFILES | WLAN_AVAILABLE_NETWORK_INCLUDE_ALL_MANUAL_PROFILES;
        uint r = WlanGetAvailableNetworkList(handle, ref iface, flags, IntPtr.Zero, out IntPtr list);
        if (r != 0 || list == IntPtr.Zero) return new List<WifiNetworkInfo>();
        try
        {
            int count = Marshal.ReadInt32(list, 0);
            for (int i = 0; i < count; i++)
            {
                IntPtr p = IntPtr.Add(list, 8 + i * AvailableNetworkSize);
                uint ssidLen = (uint)Marshal.ReadInt32(p, 512);
                if (ssidLen == 0 || ssidLen > 32) continue;
                byte[] raw = new byte[ssidLen];
                Marshal.Copy(IntPtr.Add(p, 516), raw, 0, (int)ssidLen);
                string ssid = Encoding.UTF8.GetString(raw);
                if (string.IsNullOrWhiteSpace(ssid)) continue;

                string profile = ReadFixedUnicode(p, 256);
                uint dwNetFlags = (uint)Marshal.ReadInt32(p, 620);
                bool connected = (dwNetFlags & 0x1) != 0;
                bool hasProfile = (dwNetFlags & 0x2) != 0 || !string.IsNullOrEmpty(profile);
                int signal = Marshal.ReadInt32(p, 604);
                bool secured = Marshal.ReadInt32(p, 608) != 0;
                uint auth = (uint)Marshal.ReadInt32(p, 612);
                uint cipher = (uint)Marshal.ReadInt32(p, 616);
                int bssType = Marshal.ReadInt32(p, 548);
                bool connectable = Marshal.ReadInt32(p, 556) != 0;

                if (!map.TryGetValue(ssid, out var n))
                {
                    n = new WifiNetworkInfo { Ssid = ssid };
                    map[ssid] = n;
                }

                bool preferNew = (connected && !n.Connected) ||
                                 (connected == n.Connected && !string.IsNullOrEmpty(profile) && string.IsNullOrEmpty(n.ProfileName));
                if (preferNew)
                {
                    n.ProfileName = profile;
                    n.AuthAlgorithm = auth;
                    n.CipherAlgorithm = cipher;
                    n.BssType = bssType;
                    n.Connectable = connectable;
                }
                else
                {
                    if (string.IsNullOrEmpty(n.ProfileName) && !string.IsNullOrEmpty(profile)) n.ProfileName = profile;
                    if (!n.Connectable && connectable) { n.Connectable = true; n.BssType = bssType; }
                    if (n.AuthAlgorithm == 0) { n.AuthAlgorithm = auth; n.CipherAlgorithm = cipher; }
                }
                n.Connected |= connected;
                n.HasProfile |= hasProfile;
                n.Secured |= secured;
                if (signal > n.SignalQuality) n.SignalQuality = signal;
                if (n.BssType == 0) n.BssType = bssType;
            }
        }
        finally
        {
            WlanFreeMemory(list);
        }

        return map.Values
            .OrderByDescending(n => n.Connected)
            .ThenByDescending(n => n.HasProfile)
            .ThenByDescending(n => n.SignalQuality)
            .ThenBy(n => n.Ssid, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ReadFixedUnicode(IntPtr basePtr, int maxChars)
    {
        string s = Marshal.PtrToStringUni(basePtr, maxChars) ?? "";
        int nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }

    private static string Signature(List<WifiNetworkInfo> nets)
    {
        if (nets.Count == 0) return "0";
        return nets.Count + ":" + string.Join("|", nets.Select(n => $"{n.Ssid},{n.Connected},{n.HasProfile},{n.ProfileName},{n.SignalQuality}"));
    }

    private static bool HasProfile(IntPtr handle, Guid iface, string profileName)
    {
        uint flags = 0;
        uint access = 0;
        uint r = WlanGetProfile(handle, ref iface, profileName, IntPtr.Zero, out IntPtr xml, ref flags, out access);
        if (xml != IntPtr.Zero) WlanFreeMemory(xml);
        return r == 0;
    }

    private static void DeleteProfile(IntPtr handle, Guid iface, string profileName)
    {
        try
        {
            uint r = WlanDeleteProfile(handle, ref iface, profileName, IntPtr.Zero);
            AppLog.Info($"WlanDeleteProfile '{profileName}' -> {r}");
        }
        catch { }
    }

    public static bool IsValidPassphrase(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8 || password.Length > 63) return false;
        foreach (char c in password)
            if (c < 0x20 || c > 0x7E) return false; // WPA passphrase: 8..63 printable ASCII characters
        return true;
    }

    private static string BuildProfileXml(string ssid, bool open, string? password, uint authAlgorithm, uint cipherAlgorithm)
    {
        string auth = open ? "open" : authAlgorithm switch
        {
            4 => "WPAPSK",
            7 => "WPA2PSK",
            9 => "WPA3SAE",
            _ => throw new InvalidOperationException("Unsupported authentication algorithm " + authAlgorithm)
        };
        string encryption = open ? "none" : cipherAlgorithm == 2 ? "TKIP" : "AES";
        string name = SecurityElement.Escape(ssid) ?? ssid;
        string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(ssid));
        string securityXml = open
            ? "<authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption>"
            : $"<authEncryption><authentication>{auth}</authentication><encryption>{encryption}</encryption><useOneX>false</useOneX></authEncryption>" +
              $"<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{SecurityElement.Escape(password ?? "")}</keyMaterial></sharedKey>";

        return "<?xml version=\"1.0\"?>\r\n" +
               "<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">\r\n" +
               $"\t<name>{name}</name>\r\n" +
               "\t<SSIDConfig>\r\n\t\t<SSID>\r\n" +
               $"\t\t\t<hex>{hex}</hex>\r\n\t\t\t<name>{name}</name>\r\n" +
               "\t\t</SSID>\r\n\t</SSIDConfig>\r\n" +
               "\t<connectionType>ESS</connectionType>\r\n" +
               "\t<connectionMode>auto</connectionMode>\r\n" +
               "\t<MSM>\r\n\t\t<security>\r\n\t\t\t" + securityXml + "\r\n\t\t</security>\r\n\t</MSM>\r\n" +
               "</WLANProfile>\r\n";
    }

    private static bool NetshAddProfile(string xml, out int exitCode)
    {
        exitCode = -1;
        string? file = null;
        try
        {
            file = Path.Combine(Path.GetTempPath(), "TouchCenter_wlan_" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(file, xml, new UTF8Encoding(false));
            var psi = new ProcessStartInfo("netsh.exe", $"wlan add profile filename=\"{file}\" user=current")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            _ = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(true); } catch { }
                return false;
            }
            exitCode = proc.ExitCode;
            return exitCode == 0;
        }
        catch (Exception ex)
        {
            AppLog.Info("NetshAddProfile failed: " + ex.Message);
            return false;
        }
        finally
        {
            if (file != null) try { File.Delete(file); } catch { }
        }
    }
}
