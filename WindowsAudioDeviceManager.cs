/*
 * 文件名：WindowsAudioDeviceManager.cs
 * 功能：读取 Windows 播放设备，并切换或恢复系统默认音频输出。
 * 包含：
 *   1. Core Audio COM 接口的最小封装
 *   2. 梭鱼 X 2.4G、高音质蓝牙和免提端点的可靠区分
 *   3. 自动切换会话：连接时记录原设备，断开时恢复
 *   4. 可替换的后端接口，便于离线测试全部状态转换
 * 依赖：Windows Core Audio（系统组件），不需要安装 NAudio 等第三方库。
 *
 * 设计说明：
 * - Windows 没有公开的托管 API 可以修改默认播放设备，因此这里调用系统自带的
 *   PolicyConfig COM 接口。该接口被大量 Windows 音频工具使用，但不属于正式文档 API，
 *   所以所有调用都必须捕获异常，失败时只能提示，不能影响耳机控制和电量读取。
 * - 蓝牙会同时出现立体声和 Hands-Free 端点。自动播放必须排除 Hands-Free，
 *   否则 Windows 会进入通话音质，声音会明显变差。
 */

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BarracudaXControl
{
    /// <summary>
    /// Windows 为默认音频设备划分的三个角色。
    /// Console 和 Multimedia 覆盖普通软件与游戏，Communications 覆盖语音软件。
    /// </summary>
    internal enum AudioEndpointRole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    /// <summary>
    /// 一个播放端点的只读信息。
    /// SearchText 汇总 Windows 属性中的字符串，避免只依赖“扬声器”这种通用名称。
    /// </summary>
    internal sealed class AudioEndpointInfo
    {
        public string Id = string.Empty;
        public string DisplayName = string.Empty;
        public string SearchText = string.Empty;
        public bool IsActive;

        public bool IsBarracudaUsb
        {
            get
            {
                return Contains("Razer Barracuda X 2.4") ||
                       Contains("VID_1532&PID_0552") ||
                       Contains("VID_1532&PID_0550");
            }
        }

        public bool IsBluetoothHandsFree
        {
            get
            {
                return Contains("Hands-Free") ||
                       Contains("Hands Free") ||
                       Contains("AG Audio") ||
                       Contains("BTHHFENUM");
            }
        }

        public bool IsBarracudaBluetoothStereo
        {
            get
            {
                return !IsBluetoothHandsFree &&
                       (Contains("Razer Barracuda X (BT)") ||
                        (Contains("Razer Barracuda X") && Contains("BTHENUM")));
            }
        }

        /// <summary>
        /// 用不区分大小写的方式检查汇总属性。
        /// 驱动名称在不同语言 Windows 上可能变化，因此只匹配稳定的产品名和总线标记。
        /// </summary>
        private bool Contains(string value)
        {
            return (SearchText ?? string.Empty).IndexOf(
                value,
                StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>
    /// 自动切换逻辑只依赖这个小接口。
    /// 正式程序使用 Core Audio，单元测试使用内存中的假设备列表。
    /// </summary>
    internal interface IAudioEndpointBackend
    {
        IList<AudioEndpointInfo> GetActiveRenderEndpoints();
        string GetDefaultRenderEndpointId(AudioEndpointRole role);
        void SetDefaultRenderEndpoint(string endpointId, AudioEndpointRole role);
        bool IsEndpointActive(string endpointId);
    }

    /// <summary>
    /// Core Audio 的正式后端。每次方法调用都创建并释放 COM 对象，
    /// 避免长时间持有失效的蓝牙端点引用。
    /// </summary>
    internal sealed class WindowsAudioEndpointBackend : IAudioEndpointBackend
    {
        private const int S_OK = 0;
        private const int StgmRead = 0;

        /// <summary>
        /// 枚举当前处于 Active 状态的播放端点。
        /// 已配对但未连接的蓝牙设备通常是 Unplugged，不会进入结果。
        /// </summary>
        public IList<AudioEndpointInfo> GetActiveRenderEndpoints()
        {
            var result = new List<AudioEndpointInfo>();
            const string renderRegistryPath =
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
            // 主程序必须以 x86 运行 USB 官方库。32 位进程默认会被重定向到 Wow6432Node，
            // 而 MMDevices 只存在于 64 位系统注册表，所以这里显式打开 Registry64 视图。
            using (RegistryKey localMachine = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                RegistryView.Registry64))
            using (RegistryKey renderRoot = localMachine.OpenSubKey(renderRegistryPath))
            {
                if (renderRoot == null)
                {
                    throw new InvalidOperationException("Windows 播放设备注册表不存在。");
                }

                foreach (string endpointKeyName in renderRoot.GetSubKeyNames())
                {
                    using (RegistryKey endpointKey = renderRoot.OpenSubKey(endpointKeyName))
                    {
                        if (endpointKey == null)
                        {
                            continue;
                        }

                        // MMDevices 会实时更新 DeviceState：1=Active、8=Unplugged。
                        // 直接读取这个 DWORD 能避开部分 Windows 11 不暴露集合 COM 接口的问题。
                        object rawState = endpointKey.GetValue("DeviceState");
                        int state = rawState == null ? 0 : Convert.ToInt32(rawState);
                        if ((state & (int)DeviceState.Active) == 0)
                        {
                            continue;
                        }

                        // 注册表子键只包含最后一段 GUID，而 Core Audio 默认端点使用完整 ID。
                        string endpointId = "{0.0.0.00000000}." + endpointKeyName;
                        string searchText = ReadRegistrySearchText(endpointKey);
                        result.Add(new AudioEndpointInfo
                        {
                            Id = endpointId,
                            DisplayName = ChooseDisplayName(searchText, endpointId),
                            SearchText = searchText,
                            IsActive = true
                        });
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 汇总一个 MMDevice 注册表项中的字符串属性。
        /// 属性 GUID 在不同驱动版本中并不完全一致，因此不硬编码某一个 FriendlyName 键。
        /// </summary>
        private static string ReadRegistrySearchText(RegistryKey endpointKey)
        {
            if (endpointKey == null)
            {
                return string.Empty;
            }

            var text = new StringBuilder();
            using (RegistryKey properties = endpointKey.OpenSubKey("Properties"))
            {
                if (properties == null)
                {
                    return string.Empty;
                }

                foreach (string valueName in properties.GetValueNames())
                {
                    string value = properties.GetValue(valueName) as string;
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        continue;
                    }
                    if (text.Length > 0)
                    {
                        text.Append(" | ");
                    }
                    text.Append(value.Trim());
                }
            }
            return text.ToString();
        }

        /// <summary>
        /// 读取指定角色当前的默认播放端点 ID。
        /// 没有默认设备时返回空字符串，调用方可以继续运行而不是崩溃。
        /// </summary>
        public string GetDefaultRenderEndpointId(AudioEndpointRole role)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            try
            {
                enumerator = CreateEnumerator();
                int error = enumerator.GetDefaultAudioEndpoint(
                    EDataFlow.Render,
                    (ERole)role,
                    out device);
                if (error != S_OK || device == null)
                {
                    return string.Empty;
                }

                string endpointId;
                ThrowIfFailed(device.GetId(out endpointId), "读取默认播放设备 ID");
                return endpointId ?? string.Empty;
            }
            finally
            {
                ReleaseComObject(device);
                ReleaseComObject(enumerator);
            }
        }

        /// <summary>
        /// 把一个端点设为指定角色的默认播放设备。
        /// 调用方会分别设置三个角色，从而覆盖普通声音、游戏和语音软件。
        /// </summary>
        public void SetDefaultRenderEndpoint(string endpointId, AudioEndpointRole role)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                throw new ArgumentException("音频端点 ID 不能为空。", "endpointId");
            }

            IPolicyConfig policy = null;
            try
            {
                // 旧版 .NET Framework 编译器不允许把 [ComImport] 类直接强制转换为接口，
                // 使用 CLSID 创建 COM 实例后再查询接口，兼容性更稳定。
                Type policyType = Type.GetTypeFromCLSID(
                    new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"),
                    true);
                policy = (IPolicyConfig)Activator.CreateInstance(policyType);
                ThrowIfFailed(
                    policy.SetDefaultEndpoint(endpointId, (ERole)role),
                    "设置 Windows 默认播放设备");
            }
            finally
            {
                ReleaseComObject(policy);
            }
        }

        /// <summary>
        /// 恢复前先确认旧端点仍然存在且可用。
        /// 例如用户拔掉外接显示器后，不应把默认设备恢复到已经消失的 HDMI。
        /// </summary>
        public bool IsEndpointActive(string endpointId)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                return false;
            }

            IList<AudioEndpointInfo> endpoints = GetActiveRenderEndpoints();
            foreach (AudioEndpointInfo endpoint in endpoints)
            {
                if (string.Equals(endpoint.Id, endpointId, StringComparison.OrdinalIgnoreCase))
                {
                    return endpoint.IsActive;
                }
            }
            return false;
        }

        /// <summary>
        /// 创建系统的 MMDeviceEnumerator。
        /// 单独封装后，所有入口都能使用相同的错误处理和释放方式。
        /// </summary>
        private static IMMDeviceEnumerator CreateEnumerator()
        {
            Type enumeratorType = Type.GetTypeFromCLSID(
                new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),
                true);
            return (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType);
        }

        /// <summary>
        /// 从端点读取 ID、状态和全部字符串属性。
        /// Windows 的界面名称常被拆成“扬声器”和“Razer Barracuda X 2.4”，
        /// 因此枚举字符串属性比只读一个 FriendlyName 更稳妥。
        /// </summary>
        private static AudioEndpointInfo ReadEndpoint(IMMDevice device)
        {
            string endpointId;
            DeviceState state;
            ThrowIfFailed(device.GetId(out endpointId), "读取播放设备 ID");
            ThrowIfFailed(device.GetState(out state), "读取播放设备状态");

            var text = new StringBuilder();
            IPropertyStore propertyStore = null;
            try
            {
                ThrowIfFailed(
                    device.OpenPropertyStore(StgmRead, out propertyStore),
                    "打开播放设备属性");

                uint propertyCount;
                ThrowIfFailed(propertyStore.GetCount(out propertyCount), "读取播放设备属性数量");
                for (uint index = 0; index < propertyCount; index++)
                {
                    PropertyKey key;
                    PropVariant value;
                    ThrowIfFailed(propertyStore.GetAt(index, out key), "读取播放设备属性键");
                    ThrowIfFailed(propertyStore.GetValue(ref key, out value), "读取播放设备属性值");
                    try
                    {
                        string stringValue = value.GetStringValue();
                        if (!string.IsNullOrWhiteSpace(stringValue))
                        {
                            if (text.Length > 0)
                            {
                                text.Append(" | ");
                            }
                            text.Append(stringValue.Trim());
                        }
                    }
                    finally
                    {
                        PropVariantClear(ref value);
                    }
                }
            }
            finally
            {
                ReleaseComObject(propertyStore);
            }

            string searchText = text.ToString();
            return new AudioEndpointInfo
            {
                Id = endpointId ?? string.Empty,
                DisplayName = ChooseDisplayName(searchText, endpointId),
                SearchText = searchText,
                IsActive = (state & DeviceState.Active) == DeviceState.Active
            };
        }

        /// <summary>
        /// 从汇总文本中选一个适合日志和界面显示的名称。
        /// 产品名优先；没有产品名时退回第一个属性或端点 ID。
        /// </summary>
        private static string ChooseDisplayName(string searchText, string endpointId)
        {
            if (!string.IsNullOrWhiteSpace(searchText))
            {
                string[] values = searchText.Split(new[] { " | " }, StringSplitOptions.None);
                foreach (string value in values)
                {
                    if (value.IndexOf("Razer Barracuda X", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return value;
                    }
                }
                if (values.Length > 0 && !string.IsNullOrWhiteSpace(values[0]))
                {
                    return values[0];
                }
            }
            return endpointId ?? string.Empty;
        }

        /// <summary>
        /// COM 方法返回负数 HRESULT 时转成带上下文的异常。
        /// 保留 HRESULT 便于以后根据 Windows 版本定位兼容问题。
        /// </summary>
        private static void ThrowIfFailed(int hresult, string operation)
        {
            if (hresult < 0)
            {
                throw new COMException(operation + "失败。", hresult);
            }
        }

        /// <summary>
        /// 只释放真正的 COM 对象；null 或普通托管对象直接忽略。
        /// </summary>
        private static void ReleaseComObject(object value)
        {
            if (value != null && Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);

        private enum EDataFlow
        {
            Render = 0,
            Capture = 1,
            All = 2
        }

        private enum ERole
        {
            Console = 0,
            Multimedia = 1,
            Communications = 2
        }

        [Flags]
        private enum DeviceState : uint
        {
            Active = 0x00000001,
            Disabled = 0x00000002,
            NotPresent = 0x00000004,
            Unplugged = 0x00000008
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public int PropertyId;
        }

        /// <summary>
        /// PROPVARIANT 是 Windows 属性系统使用的联合体。
        /// 本程序只关心字符串类型，其余类型读取后立即释放。
        /// </summary>
        [StructLayout(LayoutKind.Explicit)]
        private struct PropVariant
        {
            [FieldOffset(0)]
            public ushort VariantType;

            [FieldOffset(8)]
            public IntPtr PointerValue;

            public string GetStringValue()
            {
                const ushort VtBstr = 8;
                const ushort VtLpstr = 30;
                const ushort VtLpwstr = 31;

                if (PointerValue == IntPtr.Zero)
                {
                    return string.Empty;
                }
                if (VariantType == VtLpwstr)
                {
                    return Marshal.PtrToStringUni(PointerValue) ?? string.Empty;
                }
                if (VariantType == VtLpstr)
                {
                    return Marshal.PtrToStringAnsi(PointerValue) ?? string.Empty;
                }
                if (VariantType == VtBstr)
                {
                    return Marshal.PtrToStringBSTR(PointerValue) ?? string.Empty;
                }
                return string.Empty;
            }
        }

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private sealed class MMDeviceEnumeratorComObject
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(
                EDataFlow dataFlow,
                DeviceState stateMask,
                out IMMDeviceCollection devices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(
                EDataFlow dataFlow,
                ERole role,
                out IMMDevice endpoint);

            [PreserveSig]
            int GetDevice(
                [MarshalAs(UnmanagedType.LPWStr)] string endpointId,
                out IMMDevice device);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr client);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport]
        [Guid("0BD7A1BE-7A1A-44DB-8397-C0A35CEDE23E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint count);

            [PreserveSig]
            int Item(uint index, out IMMDevice device);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid interfaceId, int classContext, IntPtr activationParameters, out IntPtr instance);

            [PreserveSig]
            int OpenPropertyStore(int accessMode, out IPropertyStore properties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string endpointId);

            [PreserveSig]
            int GetState(out DeviceState state);
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint propertyCount);

            [PreserveSig]
            int GetAt(uint propertyIndex, out PropertyKey key);

            [PreserveSig]
            int GetValue(ref PropertyKey key, out PropVariant value);

            [PreserveSig]
            int SetValue(ref PropertyKey key, ref PropVariant value);

            [PreserveSig]
            int Commit();
        }

        [ComImport]
        [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
        private sealed class PolicyConfigClient
        {
        }

        /// <summary>
        /// PolicyConfig 的方法顺序必须与 Windows vtable 完全一致。
        /// 前十个方法虽然不用，也必须保留占位，否则 SetDefaultEndpoint 会调用错槽位。
        /// </summary>
        [ComImport]
        [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat(string deviceId, IntPtr format);
            [PreserveSig] int GetDeviceFormat(string deviceId, int defaultFormat, IntPtr format);
            [PreserveSig] int ResetDeviceFormat(string deviceId);
            [PreserveSig] int SetDeviceFormat(string deviceId, IntPtr endpointFormat, IntPtr mixFormat);
            [PreserveSig] int GetProcessingPeriod(string deviceId, int defaultPeriod, IntPtr defaultValue, IntPtr minimumValue);
            [PreserveSig] int SetProcessingPeriod(string deviceId, IntPtr period);
            [PreserveSig] int GetShareMode(string deviceId, IntPtr mode);
            [PreserveSig] int SetShareMode(string deviceId, IntPtr mode);
            [PreserveSig] int GetPropertyValue(string deviceId, ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetPropertyValue(string deviceId, ref PropertyKey key, ref PropVariant value);

            [PreserveSig]
            int SetDefaultEndpoint(
                [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
                ERole role);

            [PreserveSig] int SetEndpointVisibility(string deviceId, int visible);
        }
    }

    /// <summary>
    /// 一次自动切换轮询的结果。
    /// SettingsChanged 表示运行态恢复信息发生变化，需要静默写入 settings.json。
    /// </summary>
    internal sealed class AutomaticAudioSwitchResult
    {
        public bool SettingsChanged;
        public bool OutputChanged;
        public string Message = string.Empty;
        public string ErrorMessage = string.Empty;
    }

    /// <summary>
    /// 自动切换状态机。
    /// 它不创建计时器，也不接触 WinForms；MainForm 只需定时提供 USB 耳机是否在线。
    /// </summary>
    internal sealed class AutomaticAudioSwitcher
    {
        private readonly IAudioEndpointBackend backend;

        public AutomaticAudioSwitcher()
            : this(new WindowsAudioEndpointBackend())
        {
        }

        internal AutomaticAudioSwitcher(IAudioEndpointBackend endpointBackend)
        {
            if (endpointBackend == null)
            {
                throw new ArgumentNullException("endpointBackend");
            }
            backend = endpointBackend;
        }

        /// <summary>
        /// 执行一次连接判断和切换。
        /// usbHeadsetConnected 必须来自官方 USB 协议，而不是“接收器端点存在”。
        /// </summary>
        public AutomaticAudioSwitchResult Poll(
            bool usbHeadsetConnected,
            MeterSettings settings)
        {
            var result = new AutomaticAudioSwitchResult();
            if (settings == null)
            {
                result.ErrorMessage = "自动音频切换缺少设置对象。";
                return result;
            }

            try
            {
                if (!settings.AutoSwitchAudioDevice)
                {
                    RestoreAndClearSession(settings, result, "自动切换已关闭");
                    return result;
                }

                IList<AudioEndpointInfo> endpoints = backend.GetActiveRenderEndpoints();
                AudioEndpointInfo target = FindTargetEndpoint(endpoints, usbHeadsetConnected);
                if (target == null)
                {
                    RestoreAndClearSession(settings, result, "耳机已断开，已恢复原音频设备");
                    return result;
                }

                // 本次连接内用户已经手动选择过其他播放设备。
                // 此时必须完全停止自动接管，否则下一轮 2.5 秒轮询又会重新把声音抢回耳机。
                if (settings.AudioSwitchManualOverrideActive)
                {
                    return result;
                }

                if (settings.AudioSwitchSessionActive)
                {
                    ContinueExistingSession(settings, target, result);
                    return result;
                }

                StartNewSession(settings, target, result);
            }
            catch (Exception ex)
            {
                // 自动切换属于辅助功能，失败不能阻断 USB 电量、EQ 和通知功能。
                result.ErrorMessage = "自动切换音频失败：" + ex.Message;
            }
            return result;
        }

        /// <summary>
        /// 选择目标端点：真实 USB 链路在线时优先 2.4G，否则寻找高音质蓝牙端点。
        /// Hands-Free 端点在 AudioEndpointInfo 中会被明确排除。
        /// </summary>
        internal static AudioEndpointInfo FindTargetEndpoint(
            IList<AudioEndpointInfo> endpoints,
            bool usbHeadsetConnected)
        {
            if (endpoints == null)
            {
                return null;
            }

            if (usbHeadsetConnected)
            {
                foreach (AudioEndpointInfo endpoint in endpoints)
                {
                    if (endpoint != null && endpoint.IsActive && endpoint.IsBarracudaUsb)
                    {
                        return endpoint;
                    }
                }
            }

            foreach (AudioEndpointInfo endpoint in endpoints)
            {
                if (endpoint != null && endpoint.IsActive && endpoint.IsBarracudaBluetoothStereo)
                {
                    return endpoint;
                }
            }
            return null;
        }

        /// <summary>
        /// 第一次接管时保存三个角色的原端点，然后统一切换到耳机。
        /// 如果耳机本来就是全部角色的默认设备，程序没有改变系统状态，也不创建恢复会话。
        /// </summary>
        private void StartNewSession(
            MeterSettings settings,
            AudioEndpointInfo target,
            AutomaticAudioSwitchResult result)
        {
            string console = backend.GetDefaultRenderEndpointId(AudioEndpointRole.Console);
            string multimedia = backend.GetDefaultRenderEndpointId(AudioEndpointRole.Multimedia);
            string communications = backend.GetDefaultRenderEndpointId(AudioEndpointRole.Communications);

            settings.PreviousAudioConsoleEndpointId = console;
            settings.PreviousAudioMultimediaEndpointId = multimedia;
            settings.PreviousAudioCommunicationsEndpointId = communications;
            settings.AudioSwitchSessionActive = true;
            settings.AudioSwitchTargetEndpointId = target.Id;
            result.SettingsChanged = true;

            // 即使三个角色当前已经是耳机，也必须建立会话并保存恢复现场。
            // 否则用户之后手动切到扬声器时，程序会把它当成“第一次接管”又抢回耳机。
            bool alreadyTarget =
                SameEndpoint(console, target.Id) &&
                SameEndpoint(multimedia, target.Id) &&
                SameEndpoint(communications, target.Id);
            if (!alreadyTarget)
            {
                SetAllRoles(target.Id);
                result.OutputChanged = true;
                result.Message = "音频已自动切换到 " + target.DisplayName;
            }
            else
            {
                result.Message = "音频已经使用 " + target.DisplayName;
            }
        }

        /// <summary>
        /// 已有会话时处理两种情况：
        /// 1. 2.4G 与蓝牙互切：保留最初的音箱，只更新当前耳机端点。
        /// 2. 用户手动选了其他设备：立即放弃恢复权，之后不再强制干预。
        /// </summary>
        private void ContinueExistingSession(
            MeterSettings settings,
            AudioEndpointInfo target,
            AutomaticAudioSwitchResult result)
        {
            string currentConsole = backend.GetDefaultRenderEndpointId(AudioEndpointRole.Console);
            string currentMultimedia = backend.GetDefaultRenderEndpointId(AudioEndpointRole.Multimedia);
            string currentCommunications = backend.GetDefaultRenderEndpointId(AudioEndpointRole.Communications);
            string previousTarget = settings.AudioSwitchTargetEndpointId;

            bool consoleWasOverridden =
                !string.IsNullOrWhiteSpace(currentConsole) &&
                !SameEndpoint(currentConsole, previousTarget) &&
                !SameEndpoint(currentConsole, target.Id);
            bool multimediaWasOverridden =
                !string.IsNullOrWhiteSpace(currentMultimedia) &&
                !SameEndpoint(currentMultimedia, previousTarget) &&
                !SameEndpoint(currentMultimedia, target.Id);
            bool communicationsWasOverridden =
                !string.IsNullOrWhiteSpace(settings.PreviousAudioCommunicationsEndpointId) &&
                !string.IsNullOrWhiteSpace(currentCommunications) &&
                !SameEndpoint(
                    currentCommunications,
                    previousTarget) &&
                !SameEndpoint(
                    currentCommunications,
                    target.Id);

            if (consoleWasOverridden || multimediaWasOverridden || communicationsWasOverridden)
            {
                // 先记录“用户已主动放弃耳机”，再清空恢复现场。
                // 清空后不能让下一轮轮询重新发起接管，因此两个状态必须一起保存。
                settings.AudioSwitchManualOverrideActive = true;
                ClearSession(settings);
                result.SettingsChanged = true;
                result.Message = "检测到手动切换，已停止自动接管音频";
                return;
            }

            if (!SameEndpoint(previousTarget, target.Id))
            {
                SetAllRoles(target.Id);
                settings.AudioSwitchTargetEndpointId = target.Id;
                result.SettingsChanged = true;
                result.OutputChanged = true;
                result.Message = "音频已跟随耳机模式切换到 " + target.DisplayName;
            }
        }

        /// <summary>
        /// 耳机断开或用户关闭功能时恢复原设备。
        /// 每个角色单独判断：只有当前仍是本程序设置的耳机端点才恢复，
        /// 从而避免覆盖用户在连接期间做出的手动选择。
        /// </summary>
        private void RestoreAndClearSession(
            MeterSettings settings,
            AutomaticAudioSwitchResult result,
            string successMessage)
        {
            if (!settings.AudioSwitchSessionActive)
            {
                // 即使没有恢复现场，也可能残留“手动选择其他设备”的标记。
                // 耳机断开或用户关闭功能时把它清掉，下次连接才能恢复自动切换。
                if (settings.AudioSwitchManualOverrideActive)
                {
                    settings.AudioSwitchManualOverrideActive = false;
                    result.SettingsChanged = true;
                }
                return;
            }

            string targetId = settings.AudioSwitchTargetEndpointId;
            bool restored = false;
            restored |= RestoreRoleIfOwned(
                AudioEndpointRole.Console,
                targetId,
                settings.PreviousAudioConsoleEndpointId);
            restored |= RestoreRoleIfOwned(
                AudioEndpointRole.Multimedia,
                targetId,
                settings.PreviousAudioMultimediaEndpointId);
            restored |= RestoreRoleIfOwned(
                AudioEndpointRole.Communications,
                targetId,
                settings.PreviousAudioCommunicationsEndpointId);

            settings.AudioSwitchManualOverrideActive = false;
            ClearSession(settings);
            result.SettingsChanged = true;
            result.OutputChanged = restored;
            if (restored)
            {
                result.Message = successMessage;
            }
        }

        /// <summary>
        /// 只恢复仍由本程序控制的角色，并跳过已经不存在的原端点。
        /// </summary>
        private bool RestoreRoleIfOwned(
            AudioEndpointRole role,
            string sessionTargetId,
            string previousEndpointId)
        {
            string currentEndpointId = backend.GetDefaultRenderEndpointId(role);
            if (!SameEndpoint(currentEndpointId, sessionTargetId) ||
                string.IsNullOrWhiteSpace(previousEndpointId) ||
                !backend.IsEndpointActive(previousEndpointId))
            {
                return false;
            }

            backend.SetDefaultRenderEndpoint(previousEndpointId, role);
            return true;
        }

        /// <summary>
        /// 把目标端点同时设置到三个 Windows 音频角色。
        /// </summary>
        private void SetAllRoles(string endpointId)
        {
            backend.SetDefaultRenderEndpoint(endpointId, AudioEndpointRole.Console);
            backend.SetDefaultRenderEndpoint(endpointId, AudioEndpointRole.Multimedia);
            backend.SetDefaultRenderEndpoint(endpointId, AudioEndpointRole.Communications);
        }

        /// <summary>
        /// 清空持久化会话。清空后即使程序重启，也不会错误恢复过期设备。
        /// </summary>
        private static void ClearSession(MeterSettings settings)
        {
            settings.AudioSwitchSessionActive = false;
            settings.AudioSwitchTargetEndpointId = string.Empty;
            settings.PreviousAudioConsoleEndpointId = string.Empty;
            settings.PreviousAudioMultimediaEndpointId = string.Empty;
            settings.PreviousAudioCommunicationsEndpointId = string.Empty;
        }

        private static bool SameEndpoint(string left, string right)
        {
            return string.Equals(
                left ?? string.Empty,
                right ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
