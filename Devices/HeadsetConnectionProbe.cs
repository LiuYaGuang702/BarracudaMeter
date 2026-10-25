using System;
using System.Collections.Generic;
using AWHID;

namespace BarracudaXControl
{
    internal sealed class HeadsetLinkSnapshot
    {
        public bool ReceiverConnected;
        public bool HeadsetConnected;
        // false 表示连接查询没有可信结论，而不是已经证实耳机处于关机状态。
        public bool ConnectionStatusKnown;
        public ushort ReceiverProductId;
        public string ErrorMessage;
    }

    internal static class HeadsetConnectionProbe
    {
        internal const ushort VendorId = 0x1532;
        // DLL 初始化和后续原生 SOC 查询必须共享同一把锁。音频轮询只能在完整电量
        // 事务结束后进入，避免在两个阶段中间重新打开 HID，抢走 0x21 响应。
        internal static readonly object DeviceLock = new object();

        public static HeadsetLinkSnapshot Read()
        {
            return Read(
                NativeHidReceiverProbe.GetPresentProductIds,
                ReadDllStatus,
                ChargingStatusMonitor.TryReadConnectionStatus);
        }

        /// <summary>
        /// 可注入读取函数的同一条生产流程，供离线回归测试模拟 DLL 误报和原生查询失败。
        /// DLL 的否定结果必须由原生寄存器复核；只有明确在线才能提前返回。
        /// </summary>
        internal static HeadsetLinkSnapshot Read(
            Func<IList<ushort>> enumerate,
            Func<ushort, HeadsetLinkSnapshot> readDll,
            NativeConnectionReader readNative)
        {
            lock (DeviceLock)
            {
                var result = new HeadsetLinkSnapshot();
                string lastError = string.Empty;
                IList<ushort> candidateProductIds = enumerate();
                foreach (ushort productId in candidateProductIds)
                {
                    // 只探测系统实际枚举出的 PID，不再先盲试未插入的 0552。
                    // 记录物理存在和协议结论两个状态，防止把未知协议等同于未连接。
                    if (!result.ReceiverConnected)
                    {
                        result.ReceiverConnected = true;
                        result.ReceiverProductId = productId;
                    }
                    try
                    {
                        HeadsetLinkSnapshot dllResult = readDll(productId);
                        if (dllResult != null && dllResult.ReceiverConnected &&
                            dllResult.HeadsetConnected)
                        {
                            dllResult.ReceiverProductId = productId;
                            dllResult.ConnectionStatusKnown = true;
                            return dllResult;
                        }
                    }
                    catch (Exception ex)
                    {
                        lastError = "PID " + productId.ToString("X4") + "：" + GetInnermostMessage(ex);
                    }

                    // DLL 已在 ReadDllStatus 的 finally 中关闭，原生复核不会与它抢句柄。
                    // 原生明确离线时仍继续检查其他接收器，避免第一个离线设备遮住在线设备。
                    try
                    {
                        bool connected;
                        if (readNative(productId, out connected))
                        {
                            var nativeResult = new HeadsetLinkSnapshot
                            {
                                ReceiverConnected = true,
                                ReceiverProductId = productId,
                                HeadsetConnected = connected,
                                ConnectionStatusKnown = true
                            };
                            if (connected)
                            {
                                return nativeResult;
                            }
                            if (result.ReceiverProductId == productId)
                            {
                                result = nativeResult;
                            }
                        }
                        else
                        {
                            lastError = "PID " + productId.ToString("X4") + " 原生连接查询无有效响应";
                        }
                    }
                    catch (Exception ex)
                    {
                        lastError = "PID " + productId.ToString("X4") + "：" + GetInnermostMessage(ex);
                    }
                }

                if (result.ReceiverConnected && !result.ConnectionStatusKnown)
                {
                    result.ErrorMessage = string.IsNullOrEmpty(lastError)
                        ? "已识别接收器 PID " + result.ReceiverProductId.ToString("X4") + "，但协议未识别"
                        : lastError;
                    return result;
                }

                return result;
            }
        }

        /// <summary>原生查询是否成功与耳机是否在线必须分开返回，超时不是离线证据。</summary>
        internal delegate bool NativeConnectionReader(ushort productId, out bool connected);

        /// <summary>保留 DLL 初始化路径，但保证成功、失败及异常都会关闭句柄后再复核。</summary>
        private static HeadsetLinkSnapshot ReadDllStatus(ushort productId)
        {
            AW_HID_OTA device = null;
            try
            {
                device = new AW_HID_OTA();
                device.open(VendorId, productId);
                bool present = device.IS_HID_Connected;
                return new HeadsetLinkSnapshot
                {
                    ReceiverConnected = present,
                    ReceiverProductId = productId,
                    HeadsetConnected = present && string.Equals(
                        device.AW_GET_REMOTE_CONNECT_STATUS().ToString(),
                        "Connected", StringComparison.OrdinalIgnoreCase)
                };
            }
            finally
            {
                if (device != null)
                {
                    try { device.close(); }
                    catch { }
                }
            }
        }

        private static string GetInnermostMessage(Exception exception)
        {
            Exception current = exception;
            while (current.InnerException != null)
            {
                current = current.InnerException;
            }
            return current.Message ?? "未知设备错误";
        }
    }
}
