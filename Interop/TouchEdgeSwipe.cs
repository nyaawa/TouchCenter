using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TouchCenter.Services;

namespace TouchCenter.Interop;

/// <summary>
/// Observes the touchscreen through Raw Input (HID digitizer, usage page 0x0D / usage 0x04) and
/// recognizes one-finger swipes that start at the very top edge of the primary screen, anywhere
/// along the edge. Nothing is consumed and no window sits in harm's way: the touch keeps going to
/// whatever app is underneath, exactly like the Windows edge gestures. Recognized swipes are
/// reported after the finger lifts, so the panel does not steal focus in the middle of a touch.
///
/// Raw HID reports are parsed as a snapshot of every contact slot (per-link Tip Switch + X/Y +
/// contact id), never as a stream that assumes a single link. That way both report styles work:
/// a lift report whose contact count is 0, one that keeps a stale count but clears Tip Switch, and
/// hybrid-mode continuation reports (contact count 0 carrying later contacts).
///
/// Raw coordinates are mapped to primary-screen pixels using the digitizer's rotation from
/// GetPointerDevices (re-read on every touch-down, so a display rotation is picked up) and the
/// physical size from GetPointerDeviceRects sets the start band.
/// </summary>
internal sealed class TouchEdgeSwipe : IDisposable
{
    // ---- Win32 / HID constants ----
    private const ushort UsagePageGenericDesktop = 0x01;
    private const ushort UsagePageDigitizer = 0x0D;
    private const ushort UsageTouchScreen = 0x04;
    private const ushort UsageX = 0x30;
    private const ushort UsageY = 0x31;
    private const ushort UsageTipSwitch = 0x42;
    private const ushort UsageContactId = 0x51;
    private const ushort UsageContactCount = 0x54;

    private const uint RidevRemove = 0x00000001;
    private const uint RidevInputSink = 0x00000100;
    private const uint RidevDevNotify = 0x00002000;
    private const uint RimTypeMouse = 0;
    private const uint RimTypeHid = 2;
    private const ushort UsagePageMouse = 0x01;
    private const ushort UsageMouse = 0x02;
    private const ushort MouseButtonDownMask = 0x0001 | 0x0004 | 0x0010 | 0x0040 | 0x0100; // L, R, M, X1, X2
    private const uint RidInput = 0x10000003;
    private const uint RidiPreparsedData = 0x20000005;
    private const uint RidiDeviceName = 0x20000007;
    private const uint WmInput = 0x00FF;
    private const uint WmInputDeviceChange = 0x00FE;
    private const int GidcArrival = 1;
    private const int GidcRemoval = 2;
    private const int HidpStatusSuccess = 0x00110000;
    private const int HidpInput = 0;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int ErrorClassAlreadyExists = 1410;
    private static readonly IntPtr HwndMessage = new(-3);

    // POINTER_DEVICE_INFO on x64 is 1080 bytes: orientation DWORD at 0, device handle at 8.
    private const int PointerDeviceInfoStride = 1080;

    // ---- Gesture tuning (physical pixels on the primary screen) ----
    // Start band: contact must begin within ~3 mm of the top edge (falls back to 2 % of the
    // screen height when the digitizer reports no physical size). On a 1200 px / ~144 mm tall
    // side this is ~25 px, so it is deliberately independent of the visible handle line.
    private const double StartBandMm = 3.0;
    private const double StartBandFraction = 0.02;
    private const int MinStartBandPx = 12;
    private const int MaxStartBandPx = 72;
    // Direction is decided once, when the contact first leaves this slop: mostly downward admits it.
    private const int EntrySlopPx = 12;
    // Once admitted, the contact must travel this far downward within TriggerTimeMs (measured from
    // touch-down), while staying mostly downward. Fast flicks cross both thresholds in one report.
    private const int TriggerDistancePx = 28;
    private const ulong TriggerTimeMs = 1200;

    private static readonly bool AllowVirtualTouch =
        string.Equals(Environment.GetEnvironmentVariable("TOUCHCENTER_ALLOW_VIRTUAL_TOUCH"), "1", StringComparison.Ordinal);

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string? lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    // RAWMOUSE (24 bytes on x64): the union of ulButtons / (usButtonFlags, usButtonData) sits at offset 4.
    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    // HIDP_VALUE_CAPS (72 bytes): fields up to PhysicalMax, then the Range variant of the union.
    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_VALUE_CAPS
    {
        public ushort UsagePage;
        public byte ReportID;
        public byte IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        public byte IsRange;
        public byte IsStringRange;
        public byte IsDesignatorRange;
        public byte IsAbsolute;
        public byte HasNull;
        public byte Reserved;
        public ushort BitSize;
        public ushort ReportCount;
        public ushort Reserved2a;
        public ushort Reserved2b;
        public ushort Reserved2c;
        public ushort Reserved2d;
        public ushort Reserved2e;
        public uint UnitsExp;
        public uint Units;
        public int LogicalMin;
        public int LogicalMax;
        public int PhysicalMin;
        public int PhysicalMax;
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetRawInputDeviceInfoW(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] valueCaps, ref uint valueCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, [Out] ushort[] usageList,
        ref uint usageLength, IntPtr preparsedData, IntPtr report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint usageValue, IntPtr preparsedData, IntPtr report, uint reportLength);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerDevices(ref uint deviceCount, IntPtr pointerDevices);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerDeviceRects(IntPtr device, out RECT pointerDeviceRect, out RECT displayRect);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private const string ClassName = "TouchCenter.RawTouchEdge";

    /// <summary>One per-contact link collection (finger slot) of a digitizer.</summary>
    private sealed class ContactSlot
    {
        public ushort Link;
        public bool HasContactId;
        public int XMin, XMax, YMin, YMax;
    }

    private struct ActiveContact
    {
        public int SlotIndex;
        public uint X, Y;
        public uint Id;
        public bool HasId;
    }

    private enum Phase { Idle, Tracking, PendingLift }

    private sealed class Digitizer
    {
        public IntPtr Handle;
        public IntPtr Preparsed;
        public bool Usable;
        public bool WarnedUsages;
        public bool WarnedValues;
        public string Name = "";
        public readonly List<ContactSlot> Slots = new();
        public bool HasContactCount;
        public ushort ContactCountCollection;
        public uint UsageListLength = 32;
        public int XMin, XMax, YMin, YMax;
        // Windows' touch-injection digitizer ("Microsoft HID RID") writes raw X/Y equal to screen
        // pixels (verified: injecting (1500,600) yields raw X=1500, Y=600 and pixel (1500,600)),
        // regardless of the generic logical range in its descriptor.
        public bool RawIsScreenPixels;

        // Orientation state (refreshed on every touch-down).
        public int Rotation = 1; // DISPLAYCONFIG_ROTATION: 1 identity, 2 90 CW, 3 180, 4 270 CW
        public int LoggedRotation = -1;
        public bool OrientationLogged;
        public double ScreenYSpanMm;
        public bool RectsOk;

        // Gesture state for this device (one primary contact at a time, shared across slots).
        public readonly List<ActiveContact> Active = new(8);
        public bool ContactDown;
        public bool BlockedUntilLift;
        public Phase Phase;
        public bool Entered;
        public bool InStartBand;
        public bool Candidate;
        public long StartTimestamp;
        public long LastReportTimestamp;
        public int StartX, StartY, LastX, LastY;
        public uint ActiveId;
        public bool ActiveHasId;
        public int ScreenW = 1, ScreenH = 1, BandPx;
    }

    private readonly Dictionary<IntPtr, Digitizer> _devices = new();
    private WndProcDelegate? _wndProc;
    private IntPtr _hwnd;
    private byte[] _inputBuffer = new byte[512];
    private ushort[] _usageBuffer = new ushort[32];
    private bool _disposed;
    private bool _reportedFirst;
    private readonly HashSet<IntPtr> _loggedDevices = new();

    /// <summary>Raised on the UI thread after a top-edge swipe is completed (finger lifted).</summary>
    public event Action? SwipedDown;

    /// <summary>
    /// Raised for every fresh finger contact on the touchscreen with its primary-screen physical
    /// pixel position and whether it may be the start of a pull-to-open gesture (candidate).
    /// Used to collapse the open panel when a finger touches anywhere outside it, independent of
    /// window activation. Pull candidates are skipped: they belong to the top edge gesture.
    /// </summary>
    public event Action<int, int, bool>? ContactDown;

    /// <summary>
    /// Raised when a physical mouse button goes down anywhere on screen (Raw Input, observing only),
    /// with the cursor position in physical pixels. Touch-promoted mouse messages do not produce
    /// Raw Input, so this only fires for real mice / touchpads.
    /// </summary>
    public event Action<int, int>? MouseButtonDown;

    /// <summary>
    /// Optional filter for pull-to-open candidates: receives the contact's starting screen pixel.
    /// Return false to ignore that contact (白条下拉 mode ignores starts outside the handle zone).
    /// </summary>
    public Func<int, int, bool>? StartFilter { get; set; }

    public void Start()
    {
        if (_hwnd != IntPtr.Zero) return;
        try
        {
            IntPtr hInstance = GetModuleHandleW(null);
            _wndProc = WndProc;
            var wc = new WNDCLASSW
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = ClassName
            };
            ushort atom = RegisterClassW(ref wc);
            if (atom == 0 && Marshal.GetLastWin32Error() != ErrorClassAlreadyExists)
            {
                AppLog.Info("TouchEdge RegisterClass failed: " + Marshal.GetLastWin32Error());
                return;
            }

            _hwnd = CreateWindowExW(0, ClassName, "TouchCenter Raw Touch Edge", 0, 0, 0, 0, 0,
                HwndMessage, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                AppLog.Info("TouchEdge CreateWindowEx failed: " + Marshal.GetLastWin32Error());
                return;
            }

            var devices = new[]
            {
                // Mouse: tells real physical mouse input apart from touch-promoted mouse messages
                // (those never produce Raw Input) and reports clicks outside our windows.
                new RAWINPUTDEVICE
                {
                    usUsagePage = UsagePageMouse,
                    usUsage = UsageMouse,
                    dwFlags = RidevInputSink,
                    hwndTarget = _hwnd
                },
                new RAWINPUTDEVICE
                {
                    usUsagePage = UsagePageDigitizer,
                    usUsage = UsageTouchScreen,
                    dwFlags = RidevInputSink | RidevDevNotify,
                    hwndTarget = _hwnd
                }
            };
            uint size = (uint)Marshal.SizeOf<RAWINPUTDEVICE>();
            if (!RegisterRawInputDevices(devices, (uint)devices.Length, size))
            {
                AppLog.Info("TouchEdge raw input registration failed: " + Marshal.GetLastWin32Error());
            }
            else
            {
                AppLog.Info("TouchEdge raw input sinks registered (touch + mouse, observing only)");
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("TouchEdge init failed: " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                var remove = new[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = UsagePageMouse,
                        usUsage = UsageMouse,
                        dwFlags = RidevRemove,
                        hwndTarget = IntPtr.Zero
                    },
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = UsagePageDigitizer,
                        usUsage = UsageTouchScreen,
                        dwFlags = RidevRemove,
                        hwndTarget = IntPtr.Zero
                    }
                };
                RegisterRawInputDevices(remove, (uint)remove.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { }
            try { DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
        }
        foreach (var d in _devices.Values)
        {
            if (d.Preparsed != IntPtr.Zero) Marshal.FreeHGlobal(d.Preparsed);
        }
        _devices.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (hwnd == _hwnd)
        {
            try
            {
                if (msg == WmInput)
                {
                    ProcessRawInput(lParam);
                }
                else if (msg == WmInputDeviceChange)
                {
                    if ((int)wParam == GidcArrival)
                    {
                        AppLog.Info($"TouchEdge device present h=0x{lParam:X}");
                    }
                    else if ((int)wParam == GidcRemoval && _devices.Remove(lParam, out var gone))
                    {
                        if (gone.Preparsed != IntPtr.Zero) Marshal.FreeHGlobal(gone.Preparsed);
                        _loggedDevices.Remove(lParam);
                        AppLog.Info($"TouchEdge device removed h=0x{lParam:X}");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Info("TouchEdge raw processing failed: " + ex.Message);
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // ------------------------------------------------------------------ raw input plumbing

    private unsafe void ProcessRawInput(IntPtr hRawInput)
    {
        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint needed = 0;
        GetRawInputData(hRawInput, RidInput, IntPtr.Zero, ref needed, headerSize);
        if (needed < headerSize + 8) return;
        if (needed > _inputBuffer.Length) _inputBuffer = new byte[needed];

        uint read;
        fixed (byte* buffer = _inputBuffer)
        {
            uint capacity = (uint)_inputBuffer.Length;
            read = GetRawInputData(hRawInput, RidInput, (IntPtr)buffer, ref capacity, headerSize);
            if (read == unchecked((uint)-1) || read < headerSize + 8) return;
            ProcessRawInputBuffer(buffer, read, headerSize);
        }
    }

    private unsafe void ProcessRawInputBuffer(byte* buffer, uint size, uint headerSize)
    {
        var header = *(RAWINPUTHEADER*)buffer;
        if (header.dwType == RimTypeMouse)
        {
            ProcessRawMouse(buffer, size, headerSize);
            return;
        }
        if (header.dwType != RimTypeHid) return;

        var digitizer = GetDigitizer(header.hDevice);
        if (digitizer == null) return;

        if (!_reportedFirst)
        {
            _reportedFirst = true;
            AppLog.Info($"TouchEdge raw reports arriving ({digitizer.Name})");
        }

        // RAWHID: dwSizeHid, dwCount, then dwCount reports of dwSizeHid bytes each.
        if (size < headerSize + 8) return;
        byte* hid = buffer + headerSize;
        uint reportSize = *(uint*)hid;
        uint reportCount = *(uint*)(hid + 4);
        byte* reports = hid + 8;
        if (reportSize == 0 || (ulong)reportSize * reportCount > size - headerSize - 8) return;

        for (uint i = 0; i < reportCount; i++)
        {
            ProcessReport(digitizer, reports + i * reportSize, reportSize);
        }
    }

    private unsafe void ProcessRawMouse(byte* buffer, uint size, uint headerSize)
    {
        if (size < headerSize + 24) return;
        var mouse = *(RAWMOUSE*)(buffer + headerSize);
        // Every real mouse / touchpad report marks the pointer as physical for the cursor guard.
        TouchFeedbackGuard.NoteMouseInput();
        if ((mouse.usButtonFlags & MouseButtonDownMask) == 0) return;
        if (!GetCursorPos(out POINT pt)) return;
        try { MouseButtonDown?.Invoke(pt.X, pt.Y); } catch (Exception ex) { AppLog.Info("TouchEdge mouse handler failed: " + ex.Message); }
    }

    private Digitizer? GetDigitizer(IntPtr hDevice)
    {
        if (_devices.TryGetValue(hDevice, out var cached)) return cached.Usable ? cached : null;
        var d = BuildDigitizer(hDevice);
        _devices[hDevice] = d;
        return d.Usable ? d : null;
    }

    private Digitizer BuildDigitizer(IntPtr hDevice)
    {
        var d = new Digitizer { Handle = hDevice, Name = GetDeviceName(hDevice) };
        bool virtualDevice = d.Name.IndexOf("VIRTUAL_DIGITIZER", StringComparison.OrdinalIgnoreCase) >= 0;
        if (virtualDevice && !AllowVirtualTouch)
        {
            if (_loggedDevices.Add(hDevice))
            {
                AppLog.Info("TouchEdge ignoring virtual digitizer " + d.Name);
            }
            return d;
        }

        uint ppSize = 0;
        GetRawInputDeviceInfoW(hDevice, RidiPreparsedData, IntPtr.Zero, ref ppSize);
        if (ppSize == 0) return Reject(hDevice, d, "no preparsed data");
        IntPtr preparsed = Marshal.AllocHGlobal((int)ppSize);
        if (GetRawInputDeviceInfoW(hDevice, RidiPreparsedData, preparsed, ref ppSize) == unchecked((uint)-1))
        {
            Marshal.FreeHGlobal(preparsed);
            return Reject(hDevice, d, "preparsed data unreadable");
        }
        d.Preparsed = preparsed;

        if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) != HidpStatusSuccess ||
            caps.UsagePage != UsagePageDigitizer || caps.Usage != UsageTouchScreen)
        {
            return Reject(hDevice, d, "not a touch-screen collection");
        }

        d.UsageListLength = Math.Max(32, (uint)caps.NumberInputDataIndices);
        uint count = caps.NumberInputValueCaps;
        if (count == 0) return Reject(hDevice, d, "no input value caps");
        var valueCaps = new HIDP_VALUE_CAPS[count];
        if (HidP_GetValueCaps(HidpInput, valueCaps, ref count, preparsed) != HidpStatusSuccess)
        {
            return Reject(hDevice, d, "HidP_GetValueCaps failed");
        }

        var xByCollection = new Dictionary<ushort, HIDP_VALUE_CAPS>();
        var yByCollection = new Dictionary<ushort, HIDP_VALUE_CAPS>();
        var linksWithContactId = new HashSet<ushort>();
        for (int i = 0; i < count; i++)
        {
            var vc = valueCaps[i];
            if (vc.UsagePage == UsagePageDigitizer)
            {
                if (Covers(vc, UsageContactCount))
                {
                    d.HasContactCount = true;
                    d.ContactCountCollection = vc.LinkCollection;
                }
                else if (Covers(vc, UsageContactId))
                {
                    linksWithContactId.Add(vc.LinkCollection);
                }
                continue;
            }
            if (vc.UsagePage != UsagePageGenericDesktop) continue;
            if (Covers(vc, UsageX)) xByCollection.TryAdd(vc.LinkCollection, vc);
            if (Covers(vc, UsageY)) yByCollection.TryAdd(vc.LinkCollection, vc);
        }

        // Every link collection that has both X and Y is a contact slot. A one-finger swipe only
        // ever needs the slot that currently reports Tip Switch, whichever it is.
        var links = new List<ushort>();
        foreach (var link in xByCollection.Keys)
        {
            if (yByCollection.ContainsKey(link)) links.Add(link);
        }
        links.Sort();
        foreach (var link in links)
        {
            var x = xByCollection[link];
            var y = yByCollection[link];
            if (x.LogicalMax <= x.LogicalMin || y.LogicalMax <= y.LogicalMin) continue;
            d.Slots.Add(new ContactSlot
            {
                Link = link,
                HasContactId = linksWithContactId.Contains(link),
                XMin = x.LogicalMin, XMax = x.LogicalMax,
                YMin = y.LogicalMin, YMax = y.LogicalMax
            });
        }

        if (d.Slots.Count == 0) return Reject(hDevice, d, "no contact slot with X/Y");

        d.XMin = d.Slots[0].XMin;
        d.XMax = d.Slots[0].XMax;
        d.YMin = d.Slots[0].YMin;
        d.YMax = d.Slots[0].YMax;
        d.RawIsScreenPixels = d.Name.IndexOf("Microsoft HID RID", StringComparison.OrdinalIgnoreCase) >= 0;

        RefreshOrientation(d, log: true);

        if (_loggedDevices.Add(hDevice))
        {
            AppLog.Info($"TouchEdge digitizer 0x{hDevice:X}: {d.Name} | slots={d.Slots.Count} X={d.XMin}..{d.XMax} Y={d.YMin}..{d.YMax} contactCount={(d.HasContactCount ? d.ContactCountCollection.ToString() : "none")} rotation={d.Rotation} ySpan={d.ScreenYSpanMm:0.0}mm rawPixels={d.RawIsScreenPixels}");
        }
        d.Usable = true;
        return d;
    }

    private Digitizer Reject(IntPtr hDevice, Digitizer d, string reason)
    {
        if (_loggedDevices.Add(hDevice))
        {
            AppLog.Info($"TouchEdge digitizer 0x{hDevice:X}: not usable ({reason}) | {d.Name}");
        }
        return d;
    }

    /// <summary>
    /// Re-reads the display orientation and physical size of the digitizer. Cheap enough to run on
    /// every touch-down, which also picks up a display rotation without restarting the app.
    /// </summary>
    private void RefreshOrientation(Digitizer d, bool log)
    {
        bool orientationKnown = TryGetPointerOrientation(d.Handle, out int rotation) && rotation >= 1 && rotation <= 4;
        int screenW = Math.Max(1, GetSystemMetrics(SmCxScreen));
        int screenH = Math.Max(1, GetSystemMetrics(SmCyScreen));
        if (orientationKnown)
        {
            d.Rotation = rotation;
        }
        else if (!d.OrientationLogged)
        {
            // No pointer-device orientation: infer whether the digitizer axes are swapped.
            double rawAspect = (double)(d.XMax - d.XMin) / Math.Max(1, d.YMax - d.YMin);
            double screenAspect = (double)screenW / screenH;
            bool swapped = (rawAspect < 1) != (screenAspect < 1);
            d.Rotation = swapped ? 4 : 1;
        }

        RECT pointerRect = default;
        d.RectsOk = GetPointerDeviceRects(d.Handle, out pointerRect, out _) &&
                    pointerRect.Right > pointerRect.Left && pointerRect.Bottom > pointerRect.Top;
        if (d.RectsOk)
        {
            // GetPointerDeviceRects uses HIMETRIC units (0.01 mm) in the digitizer's native frame.
            // The native width runs along screen Y for the 90/270 degree orientations.
            double nativeWmm = (pointerRect.Right - pointerRect.Left) / 100.0;
            double nativeHmm = (pointerRect.Bottom - pointerRect.Top) / 100.0;
            d.ScreenYSpanMm = d.Rotation is 2 or 4 ? nativeWmm : nativeHmm;
        }

        if (!d.OrientationLogged || (log && d.LoggedRotation != d.Rotation))
        {
            d.OrientationLogged = true;
            d.LoggedRotation = d.Rotation;
            AppLog.Info($"TouchEdge orientation 0x{d.Handle:X}: rotation={d.Rotation} ({RotationName(d.Rotation)}) source={(orientationKnown ? "pointer-device" : "aspect-fallback")} rectOk={d.RectsOk} ySpan={d.ScreenYSpanMm:0.0}mm screen={screenW}x{screenH}");
        }
    }

    private static string RotationName(int rotation) => rotation switch
    {
        1 => "identity",
        2 => "90cw",
        3 => "180",
        4 => "270cw",
        _ => "?"
    };

    private static bool TryGetPointerOrientation(IntPtr hDevice, out int rotation)
    {
        rotation = 0;
        try
        {
            uint count = 0;
            if (!GetPointerDevices(ref count, IntPtr.Zero) || count == 0) return false;
            if (count > 64) count = 64;
            IntPtr buffer = Marshal.AllocHGlobal(PointerDeviceInfoStride * (int)count);
            try
            {
                uint n = count;
                if (!GetPointerDevices(ref n, buffer)) return false;
                for (int i = 0; i < n; i++)
                {
                    IntPtr item = IntPtr.Add(buffer, i * PointerDeviceInfoStride);
                    if (Marshal.ReadIntPtr(item, 8) != hDevice) continue;
                    rotation = Marshal.ReadInt32(item, 0);
                    return true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }
        return false;
    }

    private static string GetDeviceName(IntPtr hDevice)
    {
        uint chars = 0;
        GetRawInputDeviceInfoW(hDevice, RidiDeviceName, IntPtr.Zero, ref chars);
        if (chars == 0) return "";
        IntPtr buffer = Marshal.AllocHGlobal((int)chars * 2 + 4);
        try
        {
            if (GetRawInputDeviceInfoW(hDevice, RidiDeviceName, buffer, ref chars) == unchecked((uint)-1)) return "";
            return Marshal.PtrToStringUni(buffer) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool Covers(HIDP_VALUE_CAPS vc, ushort usage) =>
        vc.IsRange != 0 ? vc.UsageMin <= usage && vc.UsageMax >= usage : vc.UsageMin == usage;

    // ------------------------------------------------------------------ report parsing

    private unsafe void ProcessReport(Digitizer d, byte* report, uint reportLength)
    {
        IntPtr reportPtr = (IntPtr)report;

        uint contacts = 0;
        bool countKnown = false;
        if (d.HasContactCount)
        {
            countKnown = HidP_GetUsageValue(HidpInput, UsagePageDigitizer, d.ContactCountCollection, UsageContactCount,
                out contacts, d.Preparsed, reportPtr, reportLength) == HidpStatusSuccess;
        }

        // Snapshot every slot: which of them currently has Tip Switch set, and where.
        d.Active.Clear();
        if (_usageBuffer.Length < d.UsageListLength) _usageBuffer = new ushort[d.UsageListLength];
        int readableSlots = 0;
        for (int i = 0; i < d.Slots.Count; i++)
        {
            var slot = d.Slots[i];
            uint usageCount = (uint)_usageBuffer.Length;
            int status = HidP_GetUsages(HidpInput, UsagePageDigitizer, slot.Link, _usageBuffer, ref usageCount,
                d.Preparsed, reportPtr, reportLength);
            if (status != HidpStatusSuccess) continue; // this link collection is not part of this report
            readableSlots++;

            bool tipDown = false;
            for (int k = 0; k < (int)usageCount; k++)
            {
                if (_usageBuffer[k] == UsageTipSwitch) { tipDown = true; break; }
            }
            if (!tipDown) continue;

            if (HidP_GetUsageValue(HidpInput, UsagePageGenericDesktop, slot.Link, UsageX, out uint rawX, d.Preparsed, reportPtr, reportLength) != HidpStatusSuccess ||
                HidP_GetUsageValue(HidpInput, UsagePageGenericDesktop, slot.Link, UsageY, out uint rawY, d.Preparsed, reportPtr, reportLength) != HidpStatusSuccess)
            {
                if (!d.WarnedValues)
                {
                    d.WarnedValues = true;
                    AppLog.Info("TouchEdge report with Tip Switch but without X/Y, ignoring that contact");
                }
                continue;
            }

            uint id = 0;
            bool hasId = false;
            if (slot.HasContactId)
            {
                hasId = HidP_GetUsageValue(HidpInput, UsagePageDigitizer, slot.Link, UsageContactId, out id, d.Preparsed, reportPtr, reportLength) == HidpStatusSuccess;
            }

            d.Active.Add(new ActiveContact { SlotIndex = i, X = rawX, Y = rawY, Id = id, HasId = hasId });
        }

        if (readableSlots == 0)
        {
            // None of the contact slots exist in this report (another report id, a feature-like
            // input report, ...): it says nothing about the fingers, so never read it as a lift.
            if (!d.WarnedUsages)
            {
                d.WarnedUsages = true;
                AppLog.Info("TouchEdge report carries no contact data, ignoring");
            }
            return;
        }

        OnFrame(d, countKnown, contacts);
    }

    // ------------------------------------------------------------------ gesture

    private void OnFrame(Digitizer d, bool countKnown, uint contacts)
    {
        if (_disposed) return;

        int activeCount = d.Active.Count;
        // Keep the white touch cursor hidden for as long as any finger is on the glass, whether or
        // not WPF turns the touch into an event of its own (also tells the guard a raw contact is up).
        TouchFeedbackGuard.NoteTouchContacts(activeCount > 0);
        // All fingers up comes first: a device may keep a stale Contact Count (even > 1) on the
        // frame that clears every Tip Switch, and that frame must end the block, not look "multi".
        // Covers every lift style: contact count 0 with empty slots, a stale contact count with
        // Tip Switch cleared, and an empty frame in hybrid mode.
        if (activeCount == 0)
        {
            d.BlockedUntilLift = false;
            if (!d.ContactDown) return;
            d.ContactDown = false;
            if (d.Phase == Phase.PendingLift)
            {
                d.Phase = Phase.Idle;
                AppLog.Info($"TouchEdge swipe triggered (start={d.StartX},{d.StartY}px end={d.LastX},{d.LastY}px band={d.BandPx}px rot={d.Rotation} screen={d.ScreenW}x{d.ScreenH})");
                SwipedDown?.Invoke();
            }
            else
            {
                if (d.Phase != Phase.Idle) Cancel(d);
                d.Phase = Phase.Idle;
            }
            return;
        }

        // Hybrid mode: the first report of a frame carries the total contact count, the following
        // ones carry 0 and only the later contacts; they never describe the first finger.
        bool continuation = countKnown && contacts == 0;
        bool multi = continuation || activeCount > 1 || (countKnown && contacts > 1);

        if (multi)
        {
            // An edge swipe is strictly one finger. A second contact ends it, including one already
            // recognized and waiting for lift; nothing new starts until every finger is up.
            if (d.ContactDown) d.ContactDown = false;
            Cancel(d);
            d.BlockedUntilLift = true;
            return;
        }

        if (d.BlockedUntilLift) return; // a leftover finger from a multi-touch frame is still down

        ActiveContact c = d.Active[0];
        long now = Stopwatch.GetTimestamp();
        bool sameContact = d.ContactDown && (c.HasId && d.ActiveHasId
            ? c.Id == d.ActiveId
            : Stopwatch.GetElapsedTime(d.LastReportTimestamp, now).TotalMilliseconds < 250);
        if (!sameContact)
        {
            // A fresh finger. If a contact was still marked down its lift report was lost; the new
            // contact id (or a >250 ms gap when the device has no ids) tells us to start over.
            if (d.ContactDown) Cancel(d);
            d.ContactDown = true;
            d.ActiveId = c.Id;
            d.ActiveHasId = c.HasId;
            d.LastReportTimestamp = now;
            OnDown(d, c);
            return;
        }

        d.LastReportTimestamp = now;
        if (d.Phase == Phase.PendingLift) return; // recognized, waiting for the finger to lift
        OnMove(d, c);
    }

    private void OnDown(Digitizer d, ActiveContact c)
    {
        RefreshOrientation(d, log: false);
        d.ScreenW = Math.Max(1, GetSystemMetrics(SmCxScreen));
        d.ScreenH = Math.Max(1, GetSystemMetrics(SmCyScreen));
        d.BandPx = StartBandPx(d.ScreenYSpanMm, d.ScreenH);
        var (x, y) = MapToScreen(d, c.X, c.Y);
        d.StartX = d.LastX = x;
        d.StartY = d.LastY = y;
        d.StartTimestamp = Stopwatch.GetTimestamp();
        d.LastReportTimestamp = d.StartTimestamp;
        d.Entered = false;
        d.InStartBand = x >= 0 && x < d.ScreenW && y >= 0 && y < d.BandPx;
        bool allowedByMode = true;
        if (d.InStartBand)
        {
            try { allowedByMode = StartFilter?.Invoke(x, y) ?? true; }
            catch (Exception ex) { AppLog.Info("TouchEdge start filter failed: " + ex.Message); }
        }
        d.Candidate = d.InStartBand && allowedByMode;

        // Any new finger anywhere on the glass: an open panel collapses when this is outside it.
        // d.Candidate marks pull-gesture starts (top band, and inside the handle zone in 白条下拉 mode).
        try { ContactDown?.Invoke(x, y, d.Candidate); } catch (Exception ex) { AppLog.Info("TouchEdge contact handler failed: " + ex.Message); }

        d.Phase = d.Candidate ? Phase.Tracking : Phase.Idle;
    }

    private void OnMove(Digitizer d, ActiveContact c)
    {
        var (x, y) = MapToScreen(d, c.X, c.Y);
        d.LastX = x;
        d.LastY = y;
        int dx = x - d.StartX;
        int dy = y - d.StartY;
        int sideways = Math.Abs(dx);
        int inward = dy;
        int travel = Math.Max(sideways, Math.Max(inward, 0));

        if (d.Phase != Phase.Tracking) return;
        if (!d.Entered)
        {
            if (ElapsedMs(d) > TriggerTimeMs)
            {
                Cancel(d);
                return;
            }
            if (travel < EntrySlopPx) return;
            if (inward > 0 && inward * 2 >= sideways)
            {
                d.Entered = true;
            }
            else
            {
                Cancel(d);
                return;
            }
        }

        if (inward >= TriggerDistancePx && inward * 4 >= sideways * 3)
        {
            d.Phase = Phase.PendingLift;
        }
    }

    private void Cancel(Digitizer d)
    {
        d.Phase = Phase.Idle;
    }

    /// <summary>
    /// Maps raw digitizer coordinates to primary-screen physical pixels. Rotation follows the
    /// DISPLAYCONFIG_ROTATION convention: 1 identity, 2 = 90 degrees clockwise (x = 1 - y, y = x),
    /// 3 = 180 degrees, 4 = 270 degrees clockwise (x = y, y = 1 - x). Rotation 4 is what a
    /// portrait-native FTSC1000 panel mounted in landscape reports (displayOrientation = 4).
    /// </summary>
    private static (int X, int Y) MapToScreen(Digitizer d, uint rawX, uint rawY)
    {
        if (d.RawIsScreenPixels)
        {
            return (Math.Clamp((int)Math.Min(rawX, int.MaxValue), 0, Math.Max(0, d.ScreenW - 1)),
                    Math.Clamp((int)Math.Min(rawY, int.MaxValue), 0, Math.Max(0, d.ScreenH - 1)));
        }
        double nx = Clamp01((double)((long)rawX - d.XMin) / Math.Max(1, (long)d.XMax - d.XMin));
        double ny = Clamp01((double)((long)rawY - d.YMin) / Math.Max(1, (long)d.YMax - d.YMin));
        double fx, fy;
        switch (d.Rotation)
        {
            case 2: fx = 1.0 - ny; fy = nx; break;       // 90 degrees clockwise
            case 3: fx = 1.0 - nx; fy = 1.0 - ny; break; // 180 degrees
            case 4: fx = ny; fy = 1.0 - nx; break;       // 270 degrees clockwise
            default: fx = nx; fy = ny; break;            // identity
        }
        int x = (int)Math.Round(fx * (d.ScreenW - 1));
        int y = (int)Math.Round(fy * (d.ScreenH - 1));
        return (x, y);
    }



    private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;

    private static ulong ElapsedMs(Digitizer d) => (ulong)Stopwatch.GetElapsedTime(d.StartTimestamp).TotalMilliseconds;

    private static int StartBandPx(double axisSpanMm, int screenPx)
    {
        double band = axisSpanMm > 0 ? StartBandMm * screenPx / axisSpanMm : StartBandFraction * screenPx;
        return Math.Clamp((int)Math.Round(band), MinStartBandPx, MaxStartBandPx);
    }
}
