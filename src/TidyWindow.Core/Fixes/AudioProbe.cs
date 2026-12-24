using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

public enum AudioFlow { Playback, Recording }

/// <summary>The device states of the Core Audio API (DEVICE_STATE_*). Windows' Sound settings show Disabled for a device that was switched off there.</summary>
[Flags]
public enum AudioState { Active = 1, Disabled = 2, NotPresent = 4, Unplugged = 8 }

/// <param name="Id">The endpoint id, used to tell which one is the default.</param>
/// <param name="Muted">Null when the volume could not be read (only an active endpoint has one).</param>
/// <param name="Volume">The master volume from 0 to 1, or null when it could not be read.</param>
/// <param name="Form">What kind of thing it is (PKEY_AudioEndpoint_FormFactor, the EndpointFormFactor values), or null when Windows does not say.</param>
public sealed record AudioEndpoint(string Id, string Name, AudioFlow Flow, AudioState State, bool? Muted, double? Volume, bool IsDefault, int? Form = null);

/// <summary>What Windows says about the sound devices at one moment.</summary>
public sealed record AudioSnapshot(IReadOnlyList<AudioEndpoint> Endpoints, string? Problem = null);

/// <summary>Turns a snapshot of the sound devices into a plain-English report. Plain logic, so it is tested without any sound hardware.</summary>
public static class AudioReport
{
    /// <summary>The volume a silent device is raised to: enough to hear, not enough to hurt.</summary>
    public const double GentleVolume = 0.35;

    /// <summary>EndpointFormFactor.DigitalAudioDisplayDevice: sound that goes over HDMI or DisplayPort to a screen or TV.</summary>
    public const int ScreenForm = 9;

    private static string Percent(double? volume) => volume is { } v ? ((int)Math.Round(v * 100, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture) + "%" : "unknown";

    /// <summary>
    /// The report and the exit code. It carries the same <c>::problem::</c> markers as the fix scripts, so the findings take part in a fix's
    /// verdict. Only having nothing to play sound through is a problem (exit 1). Muted, at 0%, switched off or sent to another output can all be
    /// on purpose, so those are only worth a look.
    /// </summary>
    public static (int Code, IReadOnlyList<string> Lines) Describe(AudioSnapshot snapshot)
    {
        var lines = new List<string>();
        var code = 0;
        if (snapshot.Problem is not null)
        {
            lines.Add("Could not read the sound devices: " + snapshot.Problem);
            return (2, lines);
        }
        var playback = snapshot.Endpoints.Where(x => x.Flow == AudioFlow.Playback).ToList();
        var recording = snapshot.Endpoints.Where(x => x.Flow == AudioFlow.Recording).ToList();

        var active = playback.Where(x => x.State == AudioState.Active).ToList();
        var chosen = playback.FirstOrDefault(x => x.IsDefault && x.State == AudioState.Active);
        if (active.Count == 0 || chosen is null)
        {
            code = 1;
            lines.Add("Default playback device: none");
            lines.Add("::problem:: No speakers or headphones are ready to play sound.");
            if (playback.Any(x => x.State.HasFlag(AudioState.Unplugged)))
                lines.Add("::next:: A jack is listed as Unplugged. If something is plugged in, push the plug in all the way, try another port, then run Restart sound services with the sound hardware option ticked.");
            if (playback.Any(x => x.State.HasFlag(AudioState.Disabled)))
                lines.Add("::next:: A playback device is switched off in Sound settings. Switch it on under Settings > System > Sound > All sound devices.");
            if (playback.Count == 0)
                lines.Add("::next:: No playback device is listed at all, so the sound driver or the sound services may not be running. Run Restart sound services.");
        }
        else
        {
            lines.Add($"Default playback device: {chosen.Name}");
            lines.Add($"  Volume {Percent(chosen.Volume)}, {(chosen.Muted == true ? "muted" : chosen.Muted == false ? "not muted" : "mute state unknown")}");
            var silent = chosen.Volume is { } volume && volume < 0.005;
            if (chosen.Muted == true) lines.Add($"::maybe[unmute]:: {chosen.Name} is muted, so nothing can be heard.");
            if (silent) lines.Add($"::maybe[unmute]:: The volume of {chosen.Name} is at 0%, so nothing can be heard.");
            // Sound that leaves through a screen or a virtual cable while speakers are waiting is the usual "no sound" with nothing broken.
            var other = active.FirstOrDefault(x => x != chosen && x.Form != ScreenForm && !IsVirtual(x));
            var elsewhere = other is null ? null : IsVirtual(chosen) ? "a virtual device" : chosen.Form == ScreenForm ? "a screen or TV" : null;
            if (elsewhere is not null)
            {
                lines.Add($"::maybe:: Sound goes to {chosen.Name}, which is {elsewhere}, not to {other!.Name}.");
                lines.Add("::next:: If you expect sound elsewhere, click the speaker icon in the taskbar and choose the output.");
            }
            else if (chosen.Muted != true && !silent) lines.Add($"::good:: Sound plays on {chosen.Name} at {Percent(chosen.Volume)}.");
        }

        var capture = recording.FirstOrDefault(x => x.IsDefault && x.State == AudioState.Active);
        if (capture is null) lines.Add("Default recording device: none (no microphone is ready)");
        else
        {
            lines.Add($"Default recording device: {capture.Name} (volume {Percent(capture.Volume)}, {(capture.Muted == true ? "muted" : "not muted")})");
            if (capture.Muted == true || capture.Volume is { } level && level < 0.005)
            {
                lines.Add($"::maybe:: The microphone {capture.Name} is muted or at 0%, so nobody can hear you.");
                lines.Add("::next:: Raise or unmute the microphone under Settings > System > Sound > Input.");
            }
        }

        ListDevices(lines, "Playback devices", playback);
        ListDevices(lines, "Recording devices", recording);

        // Windows ships Stereo Mix switched off, so on its own it is nothing to mention.
        var off = snapshot.Endpoints.Where(x => x.State.HasFlag(AudioState.Disabled) && !IsOffByDefault(x)).ToList();
        if (off.Count > 0)
        {
            lines.Add($"::maybe:: {off.Count} sound device(s) are switched off in Sound settings: {string.Join(", ", off.Select(x => x.Name))}.");
            lines.Add("::next:: To use one, switch it on under Settings > System > Sound > All sound devices > the device > Allow.");
        }
        return (code, lines);
    }

    private static bool IsVirtual(AudioEndpoint device) => new[] { "virtual", "cable", "voicemeeter" }.Any(x => device.Name.Contains(x, StringComparison.OrdinalIgnoreCase));

    private static bool IsOffByDefault(AudioEndpoint device) => device.Flow == AudioFlow.Recording && device.Name.Contains("Stereo Mix", StringComparison.OrdinalIgnoreCase);

    private static void ListDevices(List<string> lines, string title, List<AudioEndpoint> devices)
    {
        lines.Add("");
        if (devices.Count == 0) { lines.Add(title + ": none listed"); return; }
        lines.Add(title + ":");
        foreach (var device in devices.OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var state = device.State.HasFlag(AudioState.Disabled) ? "Disabled" : device.State.HasFlag(AudioState.Unplugged) ? "Unplugged" : device.State.HasFlag(AudioState.Active) ? "Active" : "Not present";
            lines.Add($"  {device.Name} - {state}{(device.IsDefault ? " (default)" : "")}");
        }
    }
}

/// <summary>
/// Reads the sound devices through Windows' documented Core Audio interfaces (IMMDeviceEnumerator and IAudioEndpointVolume) and, when asked,
/// unmutes the default playback device. No third-party package and none of the undocumented interfaces that change the default device are used.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AudioProbe
{
    private const int Render = 0, Capture = 1, Multimedia = 1, AllStates = 0xB, ReadAccess = 0, ClsctxAll = 0x17, NotFound = unchecked((int)0x80070490);
    private const ushort VtLpwstr = 31, VtUi4 = 19;

    /// <summary>Everything Windows lists, with mute and volume for the devices that are active.</summary>
    public static AudioSnapshot Read()
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            var found = new List<AudioEndpoint>();
            foreach (var flow in new[] { Render, Capture })
            {
                var defaultId = DefaultId(enumerator, flow);
                if (enumerator.EnumAudioEndpoints(flow, AllStates, out var collection) < 0) continue;
                if (collection.GetCount(out var count) < 0) continue;
                for (var i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var device) < 0) continue;
                    if (device.GetId(out var id) < 0 || device.GetState(out var state) < 0) continue;
                    var audioState = (AudioState)state;
                    bool? muted = null; double? volume = null;
                    if (audioState.HasFlag(AudioState.Active) && Volume(device) is { } endpoint)
                    {
                        if (endpoint.GetMute(out var mute) >= 0) muted = mute;
                        if (endpoint.GetMasterVolumeLevelScalar(out var level) >= 0) volume = level;
                    }
                    found.Add(new(id, Name(device) ?? id, flow == Render ? AudioFlow.Playback : AudioFlow.Recording, audioState, muted, volume, id.Equals(defaultId, StringComparison.OrdinalIgnoreCase), Form(device)));
                }
            }
            return new(found);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new([], ex.Message);
        }
    }

    /// <summary>Reports the sound devices. Exit code 1 means something would keep you from hearing sound; 2 means Windows could not be asked.</summary>
    public static int Inspect(IProgress<CommandOutput> progress)
    {
        var (code, lines) = AudioReport.Describe(Read());
        foreach (var line in lines) progress.Report(new(line + "\n"));
        return code;
    }

    /// <summary>Unmutes the default playback device, and raises it to a gentle 35% if it is at 0%. Nothing else is changed.</summary>
    public static int Unmute(IProgress<CommandOutput> progress)
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            if (enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out var device) < 0) { progress.Report(new("There is no default playback device to unmute.\n", CommandOutputKind.Warning)); return 1; }
            var name = Name(device) ?? "the default playback device";
            if (Volume(device) is not { } endpoint) { progress.Report(new($"Could not open the volume control of {name}.\n", CommandOutputKind.Warning)); return 1; }
            if (endpoint.GetMute(out var muted) < 0 || endpoint.GetMasterVolumeLevelScalar(out var level) < 0) { progress.Report(new($"Could not read the volume of {name}.\n", CommandOutputKind.Warning)); return 1; }
            progress.Report(new($"{name}: {(muted ? "muted" : "not muted")}, volume {(int)Math.Round(level * 100)}%.\n"));
            var context = Guid.Empty;
            var changed = false;
            if (muted) { endpoint.SetMute(false, ref context); changed = true; progress.Report(new("Unmuted it.\n")); }
            if (level < 0.005f) { endpoint.SetMasterVolumeLevelScalar((float)AudioReport.GentleVolume, ref context); changed = true; progress.Report(new($"The volume was 0%, so it is now {(int)Math.Round(AudioReport.GentleVolume * 100)}%.\n")); }
            if (!changed) { progress.Report(new("It was already on and above 0%, so nothing was changed.\n")); return 0; }
            if (endpoint.GetMute(out var after) >= 0 && endpoint.GetMasterVolumeLevelScalar(out var now) >= 0)
                progress.Report(new($"Now: {(after ? "muted" : "not muted")}, volume {(int)Math.Round(now * 100)}%.\n", after ? CommandOutputKind.Warning : CommandOutputKind.Success));
            return 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException)
        {
            progress.Report(new($"Could not change the volume: {ex.Message}\n", CommandOutputKind.Error));
            return 2;
        }
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int flow)
    {
        var result = enumerator.GetDefaultAudioEndpoint(flow, Multimedia, out var device);
        if (result < 0 || result == NotFound) return null;
        return device.GetId(out var id) >= 0 ? id : null;
    }

    private static IAudioEndpointVolume? Volume(IMMDevice device)
    {
        var iid = typeof(IAudioEndpointVolume).GUID;
        return device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var volume) >= 0 ? volume as IAudioEndpointVolume : null;
    }

    private static string? Name(IMMDevice device)
    {
        if (device.OpenPropertyStore(ReadAccess, out var store) < 0) return null;
        // PKEY_Device_FriendlyName: "Speakers (Realtek(R) Audio)".
        var key = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
        if (store.GetValue(ref key, out var value) < 0) return null;
        try { return value.Type == VtLpwstr && value.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(value.Pointer) : null; }
        finally { PropVariantClear(ref value); }
    }

    private static int? Form(IMMDevice device)
    {
        if (device.OpenPropertyStore(ReadAccess, out var store) < 0) return null;
        // PKEY_AudioEndpoint_FormFactor.
        var key = new PropertyKey(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);
        if (store.GetValue(ref key, out var value) < 0) return null;
        try { return value.Type == VtUi4 ? unchecked((int)value.Pointer.ToInt64()) : null; }
        finally { PropVariantClear(ref value); }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid format, uint id) { public Guid Format = format; public uint Id = id; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant { public ushort Type; public ushort R1, R2, R3; public IntPtr Pointer; public IntPtr Extra; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorClass { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object volume);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    // Every method before the last one used is listed so that each lands in the right slot.
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out int count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(int channel, float level, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(int channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(int channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(int channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
