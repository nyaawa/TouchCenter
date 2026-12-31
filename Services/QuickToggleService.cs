using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TouchCenter.Services;

internal enum QuickToggleStatus
{
    Ok,
    Unsupported,
    Failed
}

internal readonly struct QuickToggleResult
{
    public QuickToggleStatus Status { get; init; }
    public bool IsOn { get; init; }
    public string Detail { get; init; }

    public static QuickToggleResult Ok(bool on) => new() { Status = QuickToggleStatus.Ok, IsOn = on };
    public static QuickToggleResult Unsupported(string detail = "") => new() { Status = QuickToggleStatus.Unsupported, Detail = detail };
    public static QuickToggleResult Failed(string detail) => new() { Status = QuickToggleStatus.Failed, Detail = detail };
}

/// <summary>
/// The two Windows quick toggles that have no public API:
///  - Night Light: toggled through the CloudStore state value in HKCU (Bond CompactBinary v1 envelope,
///    see docs/nightlight-registry-format.md of win-nightlight-cli). The existing value is parsed and
///    rewritten with the same schema; anything unrecognised is reported as a failure and never written.
///  - Focus Assist / Do Not Disturb: the undocumented QuietHoursSettings COM class (user-selected profile).
/// </summary>
internal static class QuickToggleService
{
    private const string NightLightStateKey =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

    private const string QuietHoursClsid = "f53321fa-34f8-4b7f-b9a3-361877cb94cf";
    private const string QuietHoursIid = "6bff4732-81ec-4ffb-ae67-b6c1bc29631f";
    private const string ProfileUnrestricted = "Microsoft.QuietHoursProfile.Unrestricted";
    private const string ProfilePriorityOnly = "Microsoft.QuietHoursProfile.PriorityOnly";
    private const string ProfileAlarmsOnly = "Microsoft.QuietHoursProfile.AlarmsOnly";

    public const string NightLightSettingsUri = "ms-settings:nightlight";
    public const string FocusAssistSettingsUri = "ms-settings:quiethours";

    private static readonly Dictionary<string, ulong> HighestWritten = new(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ Night Light

    public static QuickToggleResult GetNightLight()
    {
        try
        {
            byte[]? data = ReadNightLightState();
            if (data == null) return QuickToggleResult.Unsupported("state value missing");
            bool on = ParseNightLightState(data, out _);
            return QuickToggleResult.Ok(on);
        }
        catch (BondFormatException ex)
        {
            AppLog.Info("Night light state unrecognised: " + ex.Message);
            return QuickToggleResult.Failed(ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Info("Night light read failed: " + ex.Message);
            return QuickToggleResult.Failed(ex.Message);
        }
    }

    public static QuickToggleResult ToggleNightLight()
    {
        try
        {
            byte[]? data = ReadNightLightState();
            if (data == null) return QuickToggleResult.Unsupported("state value missing");

            BondEnvelope envelope = ParseEnvelope(data);
            List<BondField> fields = ParseInnerStruct(envelope.Inner);
            BondField? stateField = fields.FirstOrDefault(f => f.Id == 0);
            if (stateField != null && stateField.Type != BondTypes.Int32)
                throw new BondFormatException("unexpected state field type");
            BondField? causeField = fields.FirstOrDefault(f => f.Id == 10);
            if (causeField != null && causeField.Type != BondTypes.Int32)
                throw new BondFormatException("unexpected cause field type");
            BondField? timeField = fields.FirstOrDefault(f => f.Id == 20);
            if (timeField != null && timeField.Type != BondTypes.UInt64)
                throw new BondFormatException("unexpected time field type");
            BondField? usableField = fields.FirstOrDefault(f => f.Id == 30);
            if (usableField != null && usableField.Type == BondTypes.Bool && usableField.ValueFirstByte == 0)
                return QuickToggleResult.Unsupported("night light not usable");

            bool currentlyOn = stateField != null;
            bool target = !currentlyOn;

            var rebuilt = fields.Where(f => f.Id != 0 && f.Id != 10 && f.Id != 20).ToList();
            // Cause 10 = manual change.
            rebuilt.Add(BondField.ScalarInt32(10, 1));
            // Field 20 = FILETIME of this change.
            rebuilt.Add(BondField.ScalarUInt64(20, (ulong)DateTime.UtcNow.ToFileTimeUtc()));
            // Field 0 present with status 0 = running (Night Light on now).
            if (target) rebuilt.Add(BondField.ScalarInt32(0, 0));
            rebuilt = rebuilt.OrderBy(f => f.Id).ToList();

            byte[] newInner = BuildInnerStruct(rebuilt);
            ulong now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ulong next = Math.Max(now, envelope.Timestamp + 2);
            HighestWritten.TryGetValue(NightLightStateKey, out ulong highest);
            if (next < highest + 2) next = highest + 2;
            HighestWritten[NightLightStateKey] = next;

            byte[] newData = BuildEnvelope(next, newInner);
            using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(NightLightStateKey, writable: true))
            {
                if (key == null) return QuickToggleResult.Unsupported("state key not writable");
                key.SetValue("Data", newData, RegistryValueKind.Binary);
            }
            AppLog.Info($"Night light toggled on={target} ({data.Length} -> {newData.Length} bytes)");
            return QuickToggleResult.Ok(target);
        }
        catch (BondFormatException ex)
        {
            AppLog.Info("Night light toggle refused (unrecognised format): " + ex.Message);
            return QuickToggleResult.Failed(ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Info("Night light toggle failed: " + ex.Message);
            return QuickToggleResult.Failed(ex.Message);
        }
    }

    private static byte[]? ReadNightLightState()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(NightLightStateKey, writable: false);
        if (key?.GetValue("Data") is not byte[] data || data.Length < 5) return null;
        return data;
    }

    private static bool ParseNightLightState(byte[] data, out ulong timestamp)
    {
        BondEnvelope env = ParseEnvelope(data);
        timestamp = env.Timestamp;
        List<BondField> fields = ParseInnerStruct(env.Inner);
        BondField? stateField = fields.FirstOrDefault(f => f.Id == 0);
        if (stateField != null && stateField.Type != BondTypes.Int32)
            throw new BondFormatException("unexpected state field type");
        BondField? usableField = fields.FirstOrDefault(f => f.Id == 30);
        if (usableField != null && usableField.Type == BondTypes.Bool && usableField.ValueFirstByte == 0)
            return false;
        return stateField != null;
    }

    // ------------------------------------------------------------------ Focus Assist

    [ComImport, Guid(QuietHoursIid), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IQuietHoursSettings
    {
        [PreserveSig] int GetUserSelectedProfile([MarshalAs(UnmanagedType.LPWStr)] out string? profileId);
        [PreserveSig] int SetUserSelectedProfile([MarshalAs(UnmanagedType.LPWStr)] string profileId);
    }

    private static IQuietHoursSettings? CreateQuietHours(out string error)
    {
        error = "";
        try
        {
            Type? type = Type.GetTypeFromCLSID(new Guid(QuietHoursClsid));
            if (type == null) { error = "CLSID not registered"; return null; }
            return (IQuietHoursSettings)Activator.CreateInstance(type)!;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static QuickToggleResult ReadFocusAssist(out IQuietHoursSettings? com, out string profile)
    {
        com = null;
        profile = "";
        try
        {
            var instance = CreateQuietHours(out string err);
            if (instance == null) return QuickToggleResult.Unsupported(err);
            int hr = instance.GetUserSelectedProfile(out string? p);
            if (hr != 0 || string.IsNullOrEmpty(p))
            {
                Release(instance);
                return QuickToggleResult.Unsupported("GetUserSelectedProfile hr=0x" + hr.ToString("X8"));
            }
            com = instance;
            profile = p!;
            return QuickToggleResult.Ok(IsFocusAssistActive(profile));
        }
        catch (Exception ex)
        {
            Release(com);
            com = null;
            return QuickToggleResult.Unsupported(ex.Message);
        }
    }

    private static bool IsFocusAssistActive(string profile)
    {
        return string.Equals(profile, ProfilePriorityOnly, StringComparison.OrdinalIgnoreCase)
            || string.Equals(profile, ProfileAlarmsOnly, StringComparison.OrdinalIgnoreCase);
    }

    public static QuickToggleResult GetFocusAssist()
    {
        QuickToggleResult read = ReadFocusAssist(out IQuietHoursSettings? com, out _);
        Release(com);
        return read;
    }

    public static QuickToggleResult ToggleFocusAssist()
    {
        QuickToggleResult read = ReadFocusAssist(out IQuietHoursSettings? com, out string profile);
        if (read.Status != QuickToggleStatus.Ok || com == null) return read;
        try
        {
            bool active = IsFocusAssistActive(profile);
            bool target = !active;
            string next = target ? ProfilePriorityOnly : ProfileUnrestricted;
            int hr = com.SetUserSelectedProfile(next);
            if (hr != 0)
            {
                AppLog.Info("Focus assist SetUserSelectedProfile failed hr=0x" + hr.ToString("X8"));
                return QuickToggleResult.Failed("SetUserSelectedProfile hr=0x" + hr.ToString("X8"));
            }
            AppLog.Info($"Focus assist toggled on={target} profile={next}");
            return QuickToggleResult.Ok(target);
        }
        catch (Exception ex)
        {
            AppLog.Info("Focus assist toggle failed: " + ex.Message);
            return QuickToggleResult.Failed(ex.Message);
        }
        finally
        {
            Release(com);
        }
    }

    private static void Release(object? com)
    {
        if (com == null) return;
        try { Marshal.ReleaseComObject(com); } catch { }
    }

    // ------------------------------------------------------------------ Bond CompactBinary v1

    private static class BondTypes
    {
        public const int Stop = 0;
        public const int StopBase = 1;
        public const int Bool = 2;
        public const int UInt8 = 3;
        public const int UInt16 = 4;
        public const int UInt32 = 5;
        public const int UInt64 = 6;
        public const int Float = 7;
        public const int Double = 8;
        public const int String = 9;
        public const int Struct = 10;
        public const int List = 11;
        public const int Set = 12;
        public const int Map = 13;
        public const int Int8 = 14;
        public const int Int16 = 15;
        public const int Int32 = 16;
        public const int Int64 = 17;
        public const int WString = 18;
    }

    private sealed class BondFormatException : Exception
    {
        public BondFormatException(string message) : base(message) { }
    }

    private sealed class BondEnvelope
    {
        public ulong Timestamp;
        public byte[] Inner = Array.Empty<byte>();
    }

    private sealed class BondField
    {
        public int Id;
        public int Type;
        public byte[] Raw = Array.Empty<byte>();
        public byte ValueFirstByte;
        public byte[] ValueBytes = Array.Empty<byte>();

        public static BondField ScalarInt32(int id, int value)
        {
            using var ms = new MemoryStream();
            WriteHeader(ms, id, BondTypes.Int32);
            WriteVarInt(ms, ZigZag(value));
            return FromRaw(id, BondTypes.Int32, ms.ToArray());
        }

        public static BondField ScalarUInt64(int id, ulong value)
        {
            using var ms = new MemoryStream();
            WriteHeader(ms, id, BondTypes.UInt64);
            WriteVarInt(ms, value);
            return FromRaw(id, BondTypes.UInt64, ms.ToArray());
        }

        private static BondField FromRaw(int id, int type, byte[] raw) => new() { Id = id, Type = type, Raw = raw };
    }

    private static readonly byte[] CbHeader = { 0x43, 0x42, 0x01, 0x00 };

    private static void WriteHeader(Stream s, int id, int type)
    {
        if (id <= 5)
        {
            s.WriteByte((byte)((id << 5) | type));
        }
        else if (id <= 255)
        {
            s.WriteByte((byte)(0xC0 | type));
            s.WriteByte((byte)id);
        }
        else
        {
            s.WriteByte((byte)(0xE0 | type));
            s.WriteByte((byte)(id & 0xFF));
            s.WriteByte((byte)((id >> 8) & 0xFF));
        }
    }

    private static void WriteVarInt(Stream s, ulong value)
    {
        while (true)
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) { b |= 0x80; s.WriteByte(b); }
            else { s.WriteByte(b); break; }
        }
    }

    private static ulong ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static int UnZigZag(uint value) => (int)((value >> 1) ^ (uint)-(int)(value & 1));

    private static byte[] BuildInnerStruct(List<BondField> fields)
    {
        using var ms = new MemoryStream();
        ms.Write(CbHeader, 0, 4);
        foreach (var f in fields) ms.Write(f.Raw, 0, f.Raw.Length);
        ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] BuildEnvelope(ulong timestamp, byte[] inner)
    {
        using var ms = new MemoryStream();
        ms.Write(CbHeader, 0, 4);
        // Field 0: metadata struct { field 0 bool = true }
        ms.WriteByte(0x0A); ms.WriteByte(0x02); ms.WriteByte(0x01); ms.WriteByte(0x00);
        // Field 1: payload container struct
        ms.WriteByte(0x2A);
        ms.WriteByte(0x06); WriteVarInt(ms, timestamp);      // field 0: uint64 timestamp
        ms.WriteByte(0x2A);                                  // field 1: data wrapper struct
        ms.WriteByte(0x2B); ms.WriteByte((byte)BondTypes.Int8); WriteVarInt(ms, (ulong)inner.Length);
        ms.Write(inner, 0, inner.Length);
        ms.WriteByte(0x00); // wrapper stop
        ms.WriteByte(0x00); // payload stop
        ms.WriteByte(0x00); // outer stop
        return ms.ToArray();
    }

    private static BondEnvelope ParseEnvelope(byte[] data)
    {
        if (data.Length < 8 || data[0] != 0x43 || data[1] != 0x42 || data[2] != 0x01 || data[3] != 0x00)
            throw new BondFormatException("missing CB v1 header");
        int pos = 4;
        var env = new BondEnvelope();
        bool gotPayload = false;
        while (true)
        {
            if (!ReadHeader(data, ref pos, out int id, out int type)) throw new BondFormatException("truncated envelope");
            if (type == BondTypes.Stop) break;
            if (type == BondTypes.StopBase) continue;
            if (id == 0 && type == BondTypes.Struct)
            {
                SkipStruct(data, ref pos, 1);
            }
            else if (id == 1 && type == BondTypes.Struct)
            {
                gotPayload = true;
                ParsePayloadContainer(data, ref pos, env);
            }
            else
            {
                throw new BondFormatException("unexpected envelope field " + id + "/" + type);
            }
        }
        if (pos != data.Length) throw new BondFormatException("trailing bytes after envelope");
        if (!gotPayload) throw new BondFormatException("missing payload container");
        if (env.Inner.Length < 5 || env.Inner[0] != 0x43 || env.Inner[1] != 0x42 || env.Inner[2] != 0x01 || env.Inner[3] != 0x00)
            throw new BondFormatException("missing inner CB header");
        return env;
    }

    private static void ParsePayloadContainer(byte[] data, ref int pos, BondEnvelope env)
    {
        bool gotTimestamp = false, gotWrapper = false;
        while (true)
        {
            if (!ReadHeader(data, ref pos, out int id, out int type)) throw new BondFormatException("truncated payload");
            if (type == BondTypes.Stop) break;
            if (type == BondTypes.StopBase) continue;
            if (id == 0 && type == BondTypes.UInt64)
            {
                env.Timestamp = ReadVarInt(data, ref pos);
                gotTimestamp = true;
            }
            else if (id == 1 && type == BondTypes.Struct)
            {
                gotWrapper = true;
                ParseDataWrapper(data, ref pos, env);
            }
            else
            {
                SkipValue(data, ref pos, type, 1);
            }
        }
        if (!gotTimestamp || !gotWrapper) throw new BondFormatException("incomplete payload container");
    }

    private static void ParseDataWrapper(byte[] data, ref int pos, BondEnvelope env)
    {
        bool gotList = false;
        while (true)
        {
            if (!ReadHeader(data, ref pos, out int id, out int type)) throw new BondFormatException("truncated data wrapper");
            if (type == BondTypes.Stop) break;
            if (type == BondTypes.StopBase) continue;
            if (id == 1 && type == BondTypes.List)
            {
                int elemType = ReadByte(data, ref pos);
                if (elemType != BondTypes.Int8 && elemType != BondTypes.UInt8)
                    throw new BondFormatException("unexpected payload element type");
                ulong count = ReadVarInt(data, ref pos);
                if (count > (ulong)(data.Length - pos)) throw new BondFormatException("payload length out of range");
                env.Inner = new byte[(int)count];
                Array.Copy(data, pos, env.Inner, 0, (int)count);
                pos += (int)count;
                gotList = true;
            }
            else
            {
                SkipValue(data, ref pos, type, 2);
            }
        }
        if (!gotList) throw new BondFormatException("missing inner payload list");
    }

    private static List<BondField> ParseInnerStruct(byte[] inner)
    {
        if (inner.Length < 5 || inner[0] != 0x43 || inner[1] != 0x42 || inner[2] != 0x01 || inner[3] != 0x00)
            throw new BondFormatException("missing inner CB header");
        var fields = new List<BondField>();
        int pos = 4;
        while (true)
        {
            if (pos >= inner.Length) throw new BondFormatException("inner struct not terminated");
            int headerStart = pos;
            if (!ReadHeader(inner, ref pos, out int id, out int type)) throw new BondFormatException("truncated inner struct");
            if (type == BondTypes.Stop) break;
            if (type == BondTypes.StopBase) continue;
            int valueStart = pos;
            SkipValue(inner, ref pos, type, 1);
            var field = new BondField
            {
                Id = id,
                Type = type,
                Raw = inner[headerStart..pos],
                ValueBytes = inner[valueStart..pos]
            };
            if (field.ValueBytes.Length > 0) field.ValueFirstByte = field.ValueBytes[0];
            fields.Add(field);
        }
        if (pos != inner.Length) throw new BondFormatException("trailing bytes in inner struct");
        return fields;
    }

    private static byte ReadByte(byte[] d, ref int pos)
    {
        if (pos < 0 || pos >= d.Length) throw new BondFormatException("unexpected end of data");
        return d[pos++];
    }

    private static bool ReadHeader(byte[] d, ref int pos, out int id, out int type)
    {
        if (pos >= d.Length) { id = 0; type = 0; return false; }
        byte b = d[pos++];
        type = b & 0x1F;
        int idBits = b >> 5;
        if (idBits <= 5)
        {
            id = idBits;
        }
        else if (idBits == 6)
        {
            id = ReadByte(d, ref pos);
        }
        else
        {
            int lo = ReadByte(d, ref pos);
            int hi = ReadByte(d, ref pos);
            id = lo | (hi << 8);
        }
        return true;
    }

    private static ulong ReadVarInt(byte[] d, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            byte b = ReadByte(d, ref pos);
            result |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return result;
            shift += 7;
        }
        throw new BondFormatException("varint too long");
    }

    private static int ReadInt32VarInt(byte[] d, ref int pos) => UnZigZag((uint)ReadVarInt(d, ref pos));

    private static void SkipStruct(byte[] d, ref int pos, int depth)
    {
        if (depth > 32) throw new BondFormatException("nesting too deep");
        while (true)
        {
            if (!ReadHeader(d, ref pos, out _, out int type)) throw new BondFormatException("truncated struct");
            if (type == BondTypes.Stop) return;
            if (type == BondTypes.StopBase) continue;
            SkipValue(d, ref pos, type, depth + 1);
        }
    }

    private static void SkipValue(byte[] d, ref int pos, int type, int depth)
    {
        if (depth > 32) throw new BondFormatException("nesting too deep");
        switch (type)
        {
            case BondTypes.Bool:
            case BondTypes.UInt8:
            case BondTypes.Int8:
                ReadByte(d, ref pos);
                return;
            case BondTypes.UInt16:
            case BondTypes.UInt32:
            case BondTypes.UInt64:
            case BondTypes.Int16:
            case BondTypes.Int32:
            case BondTypes.Int64:
                ReadVarInt(d, ref pos);
                return;
            case BondTypes.Float:
                if (pos + 4 > d.Length) throw new BondFormatException("unexpected end of data");
                pos += 4;
                return;
            case BondTypes.Double:
                if (pos + 8 > d.Length) throw new BondFormatException("unexpected end of data");
                pos += 8;
                return;
            case BondTypes.String:
            {
                ulong len = ReadVarInt(d, ref pos);
                if (len > (ulong)(d.Length - pos)) throw new BondFormatException("string length out of range");
                pos += (int)len;
                return;
            }
            case BondTypes.WString:
            {
                ulong len = ReadVarInt(d, ref pos);
                if (len > (ulong)(d.Length - pos) / 2) throw new BondFormatException("wstring length out of range");
                pos += (int)len * 2;
                return;
            }
            case BondTypes.Struct:
                SkipStruct(d, ref pos, depth + 1);
                return;
            case BondTypes.List:
            case BondTypes.Set:
            {
                int elem = ReadByte(d, ref pos) & 0x1F;
                ulong count = ReadVarInt(d, ref pos);
                if (count > (ulong)d.Length) throw new BondFormatException("list count out of range");
                for (ulong i = 0; i < count; i++) SkipValue(d, ref pos, elem, depth + 1);
                return;
            }
            case BondTypes.Map:
            {
                int kt = ReadByte(d, ref pos) & 0x1F;
                int vt = ReadByte(d, ref pos) & 0x1F;
                ulong count = ReadVarInt(d, ref pos);
                if (count > (ulong)d.Length) throw new BondFormatException("map count out of range");
                for (ulong i = 0; i < count; i++)
                {
                    SkipValue(d, ref pos, kt, depth + 1);
                    SkipValue(d, ref pos, vt, depth + 1);
                }
                return;
            }
            default:
                throw new BondFormatException("unknown bond type " + type);
        }
    }
}
