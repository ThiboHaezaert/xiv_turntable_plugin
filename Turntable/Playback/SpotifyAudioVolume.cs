using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Turntable.Playback;

/// <summary>
/// Reads and sets Spotify's per-app volume in the Windows volume mixer (Core Audio).
/// This lets the media session source offer a volume slider without the Web API.
/// </summary>
internal static class SpotifyAudioVolume
{
    private const int DeviceStateActive = 0x1;
    private const int ClsCtxAll = 0x17;

    public static int? TryGetVolume()
    {
        int? result = null;
        ForEachSpotifySession(vol =>
        {
            if (vol.GetMasterVolume(out var level) == 0)
                result = Math.Max(result ?? 0, (int)Math.Round(level * 100));
        });
        return result;
    }

    public static bool TrySetVolume(int percent)
    {
        var level = Math.Clamp(percent, 0, 100) / 100f;
        var any = false;
        ForEachSpotifySession(vol =>
        {
            var ctx = Guid.Empty;
            any |= vol.SetMasterVolume(level, ref ctx) == 0;
        });
        return any;
    }

    private static void ForEachSpotifySession(Action<ISimpleAudioVolume> action)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceStateActive, out devices) != 0 || devices == null)
                return;
            devices.GetCount(out var deviceCount);

            for (uint d = 0; d < deviceCount; d++)
            {
                if (devices.Item(d, out var device) != 0 || device == null)
                    continue;
                try
                {
                    var iid = typeof(IAudioSessionManager2).GUID;
                    if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var managerObj) != 0)
                        continue;
                    var manager = (IAudioSessionManager2)managerObj;
                    if (manager.GetSessionEnumerator(out var sessions) != 0 || sessions == null)
                        continue;
                    sessions.GetCount(out var sessionCount);

                    for (var s = 0; s < sessionCount; s++)
                    {
                        if (sessions.GetSession(s, out var control) != 0 || control == null)
                            continue;
                        try
                        {
                            if (control is not IAudioSessionControl2 control2 || control2.GetProcessId(out var pid) != 0)
                                continue;
                            if (!IsSpotify(pid) || control is not ISimpleAudioVolume volume)
                                continue;
                            action(volume);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(control);
                        }
                    }

                    Marshal.ReleaseComObject(sessions);
                    Marshal.ReleaseComObject(manager);
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "Failed to access Spotify audio session");
        }
        finally
        {
            if (devices != null) Marshal.ReleaseComObject(devices);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static bool IsSpotify(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.Equals("Spotify", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    #region Core Audio COM interop

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection devices);
        // Remaining methods unused; vtable order only matters up to the last one we call.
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
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, ref Guid eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
    }

    #endregion
}
