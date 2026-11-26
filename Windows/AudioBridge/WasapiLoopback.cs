using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AudioBridge
{
    // ── WASAPI / MMDevice COM interfaces ──────────────────────────────────────────

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), ClassInterface(ClassInterfaceType.None)]
    class MMDeviceEnumeratorClass { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out int pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long hnsBufferDuration,
            long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesAvailable,
            out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    // WASAPI loopback captures audio BEFORE the endpoint volume stage. We read
    // GetMasterVolumeLevelScalar() each cycle (in DrainAvailable) and apply it
    // manually ( * _gainMultiplier) in software so the phone stream volume tracks
    // the Windows volume knob. This is key for the no-VB-Cable fallback fix:
    // in fallback we leave the physical endpoint volume/mute untouched by default
    // (speakers play normally); the scalar we read still reflects the master vol
    // and is applied to captured PCM for the phone. SetMute() controls only the
    // local speakers toggle and does NOT zero the scalar (phone path unaffected).
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        [PreserveSig] int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);
        [PreserveSig] int VolumeStepUp(IntPtr pguidEventContext);
        [PreserveSig] int VolumeStepDown(IntPtr pguidEventContext);
        [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
        [PreserveSig] int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
    }

    // Undocumented but stable on Windows 8+ — used by EarTrumpet, SoundSwitch, etc.
    // Lets us redirect the default render endpoint to VB-Cable when streaming starts,
    // so audio never reaches the physical speakers at all.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr ppFmt);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, out IntPtr ppFmt);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr pMixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long phnsDevicePeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref IntPtr pMode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, ref PROPERTYKEY pKey, out PROPVARIANT pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, ref PROPERTYKEY pKey, ref PROPVARIANT pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int eRole);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bVisible);
    }

    // Undocumented PolicyConfig for redirecting default audio endpoints (used for VB-Cable support).
    [ComImport, Guid("294935CE-F637-4E7C-A41B-AB255460B862"), ClassInterface(ClassInterfaceType.None)]
    class PolicyConfigClientClass { }

    // ── Structs ───────────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint   nSamplesPerSec;
        public uint   nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort       Samples;
        public uint         dwChannelMask;
        public Guid         SubFormat;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    // Minimal PROPVARIANT — only covers VT_LPWSTR (31) which is what FriendlyName returns.
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;   // VT_LPWSTR: pointer to null-terminated WCHAR
    }

    // ── WasapiLoopback ────────────────────────────────────────────────────────────

    public sealed class WasapiLoopback : IDisposable
    {
        // Class summary (updated for Task 5a virtual audio fix):
        // Provides direct WASAPI loopback capture (pure COM interop, no NAudio etc.).
        // Two paths:
        //   1. Preferred: VB-Cable (if "CABLE Output" capture + "CABLE Input" render present).
        //      Uses IPolicyConfig to redirect default render to cable; capture from cable output.
        //      Physical speakers unaffected (bypassed). Endpoint vol on cable input read live
        //      so Windows master volume controls phone stream. Unchanged by this fix.
        //   2. Fallback (no VB-Cable): loopback from the *real* default render endpoint.
        //      OLD: forced mute/zero on endpoint (disruptive, speakers silent).
        //      NEW (this fix): do not touch endpoint volume/mute on Start(). Speakers play
        //      normally at full system level. For the PCM delivered to phone, we always
        //      multiply by current ReadVolumeScalar() * GainMultiplier in DrainAvailable.
        //      Thus: master volume slider controls what phone hears; local speakers unaffected
        //      (unless user uses the speakers toggle which does a SetMute for optional local
        //      silence only). In-app gain is still available as override.
        //      This achieves the "speakers play + master vol to phone" goal for the capture
        //      use-case without requiring a virtual driver (research: true system-wide virtual
        //      endpoint needs driver/APO; this software approach suffices here).
        // Preserves all prior fixes: stereo channel mask (dwChannelMask + Resolve), format log,
        // reconnect (Sender), encryption (v2 handshake), discovery (UDP beacons), etc.
        // ── well-known IIDs ───────────────────────────────────────────────────────
        private static readonly Guid IID_IAudioClient =
            new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient =
            new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        private static readonly Guid IID_IAudioEndpointVolume =
            new("5CDF2C82-841E-4546-9722-0CF74078229A");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT =
            new("00000003-0000-0010-8000-00AA00389B71");

        // PKEY_Device_FriendlyName = {a45c254e-df1c-4efd-8020-67d146a850e0}, pid 14
        private static readonly PROPERTYKEY PKEY_FriendlyName = new()
        {
            fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
            pid   = 14,
        };

        private const int  AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const int  AUDCLNT_SHAREMODE_SHARED     = 0;
        private const int  CLSCTX_ALL                   = 23;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT   = 0x2;
        private const int  STGM_READ                    = 0;
        private const int  eRender                      = 0;
        private const int  eCapture                     = 1;
        private const int  DEVICE_STATE_ACTIVE          = 1;

        private IMMDevice?            _device;
        private IAudioClient?         _audioClient;
        private IAudioCaptureClient?  _captureClient;
        private IAudioEndpointVolume? _endpointVolume;

        // Volume/mute state for fallback loopback mode (no VB-Cable).
        // In no-VB-Cable fallback: speakers play normally by default (endpoint volume untouched on Start);
        // we still save the *initial* mute state (only) so that explicit Stop() can restore whatever
        // the user had before streaming began. The SetSpeakersEnabled toggle can optionally SetMute
        // locals during a stream if desired (e.g. for silence while phone still receives).
        // _savedVol is retained for backward compat but no longer used to zero scalar (see Start/Stop/Drain).
        // _usingVolumeZero and the old forced-zero/mute-on-start logic have been removed per the 5a fix
        // (Task 5a / Steps 19-21 workaround): master volume now naturally controls the phone stream via
        // live ReadVolumeScalar() * _gainMultiplier in software; speakers unaffected unless user toggles.
        // VB-Cable path is unchanged (bypasses physical speakers by design; volume read from CABLE Input).
        private bool  _savedMute;
        private float _savedVol;
        private bool  _usingVolumeZero;  // legacy field (no longer set/used for zeroing; kept to avoid touching other prior fixes)

        // VB-Cable routing state.
        private bool   _usingVbCable;
        private string _prevDefaultRenderId  = "";
        private string _vbCableRenderId      = "";

        // Independent gain applied on top of endpoint volume (0.0 – 1.0).
        private float _gainMultiplier = 1.0f;
        public  float GainMultiplier  { get => _gainMultiplier; set => _gainMultiplier = Math.Clamp(value, 0f, 1f); }

        /// <summary>Fallback path only (no VB-Cable): mute the physical speakers when capture starts.</summary>
        public bool MuteSpeakersOnStart { get; set; } = true;

        /// <summary>
        /// VB-Cable path only: ID of the render device that was the Windows default before we
        /// redirected it. Exposed so the app can restore it after a crash.
        /// </summary>
        public string PreviousDefaultRenderId => _usingVbCable ? _prevDefaultRenderId : "";

        /// <summary>Makes the given render device the Windows default again (crash recovery).</summary>
        public static void RestoreDefaultRender(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return;
            var policy = CreatePolicyConfig();
            try
            {
                for (int role = 0; role < 3; role++)
                    policy.SetDefaultEndpoint(deviceId, role);
            }
            finally { Marshal.ReleaseComObject(policy); }
        }

        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);

        private WAVEFORMATEX  _format;
        private bool          _isFloat;
        private int           _outChannels;  // always ≤ 2: extracts FL+FR from any WASAPI layout
        private int           _chL = 0;      // resolved index of SPEAKER_FRONT_LEFT within frame
        private int           _chR = 1;      // resolved index of SPEAKER_FRONT_RIGHT within frame
        private Thread?       _thread;
        private volatile bool _running;

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(
            [In] ref Guid rclsid,
            [In, MarshalAs(UnmanagedType.IUnknown)] object pUnkOuter,
            [In] uint dwClsContext,
            [In] ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

        // Created by CLSID and cast to the interface (rather than "new MMDeviceEnumeratorClass()"),
        // because the enumerator is a process-wide COM object: if anything else in the process
        // already holds it, a cast to the class type fails while a cast to the interface never does.
        internal static IMMDeviceEnumerator CreateDeviceEnumerator()
        {
            Type type = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), throwOnError: true)!;
            return (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
        }

        private static IPolicyConfig CreatePolicyConfig()
        {
            Guid clsid = new Guid("294935CE-F637-4E7C-A41B-AB255460B862");
            Guid iid = new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9");
            int hr = CoCreateInstance(ref clsid, null, 23 /* CLSCTX_ALL */, ref iid, out object ppv);
            if (hr != 0 || ppv == null)
                throw new InvalidOperationException($"CoCreateInstance for IPolicyConfig failed: 0x{hr:X}");
            return (IPolicyConfig)ppv;
        }

        public event Action<byte[], int, int>? OnPcm16;
        public event Action<string>? OnStatus;

        public int  SampleRate      => (int)_format.nSamplesPerSec;
        public int  Channels        => _outChannels;
        public bool IsUsingVbCable  => _usingVbCable;

        // AreSpeakersEnabled / SetSpeakersEnabled:
        // - VB-Cable (virtual device path): always report false / ignore sets. Audio from all
        //   apps is redirected to the virtual cable (CABLE Input); we capture from CABLE Output.
        //   Physical speakers receive nothing — this is the clean "virtual sound device" model
        //   the user requested. The app auto-detects and prefers this when VB-Cable is installed.
        // - Fallback (no VB-Cable): default is "speakers disabled" (muted) so the PC does not
        //   play the audio that is being sent to the phone. The captured PCM for the phone
        //   *always* receives the current system master volume (ReadVolumeScalar * gain) in
        //   software inside DrainAvailable. The "PC speakers" tray toggle lets the user
        //   optionally un-mute for local monitoring while the phone still gets the correct
        //   level. On Stop we restore the original mute state. This gives the desired
        //   "no local playback while sending" behavior without requiring a third-party cable.
        public bool AreSpeakersEnabled
        {
            get
            {
                if (_usingVbCable) return false;  // speakers never get audio when VB-Cable is active
                if (_endpointVolume == null) return false;
                _endpointVolume.GetMute(out bool muted);
                return !muted;
            }
        }

        public void SetSpeakersEnabled(bool enabled)
        {
            if (_usingVbCable) return;  // irrelevant — audio goes to VB-Cable, not speakers
            if (_endpointVolume == null) return;
            // In fallback we use SetMute to control whether locals also play the captured
            // content. Phone side is unaffected (always gets scalar * gain in software).
            _endpointVolume.SetMute(!enabled, IntPtr.Zero);
        }

        public void Start()
        {
            var enumerator = CreateDeviceEnumerator();

            // ── Try VB-Cable first ────────────────────────────────────────────────
            if (TryStartWithVbCable(enumerator))
                return;

            // ── Fall back to loopback from default render endpoint ────────────────
            // When no VB-Cable virtual device is present we capture via WASAPI loopback from
            // the physical default render endpoint. To achieve the desired "PC does not play
            // the sounds while sending to the phone" behavior we default to muting the
            // endpoint speakers (SetMute(true)). The captured PCM sent over the wire to the
            // phone *always* receives the *current live* system master volume (ReadVolumeScalar)
            // * in-app gain via software in DrainAvailable, so the phone hears the intended
            // level even though locals are silenced.
            //
            // The "PC speakers" tray toggle (SetSpeakersEnabled) lets the user optionally
            // un-mute for local monitoring while the phone still gets the full scalar-applied
            // stream. On Stop() we restore the original mute state we saved at Start().
            //
            // This gives "virtual device like" experience in the no-cable case: apps continue
            // to play to the normal default device, we capture what they produce, but by
            // default the physical speakers stay silent for the captured content.
            // (True app-transparent routing to a virtual device requires a cable/driver such
            // as VB-Cable, which the code auto-detects and prefers when present.)
            Marshal.ThrowExceptionForHR(
                enumerator.GetDefaultAudioEndpoint(eRender, 0, out _device));

            var iidEV = IID_IAudioEndpointVolume;
            if (_device!.Activate(ref iidEV, CLSCTX_ALL, IntPtr.Zero, out object evObj) == 0)
            {
                _endpointVolume = (IAudioEndpointVolume)evObj;
                _endpointVolume.GetMasterVolumeLevelScalar(out _savedVol);
                _endpointVolume.GetMute(out _savedMute);

                // Default for send/capture use-case: mute physical speakers so the PC does
                // not play the audio that is being sent to the phone. The phone path still
                // gets the correct volume via software scalar in DrainAvailable.
                if (MuteSpeakersOnStart)
                    _endpointVolume.SetMute(true, IntPtr.Zero);
            }

            StartCapture(_device, loopback: true);
        }

        // Returns true if VB-Cable was found and capture started successfully.
        private bool TryStartWithVbCable(IMMDeviceEnumerator enumerator)
        {
            // Look for "CABLE Input" render device and "CABLE Output" capture device.
            if (!FindVbCableDevices(enumerator,
                    out string captureId, out IMMDevice captureDevice,
                    out string renderId))
                return false;

            // Remember current default render endpoint so we can restore it on stop.
            if (enumerator.GetDefaultAudioEndpoint(eRender, 0, out IMMDevice prevDefault) == 0)
            {
                prevDefault.GetId(out _prevDefaultRenderId);
                Marshal.ReleaseComObject(prevDefault);
            }

            // Switch the default render endpoint to CABLE Input (all roles).
            // Use helper which does robust CoCreateInstance to avoid "Specified cast is not valid."
            IPolicyConfig policy;
            try
            {
                policy = CreatePolicyConfig();
            }
            catch (Exception ex)
            {
                // Cannot set up redirection: fall back to plain loopback capture.
                Marshal.ReleaseComObject(captureDevice);
                OnStatus?.Invoke($"VB-Cable is installed, but Windows refused to route sound through it ({ex.Message}). Capturing from the speakers instead.");
                return false;
            }
            for (int role = 0; role < 3; role++)
                policy.SetDefaultEndpoint(renderId, role);
            Marshal.ReleaseComObject(policy);

            _vbCableRenderId = renderId;
            _usingVbCable    = true;
            _device          = captureDevice;

            // Acquire endpoint volume for CABLE Input so the Windows volume knob works in VB-Cable mode.
            // (This path is unchanged by the 5a fallback fix; speakers are bypassed entirely via
            // default-endpoint redirection, capture is from CABLE Output.)
            if (enumerator.GetDevice(renderId, out IMMDevice renderDev) == 0)
            {
                var iidEV2 = IID_IAudioEndpointVolume;
                if (renderDev.Activate(ref iidEV2, CLSCTX_ALL, IntPtr.Zero, out object evObj2) == 0)
                    _endpointVolume = (IAudioEndpointVolume)evObj2;
                Marshal.ReleaseComObject(renderDev);
            }

            StartCapture(captureDevice, loopback: false);
            return true;
        }

        private static bool FindVbCableDevices(
            IMMDeviceEnumerator enumerator,
            out string captureId, out IMMDevice captureDevice,
            out string renderId)
        {
            captureId     = "";
            captureDevice = null!;
            renderId      = "";

            // Find "CABLE Output" among active capture devices.
            if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var capColl) != 0)
                return false;
            capColl.GetCount(out uint capCount);
            for (uint i = 0; i < capCount; i++)
            {
                capColl.Item(i, out IMMDevice dev);
                string name = GetFriendlyName(dev);
                if (name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase))
                {
                    dev.GetId(out captureId);
                    captureDevice = dev;
                    break;
                }
                Marshal.ReleaseComObject(dev);
            }
            Marshal.ReleaseComObject(capColl);
            if (string.IsNullOrEmpty(captureId)) return false;

            // Find matching "CABLE Input" render device.
            if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out var renColl) != 0)
                return false;
            renColl.GetCount(out uint renCount);
            for (uint i = 0; i < renCount; i++)
            {
                renColl.Item(i, out IMMDevice dev);
                string name = GetFriendlyName(dev);
                if (name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                {
                    dev.GetId(out renderId);
                    Marshal.ReleaseComObject(dev);
                    break;
                }
                Marshal.ReleaseComObject(dev);
            }
            Marshal.ReleaseComObject(renColl);
            return !string.IsNullOrEmpty(renderId);
        }

        private static string GetFriendlyName(IMMDevice dev)
        {
            if (dev.OpenPropertyStore(STGM_READ, out IPropertyStore store) != 0) return "";
            var key = PKEY_FriendlyName;
            if (store.GetValue(ref key, out PROPVARIANT pv) != 0) { Marshal.ReleaseComObject(store); return ""; }
            const ushort VT_LPWSTR = 31;
            string result = pv.vt == VT_LPWSTR && pv.ptr != IntPtr.Zero
                ? Marshal.PtrToStringUni(pv.ptr) ?? ""
                : "";
            Marshal.ReleaseComObject(store);
            return result;
        }

        private void StartCapture(IMMDevice device, bool loopback)
        {
            var iid = IID_IAudioClient;
            Marshal.ThrowExceptionForHR(
                device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object audioObj));
            _audioClient = (IAudioClient)audioObj;

            Marshal.ThrowExceptionForHR(_audioClient.GetMixFormat(out IntPtr fmtPtr));
            _format  = Marshal.PtrToStructure<WAVEFORMATEX>(fmtPtr);
            _isFloat = IsFloatFormat(fmtPtr);

            int inCh = (int)_format.nChannels;

            // ── Step 30: resolve real FL/FR channel indices from dwChannelMask when EXTENSIBLE ──
            // This fixes stereo separation / channel leak when Spatial Sound, Windows Sonic,
            // or surround endpoints make the first two slots *not* be the real front L/R.
            if (_format.wFormatTag == 0xFFFE && _format.cbSize >= 22)
            {
                var ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(fmtPtr);
                var (fl, fr) = ResolveStereoIndices(ext.dwChannelMask);
                _chL = fl;
                _chR = fr;
            }
            else
            {
                // plain WAVEFORMATEX: always treat as stereo/mono with L=0, R=1
                _chL = 0;
                _chR = 1;
            }

            // clamp in case of mono or exotic masks (positions must be valid frame channels)
            _chL = Math.Clamp(_chL, 0, Math.Max(0, inCh - 1));
            _chR = Math.Clamp(_chR, 0, Math.Max(0, inCh - 1));

            // Always output up to stereo by extracting the (resolved) FL+FR.
            _outChannels = Math.Min(inCh, 2);

            // ── Step 31: emit format diagnostics via OnStatus (wired up through Sender) ──
            string sampleFmt = _isFloat ? "float32" : (_format.wBitsPerSample == 16 ? "s16" : $"s{_format.wBitsPerSample}");
            OnStatus?.Invoke($"Format: {_format.nSamplesPerSec} Hz {_outChannels}ch {sampleFmt} (FL={_chL}, FR={_chR})");

            int streamFlags = loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
            // 100 ms capture buffer. For capture the buffer size is only overflow headroom (latency
            // is set by how often CaptureLoop drains it), so a generous buffer costs nothing and
            // avoids dropped audio when the polling thread is scheduled late.
            Marshal.ThrowExceptionForHR(_audioClient.Initialize(
                AUDCLNT_SHAREMODE_SHARED, streamFlags,
                1_000_000L, 0L, fmtPtr, IntPtr.Zero));
            Marshal.FreeCoTaskMem(fmtPtr);

            iid = IID_IAudioCaptureClient;
            Marshal.ThrowExceptionForHR(_audioClient.GetService(ref iid, out object capObj));
            _captureClient = (IAudioCaptureClient)capObj;

            Marshal.ThrowExceptionForHR(_audioClient.Start());
            _running = true;
            _thread  = new Thread(CaptureLoop) { IsBackground = true, Name = "WasapiCapture" };
            _thread.Start();
        }

        private void CaptureLoop()
        {
            // 5ms sleep is a good balance. With 20ms WASAPI buffer, this keeps data flowing
            // without too much CPU or gaps. Adjust if you see crackling (higher sleep) or
            // high CPU (lower, but not below 1-2ms).
            // The default Windows timer tick is ~15.6 ms, which would turn Sleep(5) into ~15 ms.
            // Ask for 1 ms resolution while capturing so packets leave at a steady cadence.
            timeBeginPeriod(1);
            try
            {
                while (_running)
                {
                    Thread.Sleep(5);
                    try { DrainAvailable(); }
                    catch (Exception ex)
                    {
                        // e.g. the audio device was unplugged. Stop capturing instead of crashing the app.
                        _running = false;
                        OnStatus?.Invoke($"Audio capture stopped: {ex.Message}");
                    }
                }
            }
            finally { timeEndPeriod(1); }
        }

        private void DrainAvailable()
        {
            // Volume for the phone stream (PCM sent over the wire):
            // - VB-Cable path (the preferred virtual sound device): live ReadVolumeScalar() from
            //   the CABLE Input render endpoint. Windows master volume directly controls what the
            //   phone receives. Physical speakers get nothing (apps are routed to the virtual cable).
            // - Fallback (no VB-Cable): ALWAYS use the *current* live ReadVolumeScalar() * gain.
            //   In this path we default to muting the physical speakers at Start() (see Start())
            //   so the PC does not play the audio being sent to the phone. The loopback capture
            //   sees the pre-endpoint mix; we apply the system master volume in software here
            //   so the phone gets the correct level. The in-app gain slider is an additional
            //   fine override. The "PC speakers" toggle can un-mute for optional local monitoring.
            float vol = ReadVolumeScalar() * _gainMultiplier;

            _captureClient!.GetNextPacketSize(out uint packetSize);
            while (packetSize > 0)
            {
                int hr = _captureClient.GetBuffer(
                    out IntPtr data, out uint frames, out uint flags,
                    out _, out _);

                if (hr == 0 && frames > 0)
                {
                    byte[] pcm16 = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0
                        ? new byte[frames * _outChannels * 2]
                        : ConvertToPcm16(data, frames, vol);

                    OnPcm16?.Invoke(pcm16, (int)_format.nSamplesPerSec, _outChannels);
                    _captureClient.ReleaseBuffer(frames);
                }

                _captureClient.GetNextPacketSize(out packetSize);
            }
        }

        private float ReadVolumeScalar()
        {
            if (_endpointVolume == null) return 1.0f;
            _endpointVolume.GetMasterVolumeLevelScalar(out float v);
            return v;
        }

        // Converts raw WASAPI frames to 16-bit PCM (≤2ch). Uses the resolved _chL/_chR
        // (from dwChannelMask when EXTENSIBLE) to pick the true front-left and front-right
        // samples instead of blindly taking input channels 0 and 1. This fixes crosstalk/leak
        // when the endpoint layout (e.g. Sonic upmix, 5.1/7.1, Spatial) places FL/FR at other
        // positions within the frame.
        private byte[] ConvertToPcm16(IntPtr src, uint frames, float vol)
        {
            int inCh   = (int)_format.nChannels;
            int outCh  = _outChannels;
            int stride = _format.wBitsPerSample / 8;

            byte[] raw   = new byte[frames * inCh * stride];
            Marshal.Copy(src, raw, 0, raw.Length);

            byte[] out16 = new byte[frames * outCh * 2];

            for (int f = 0; f < (int)frames; f++)
            {
                for (int c = 0; c < outCh; c++)
                {
                    // Use resolved indices instead of hard-coded c for source channel.
                    int srcCh = (c == 0 ? _chL : _chR);
                    int si = (f * inCh + srcCh) * stride;
                    int di = (f * outCh + c) * 2;
                    short s = SampleToShort(raw, si, stride, vol);
                    out16[di]     = (byte)(s & 0xFF);
                    out16[di + 1] = (byte)(s >> 8);
                }
            }

            return out16;
        }

        private short SampleToShort(byte[] raw, int offset, int stride, float vol)
        {
            if (_isFloat && stride == 4)
            {
                float f = BitConverter.ToSingle(raw, offset) * vol;
                return (short)(Math.Clamp(f, -1f, 1f) * 32767f);
            }
            if (!_isFloat && stride == 2)
                return (short)(BitConverter.ToInt16(raw, offset) * vol);
            if (!_isFloat && stride == 4)
                return (short)((BitConverter.ToInt32(raw, offset) >> 16) * vol);
            if (!_isFloat && stride == 3)
            {
                int v = raw[offset] | (raw[offset + 1] << 8) | (raw[offset + 2] << 16);
                if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                return (short)((v >> 8) * vol);
            }
            return 0;
        }

        private static bool IsFloatFormat(IntPtr fmtPtr)
        {
            var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(fmtPtr);
            if (fmt.wFormatTag == 3) return true;
            if (fmt.wFormatTag == 0xFFFE && fmt.cbSize >= 22)
            {
                var ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(fmtPtr);
                return ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            }
            return false;
        }

        // Step 30 helper (commented per plan for TDD/manual verification of interop logic).
        // Walk the set bits in channel mask order to find the frame positions of
        // SPEAKER_FRONT_LEFT (bit 0) and SPEAKER_FRONT_RIGHT (bit 1).
        // Examples:
        //   dwChannelMask = 0x3F (5.1) — FL is bit 0 (pos 0), FR is bit 1 (pos 1) ✓
        //   dwChannelMask = 0x63F (7.1) — still pos 0 and 1 ✓
        // Key case: Windows Sonic upmix / Spatial Sound where first two channels may be virtual.
        private static (int flIdx, int frIdx) ResolveStereoIndices(uint channelMask)
        {
            // Walk the set bits in order; find position of bit 0 (FL) and bit 1 (FR).
            int pos = 0, fl = 0, fr = 1;
            bool flFound = false;
            for (int bit = 0; bit < 32; bit++)
            {
                if ((channelMask & (1u << bit)) == 0) continue;
                if (bit == 0) { fl = pos; flFound = true; }
                if (bit == 1) { fr = pos; break; }
                pos++;
            }
            return (fl, fr);
        }

        public void Stop()
        {
            _running = false;
            _thread?.Join(500);
            try { _audioClient?.Stop(); } catch { }

            if (_usingVbCable && !string.IsNullOrEmpty(_prevDefaultRenderId))
            {
                // Restore original default render endpoint.
                try
                {
                    var policy = CreatePolicyConfig();
                    for (int role = 0; role < 3; role++)
                        policy.SetDefaultEndpoint(_prevDefaultRenderId, role);
                    Marshal.ReleaseComObject(policy);
                }
                catch { }
            }
            else
            {
                // Fallback (no VB-Cable): restore only the mute state we saved at Start time.
                // We never touched the scalar in this path (new behavior), so no scalar restore.
                // If the user used the speakers toggle during the session, this puts the endpoint
                // mute back to whatever it was before we started streaming.
                // (Legacy _usingVolumeZero scalar-restore removed.)
                try
                {
                    if (_endpointVolume != null)
                    {
                        _endpointVolume.SetMute(_savedMute, IntPtr.Zero);
                    }
                }
                catch { }
            }
        }

        public void Dispose()
        {
            Stop();
            if (_captureClient  != null) { Marshal.ReleaseComObject(_captureClient);  _captureClient  = null; }
            if (_audioClient    != null) { Marshal.ReleaseComObject(_audioClient);    _audioClient    = null; }
            if (_endpointVolume != null) { Marshal.ReleaseComObject(_endpointVolume); _endpointVolume = null; }
            if (_device         != null) { Marshal.ReleaseComObject(_device);         _device         = null; }
        }
    }
}
