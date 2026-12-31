using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Radios;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace TouchCenter.Services;

internal sealed class NetworkState
{
    public bool? WifiOn { get; set; }
    public bool? BluetoothOn { get; set; }
    public bool? HotspotOn { get; set; }
    public bool? AirplaneOn { get; set; }
    public string WifiName { get; set; } = "";
}

internal readonly record struct ToggleResult(bool Ok, string Message);

/// <summary>
/// Real Wi-Fi / Bluetooth / mobile hotspot / airplane-mode state and direct toggles
/// (Windows Radio API + NetworkOperatorTetheringManager). No Settings app round-trips.
/// </summary>
internal static class NetworkStatusService
{
    private static bool _accessRequested;

    private static async Task<bool> EnsureAccessAsync()
    {
        if (_accessRequested) return true;
        try
        {
            var status = await Radio.RequestAccessAsync();
            _accessRequested = status == RadioAccessStatus.Allowed;
            if (!_accessRequested) AppLog.Info("Radio access not allowed: " + status);
            return _accessRequested;
        }
        catch (Exception ex)
        {
            AppLog.Info("Radio access request failed: " + ex.Message);
            return false;
        }
    }

    public static async Task<NetworkState> GetStatesAsync()
    {
        var state = new NetworkState();

        try
        {
            await EnsureAccessAsync();
            var radios = await Radio.GetRadiosAsync();
            if (radios != null)
            {
                bool anyRelevant = false;
                bool anyOn = false;
                foreach (var r in radios)
                {
                    try
                    {
                        if (r.Kind == RadioKind.WiFi && state.WifiOn == null) state.WifiOn = r.State == RadioState.On;
                        else if (r.Kind == RadioKind.Bluetooth && state.BluetoothOn == null) state.BluetoothOn = r.State == RadioState.On;
                        else if (r.Kind == RadioKind.MobileBroadband) { /* counted below */ }
                        else continue;

                        anyRelevant = true;
                        if (r.State == RadioState.On) anyOn = true;
                    }
                    catch
                    {
                        // Ignore individual radio failures and keep going.
                    }
                }
                if (anyRelevant) state.AirplaneOn = !anyOn;
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Radio status failed: " + ex.Message);
        }

        if (state.WifiOn == null)
        {
            try
            {
                var profiles = NetworkInformation.GetConnectionProfiles();
                state.WifiOn = profiles.Any(p => p.IsWlanConnectionProfile && p.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None);
            }
            catch (Exception ex)
            {
                AppLog.Info("Wi-Fi profile status failed: " + ex.Message);
            }
        }

        // Prefer the real system airplane-mode state; fall back to "all wireless radios off".
        bool? airplane = AirplaneMode.Read();
        if (airplane.HasValue) state.AirplaneOn = airplane;
        else if (state.AirplaneOn == null && state.WifiOn.HasValue && state.BluetoothOn.HasValue)
            state.AirplaneOn = state.WifiOn == false && state.BluetoothOn == false;

        try
        {
            var internet = NetworkInformation.GetInternetConnectionProfile();
            if (internet != null && internet.IsWlanConnectionProfile)
                state.WifiName = internet.ProfileName ?? "";
        }
        catch { }

        try
        {
            var mgr = CreateTetheringManager();
            if (mgr != null)
                state.HotspotOn = mgr.TetheringOperationalState == TetheringOperationalState.On;
            else
                state.HotspotOn = false;
        }
        catch (Exception ex)
        {
            AppLog.Info("Hotspot status failed: " + ex.Message);
        }

        return state;
    }

    private static NetworkOperatorTetheringManager? CreateTetheringManager()
    {
        ConnectionProfile? profile = null;
        try { profile = NetworkInformation.GetInternetConnectionProfile(); } catch { }
        if (profile == null)
        {
            try
            {
                profile = NetworkInformation.GetConnectionProfiles()
                    .FirstOrDefault(p => p.IsWlanConnectionProfile)
                    ?? NetworkInformation.GetConnectionProfiles().FirstOrDefault(p => p.NetworkAdapter != null);
            }
            catch { }
        }
        if (profile == null) return null;
        try { return NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile); }
        catch (Exception ex)
        {
            AppLog.Info("Tethering manager unavailable: " + ex.Message);
            return null;
        }
    }

    // ---------------------------------------------------------------- toggles

    public static async Task<ToggleResult> ToggleRadioAsync(RadioKind kind)
    {
        string label = kind == RadioKind.WiFi ? "Wi-Fi" : global::TouchCenter.Services.Loc.T("蓝牙");
        try
        {
            if (!await EnsureAccessAsync())
                return new ToggleResult(false, global::TouchCenter.Services.Loc.T("系统未允许控制") + label + global::TouchCenter.Services.Loc.T("，可在设置中开启权限"));
            var radios = await Radio.GetRadiosAsync();
            var radio = radios?.FirstOrDefault(r => r.Kind == kind);
            if (radio == null) return new ToggleResult(false, global::TouchCenter.Services.Loc.T("未找到") + label + global::TouchCenter.Services.Loc.T("无线设备"));

            bool turningOn = radio.State != RadioState.On;
            var status = await radio.SetStateAsync(turningOn ? RadioState.On : RadioState.Off);
            if (status != RadioAccessStatus.Allowed)
            {
                AppLog.Info($"ToggleRadio {label} -> {turningOn} denied: {status}");
                return new ToggleResult(false, global::TouchCenter.Services.Loc.F("{0}切换被系统拒绝",label));
            }

            // Whitelist: verify the radio really settled.
            bool nowOn = radio.State == RadioState.On;
            AppLog.Info($"ToggleRadio {label} -> {nowOn}");
            return new ToggleResult(true, nowOn ? global::TouchCenter.Services.Loc.F("{0}已开启",label) : global::TouchCenter.Services.Loc.F("{0}已关闭",label));
        }
        catch (Exception ex)
        {
            AppLog.Info($"ToggleRadio {label} failed: {ex.Message}");
            return new ToggleResult(false, global::TouchCenter.Services.Loc.F("{0}切换失败",label));
        }
    }

    public static async Task<ToggleResult> ToggleHotspotAsync()
    {
        try
        {
            var mgr = CreateTetheringManager();
            if (mgr == null) return new ToggleResult(false, global::TouchCenter.Services.Loc.T("没有可用的网络适配器，无法开启热点"));

            bool turningOn = mgr.TetheringOperationalState != TetheringOperationalState.On;
            NetworkOperatorTetheringOperationResult result = turningOn
                ? await mgr.StartTetheringAsync()
                : await mgr.StopTetheringAsync();

            bool nowOn = mgr.TetheringOperationalState == TetheringOperationalState.On || (turningOn && result.Status == TetheringOperationStatus.Success);
            AppLog.Info($"ToggleHotspot requested={(turningOn ? "On" : "Off")} status={result.Status} state={mgr.TetheringOperationalState} err='{result.AdditionalErrorMessage}'");

            if (result.Status != TetheringOperationStatus.Success)
            {
                string detail = string.IsNullOrWhiteSpace(result.AdditionalErrorMessage) ? "" : "：" + result.AdditionalErrorMessage;
                return new ToggleResult(false, (turningOn ? global::TouchCenter.Services.Loc.T("热点开启失败") : global::TouchCenter.Services.Loc.T("热点关闭失败")) + detail);
            }
            return new ToggleResult(true, nowOn ? global::TouchCenter.Services.Loc.T("移动热点已开启") : global::TouchCenter.Services.Loc.T("移动热点已关闭"));
        }
        catch (Exception ex)
        {
            AppLog.Info("ToggleHotspot failed: " + ex.Message);
            return new ToggleResult(false, global::TouchCenter.Services.Loc.T("移动热点切换失败（请确认 Wi-Fi 已开启）"));
        }
    }

    public static async Task<ToggleResult> ToggleAirplaneAsync()
    {
        // 1) Real system airplane mode through the RadioManagement compatibility adapter.
        bool? before = AirplaneMode.Read();
        if (before.HasValue)
        {
            bool accepted = AirplaneMode.Toggle();
            bool? after = AirplaneMode.Read();
            AppLog.Info($"ToggleAirplane(COM) before={before} accepted={accepted} after={after}");
            if (accepted && after.HasValue && after != before)
                return new ToggleResult(true, after.Value ? global::TouchCenter.Services.Loc.T("飞行模式已开启") : global::TouchCenter.Services.Loc.T("飞行模式已关闭"));
        }

        // 2) Fallback: drive every wireless radio through the public Radio API.
        try
        {
            if (!await EnsureAccessAsync())
                return new ToggleResult(false, global::TouchCenter.Services.Loc.T("系统未允许控制无线设备"));
            var radios = await Radio.GetRadiosAsync();
            var relevant = radios?.Where(r => r.Kind is RadioKind.WiFi or RadioKind.Bluetooth or RadioKind.MobileBroadband).ToList() ?? new List<Radio>();
            if (relevant.Count == 0) return new ToggleResult(false, global::TouchCenter.Services.Loc.T("未找到无线设备"));

            bool anyOn = relevant.Any(r => r.State == RadioState.On);
            var target = anyOn ? RadioState.Off : RadioState.On;
            bool allOk = true;
            foreach (var r in relevant)
            {
                try
                {
                    var status = await r.SetStateAsync(target);
                    if (status != RadioAccessStatus.Allowed) allOk = false;
                }
                catch (Exception ex)
                {
                    allOk = false;
                    AppLog.Info($"Airplane radio {r.Kind} failed: {ex.Message}");
                }
            }

            bool anyStillOn = false;
            try
            {
                var fresh = await Radio.GetRadiosAsync();
                anyStillOn = fresh != null && fresh.Any(r => r.Kind is RadioKind.WiFi or RadioKind.Bluetooth or RadioKind.MobileBroadband && r.State == RadioState.On);
            }
            catch { }

            bool airplaneNowOn = !anyStillOn;
            AppLog.Info($"ToggleAirplane(radios) -> {target}; airplaneNowOn={airplaneNowOn} allOk={allOk}");
            if (target == RadioState.On && anyStillOn) return new ToggleResult(true, global::TouchCenter.Services.Loc.T("飞行模式已关闭"));
            if (!allOk && target == RadioState.Off && anyStillOn) return new ToggleResult(false, global::TouchCenter.Services.Loc.T("部分无线设备未能关闭"));
            return new ToggleResult(true, airplaneNowOn ? global::TouchCenter.Services.Loc.T("飞行模式已开启（无线已关闭）") : global::TouchCenter.Services.Loc.T("飞行模式已关闭（无线已恢复）"));
        }
        catch (Exception ex)
        {
            AppLog.Info("ToggleAirplane failed: " + ex.Message);
            return new ToggleResult(false, global::TouchCenter.Services.Loc.T("飞行模式切换失败"));
        }
    }
}
