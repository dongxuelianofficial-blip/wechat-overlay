using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

internal static class WeixinAudio
{
    private const int Capture = 1;
    private const int ActiveDevice = 1;
    private const int RoleCount = 3;
    private const string EndpointPrefix = @"\\?\SWD#MMDEVAPI#";
    private const string CaptureSuffix = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";
    private static readonly Guid PolicyInterface = new Guid("ab3d4648-e242-459f-b02f-541c70306324");
    private static readonly object SelectionLock = new object();

    internal sealed class Device
    {
        internal readonly string Id;
        internal readonly string Name;

        internal Device(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public override string ToString() { return Name; }
    }

    internal static List<Device> GetDevices()
    {
        var enumerator = (IDeviceEnumerator)new DeviceEnumerator();
        IDeviceCollection collection = null;
        try
        {
            enumerator.EnumAudioEndpoints(Capture, ActiveDevice, out collection);
            uint count;
            collection.GetCount(out count);
            var devices = new List<Device>();
            for (uint index = 0; index < count; index++)
            {
                IDevice endpoint;
                collection.Item(index, out endpoint);
                IPropertyStore properties = null;
                try
                {
                    string id;
                    endpoint.GetId(out id);
                    endpoint.OpenPropertyStore(0, out properties);
                    var nameKey = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Index = 14 };
                    PropVariant value;
                    properties.GetValue(ref nameKey, out value);
                    try
                    {
                        string name = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null;
                        devices.Add(new Device(id, String.IsNullOrWhiteSpace(name) ? id : name));
                    }
                    finally { PropVariantClear(ref value); }
                }
                finally
                {
                    if (properties != null) Marshal.ReleaseComObject(properties);
                    Marshal.ReleaseComObject(endpoint);
                }
            }

            return devices.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        finally
        {
            if (collection != null) Marshal.ReleaseComObject(collection);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    internal static string Describe(List<Device> devices, string endpointId)
    {
        if (String.IsNullOrEmpty(endpointId)) return "跟随 Windows 默认麦克风";
        var device = devices.FirstOrDefault(item => String.Equals(item.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        return device == null ? "先前的麦克风（未连接）" : device.Name;
    }

    internal static string[] ReadSelection(int processId)
    {
        ValidateTarget(processId);
        lock (SelectionLock)
            using (var policy = new AudioPolicy())
                return ReadRoles(policy, processId);
    }

    internal static void Apply(int processId, string endpointId)
    {
        ValidateTarget(processId);
        lock (SelectionLock)
        {
            if (endpointId != null)
            {
                var chosen = GetDevices().FirstOrDefault(device => String.Equals(device.Id, endpointId, StringComparison.OrdinalIgnoreCase));
                if (chosen == null)
                    throw new InvalidOperationException("所选麦克风已断开，请重新选择。");
                endpointId = chosen.Id;
            }

            using (var policy = new AudioPolicy())
            {
                var before = ReadRoles(policy, processId);
                var attempted = new List<int>();
                try
                {
                    for (int role = 0; role < RoleCount; role++)
                    {
                        if (String.Equals(before[role], endpointId, StringComparison.OrdinalIgnoreCase)) continue;
                        attempted.Add(role);
                        policy.Write(processId, role, endpointId);
                    }

                    if (ReadRoles(policy, processId).Any(id => !String.Equals(id, endpointId, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Windows 没有保存这次麦克风切换，请重新选择。");
                }
                catch (Exception error)
                {
                    var restoreFailures = new List<Exception>();
                    for (int index = attempted.Count - 1; index >= 0; index--)
                    {
                        int role = attempted[index];
                        try { policy.Write(processId, role, before[role]); }
                        catch (Exception restoreError) { restoreFailures.Add(restoreError); }
                    }

                    if (restoreFailures.Count > 0)
                    {
                        restoreFailures.Insert(0, error);
                        throw new InvalidOperationException("麦克风切换失败，部分设置未能恢复。请重新选择设备。", new AggregateException(restoreFailures));
                    }

                    throw;
                }
            }
        }
    }

    internal static void TestMicrophone(int processId, CancellationToken cancellation,
        Action<string> showDevice, Action<float> reportPeak)
    {
        cancellation.ThrowIfCancellationRequested();
        if (showDevice == null) throw new ArgumentNullException("showDevice");
        if (reportPeak == null) throw new ArgumentNullException("reportPeak");

        IDeviceEnumerator enumerator = null;
        IDevice endpoint = null;
        try
        {
            enumerator = (IDeviceEnumerator)new DeviceEnumerator();
            var selection = ReadSelection(processId);
            var defaults = new string[RoleCount];
            for (int role = 0; role < RoleCount; role++)
            {
                if (selection[role] == null)
                    defaults[role] = GetDefaultInput(enumerator, role);
            }

            var device = SelectTestDevice(GetDevices(), selection, defaults);
            enumerator.GetDevice(device.Id, out endpoint);
            int state;
            endpoint.GetState(out state);
            if (state != ActiveDevice)
                throw new InvalidOperationException("当前麦克风已断开，请重新连接或另选设备。");

            showDevice(device.Name);
            cancellation.ThrowIfCancellationRequested();
            if (IsMuted(endpoint))
                throw new InvalidOperationException("这个麦克风已在 Windows 中静音。请取消静音后重试。");
            MeasureInput(endpoint, cancellation, reportPeak);
        }
        catch (UnauthorizedAccessException error)
        {
            throw new InvalidOperationException("Windows 未允许桌面应用访问麦克风。", error);
        }
        catch (COMException error)
        {
            throw MicrophoneTestError(error);
        }
        finally
        {
            if (endpoint != null) Marshal.ReleaseComObject(endpoint);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static string GetDefaultInput(IDeviceEnumerator enumerator, int role)
    {
        IDevice device;
        enumerator.GetDefaultAudioEndpoint(Capture, role, out device);
        try
        {
            string id;
            device.GetId(out id);
            return id;
        }
        finally { Marshal.ReleaseComObject(device); }
    }

    private static Device SelectTestDevice(List<Device> available, string[] selection, string[] defaults)
    {
        Device selected = null;
        for (int role = 0; role < RoleCount; role++)
        {
            string id = selection[role] ?? defaults[role];
            var device = available.FirstOrDefault(item => String.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
            if (device == null)
                throw new InvalidOperationException("当前麦克风已断开，请重新连接或另选设备。");
            if (selected != null && !String.Equals(selected.Id, device.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("微信的录音用途对应不同的麦克风。请先在菜单里选择一个设备再测试。");
            selected = device;
        }
        return selected;
    }

    private static void MeasureInput(IDevice endpoint, CancellationToken cancellation, Action<float> reportPeak)
    {
        const long BufferDuration = 1000000; // 100 ms in WASAPI's 100 ns units.
        const int TestDurationMs = 3000;
        const int ReportIntervalMs = 100;
        IAudioMeterInformation meter = null;
        IAudioClient client = null;
        IAudioCaptureClient capture = null;
        bool started = false;
        try
        {
            var meterId = typeof(IAudioMeterInformation).GUID;
            var clientId = typeof(IAudioClient).GUID;
            IntPtr native;
            endpoint.Activate(ref meterId, 23, IntPtr.Zero, out native);
            meter = AudioInterface<IAudioMeterInformation>(native);
            endpoint.Activate(ref clientId, 23, IntPtr.Zero, out native);
            client = AudioInterface<IAudioClient>(native);

            IntPtr format;
            client.GetMixFormat(out format);
            try { client.Initialize(0, 0, BufferDuration, 0, format, IntPtr.Zero); }
            finally { Marshal.FreeCoTaskMem(format); }

            var captureId = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref captureId, out native);
            capture = AudioInterface<IAudioCaptureClient>(native);
            cancellation.ThrowIfCancellationRequested();
            client.Start();
            started = true;

            var clock = Stopwatch.StartNew();
            float peak = 0;
            long nextReport = ReportIntervalMs;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                DrainCapture(capture, cancellation);
                float value;
                meter.GetPeakValue(out value);
                if (!Single.IsNaN(value) && !Single.IsInfinity(value))
                    peak = Math.Max(peak, Math.Min(1f, value));

                long elapsed = clock.ElapsedMilliseconds;
                if (elapsed >= nextReport || elapsed >= TestDurationMs)
                {
                    reportPeak(peak);
                    peak = 0;
                    nextReport = elapsed + ReportIntervalMs;
                }
                if (elapsed >= TestDurationMs) break;
                Thread.Sleep(15);
            }
        }
        finally
        {
            if (started)
            {
                try { client.Stop(); }
                catch (COMException) { }
            }
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (meter != null) Marshal.ReleaseComObject(meter);
        }
    }

    private static void DrainCapture(IAudioCaptureClient capture, CancellationToken cancellation)
    {
        // Bound work per poll so an incoming stream cannot starve the test deadline.
        for (int packet = 0; packet < 32; packet++)
        {
            cancellation.ThrowIfCancellationRequested();
            uint available;
            capture.GetNextPacketSize(out available);
            if (available == 0) return;

            IntPtr unusedAudio;
            uint frames, flags;
            capture.GetBuffer(out unusedAudio, out frames, out flags, IntPtr.Zero, IntPtr.Zero);
            // Return the packet without reading or copying the microphone samples.
            if (frames == 0) return;
            capture.ReleaseBuffer(frames);
        }
    }

    private static bool IsMuted(IDevice endpoint)
    {
        IAudioEndpointVolume volume = null;
        try
        {
            var volumeId = typeof(IAudioEndpointVolume).GUID;
            IntPtr native;
            endpoint.Activate(ref volumeId, 23, IntPtr.Zero, out native);
            volume = AudioInterface<IAudioEndpointVolume>(native);
            bool muted;
            volume.GetMute(out muted);
            return muted;
        }
        catch (COMException error)
        {
            if (error.ErrorCode == unchecked((int)0x80004002)) return false; // E_NOINTERFACE
            throw;
        }
        catch (InvalidCastException) { return false; }
        catch (NotImplementedException) { return false; }
        finally
        {
            if (volume != null) Marshal.ReleaseComObject(volume);
        }
    }

    private static T AudioInterface<T>(IntPtr pointer) where T : class
    {
        try { return (T)Marshal.GetObjectForIUnknown(pointer); }
        finally { Marshal.Release(pointer); }
    }

    private static InvalidOperationException MicrophoneTestError(COMException error)
    {
        string message;
        switch ((uint)error.ErrorCode)
        {
            case 0x80070490: // E_NOTFOUND
            case 0x88890004: // AUDCLNT_E_DEVICE_INVALIDATED
            case 0x88890026: // AUDCLNT_E_RESOURCES_INVALIDATED
                message = "当前麦克风已不可用，请重新连接或另选设备。";
                break;
            case 0x8889000A: // AUDCLNT_E_DEVICE_IN_USE
                message = "麦克风正被其他应用独占。请关闭占用它的应用后重试。";
                break;
            case 0x88890010: // AUDCLNT_E_SERVICE_NOT_RUNNING
                message = "Windows 音频服务未运行。";
                break;
            default:
                message = String.Format("无法测试麦克风。Windows 音频错误 0x{0:X8}。", error.ErrorCode);
                break;
        }
        return new InvalidOperationException(message, error);
    }

    private static void ValidateTarget(int processId)
    {
        try
        {
            using (var current = Process.GetCurrentProcess())
            using (var target = Process.GetProcessById(processId))
            {
                if (target.SessionId == current.SessionId &&
                    String.Equals(target.ProcessName, "Weixin", StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(target.MainModule.FileVersionInfo.CompanyName, "Tencent", StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        throw new InvalidOperationException("找不到当前微信窗口，请重开微信后再切换麦克风。");
    }

    private static string[] ReadRoles(AudioPolicy policy, int processId)
    {
        var endpoints = new string[RoleCount];
        for (int role = 0; role < RoleCount; role++)
            endpoints[role] = policy.Read(processId, role);
        return endpoints;
    }

    private sealed class AudioPolicy : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadEndpoint(IntPtr factory, uint processId, int flow, int role, out IntPtr endpoint);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int WriteEndpoint(IntPtr factory, uint processId, int flow, int role, IntPtr endpoint);

        private readonly IntPtr factory;
        private readonly ReadEndpoint readEndpoint;
        private readonly WriteEndpoint writeEndpoint;

        internal AudioPolicy()
        {
            // IInspectable precedes 19 Windows 11 policy members before the setter and getter.
            // ABI reference: https://github.com/File-New-Project/EarTrumpet/blob/master/EarTrumpet/Interop/MMDeviceAPI/IAudioPolicyConfigFactoryVariantFor21H2.cs
            IntPtr className = MakeString("Windows.Media.Internal.AudioPolicyConfig");
            try
            {
                var iid = PolicyInterface;
                Check(RoGetActivationFactory(className, ref iid, out factory));
                try
                {
                    IntPtr table = Marshal.ReadIntPtr(factory);
                    writeEndpoint = (WriteEndpoint)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(table, 25 * IntPtr.Size), typeof(WriteEndpoint));
                    readEndpoint = (ReadEndpoint)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(table, 26 * IntPtr.Size), typeof(ReadEndpoint));
                }
                catch
                {
                    Marshal.Release(factory);
                    throw;
                }
            }
            finally { WindowsDeleteString(className); }
        }

        internal string Read(int processId, int role)
        {
            IntPtr endpoint;
            int result = readEndpoint(factory, (uint)processId, Capture, role, out endpoint);
            try
            {
                if (result == unchecked((int)0x80070490)) return null;
                if (result < 0)
                    throw new InvalidOperationException(String.Format("无法读取微信录音设置。Windows 错误 0x{0:X8}。", result));
                string value = Marshal.PtrToStringUni(WindowsGetStringRawBuffer(endpoint, IntPtr.Zero));
                if (String.IsNullOrEmpty(value)) return null;
                if (value.StartsWith(EndpointPrefix, StringComparison.OrdinalIgnoreCase) &&
                    value.EndsWith(CaptureSuffix, StringComparison.OrdinalIgnoreCase))
                    return value.Substring(EndpointPrefix.Length, value.Length - EndpointPrefix.Length - CaptureSuffix.Length);
                return value;
            }
            finally { WindowsDeleteString(endpoint); }
        }

        internal void Write(int processId, int role, string endpointId)
        {
            string path = endpointId == null || endpointId.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? endpointId : EndpointPrefix + endpointId + CaptureSuffix;
            IntPtr endpoint = MakeString(path);
            try
            {
                int result = writeEndpoint(factory, (uint)processId, Capture, role, endpoint);
                if (result < 0)
                    throw new InvalidOperationException(String.Format("无法切换微信麦克风。Windows 错误 0x{0:X8}。", result));
            }
            finally { WindowsDeleteString(endpoint); }
        }

        public void Dispose() { Marshal.Release(factory); }
    }

    private static IntPtr MakeString(string text)
    {
        if (text == null) return IntPtr.Zero;
        IntPtr handle;
        Check(WindowsCreateString(text, text.Length, out handle));
        return handle;
    }

    private static void Check(int result)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result, new IntPtr(-1));
    }

    [ComImport, Guid("bcde0395-e52f-467c-8e3d-c4579291692e")]
    private class DeviceEnumerator {}

    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int state, out IDeviceCollection collection);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice endpoint);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice endpoint);
    }

    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IDevice endpoint);
    }

    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, int context, IntPtr arguments, out IntPtr result);
        void OpenPropertyStore(int access, out IPropertyStore properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [ComImport, Guid("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int mode, uint flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        void IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, out IntPtr service);
    }

    [ComImport, Guid("c8adbd64-e71e-48a0-a4de-185c395cd317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, IntPtr devicePosition, IntPtr clockPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("c02216f6-8c67-4b5b-9d00-d008e73e0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
    }

    [ComImport, Guid("5cdf2c82-841e-4546-9722-0cf74078229a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr callback);
        void UnregisterControlChangeNotify(IntPtr callback);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float level, IntPtr context);
        void SetMasterVolumeLevelScalar(float level, IntPtr context);
        void GetMasterVolumeLevel(out float level);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float level, IntPtr context);
        void SetChannelVolumeLevelScalar(uint channel, float level, IntPtr context);
        void GetChannelVolumeLevel(uint channel, out float level);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Index;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr handle);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr handle);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr handle, IntPtr length);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr className, ref Guid iid, out IntPtr factory);
}

