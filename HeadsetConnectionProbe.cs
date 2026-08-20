using System;
using AWHID;

namespace BarracudaXControl
{
    internal sealed class HeadsetLinkSnapshot
    {
        public bool ReceiverConnected;
        public bool HeadsetConnected;
        public string ErrorMessage;
    }

    internal static class HeadsetConnectionProbe
    {
        // DLL 初始化和后续原生 SOC 查询必须共享同一把锁。音频轮询只能在完整电量
        // 事务结束后进入，避免在两个阶段中间重新打开 HID，抢走 0x21 响应。
        internal static readonly object DeviceLock = new object();

        public static HeadsetLinkSnapshot Read()
        {
            lock (DeviceLock)
            {
                var result = new HeadsetLinkSnapshot();
                AW_HID_OTA device = null;
                try
                {
                    // 旧版实测正常的链路先由官方库打开接收器并读取一次远端状态。
                    // 这个只读调用会完成 0552 所需的 PA 会话初始化；随后立即关闭
                    // 官方句柄，由 ChargingStatusMonitor 独占读取真实 SOC。
                    device = new AW_HID_OTA();
                    device.open(0x1532, 0x0552);
                    result.ReceiverConnected = device.IS_HID_Connected;
                    if (result.ReceiverConnected)
                    {
                        result.HeadsetConnected = string.Equals(
                            device.AW_GET_REMOTE_CONNECT_STATUS().ToString(),
                            "Connected",
                            StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch (Exception ex)
                {
                    result.ErrorMessage = GetInnermostMessage(ex);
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
