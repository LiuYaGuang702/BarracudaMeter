using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BarracudaXControl
{
    /// <summary>
    /// 使用 Windows 内置 HID/SetupAPI 只读枚举 Razer 2.4G 接收器。
    /// 该类只打开 GenericRead 句柄读取静态属性，不发送任何 HID 输出报告。
    /// </summary>
    internal static class NativeHidReceiverProbe
    {
        private const ushort VendorId = 0x1532;
        private const ushort UsagePage = 0xFF00;
        private const uint DigcfPresent = 0x00000002;
        private const uint DigcfDeviceInterface = 0x00000010;
        private const uint GenericRead = 0x80000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;

        internal static bool IsPresent()
        {
            return GetPresentProductIds().Count > 0;
        }

        /// <summary>
        /// 返回当前插入的 Razer 自定义 HID 接收器 PID。
        ///
        /// 这里故意不限制 PID。PID 只用于选择协议解析路径，不能被用来判断设备
        /// 是否存在，否则新硬件会在还没尝试协议前就被误报成“未连接”。
        /// </summary>
        internal static IList<ushort> GetPresentProductIds()
        {
            var productIds = new List<ushort>();
            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr devices = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero,
                DigcfPresent | DigcfDeviceInterface);
            if (devices == IntPtr.Zero || devices == new IntPtr(-1))
            {
                return productIds;
            }

            try
            {
                for (uint index = 0; ; index++)
                {
                    var interfaceData = new DeviceInterfaceData
                    {
                        Size = Marshal.SizeOf(typeof(DeviceInterfaceData))
                    };
                    if (!SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref hidGuid, index, ref interfaceData))
                    {
                        break;
                    }

                    int requiredSize;
                    SetupDiGetDeviceInterfaceDetail(devices, ref interfaceData, IntPtr.Zero, 0,
                        out requiredSize, IntPtr.Zero);
                    if (requiredSize <= 0)
                    {
                        continue;
                    }

                    IntPtr detail = Marshal.AllocHGlobal(requiredSize);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(devices, ref interfaceData, detail,
                            requiredSize, out requiredSize, IntPtr.Zero))
                        {
                            continue;
                        }

                        string path = Marshal.PtrToStringAuto(IntPtr.Add(detail, 4));
                        ushort productId;
                        if (TryGetTargetProductId(path, out productId) &&
                            !productIds.Contains(productId))
                        {
                            productIds.Add(productId);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detail);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devices);
            }

            return productIds;
        }

        private static bool TryGetTargetProductId(string path, out ushort productId)
        {
            productId = 0;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            using (SafeFileHandle handle = CreateFile(path, GenericRead,
                FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
            {
                if (handle == null || handle.IsInvalid)
                {
                    return false;
                }

                var attributes = new HidAttributes { Size = Marshal.SizeOf(typeof(HidAttributes)) };
                if (!HidD_GetAttributes(handle, ref attributes) ||
                    attributes.VendorId != VendorId)
                {
                    return false;
                }

                IntPtr preparsed;
                if (!HidD_GetPreparsedData(handle, out preparsed) || preparsed == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    HidpCaps caps;
                    if (HidP_GetCaps(preparsed, out caps) < 0 || caps.UsagePage != UsagePage)
                    {
                        return false;
                    }

                    productId = attributes.ProductId;
                    return true;
                }
                finally
                {
                    HidD_FreePreparsedData(preparsed);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInterfaceData
        {
            public int Size;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HidAttributes
        {
            public int Size;
            public ushort VendorId;
            public ushort ProductId;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HidpCaps
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;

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

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HidAttributes attributes);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr preparsedData);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

        [DllImport("hid.dll")]
        private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator,
            IntPtr parentWindow, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
            ref Guid interfaceClassGuid, uint memberIndex, ref DeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
            ref DeviceInterfaceData deviceInterfaceData, IntPtr detailData, int detailDataSize,
            out int requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
    }
}
