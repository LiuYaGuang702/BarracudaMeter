using System;
using System.Collections.Generic;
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
        // 这些 PID 代表已经验证过协议布局的设备；设备发现本身不依赖这个列表。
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
                IList<ushort> presentProductIds = NativeHidReceiverProbe.GetPresentProductIds();
                IList<ushort> candidateProductIds = BuildCandidateProductIds(presentProductIds);
                foreach (ushort productId in candidateProductIds)
                {
                    if (presentProductIds.Contains(productId))
                    {
                        // 先记录物理接收器存在。后续协议探测失败时也不能把它伪装成
                        // “没有接收器”，这样用户才能根据 PID 继续排查或补充协议。
                        result.ReceiverConnected = true;
                        result.ReceiverProductId = productId;
                    }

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

                // 官方 DLL 不认识某个 PID 时，再用原生 HID/PA 只读查询尝试已知或
                // 兼容的协议布局。未知 PID 若没有匹配协议，仍保留接收器识别结果。
                foreach (ushort productId in presentProductIds)
                {
                    bool nativeHeadsetConnected;
                    if (ChargingStatusMonitor.TryReadConnectionStatus(
                        productId,
                        out nativeHeadsetConnected))
                    {
                        result.ReceiverConnected = true;
                        result.ReceiverProductId = productId;
                        result.HeadsetConnected = nativeHeadsetConnected;
                        result.ErrorMessage = string.Empty;
                        return result;
                    }
                }

                if (result.ReceiverConnected)
                {
                    result.ErrorMessage = string.IsNullOrEmpty(lastError)
                        ? "已识别接收器 PID " + result.ReceiverProductId.ToString("X4") + "，但协议未识别"
                        : lastError;
                    return result;
                }

                result.ErrorMessage = lastError;
                return result;
            }
        }

        private static IList<ushort> BuildCandidateProductIds(IList<ushort> presentProductIds)
        {
            var candidates = new List<ushort>();
            foreach (ushort productId in SupportedProductIds)
            {
                candidates.Add(productId);
            }
            foreach (ushort productId in presentProductIds)
            {
                if (!candidates.Contains(productId))
                {
                    candidates.Add(productId);
                }
            }
            return candidates;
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
