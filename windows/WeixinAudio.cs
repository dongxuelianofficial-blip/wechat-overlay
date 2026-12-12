using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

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

