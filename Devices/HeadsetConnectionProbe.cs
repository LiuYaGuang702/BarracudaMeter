using System;
using AWHID;

namespace BarracudaXControl
{
    internal sealed class HeadsetLinkSnapshot
    {
        public bool ReceiverConnected;
        public bool HeadsetConnected;
        public ushort ReceiverProductId;
        public string ErrorMessage;
    }

    internal static class HeadsetConnectionProbe
    {
        internal const ushort VendorId = 0x1532;
        internal static readonly ushort[] SupportedProductIds = { 0x0552, 0x0550 };

        // DLL 初始化和后续原生 SOC 查询必须共享同一把锁。音频轮询只能在完整电量
        // 事务结束后进入，避免在两个阶段中间重新打开 HID，抢走 0x21 响应。
        internal static readonly object DeviceLock = new object();

        public static HeadsetLinkSnapshot Read()
        {
            lock (DeviceLock)
            {
                var result = new HeadsetLinkSnapshot();
                string lastError = string.Empty;
                foreach (ushort productId in SupportedProductIds)
                {
                    AW_HID_OTA device = null;
                    try
                    {
                        // openbarracuda 的 0550 PR 证明 0550 与 0584 使用同一套
                        // PA 读寄存器协议；Windows 侧仍通过官方 DLL 完成只读初始化。
                        // 先尝试当前已验证的 0552，再尝试 PR 对应的 0550。
                        device = new AW_HID_OTA();
                        device.open(VendorId, productId);
                        if (!device.IS_HID_Connected)
                        {
                            lastError = "PID " + productId.ToString("X4") + " 未连接";
                            continue;
                        }

                        result.ReceiverConnected = true;
                        result.ReceiverProductId = productId;
                        result.HeadsetConnected = string.Equals(
                            device.AW_GET_REMOTE_CONNECT_STATUS().ToString(),
                            "Connected",
                            StringComparison.OrdinalIgnoreCase);
                        return result;
                    }
                    catch (Exception ex)
                    {
                        lastError = "PID " + productId.ToString("X4") + "：" + GetInnermostMessage(ex);
                    }
                    finally
                    {
                        if (device != null)
                        {
                            try
                            {
                                device.close();
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                // 如果 AWToolLIB2.dll 的旧版本不认识 0550，仍使用 openbarracuda
                // PR 中验证过的原生 HID/PA 只读查询确认连接状态。这样不会把 0550
                // 误判为“不存在”，也不会依赖任何设置写入能力。
                bool nativeHeadsetConnected;
                if (ChargingStatusMonitor.TryReadConnectionStatus0550(
                    out nativeHeadsetConnected))
                {
                    result.ReceiverConnected = true;
                    result.ReceiverProductId = 0x0550;
                    result.HeadsetConnected = nativeHeadsetConnected;
                    result.ErrorMessage = string.Empty;
                    return result;
                }

                result.ErrorMessage = lastError;
                return result;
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
