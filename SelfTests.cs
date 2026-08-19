using System;
using System.IO;
using System.Text;
using System.Threading;

namespace BarracudaXControl
{
    /// <summary>
    /// 不依赖真实耳机的离线自检，以及用户明确运行时才执行的实机只读自检。
    /// 结果写入指定文件，便于 WinExe 在没有控制台窗口时仍可自动验证。
    /// </summary>
    internal static class SelfTests
    {
        public static void RunOffline(string outputPath)
        {
            try
            {
                TestBatteryFrameParser();
                TestChargingFrameParser();
                TestBatterySmoother();
                TestNotificationTracker();
                TestTrayIcon();
                File.WriteAllText(outputPath, "SELF_TEST=PASS", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                File.WriteAllText(outputPath, "SELF_TEST=FAIL\r\n" + ex, Encoding.UTF8);
            }
        }

        public static void RunDevice(string outputPath)
        {
            var lines = new StringBuilder();
            try
            {
                using (var monitor = new ChargingStatusMonitor())
                {
                    // 与正式程序保持相同顺序：先建立常驻输入监听，再由官方库
                    // 初始化远端会话，最后暂停监听并独占查询真实 SOC。
                    monitor.Start();
                    Thread.Sleep(900);
                    HeadsetLinkSnapshot link = HeadsetConnectionProbe.Read();
                    lines.AppendLine("RECEIVER_CONNECTED=" + link.ReceiverConnected);
                    lines.AppendLine("HEADSET_CONNECTED=" + link.HeadsetConnected);
                    lines.AppendLine("CONNECTION_ERROR=" + (link.ErrorMessage ?? string.Empty));
                    int battery = -1;
                    bool available = link.ReceiverConnected && link.HeadsetConnected &&
                        monitor.TryReadBatteryPercent(out battery);
                    lines.AppendLine("HEADSET_CONNECTED_BY_SOC=" + available);
                    lines.AppendLine("BATTERY_AVAILABLE=" + available);
                    lines.AppendLine("BATTERY_PERCENT=" + (available ? battery.ToString() : "--"));
                    lines.AppendLine("CHARGING_STATUS=" + monitor.CurrentStatus);
                }
                lines.AppendLine("DEVICE_TEST=PASS");
            }
            catch (Exception ex)
            {
                lines.AppendLine("DEVICE_TEST=FAIL");
                lines.AppendLine(ex.ToString());
            }
            File.WriteAllText(outputPath, lines.ToString(), Encoding.UTF8);
        }

        private static void TestBatteryFrameParser()
        {
            byte[] frame = new byte[64];
            frame[13] = 0x00;
            frame[14] = 0x04;
            frame[15] = 0x00;
            frame[16] = 0x21;
            frame[17] = 0x01;
            frame[18] = 0x01;
            frame[19] = 0x58;
            int percent;
            Assert(ChargingStatusMonitor.TryParseBatteryFrame(frame, frame.Length, out percent), "真实SOC帧未被识别");
            Assert(percent == 88, "SOC帧解析结果不是88%");
        }

        private static void TestChargingFrameParser()
        {
            byte[] frame = new byte[64];
            frame[0] = 0x01;
            frame[13] = 0x2A;
            frame[14] = 0x02;
            frame[15] = 0x01;
            frame[16] = 0x01;
            ChargingStatus status;
            Assert(ChargingStatusMonitor.TryParseChargingFrame(frame, frame.Length, out status), "充电帧未被识别");
            Assert(status == ChargingStatus.Charging, "充电帧状态错误");
        }

        private static void TestBatterySmoother()
        {
            var smoother = new BatterySampleSmoother();
            Assert(smoother.AddSample(88) == 88, "首个样本应立即显示");
            Assert(smoother.AddSample(89) == 88, "第二个相邻样本应等待确认");
            Assert(smoother.AddSample(89) == 89, "第三个一致样本应确认变化");
            smoother.Reset();
            Assert(smoother.SampleCount == 0, "断线重置没有清空样本");
        }

        private static void TestNotificationTracker()
        {
            var tracker = new NotificationTracker();
            var state = new MeterState
            {
                ReceiverConnected = true,
                HeadsetConnected = true,
                BatteryAvailable = true,
                RawBatteryPercent = 19,
                ChargingStatus = ChargingStatus.NotCharging
            };
            Assert(tracker.Evaluate(state, true) == MeterNotificationKind.None, "低电量首样本不应通知");
            Assert(tracker.Evaluate(state, true) == MeterNotificationKind.LowBattery, "低电量第二样本应通知");
            Assert(tracker.Evaluate(state, true) == MeterNotificationKind.None, "低电量通知不应重复");
        }

        private static void TestTrayIcon()
        {
            var state = new MeterState
            {
                HeadsetConnected = true,
                BatteryAvailable = true,
                DisplayBatteryPercent = 88,
                ChargingStatus = ChargingStatus.Charging
            };
            using (System.Drawing.Icon icon = TrayIconRenderer.Create(state))
            {
                Assert(icon != null && icon.Width > 0 && icon.Height > 0, "托盘图标生成失败");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
