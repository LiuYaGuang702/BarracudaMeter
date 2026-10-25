using System;
using System.Collections.Generic;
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
                Test0550RegisterParser();
                Test0550ReceiverReport();
                TestChargingFrameParser();
                TestBatterySmoother();
                TestNotificationTracker();
                TestTrayIcon();
                TestAutomaticAudioSwitching();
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
                    lines.AppendLine(
                        "RECEIVER_PID=" +
                        (link.ReceiverProductId == 0
                            ? "--"
                            : link.ReceiverProductId.ToString("X4")));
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

        /// <summary>
        /// 运行面向未知接收器的协议诊断，并把原始 HID 收发帧写入报告。
        /// 该入口只使用已验证的只读寄存器查询，不执行配对、固件或设置写入。
        /// </summary>
        public static void RunProtocolDiagnostics(string outputPath)
        {
            try
            {
                ChargingStatusMonitor.WriteProtocolDiagnostics(outputPath);
            }
            catch (Exception ex)
            {
                File.WriteAllText(
                    outputPath,
                    "PROTOCOL_TEST=FAIL\r\n" + ex,
                    Encoding.UTF8);
            }
        }

        /// <summary>
        /// 枚举当前 Windows 活动播放端点并记录识别结果。此入口不调用
        /// SetDefaultEndpoint，因此不会改变当前扬声器、耳机或通信设备。
        /// </summary>
        public static void RunAudioDeviceReadOnly(string outputPath)
        {
            var lines = new StringBuilder();
            try
            {
                var backend = new WindowsAudioEndpointBackend();
                IList<AudioEndpointInfo> endpoints = backend.GetActiveRenderEndpoints();
                lines.AppendLine("ACTIVE_ENDPOINT_COUNT=" + endpoints.Count);
                int index = 0;
                foreach (AudioEndpointInfo endpoint in endpoints)
                {
                    lines.AppendLine(
                        "ENDPOINT_" + index + "=" + endpoint.DisplayName +
                        "|USB=" + endpoint.IsBarracudaUsb +
                        "|BT_STEREO=" + endpoint.IsBarracudaBluetoothStereo +
                        "|HANDS_FREE=" + endpoint.IsBluetoothHandsFree);
                    index++;
                }
                lines.AppendLine(
                    "DEFAULT_CONSOLE=" +
                    backend.GetDefaultRenderEndpointId(AudioEndpointRole.Console));
                lines.AppendLine(
                    "DEFAULT_MULTIMEDIA=" +
                    backend.GetDefaultRenderEndpointId(AudioEndpointRole.Multimedia));
                lines.AppendLine(
                    "DEFAULT_COMMUNICATIONS=" +
                    backend.GetDefaultRenderEndpointId(AudioEndpointRole.Communications));
                lines.AppendLine("AUDIO_DEVICE_TEST=PASS");
            }
            catch (Exception ex)
            {
                lines.AppendLine("AUDIO_DEVICE_TEST=FAIL");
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

        /// <summary>
        /// 验证 openbarracuda PR 使用的 0550 子帧格式：00 LL 00 REG VER1 VER2 VALUE。
        /// 该测试只解析内存数据，不打开 HID，也不会向设备发送任何命令。
        /// </summary>
        private static void Test0550RegisterParser()
        {
            byte[] frame = new byte[64];
            frame[20] = 0x00;
            frame[21] = 0x04;
            frame[22] = 0x00;
            frame[23] = 0x21;
            frame[24] = 0x01;
            frame[25] = 0x00;
            frame[26] = 79;

            byte value;
            Assert(
                ChargingStatusMonitor.TryParse0550RegisterFrame(
                    frame,
                    frame.Length,
                    0x21,
                    out value),
                "0550 PA 电量子帧未被识别");
            Assert(value == 79, "0550 PA 电量解析结果不是79%");

            frame[24] = 0x02;
            Assert(
                !ChargingStatusMonitor.TryParse0550RegisterFrame(
                    frame,
                    frame.Length,
                    0x21,
                    out value),
                "0550 静态版本子帧被误判为实时电量");
        }

        /// <summary>
        /// 回放 RC30-0380（实测 PID 0550）报告中的有效响应头，防止已成功的设备回归。
        /// 仅保留解析所需的前 16 字节，不保存设备路径、时间戳等用户诊断信息；
        /// 电量 0x32 是十进制 50，而不是字符串中的 32%。测试不会访问真实硬件。
        /// </summary>
        private static void Test0550ReceiverReport()
        {
            string[] responses =
            {
                "02 0E 50 49 08 F0 4A 2B 60 00 04 00 20 01 01 01",
                "02 0E 50 49 08 F1 5B 2B 60 00 04 00 21 01 01 32",
                "02 0E 50 49 08 F2 6D 2B 60 00 04 00 2A 01 01 00"
            };
            byte[] registers = { 0x20, 0x21, 0x2A };
            byte[] expectedValues = { 1, 50, 0 };

            // 接收器每次返回 64 字节；解析器必须在实际偏移 15 读取值，
            // 不能把事务编号、尾部旧数据或十六进制显示字符串当成电量。
            for (int index = 0; index < responses.Length; index++)
            {
                byte[] frame = new byte[64];
                string[] tokens = responses[index].Split(' ');
                for (int offset = 0; offset < tokens.Length; offset++)
                {
                    frame[offset] = Convert.ToByte(tokens[offset], 16);
                }

                byte value;
                Assert(
                    ChargingStatusMonitor.TryParse0550RegisterFrame(
                        frame, frame.Length, registers[index], out value),
                    "RC30-0380 响应未识别：寄存器 " + registers[index].ToString("X2"));
                Assert(value == expectedValues[index], "RC30-0380 寄存器值解析错误");

                // 截断到值字节之前必须失败，避免短帧被当成完整响应。
                Assert(
                    !ChargingStatusMonitor.TryParse0550RegisterFrame(
                        frame, 15, registers[index], out value),
                    "RC30-0380 截断响应不应被接受");
            }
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

        /// <summary>
        /// 使用内存中的假播放设备验证自动切换，不调用 Windows PolicyConfig，
        /// 因而离线自检绝不会改变用户当前的声音输出。
        /// </summary>
        private static void TestAutomaticAudioSwitching()
        {
            TestAudioConnectAndRestore();
            TestAudioManualOverride();
            TestAudioHandsFreeExclusion();
            TestAudio0550Recognition();
            TestAudioUnknownPidRecognition();
        }

        /// <summary>PID 0550 的通用 USB 名称也应被识别为 2.4G 目标端点。</summary>
        private static void TestAudio0550Recognition()
        {
            FakeAudioEndpointBackend backend = new FakeAudioEndpointBackend();
            backend.AddEndpoint("speaker", "Realtek Speakers", true);
            backend.AddEndpoint("usb0550", "USB VID_1532&PID_0550", true);
            backend.SetDefaultForTest(AudioEndpointRole.Console, "speaker");
            backend.SetDefaultForTest(AudioEndpointRole.Multimedia, "speaker");
            backend.SetDefaultForTest(AudioEndpointRole.Communications, "speaker");
            var settings = new MeterSettings { AutoSwitchAudioDevice = true };
            var switcher = new AutomaticAudioSwitcher(backend);

            AutomaticAudioSwitchResult result = switcher.Poll(true, settings);
            Assert(result.OutputChanged, "PID 0550 音频端点没有触发自动切换");
            AssertAllAudioRoles(backend, "usb0550");
        }

        /// <summary>未知 PID 只要属于 VID_1532 USB 端点，也应被自动音频识别。</summary>
        private static void TestAudioUnknownPidRecognition()
        {
            FakeAudioEndpointBackend backend = new FakeAudioEndpointBackend();
            backend.AddEndpoint("speaker", "Realtek Speakers", true);
            backend.AddEndpoint("usb0510", "USB VID_1532&PID_0510", true);
            backend.SetDefaultForTest(AudioEndpointRole.Console, "speaker");
            backend.SetDefaultForTest(AudioEndpointRole.Multimedia, "speaker");
            backend.SetDefaultForTest(AudioEndpointRole.Communications, "speaker");
            var settings = new MeterSettings { AutoSwitchAudioDevice = true };
            var switcher = new AutomaticAudioSwitcher(backend);

            AutomaticAudioSwitchResult result = switcher.Poll(true, settings);
            Assert(result.OutputChanged, "未知 PID 的 USB 端点没有触发自动切换");
            AssertAllAudioRoles(backend, "usb0510");
        }

        /// <summary>连接时切到 2.4G，断开时恢复三个角色原来的扬声器。</summary>
        private static void TestAudioConnectAndRestore()
        {
            FakeAudioEndpointBackend backend = CreateAudioBackend();
            var settings = new MeterSettings { AutoSwitchAudioDevice = true };
            var switcher = new AutomaticAudioSwitcher(backend);

            AutomaticAudioSwitchResult connected = switcher.Poll(true, settings);
            Assert(connected.OutputChanged, "耳机连接后没有切换音频输出");
            Assert(settings.AudioSwitchSessionActive, "自动切换没有保存恢复现场");
            AssertAllAudioRoles(backend, "usb");

            backend.SetEndpointActive("usb", false);
            AutomaticAudioSwitchResult disconnected = switcher.Poll(false, settings);
            Assert(disconnected.OutputChanged, "耳机断开后没有恢复原音频设备");
            Assert(!settings.AudioSwitchSessionActive, "恢复后没有清理音频会话");
            AssertAllAudioRoles(backend, "speaker");
        }

        /// <summary>
        /// 用户主动切回显示器后，后续轮询必须保持显示器，直到耳机断开重连。
        /// 这是避免程序每 2.5 秒把声音抢回耳机的核心回归测试。
        /// </summary>
        private static void TestAudioManualOverride()
        {
            FakeAudioEndpointBackend backend = CreateAudioBackend();
            var settings = new MeterSettings { AutoSwitchAudioDevice = true };
            var switcher = new AutomaticAudioSwitcher(backend);
            switcher.Poll(true, settings);

            backend.SetDefaultForTest(AudioEndpointRole.Console, "monitor");
            backend.SetDefaultForTest(AudioEndpointRole.Multimedia, "monitor");
            backend.SetDefaultForTest(AudioEndpointRole.Communications, "monitor");
            switcher.Poll(true, settings);
            switcher.Poll(true, settings);

            Assert(settings.AudioSwitchManualOverrideActive, "没有记录用户手动切换");
            Assert(!settings.AudioSwitchSessionActive, "手动切换后仍保留接管会话");
            AssertAllAudioRoles(backend, "monitor");

            // 断开会清除手动覆盖锁；再次连接时自动切换恢复工作。
            backend.SetEndpointActive("usb", false);
            switcher.Poll(false, settings);
            backend.SetEndpointActive("usb", true);
            switcher.Poll(true, settings);
            Assert(!settings.AudioSwitchManualOverrideActive, "断开后没有清除手动覆盖锁");
            AssertAllAudioRoles(backend, "usb");
        }

        /// <summary>免提端点音质较低，只有它在线时不得自动切换。</summary>
        private static void TestAudioHandsFreeExclusion()
        {
            FakeAudioEndpointBackend backend = CreateAudioBackend();
            backend.SetEndpointActive("usb", false);
            backend.SetEndpointActive("handsfree", true);
            var settings = new MeterSettings { AutoSwitchAudioDevice = true };
            var switcher = new AutomaticAudioSwitcher(backend);

            switcher.Poll(false, settings);
            Assert(!settings.AudioSwitchSessionActive, "错误接管了 Hands-Free 端点");
            AssertAllAudioRoles(backend, "speaker");
        }

        /// <summary>构造测试使用的扬声器、显示器、2.4G 和免提播放端点。</summary>
        private static FakeAudioEndpointBackend CreateAudioBackend()
        {
            var backend = new FakeAudioEndpointBackend();
            backend.AddEndpoint("speaker", "Realtek Speakers", true);
            backend.AddEndpoint("monitor", "NVIDIA HDMI Monitor", true);
            backend.AddEndpoint(
                "usb",
                "Razer Barracuda X 2.4 USB VID_1532&PID_0552",
                true);
            backend.AddEndpoint(
                "handsfree",
                "Razer Barracuda X (BT) Hands-Free BTHHFENUM",
                false);
            backend.SetDefaultForTest(AudioEndpointRole.Console, "speaker");
            backend.SetDefaultForTest(AudioEndpointRole.Multimedia, "speaker");
            backend.SetDefaultForTest(AudioEndpointRole.Communications, "speaker");
            return backend;
        }

        /// <summary>确认普通、多媒体和通信三个 Windows 角色均指向期望端点。</summary>
        private static void AssertAllAudioRoles(
            FakeAudioEndpointBackend backend,
            string expectedEndpointId)
        {
            foreach (AudioEndpointRole role in new[]
            {
                AudioEndpointRole.Console,
                AudioEndpointRole.Multimedia,
                AudioEndpointRole.Communications
            })
            {
                Assert(
                    string.Equals(
                        backend.GetDefaultRenderEndpointId(role),
                        expectedEndpointId,
                        StringComparison.OrdinalIgnoreCase),
                    "音频角色 " + role + " 没有指向 " + expectedEndpointId);
            }
        }

        /// <summary>
        /// 仅供单元测试的内存后端。它实现与 Windows 后端相同的接口，但不会调用 COM。
        /// </summary>
        private sealed class FakeAudioEndpointBackend : IAudioEndpointBackend
        {
            private readonly List<AudioEndpointInfo> endpoints =
                new List<AudioEndpointInfo>();
            private readonly Dictionary<AudioEndpointRole, string> defaults =
                new Dictionary<AudioEndpointRole, string>();

            public IList<AudioEndpointInfo> GetActiveRenderEndpoints()
            {
                var active = new List<AudioEndpointInfo>();
                foreach (AudioEndpointInfo endpoint in endpoints)
                {
                    if (endpoint.IsActive)
                    {
                        active.Add(endpoint);
                    }
                }
                return active;
            }

            public string GetDefaultRenderEndpointId(AudioEndpointRole role)
            {
                string endpointId;
                return defaults.TryGetValue(role, out endpointId)
                    ? endpointId
                    : string.Empty;
            }

            public void SetDefaultRenderEndpoint(
                string endpointId,
                AudioEndpointRole role)
            {
                if (!IsEndpointActive(endpointId))
                {
                    throw new InvalidOperationException("测试端点未激活：" + endpointId);
                }
                defaults[role] = endpointId;
            }

            public bool IsEndpointActive(string endpointId)
            {
                foreach (AudioEndpointInfo endpoint in endpoints)
                {
                    if (endpoint.IsActive && string.Equals(
                        endpoint.Id,
                        endpointId,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }

            public void AddEndpoint(string id, string searchText, bool active)
            {
                endpoints.Add(new AudioEndpointInfo
                {
                    Id = id,
                    DisplayName = searchText,
                    SearchText = searchText,
                    IsActive = active
                });
            }

            public void SetEndpointActive(string id, bool active)
            {
                foreach (AudioEndpointInfo endpoint in endpoints)
                {
                    if (string.Equals(endpoint.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        endpoint.IsActive = active;
                    }
                }
            }

            public void SetDefaultForTest(AudioEndpointRole role, string endpointId)
            {
                defaults[role] = endpointId;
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
