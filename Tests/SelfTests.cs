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
                TestProtocolSelection();
                Test054EProtocolFallback();
                TestConnectionFallback();
                TestBatteryRefreshFallback();
                TestExclusiveQuery();
                TestListenerLifecycle();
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
                    HeadsetLinkSnapshot link = monitor.RunExclusiveQuery(HeadsetConnectionProbe.Read);
                    lines.AppendLine("RECEIVER_CONNECTED=" + link.ReceiverConnected);
                    lines.AppendLine(
                        "RECEIVER_PID=" +
                        (link.ReceiverProductId == 0
                            ? "--"
                            : link.ReceiverProductId.ToString("X4")));
                    lines.AppendLine("HEADSET_CONNECTED=" + link.HeadsetConnected);
                    lines.AppendLine("CONNECTION_STATUS_KNOWN=" + link.ConnectionStatusKnown);
                    lines.AppendLine("CONNECTION_ERROR=" + (link.ErrorMessage ?? string.Empty));
                    int battery = -1;
                    bool available = link.ReceiverConnected &&
                        (!link.ConnectionStatusKnown || link.HeadsetConnected) &&
                        monitor.TryReadBatteryPercent(link.ReceiverProductId, out battery);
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

        /// <summary>验证备用布局、按接口缓存、重试与有效值边界，不访问真实硬件。</summary>
        private static void TestProtocolSelection()
        {
            var selector = new ReceiverProtocolSelector();
            var calls = new List<ReceiverProtocolLayout>();
            ReceiverProtocolSelector.LayoutReader only0550 =
                delegate(ReceiverProtocolLayout layout, out int value)
                {
                    calls.Add(layout);
                    value = 99;
                    return layout == ReceiverProtocolLayout.Layout0550;
                };
            int percent;
            // 不只测 054E：任意新 PID 都应能根据响应选择，而不是加另一张 PID 白名单。
            foreach (ushort pid in new ushort[] { 0x054E, 0x7777 })
            {
                string path = "offline-device-" + pid;
                calls.Clear();
                Assert(selector.TryReadBattery(path, pid, only0550, out percent) && percent == 99,
                    "未知 PID 应通过备用布局读取真实电量");
                Assert(calls.Count == 2 && calls[0] == ReceiverProtocolLayout.Layout0552 &&
                    calls[1] == ReceiverProtocolLayout.Layout0550, "必须按默认→备用顺序尝试");
                calls.Clear();
                Assert(selector.TryReadBattery(path, pid, only0550, out percent) && calls.Count == 1 &&
                    calls[0] == ReceiverProtocolLayout.Layout0550, "必须复用已成功布局");
            }

            // 同 PID 不同接口不能互相污染；已知 0550/0552 的首选顺序仍保持不变。
            foreach (ushort pid in new ushort[] { 0x0550, 0x0552, 0x054E })
            {
                calls.Clear();
                Assert(selector.TryReadBattery("separate-interface-" + pid, pid,
                    delegate(ReceiverProtocolLayout layout, out int value)
                    {
                        calls.Add(layout);
                        value = 50;
                        return true;
                    }, out percent) && calls.Count == 1 && calls[0] == (pid == 0x0550
                        ? ReceiverProtocolLayout.Layout0550 : ReceiverProtocolLayout.Layout0552),
                    "接口缓存必须隔离，并保留已知设备的首选顺序");
            }

            // 缓存失效后可切换布局；两种均失败则清缓存，下轮重新从默认协议探测。
            string cachedPath = "offline-device-" + (ushort)0x054E;
            calls.Clear();
            Assert(selector.TryReadBattery(cachedPath, 0x054E,
                delegate(ReceiverProtocolLayout layout, out int value)
                {
                    calls.Add(layout);
                    value = 88;
                    return layout == ReceiverProtocolLayout.Layout0552;
                }, out percent) && percent == 88 && calls.Count == 2 &&
                calls[0] == ReceiverProtocolLayout.Layout0550, "缓存协议失败后须允许重新选择");
            Assert(!selector.TryReadBattery(cachedPath, 0x054E,
                delegate(ReceiverProtocolLayout layout, out int value) { value = 0; return false; },
                out percent) && percent == -1, "无响应不得显示 0% 或旧电量");
            calls.Clear();
            Assert(selector.TryReadBattery(cachedPath, 0x054E, only0550, out percent) &&
                calls[0] == ReceiverProtocolLayout.Layout0552, "双协议失败后必须清除缓存");

            bool connected;
            int connectionCalls = 0;
            Assert(selector.TryReadConnection("confirmed-offline", 0x054E,
                delegate(ReceiverProtocolLayout layout, out int value)
                {
                    connectionCalls++;
                    value = 0;
                    return true;
                }, out connected) && !connected && connectionCalls == 1,
                "有效离线不能触发备用协议并被误覆盖");
            Assert(selector.TryReadConnection("invalid-first-state", 0x054E,
                delegate(ReceiverProtocolLayout layout, out int value)
                {
                    value = layout == ReceiverProtocolLayout.Layout0552 ? 2 : 1;
                    return true;
                }, out connected) && connected, "非法连接值不能阻止备用布局");
            Assert(!selector.TryReadConnection("invalid-both-states", 0x054E,
                delegate(ReceiverProtocolLayout layout, out int value) { value = 2; return true; },
                out connected) && !connected, "非法连接值不得变成在线或明确离线");

            // 0% 和 100% 是有效电量，-1/101 等非法值即使读取器返回 true 也不能采纳。
            foreach (int sample in new[] { -1, 0, 100, 101 })
            {
                bool valid = sample >= 0 && sample <= 100;
                Assert(selector.TryReadBattery("range-" + sample, 0x054E,
                    delegate(ReceiverProtocolLayout layout, out int value) { value = sample; return true; },
                    out percent) == valid && percent == (valid ? sample : -1), "电量边界验证失败");
            }
        }

        /// <summary>
        /// 回放朋友2的 054E 响应，贯穿连接选择、共享协议缓存及正式后台刷新。
        /// 只保留前16字节，避免把报告尾部设备数据或个人原始日志提交进源码。
        /// </summary>
        private static void Test054EProtocolFallback()
        {
            byte[] registers = { 0x20, 0x21, 0x2A };
            string[] headers =
            {
                "02 0E 50 49 08 D9 0F 45 00 00 04 00 20 01 01 01",
                "02 0E 50 49 08 DA 39 45 00 00 04 00 21 01 01 63",
                "02 0E 50 49 08 DB 55 45 00 00 04 00 2A 01 01 00"
            };
            var frames = new Dictionary<byte, byte[]>();
            for (int index = 0; index < headers.Length; index++)
            {
                byte[] frame = new byte[64];
                string[] tokens = headers[index].Split(' ');
                for (int offset = 0; offset < tokens.Length; offset++)
                {
                    frame[offset] = Convert.ToByte(tokens[offset], 16);
                }
                frames.Add(registers[index], frame);
                byte parsed;
                Assert(ChargingStatusMonitor.TryParse0550RegisterFrame(frame, 64, registers[index],
                    out parsed) && parsed == (index == 0 ? 1 : index == 1 ? 99 : 0),
                    "054E 实机报告解析失败");
                Assert(!ChargingStatusMonitor.TryParse0550RegisterFrame(frame, 15, registers[index],
                    out parsed), "054E 截断响应不能被接受");
            }

            string path = "offline-054e-" + Guid.NewGuid().ToString("N");
            int wrongLayoutCalls = 0;
            int batteryCalls = 0;
            using (var monitor = new ChargingStatusMonitor())
            using (var service = new BatteryMonitorService(
                delegate
                {
                    return HeadsetConnectionProbe.Read(
                        delegate { return new List<ushort> { 0x054E }; },
                        delegate(ushort pid) { return new HeadsetLinkSnapshot { ReceiverConnected = true }; },
                        delegate(ushort pid, out bool online)
                        {
                            return ChargingStatusMonitor.TryReadConnectionStatus(path, pid,
                                delegate(ReceiverProtocolLayout layout, out int value)
                                {
                                    value = -1;
                                    if (layout != ReceiverProtocolLayout.Layout0550)
                                    {
                                        wrongLayoutCalls++;
                                        return false;
                                    }
                                    byte raw;
                                    bool read = ChargingStatusMonitor.TryParse0550RegisterFrame(
                                        frames[0x20], 64, 0x20, out raw);
                                    value = raw;
                                    return read;
                                }, out online);
                        });
                },
                delegate(ushort pid, out int percent)
                {
                    Assert(pid == 0x054E, "电量查询必须保留实际 PID，不能改成 0550");
                    return monitor.TryReadBatteryPercent(path, pid,
                        delegate(ReceiverProtocolLayout layout, out int value)
                        {
                            batteryCalls++;
                            Assert(layout == ReceiverProtocolLayout.Layout0550,
                                "电量必须复用连接确认的协议");
                            byte raw;
                            bool read = ChargingStatusMonitor.TryParse0550RegisterFrame(
                                frames[0x21], 64, 0x21, out raw);
                            value = raw;
                            return read;
                        }, out percent);
                }))
            {
                MeterState state = RefreshForTest(service);
                Assert(state.ReceiverConnected && state.HeadsetConnected && state.BatteryAvailable &&
                    state.RawBatteryPercent == 99 && state.DisplayBatteryPercent == 99,
                    "054E 应通过备用协议在正式刷新中显示99%");
                Assert(wrongLayoutCalls == 1 && batteryCalls == 1,
                    "首次允许默认协议失败，但电量阶段不得重复走错误布局");
                Assert(RefreshForTest(service).RawBatteryPercent == 99 && wrongLayoutCalls == 1,
                    "下一轮连接和电量都应复用已确认布局");
            }

            // DLL 可能直接报告在线，使原生连接探测没有机会建立缓存；这时电量入口
            // 本身也必须能从默认布局兜底，而不能依赖“先运行过诊断工具”。
            using (var monitor = new ChargingStatusMonitor())
            {
                int attempts = 0;
                int percent;
                Assert(monitor.TryReadBatteryPercent(path + "-cold", 0x054E,
                    delegate(ReceiverProtocolLayout layout, out int value)
                    {
                        attempts++;
                        value = -1;
                        if (layout != ReceiverProtocolLayout.Layout0550) { return false; }
                        byte raw;
                        bool read = ChargingStatusMonitor.TryParse0550RegisterFrame(
                            frames[0x21], 64, 0x21, out raw);
                        value = raw;
                        return read;
                    }, out percent) && percent == 99 && attempts == 2,
                    "未建立连接协议缓存时，电量入口也必须独立兜底");
            }
        }

        /// <summary>
        /// 模拟 DLL 把已插入接收器误报为离线、无法打开、抛异常三种情况。
        /// 注入函数只访问内存，但执行的是正式连接选择流程，确保不会提前 return。
        /// </summary>
        private static void TestConnectionFallback()
        {
            foreach (int dllMode in new[] { 0, 1, 2, 3 })
            {
                int nativeCalls = 0;
                HeadsetLinkSnapshot result = HeadsetConnectionProbe.Read(
                    delegate { return new List<ushort> { 0x0550 }; },
                    delegate(ushort pid)
                    {
                        Assert(pid == 0x0550, "不应尝试未插入的 PID 0552");
                        if (dllMode == 2)
                        {
                            throw new InvalidOperationException("模拟 DLL 错误");
                        }
                        return new HeadsetLinkSnapshot
                        {
                            ReceiverConnected = dllMode == 0,
                            HeadsetConnected = false
                        };
                    },
                    delegate(ushort pid, out bool connected)
                    {
                        nativeCalls++;
                        if (dllMode == 3)
                        {
                            connected = false;
                            throw new InvalidOperationException("模拟原生查询异常");
                        }
                        connected = true;
                        return true;
                    });
                Assert(nativeCalls == 1, "DLL 否定或异常必须触发原生复核");
                if (dllMode == 3)
                {
                    Assert(result.ReceiverConnected && !result.HeadsetConnected &&
                        !result.ConnectionStatusKnown, "原生异常必须保留未知状态供 SOC 兜底");
                    continue;
                }
                Assert(result.ReceiverConnected && result.HeadsetConnected &&
                    result.ConnectionStatusKnown && result.ReceiverProductId == 0x0550,
                    "原生在线结果必须覆盖 DLL 的错误否定");
            }

            // 没有插入设备时，不调用 DLL 或原生查询；避免虚构接收器和无谓等待。
            HeadsetLinkSnapshot absent = HeadsetConnectionProbe.Read(
                delegate { return new List<ushort>(); },
                delegate(ushort pid) { throw new Exception("不应访问 DLL"); },
                delegate(ushort pid, out bool connected)
                {
                    connected = false;
                    throw new Exception("不应访问原生 HID");
                });
            Assert(!absent.ReceiverConnected, "无设备时不得显示接收器在线");

            HeadsetLinkSnapshot dllOnline = HeadsetConnectionProbe.Read(
                delegate { return new List<ushort> { 0x0552 }; },
                delegate(ushort pid)
                {
                    return new HeadsetLinkSnapshot { ReceiverConnected = true, HeadsetConnected = true };
                },
                delegate(ushort pid, out bool connected)
                {
                    connected = false;
                    throw new Exception("DLL 明确在线时不应重复查询");
                });
            Assert(dllOnline.HeadsetConnected && dllOnline.ConnectionStatusKnown,
                "原有 DLL 在线路径必须保持有效");

            // 两种查询都失败是未知，只有原生明确返回 00 才能确认离线。
            foreach (bool nativeSucceeded in new[] { false, true })
            {
                HeadsetLinkSnapshot offline = HeadsetConnectionProbe.Read(
                    delegate { return new List<ushort> { 0x0550 }; },
                    delegate(ushort pid) { return new HeadsetLinkSnapshot { ReceiverConnected = true }; },
                    delegate(ushort pid, out bool connected)
                    {
                        connected = false;
                        return nativeSucceeded;
                    });
                Assert(offline.ReceiverConnected && !offline.HeadsetConnected &&
                    offline.ConnectionStatusKnown == nativeSucceeded,
                    "连接未知与确认离线不能合并");
            }

            // 第一个接收器明确离线不能遮住后续在线设备。
            HeadsetLinkSnapshot second = HeadsetConnectionProbe.Read(
                delegate { return new List<ushort> { 0x0552, 0x0550 }; },
                delegate(ushort pid) { return new HeadsetLinkSnapshot { ReceiverConnected = true }; },
                delegate(ushort pid, out bool connected)
                {
                    connected = pid == 0x0550;
                    return true;
                });
            Assert(second.HeadsetConnected && second.ReceiverProductId == 0x0550,
                "必须选中后续实际在线的接收器");
        }

        /// <summary>
        /// 让正式后台刷新消费朋友的 0550 电量子帧；检查最终 UI 状态而不只检查解析器。
        /// 未知连接可以由真实 SOC 恢复，明确离线、设备缺失和无效电量不能伪装为在线。
        /// </summary>
        private static void TestBatteryRefreshFallback()
        {
            // case: 0=DLL 否定/原生在线，1=连接未知/SOC 成功，2=明确离线，
            // 3=无接收器，4=未知且 SOC 失败，5=0%，6=100%，7=非法 101%。
            for (int scenario = 0; scenario < 8; scenario++)
            {
                int currentCase = scenario;
                int batteryCalls = 0;
                using (var service = new BatteryMonitorService(
                    delegate
                    {
                        return HeadsetConnectionProbe.Read(
                            delegate
                            {
                                return currentCase == 3
                                    ? new List<ushort>() : new List<ushort> { 0x0550 };
                            },
                            delegate(ushort pid)
                            {
                                return new HeadsetLinkSnapshot { ReceiverConnected = true };
                            },
                            delegate(ushort pid, out bool connected)
                            {
                                connected = currentCase == 0;
                                return currentCase == 0 || currentCase == 2;
                            });
                    },
                    delegate(ushort pid, out int percent)
                    {
                        batteryCalls++;
                        Assert(pid == 0x0550, "电量查询必须使用选中的实际 PID");
                        byte[] frame = new byte[64];
                        byte[] header = { 0x02, 0x0E, 0x50, 0x49, 0x08, 0xF1, 0x5B,
                            0x2B, 0x60, 0x00, 0x04, 0x00, 0x21, 0x01, 0x01, 0x32 };
                        Buffer.BlockCopy(header, 0, frame, 0, header.Length);
                        if (currentCase == 5) { frame[15] = 0; }
                        if (currentCase == 6) { frame[15] = 100; }
                        if (currentCase == 7) { frame[15] = 101; }
                        byte value;
                        bool parsed = ChargingStatusMonitor.TryParse0550RegisterFrame(
                            frame, frame.Length, 0x21, out value);
                        percent = value;
                        return parsed && currentCase != 4;
                    }))
                {
                    MeterState state = RefreshForTest(service);
                    bool expectedBattery = currentCase == 0 || currentCase == 1 ||
                        currentCase == 5 || currentCase == 6;
                    Assert(state.BatteryAvailable == expectedBattery &&
                        state.HeadsetConnected == expectedBattery,
                        "后台刷新状态错误，场景 " + currentCase);
                    Assert(batteryCalls == (currentCase == 2 || currentCase == 3 ? 0 : 1),
                        "电量兜底执行次数不正确");
                    Assert(state.RawBatteryPercent == (expectedBattery
                        ? (currentCase == 5 ? 0 : currentCase == 6 ? 100 : 50) : -1),
                        "UI 电量应来自真实 SOC，不应填零或保留旧值");
                }
            }

            // 同一实例从在线变为未知且失败时，必须立即清理缓存电量。
            bool firstRead = true;
            using (var service = new BatteryMonitorService(
                delegate { return new HeadsetLinkSnapshot { ReceiverConnected = true, ReceiverProductId = 0x0550 }; },
                delegate(ushort pid, out int percent)
                {
                    percent = firstRead ? 50 : -1;
                    return firstRead;
                }))
            {
                Assert(RefreshForTest(service).BatteryAvailable, "首轮电量应可用");
                firstRead = false;
                MeterState failed = RefreshForTest(service);
                Assert(!failed.BatteryAvailable && failed.RawBatteryPercent == -1 &&
                    !failed.HeadsetConnected, "未知且查询失败不得沿用旧电量");
            }
        }

        /// <summary>等待真实 ThreadPool 刷新结束；事件完成后取状态，避免靠固定睡眠猜测。</summary>
        private static MeterState RefreshForTest(BatteryMonitorService service)
        {
            using (var completed = new ManualResetEvent(false))
            {
                EventHandler<MeterStateChangedEventArgs> onState = delegate(object sender, MeterStateChangedEventArgs e)
                {
                    if (!e.State.IsRefreshing) { completed.Set(); }
                };
                service.StateChanged += onState;
                try
                {
                    Assert(service.RequestRefresh(false), "刷新未启动");
                    Assert(completed.WaitOne(3000), "后台刷新超时");
                    return service.CurrentState;
                }
                finally { service.StateChanged -= onState; }
            }
        }

        /// <summary>验证独占事务可重入且异常后释放锁；不启动监听，因而不访问 HID。</summary>
        private static void TestExclusiveQuery()
        {
            using (var monitor = new ChargingStatusMonitor())
            {
                int value = monitor.RunExclusiveQuery(delegate
                {
                    return monitor.RunExclusiveQuery(delegate { return 50; });
                });
                Assert(value == 50, "嵌套独占查询应可重入");
                bool caught = false;
                try
                {
                    monitor.RunExclusiveQuery<int>(delegate { throw new InvalidOperationException("模拟查询失败"); });
                }
                catch (InvalidOperationException) { caught = true; }
                Assert(caught && monitor.RunExclusiveQuery(delegate { return true; }),
                    "异常不能留下锁导致后续查询永久失败");

                // 在一条线程持有独占查询时，让另一条模拟音频轮询的线程尝试进入；
                // 它只能等待，不能穿插进连接→电量事务。最后等待线程退出再释放事件。
                using (var attempting = new ManualResetEvent(false))
                using (var entered = new ManualResetEvent(false))
                {
                    Thread contender = null;
                    Exception threadError = null;
                    monitor.RunExclusiveQuery(delegate
                    {
                        contender = new Thread(delegate()
                        {
                            try
                            {
                                attempting.Set();
                                monitor.RunExclusiveQuery(delegate
                                {
                                    entered.Set();
                                    return true;
                                });
                            }
                            catch (Exception ex) { threadError = ex; }
                        });
                        contender.IsBackground = true;
                        contender.Start();
                        Assert(attempting.WaitOne(1000), "竞争线程未启动");
                        Assert(!entered.WaitOne(50), "连接与电量事务被并发查询穿插");
                        return true;
                    });
                    Assert(contender.Join(3000) && entered.WaitOne(0) && threadError == null,
                        "事务释放后音频轮询必须继续执行");
                }
            }
        }

        /// <summary>使用等待事件替代 HID，覆盖监听暂停、异常恢复和停止超时重试。</summary>
        private static void TestListenerLifecycle()
        {
            using (var firstStarted = new ManualResetEvent(false))
            using (var releaseFirst = new ManualResetEvent(false))
            using (var restarted = new ManualResetEvent(false))
            {
                int starts = 0;
                int active = 0;
                bool overlap = false;
                using (var monitor = new ChargingStatusMonitor(delegate(WaitHandle stop)
                {
                    // 第一条假监听故意忽略停止信号，重现驱动暂时未结束读取的情况；
                    // 后续线程正常响应停止，验证重试确实恢复了常驻监听。
                    if (Interlocked.Increment(ref active) != 1) { overlap = true; }
                    try
                    {
                        if (Interlocked.Increment(ref starts) == 1)
                        {
                            firstStarted.Set();
                            releaseFirst.WaitOne();
                        }
                        else
                        {
                            restarted.Set();
                            stop.WaitOne();
                        }
                    }
                    finally { Interlocked.Decrement(ref active); }
                }))
                {
                    monitor.Start();
                    Assert(firstStarted.WaitOne(1000), "监听线程未启动");
                    bool queried = false;
                    bool timedOut = false;
                    try
                    {
                        monitor.RunExclusiveQuery(delegate { queried = true; return true; });
                    }
                    catch (TimeoutException) { timedOut = true; }
                    finally { releaseFirst.Set(); }
                    Assert(timedOut && !queried, "旧监听未退出时必须拒绝查询");
                    Assert(monitor.RunExclusiveQuery(delegate
                    {
                        Assert(active == 0, "重试必须先等旧监听退出");
                        return true;
                    }), "停止超时后应能重试");
                    Assert(restarted.WaitOne(1000), "重试成功后必须恢复监听");

                    // 查询抛异常也要恢复监听；嵌套查询期间不能提前重启读取线程。
                    int before = starts;
                    restarted.Reset();
                    bool failed = false;
                    try
                    {
                        monitor.RunExclusiveQuery<int>(delegate
                        {
                            monitor.RunExclusiveQuery(delegate
                            {
                                Assert(active == 0, "嵌套查询期间监听必须保持暂停");
                                return true;
                            });
                            throw new InvalidOperationException("模拟查询异常");
                        });
                    }
                    catch (InvalidOperationException) { failed = true; }
                    Assert(failed && restarted.WaitOne(1000) && starts == before + 1,
                        "异常后必须且只能恢复一条监听线程");
                    monitor.Stop();
                    Assert(active == 0 && !overlap, "停止后不得残留或重叠监听线程");
                }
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
