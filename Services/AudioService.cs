using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace TouchCenter.Services;

/// <summary>One active audio endpoint as shown in the output/input-device chooser.</summary>
internal sealed class AudioDeviceInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsDefault { get; init; }
}

/// <summary>One app (or "系统声音") in the volume mixer: grouped by process ID across its audio sessions.</summary>
internal sealed class AudioSessionInfo
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public float Volume { get; init; }
    public bool Muted { get; init; }
    public bool IsSystem { get; init; }
}

/// <summary>
/// Core Audio (WASAPI) helper: default playback device volume / mute, microphone mute, active
/// playback / recording-device enumeration, switching the default endpoint for either flow and
/// per-application volume control (audio sessions on the default playback device).
/// </summary>
internal sealed class AudioService : IDisposable
{
    private const int E_RENDER = 0;
    private const int E_CAPTURE = 1;
    private const int E_CONSOLE = 0;
    private const int CLSCTX_ALL = 23;
    private const int STGM_READ = 0;
    private const int DEVICE_STATE_ACTIVE = 1;
    private const ushort VT_BSTR = 8;
    private const ushort VT_LPWSTR = 31;

    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };
    private static readonly PROPERTYKEY PKEY_Device_DeviceDesc = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 2
    };

    private readonly object _sync = new();
    private IMMDeviceEnumerator? _enumerator;
    private IAudioEndpointVolume? _endpoint;
    private string _endpointDeviceId = "";
    private IAudioEndpointVolume? _micEndpoint;
    private string _micDeviceId = "";
    // Per-app sessions of the last GetRenderSessions() call, keyed by "pid:<n>" or "sys".
    private readonly Dictionary<string, List<ISimpleAudioVolume>> _sessionVolumes = new(StringComparer.Ordinal);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1;
        public ushort r2;
        public ushort r3;
        public IntPtr p;
        public IntPtr p2;
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // ---- Audio session (per-application volume) COM interfaces ----
    // IAudioSessionManager2 derives from IAudioSessionManager, so the two base methods must come first.

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
        [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr displayName);
        [PreserveSig] int SetDisplayName(IntPtr displayName, ref Guid eventContext);
        [PreserveSig] int GetIconPath(out IntPtr iconPath);
        [PreserveSig] int SetIconPath(IntPtr iconPath, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl (base)
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr displayName);
        [PreserveSig] int SetDisplayName(IntPtr displayName, ref Guid eventContext);
        [PreserveSig] int GetIconPath(out IntPtr iconPath);
        [PreserveSig] int SetIconPath(IntPtr iconPath, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr retVal);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr retVal);
        [PreserveSig] int GetProcessId(out uint retVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    /// <summary>Undocumented but long-standing COM interface used by the Windows sound UI to change the default endpoint.</summary>
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, out IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bVisible);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    private static void ReleaseCom(object? obj)
    {
        try
        {
            if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
        }
        catch
        {
        }
    }

    private bool EnsureEnumerator()
    {
        if (_enumerator != null) return true;
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("Audio enumerator init failed: " + ex.Message);
            _enumerator = null;
            return false;
        }
    }

    private static string ReadDeviceId(IMMDevice device)
    {
        try
        {
            return device.GetId(out string? id) == 0 && id != null ? id : "";
        }
        catch
        {
            return "";
        }
    }

    private bool EnsureEndpointCore()
    {
        if (!EnsureEnumerator()) return false;
        IMMDevice? device = null;
        try
        {
            int hr = _enumerator!.GetDefaultAudioEndpoint(E_RENDER, E_CONSOLE, out device);
            if (hr != 0 || device == null)
            {
                ReleaseEndpointCore();
                return false;
            }
            string id = ReadDeviceId(device);
            if (_endpoint != null && string.Equals(id, _endpointDeviceId, StringComparison.OrdinalIgnoreCase)) return true;
            ReleaseEndpointCore();
            var iid = IID_IAudioEndpointVolume;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object obj);
            if (hr != 0 || obj is not IAudioEndpointVolume endpoint)
            {
                ReleaseCom(obj);
                return false;
            }
            _endpoint = endpoint;
            _endpointDeviceId = id;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("Audio init failed: " + ex.Message);
            ReleaseEndpointCore();
            return false;
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    private bool EnsureMicEndpointCore()
    {
        if (!EnsureEnumerator()) return false;
        IMMDevice? device = null;
        try
        {
            int hr = _enumerator!.GetDefaultAudioEndpoint(E_CAPTURE, E_CONSOLE, out device);
            if (hr != 0 || device == null)
            {
                ReleaseMicEndpointCore();
                return false;
            }
            string id = ReadDeviceId(device);
            if (_micEndpoint != null && string.Equals(id, _micDeviceId, StringComparison.OrdinalIgnoreCase)) return true;
            ReleaseMicEndpointCore();
            var iid = IID_IAudioEndpointVolume;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object obj);
            if (hr != 0 || obj is not IAudioEndpointVolume endpoint)
            {
                ReleaseCom(obj);
                return false;
            }
            _micEndpoint = endpoint;
            _micDeviceId = id;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Info("Mic init failed: " + ex.Message);
            ReleaseMicEndpointCore();
            return false;
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    private void ReleaseEndpointCore()
    {
        ReleaseCom(_endpoint);
        _endpoint = null;
        _endpointDeviceId = "";
    }

    private void ReleaseMicEndpointCore()
    {
        ReleaseCom(_micEndpoint);
        _micEndpoint = null;
        _micDeviceId = "";
    }

    private void ReleaseSessionVolumesCore()
    {
        foreach (var list in _sessionVolumes.Values)
            foreach (var v in list) ReleaseCom(v);
        _sessionVolumes.Clear();
    }

    private void ResetCore()
    {
        ReleaseEndpointCore();
        ReleaseMicEndpointCore();
        ReleaseSessionVolumesCore();
        ReleaseCom(_enumerator);
        _enumerator = null;
    }

    /// <summary>Reads the current volume (0..1) and mute state of the default playback device.</summary>
    public bool TryGet(out float volume, out bool muted)
    {
        lock (_sync)
        {
            volume = 0f;
            muted = false;
            if (!EnsureEndpointCore()) return false;
            try
            {
                int hr = _endpoint!.GetMasterVolumeLevelScalar(out volume);
                if (hr != 0) { ReleaseEndpointCore(); return false; }
                hr = _endpoint.GetMute(out muted);
                if (hr != 0) { ReleaseEndpointCore(); return false; }
                volume = Math.Clamp(volume, 0f, 1f);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info("Audio read failed: " + ex.Message);
                ReleaseEndpointCore();
                return false;
            }
        }
    }

    public bool TrySetVolume(float volume)
    {
        lock (_sync)
        {
            if (!EnsureEndpointCore()) return false;
            try
            {
                var ctx = Guid.Empty;
                int hr = _endpoint!.SetMasterVolumeLevelScalar(Math.Clamp(volume, 0f, 1f), ref ctx);
                if (hr != 0) { AppLog.Info($"Audio SetVolume hr=0x{hr:X8}"); ReleaseEndpointCore(); return false; }
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info("Audio SetVolume failed: " + ex.Message);
                ReleaseEndpointCore();
                return false;
            }
        }
    }

    public bool TrySetMute(bool muted)
    {
        lock (_sync)
        {
            if (!EnsureEndpointCore()) return false;
            try
            {
                var ctx = Guid.Empty;
                int hr = _endpoint!.SetMute(muted, ref ctx);
                if (hr != 0) { AppLog.Info($"Audio SetMute hr=0x{hr:X8}"); ReleaseEndpointCore(); return false; }
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info("Audio SetMute failed: " + ex.Message);
                ReleaseEndpointCore();
                return false;
            }
        }
    }

    /// <summary>Reads the mute state of the default recording (microphone) device.</summary>
    public bool TryGetMicMuted(out bool muted)
    {
        lock (_sync)
        {
            muted = false;
            if (!EnsureMicEndpointCore()) return false;
            try
            {
                int hr = _micEndpoint!.GetMute(out muted);
                if (hr != 0) { ReleaseMicEndpointCore(); return false; }
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info("Mic mute read failed: " + ex.Message);
                ReleaseMicEndpointCore();
                return false;
            }
        }
    }

    public bool TrySetMicMuted(bool muted)
    {
        lock (_sync)
        {
            if (!EnsureMicEndpointCore()) return false;
            try
            {
                var ctx = Guid.Empty;
                int hr = _micEndpoint!.SetMute(muted, ref ctx);
                if (hr != 0) { AppLog.Info($"Mic SetMute hr=0x{hr:X8}"); ReleaseMicEndpointCore(); return false; }
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info("Mic SetMute failed: " + ex.Message);
                ReleaseMicEndpointCore();
                return false;
            }
        }
    }

    // ---- per-application volume (volume mixer) ----

    private sealed class SessionGroup
    {
        public string Key = "";
        public uint Pid;
        public bool IsSystem;
        public int BestPriority;
        public float Volume;
        public bool Muted;
        public string SessionName = "";
        public readonly List<ISimpleAudioVolume> Volumes = new();
    }

    private static void ResolveSessionProcess(uint pid, out string name, out string path)
    {
        name = "";
        path = "";
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            name = p.ProcessName;
            try
            {
                string? file = p.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(file))
                {
                    path = file!;
                    string? desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(file).FileDescription;
                    if (!string.IsNullOrWhiteSpace(desc)) name = desc!.Trim();
                }
            }
            catch
            {
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Lists the non-expired audio sessions on the default playback device, grouped by process ID
    /// (system sounds share the key "sys"). Keys stay valid for SetRenderSessionVolume / Mute until
    /// the next GetRenderSessions call.
    /// </summary>
    public List<AudioSessionInfo> GetRenderSessions()
    {
        lock (_sync)
        {
            var result = new List<AudioSessionInfo>();
            ReleaseSessionVolumesCore();
            if (!EnsureEnumerator()) return result;
            IMMDevice? device = null;
            object? managerObj = null;
            IAudioSessionEnumerator? sessionEnum = null;
            try
            {
                int hr = _enumerator!.GetDefaultAudioEndpoint(E_RENDER, E_CONSOLE, out device);
                if (hr != 0 || device == null)
                {
                    ReleaseEndpointCore();
                    return result;
                }
                var iid = IID_IAudioSessionManager2;
                hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object obj);
                if (hr != 0 || obj is not IAudioSessionManager2 manager)
                {
                    AppLog.Info($"Mixer session manager activate hr=0x{hr:X8}");
                    ReleaseCom(obj);
                    return result;
                }
                managerObj = obj;
                hr = manager.GetSessionEnumerator(out sessionEnum);
                if (hr != 0 || sessionEnum == null)
                {
                    AppLog.Info($"Mixer session enumerate hr=0x{hr:X8}");
                    return result;
                }
                if (sessionEnum.GetCount(out int count) != 0) return result;
                var groups = new Dictionary<string, SessionGroup>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl? control = null;
                    bool kept = false;
                    try
                    {
                        if (sessionEnum.GetSession(i, out control) != 0 || control == null) continue;
                        if (control.GetState(out int state) != 0) continue;
                        if (state == 2) continue; // AudioSessionStateExpired
                        if (control is not IAudioSessionControl2 control2) continue;
                        uint pid = 0;
                        control2.GetProcessId(out pid);
                        bool system = pid == 0 || control2.IsSystemSoundsSession() == 0;
                        if (control is not ISimpleAudioVolume volume) continue;
                        if (volume.GetMasterVolume(out float level) != 0) continue;
                        if (volume.GetMute(out bool muted) != 0) continue;

                        string key = system ? "sys" : "pid:" + pid;
                        if (!groups.TryGetValue(key, out SessionGroup? group))
                        {
                            group = new SessionGroup { Key = key, Pid = system ? 0 : pid, IsSystem = system };
                            if (!system)
                            {
                                try
                                {
                                    if (control2.GetDisplayName(out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
                                    {
                                        try { group.SessionName = Marshal.PtrToStringUni(ptr) ?? ""; }
                                        finally { try { CoTaskMemFree(ptr); } catch { } }
                                    }
                                }
                                catch
                                {
                                }
                            }
                            groups[key] = group;
                        }
                        // Prefer an active session's volume / mute for the group's displayed value.
                        int priority = state == 1 ? 2 : 1;
                        if (priority > group.BestPriority)
                        {
                            group.BestPriority = priority;
                            group.Volume = level;
                            group.Muted = muted;
                        }
                        group.Volumes.Add(volume);
                        kept = true;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Info("Mixer session read failed: " + ex.Message);
                    }
                    finally
                    {
                        if (!kept) ReleaseCom(control);
                    }
                }

                foreach (SessionGroup g in groups.Values)
                {
                    string name;
                    string path = "";
                    if (g.IsSystem)
                    {
                        name = global::TouchCenter.Services.Loc.T("系统声音");
                    }
                    else
                    {
                        ResolveSessionProcess(g.Pid, out name, out path);
                        if (!string.IsNullOrWhiteSpace(g.SessionName) && !g.SessionName.StartsWith("@", StringComparison.Ordinal))
                            name = g.SessionName.Trim();
                    }
                    if (string.IsNullOrWhiteSpace(name)) name = global::TouchCenter.Services.Loc.T("应用");
                    _sessionVolumes[g.Key] = g.Volumes;
                    result.Add(new AudioSessionInfo
                    {
                        Key = g.Key,
                        Name = name,
                        Path = path,
                        Volume = Math.Clamp(g.Volume, 0f, 1f),
                        Muted = g.Muted,
                        IsSystem = g.IsSystem
                    });
                }
            }
            catch (Exception ex)
            {
                AppLog.Info("Mixer session enumerate failed: " + ex.Message);
                ReleaseSessionVolumesCore();
                result.Clear();
            }
            finally
            {
                ReleaseCom(sessionEnum);
                ReleaseCom(managerObj);
                ReleaseCom(device);
            }
            return result
                .OrderBy(s => s.IsSystem ? 1 : 0)
                .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Sets the volume (0..1) of every session in the group (all sessions of that process).</summary>
    public bool SetRenderSessionVolume(string key, float volume)
    {
        lock (_sync)
        {
            if (!_sessionVolumes.TryGetValue(key, out List<ISimpleAudioVolume>? volumes) || volumes.Count == 0) return false;
            var ctx = Guid.Empty;
            float level = Math.Clamp(volume, 0f, 1f);
            bool ok = false;
            foreach (ISimpleAudioVolume v in volumes)
            {
                try
                {
                    if (v.SetMasterVolume(level, ref ctx) == 0) ok = true;
                }
                catch
                {
                }
            }
            return ok;
        }
    }

    /// <summary>Mutes / unmutes every session in the group (all sessions of that process).</summary>
    public bool SetRenderSessionMute(string key, bool muted)
    {
        lock (_sync)
        {
            if (!_sessionVolumes.TryGetValue(key, out List<ISimpleAudioVolume>? volumes) || volumes.Count == 0) return false;
            var ctx = Guid.Empty;
            bool ok = false;
            foreach (ISimpleAudioVolume v in volumes)
            {
                try
                {
                    if (v.SetMute(muted, ref ctx) == 0) ok = true;
                }
                catch
                {
                }
            }
            return ok;
        }
    }

    private string GetDefaultDeviceIdCore(int dataFlow)
    {
        IMMDevice? device = null;
        try
        {
            if (_enumerator == null) return "";
            if (_enumerator.GetDefaultAudioEndpoint(dataFlow, E_CONSOLE, out device) != 0 || device == null) return "";
            return ReadDeviceId(device);
        }
        catch
        {
            return "";
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    private static string GetFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out store) != 0 || store == null) return "";
            string? friendly = ReadStoreString(store, PKEY_Device_FriendlyName);
            if (!string.IsNullOrWhiteSpace(friendly)) return friendly.Trim();
            string? desc = ReadStoreString(store, PKEY_Device_DeviceDesc);
            if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
        }
        catch (Exception ex)
        {
            AppLog.Info("Audio device name failed: " + ex.Message);
        }
        finally
        {
            ReleaseCom(store);
        }
        return "";
    }

    private static string? ReadStoreString(IPropertyStore store, PROPERTYKEY key)
    {
        var pv = new PROPVARIANT();
        try
        {
            if (store.GetValue(ref key, out pv) != 0) return null;
            if (pv.vt == VT_LPWSTR && pv.p != IntPtr.Zero) return Marshal.PtrToStringUni(pv.p);
            if (pv.vt == VT_BSTR && pv.p != IntPtr.Zero) return Marshal.PtrToStringBSTR(pv.p);
            return null;
        }
        finally
        {
            try { PropVariantClear(ref pv); } catch { }
        }
    }

    /// <summary>Active playback devices, default device first.</summary>
    public List<AudioDeviceInfo> GetRenderDevices() => GetDevices(E_RENDER);

    /// <summary>Active recording (microphone) devices, default device first.</summary>
    public List<AudioDeviceInfo> GetCaptureDevices() => GetDevices(E_CAPTURE);

    private List<AudioDeviceInfo> GetDevices(int dataFlow)
    {
        lock (_sync)
        {
            var result = new List<AudioDeviceInfo>();
            if (!EnsureEnumerator()) return result;
            string defaultId = GetDefaultDeviceIdCore(dataFlow);
            IMMDeviceCollection? collection = null;
            try
            {
                int hr = _enumerator!.EnumAudioEndpoints(dataFlow, DEVICE_STATE_ACTIVE, out collection);
                if (hr != 0 || collection == null)
                {
                    AppLog.Info($"Audio EnumAudioEndpoints(flow={dataFlow}) hr=0x{hr:X8}");
                    return result;
                }
                hr = collection.GetCount(out uint count);
                if (hr != 0) return result;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice? device = null;
                    try
                    {
                        if (collection.Item(i, out device) != 0 || device == null) continue;
                        string id = ReadDeviceId(device);
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        string name = GetFriendlyName(device);
                        if (string.IsNullOrWhiteSpace(name)) name = (dataFlow == E_CAPTURE ? global::TouchCenter.Services.Loc.T("麦克风 ") : global::TouchCenter.Services.Loc.T("音频设备 ")) + (i + 1);
                        result.Add(new AudioDeviceInfo
                        {
                            Id = id,
                            Name = name,
                            IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                    catch (Exception ex)
                    {
                        AppLog.Info("Audio device read failed: " + ex.Message);
                    }
                    finally
                    {
                        ReleaseCom(device);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Info("Audio enumerate failed: " + ex.Message);
            }
            finally
            {
                ReleaseCom(collection);
            }
            return result
                .OrderByDescending(d => d.IsDefault)
                .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Make the given playback endpoint the system default (console + communications + multimedia roles).</summary>
    public bool TrySetDefaultRenderDevice(string deviceId) => TrySetDefaultDevice(deviceId, input: false);

    /// <summary>Make the given recording (microphone) endpoint the system default (console + communications + multimedia roles).</summary>
    public bool TrySetDefaultCaptureDevice(string deviceId) => TrySetDefaultDevice(deviceId, input: true);

    private bool TrySetDefaultDevice(string deviceId, bool input)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        string kind = input ? "input" : "output";
        lock (_sync)
        {
            object? com = null;
            try
            {
                com = new PolicyConfigClient();
                if (com is not IPolicyConfig policy)
                {
                    AppLog.Info("Audio PolicyConfig unavailable");
                    return false;
                }
                int hr = policy.SetDefaultEndpoint(deviceId, 0); // eConsole
                if (hr != 0)
                {
                    AppLog.Info($"Audio SetDefaultEndpoint({kind}) hr=0x{hr:X8}");
                    return false;
                }
                int hr2 = policy.SetDefaultEndpoint(deviceId, 1); // eCommunications
                if (hr2 != 0) AppLog.Info($"Audio SetDefaultEndpoint({kind},comm) hr=0x{hr2:X8}");
                int hr3 = policy.SetDefaultEndpoint(deviceId, 2); // eMultimedia
                if (hr3 != 0) AppLog.Info($"Audio SetDefaultEndpoint({kind},multimedia) hr=0x{hr3:X8}");
                // The next read must open the new default endpoint on the right flow.
                if (input) ReleaseMicEndpointCore();
                else ReleaseEndpointCore();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Info($"Audio SetDefaultDevice({kind}) failed: " + ex.Message);
                return false;
            }
            finally
            {
                ReleaseCom(com);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ResetCore();
        }
    }
}
