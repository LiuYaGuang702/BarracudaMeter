/*
 * 文件名：ChargingStatusMonitor.cs
 * 功能：监听 Razer Barracuda X 2022（VID 1532、FF00 HID Usage Page）USB 接收器的
 *       FF00 HID 输入报告，并通过已验证的 PA 只读查询获取真实电量百分比。
 *
 * 设计边界：
 *   1. 常驻线程只读输入；电量刷新时仅发送 Remote Mode 和 class 0x03/register 0x21
 *      查询，不发送 class 0x04、Feature 报告、固件、配对或设置命令。
 *   2. 只接受本机实际捕获过的报告结构：报告 ID 01，偏移 13..15 为 2A 02 01，
 *      偏移 16 只能是 00（未充电）或 01（正在充电）。
 *   3. 没有收到可验证帧、设备拔出或读取失败时，状态为 Unknown；绝不把“没有数据”
 *      猜成“未充电”。
 *
 *   3. PID 0550/0552 是当前已验证的协议布局；其他 PID 先尝试兼容布局，失败时
 *      保留“接收器已识别”诊断，不把未知协议误判为设备不存在。
 *
 * 依赖：Windows 内置 hid.dll、setupapi.dll、kernel32.dll，以及 .NET Framework 4。
 */

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace BarracudaXControl
{
    /// <summary>
    /// 充电状态的三态模型。
    ///
    /// Unknown 很重要：当耳机进入充电关机、接收器被拔出或 HID 输入流暂时没有数据时，
    /// 程序只能说“目前没有可验证的状态”，不能把它误报成 NotCharging。
    /// </summary>
    internal enum ChargingStatus
    {
        Unknown,
        Charging,
        NotCharging
    }

    /// <summary>
    /// 充电状态变化事件的参数，供 WinForms 主线程更新界面。
    /// </summary>
    internal sealed class ChargingStatusChangedEventArgs : EventArgs
    {
        public ChargingStatusChangedEventArgs(ChargingStatus status)
        {
            Status = status;
            Timestamp = DateTime.Now;
        }

        /// <summary>经过严格帧校验后得到的三态结果。</summary>
        public ChargingStatus Status { get; private set; }

        /// <summary>状态被监视器确认的本地时间，仅用于日志和界面刷新。</summary>
        public DateTime Timestamp { get; private set; }
    }

    /// <summary>
    /// Barracuda X 2022 的 HID 状态监视器和真实 SOC 读取器。
    ///
    /// 监视器在后台线程中等待 HID 输入报告；主线程只接收状态变化事件，不会被 Windows
    /// 设备读取阻塞。监听器与现有 AWToolLIB2 通信使用不同的只读句柄，因此不会发送或
    /// 改写耳机设置。
    /// </summary>
    internal sealed class ChargingStatusMonitor : IDisposable
    {
        // 连接为静态入口，电量和音频使用实例入口；按接口路径共享成功的协议选择。
        private static readonly ReceiverProtocolSelector ProtocolSelector = new ReceiverProtocolSelector();
        // 这些标识来自用户这台接收器的实际 HID 枚举结果，不沿用 Chroma 版本的 PID。
        private const ushort TargetVendorId = 0x1532;
        private const ushort TargetUsagePage = 0xFF00;

        // 下面四个字节是对本机 64 字节输入报告做插线/拔线对比后确认的字段。
        // 报告数组包含 HID 报告 ID，因此这里的偏移是从原始输入帧第 0 字节开始计算。
        private const int ChargingFieldOffset = 13;
        private const byte ChargingCommandMarker = 0x2A;
        private const byte ChargingSubMarker = 0x02;
        private const byte ChargingValueMarker = 0x01;
        private const byte ChargingReportId = 0x01;

        // 实机确认的 0552 电量响应格式为 00 04 00 21 01 01 XX，XX 是 0～100。
        // 该接收器会把 0x21 响应排队，直到后续 Remote Mode Off 输出后才送出。
        private const int HidPacketLength = 64;
        private const byte BatteryRegister = 0x21;
        private const byte ConnectionRegister = 0x20;
        private const byte ChargingRegister = 0x2A;
        private const int BatteryResponseWaitMilliseconds = 500;

        // 常驻监听只使用 GenericRead；短暂电量查询需要 GenericWrite 发送只读 PA 请求。
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint FileFlagOverlapped = 0x40000000;

        // SetupAPI 枚举当前已插入的 HID 接口所需的标志。
        private const uint DigcfPresent = 0x00000002;
        private const uint DigcfDeviceInterface = 0x00000010;

        // ReadFile/WaitForSingleObject/CancelIoEx 返回的几个固定错误码。
        private const int ErrorIoPending = 997;
        private const int ErrorOperationAborted = 995;
        private const uint WaitObject0 = 0;
        private const uint WaitTimeout = 258;
        private const uint WaitFailed = 0xFFFFFFFF;

        // 枚举失败或设备刚拔出时不要紧密循环，给 Windows 一秒钟重新建立 HID 接口。
        private const int DeviceRetryMilliseconds = 1000;
        private const int ReadWaitSliceMilliseconds = 250;

        private readonly object stateLock = new object();
        private readonly ManualResetEvent stopSignal = new ManualResetEvent(false);
        private readonly Action<WaitHandle> listenerLoop;
        private Thread workerThread;
        private bool started;
        private bool disposed;
        private bool preserveStatusWhilePaused;
        private ChargingStatus currentStatus = ChargingStatus.Unknown;

        /// <summary>正式实例使用 HID 循环；测试实例只替换线程体，不改变启停和互斥逻辑。</summary>
        public ChargingStatusMonitor() : this(null) { }

        internal ChargingStatusMonitor(Action<WaitHandle> listener)
        {
            listenerLoop = listener ?? delegate(WaitHandle ignored) { MonitorLoop(); };
        }

        /// <summary>
        /// 只有状态真正变化时才触发，避免耳机持续广播帧时反复刷新界面。
        /// </summary>
        public event EventHandler<ChargingStatusChangedEventArgs> StatusChanged;

        /// <summary>
        /// 返回最近一次严格解析出的状态。没有可验证帧时返回 Unknown。
        /// </summary>
        public ChargingStatus CurrentStatus
        {
            get
            {
                lock (stateLock)
                {
                    return currentStatus;
                }
            }
        }

        /// <summary>
        /// 暂停本实例的常驻输入监听，独占 HID 输入流读取一次真实电量，再恢复监听。
        /// 返回 false 表示本轮没有捕获到经过严格校验的 0～100 SOC；调用方不得用
        /// 电压曲线或 0% 代替。
        /// </summary>
        internal bool TryReadBatteryPercent(out int batteryPercent)
        {
            return TryReadBatteryPercent(0, out batteryPercent);
        }

        /// <summary>按连接探测选中的 PID 查询，避免多个接收器插入时读取到另一台设备。</summary>
        internal bool TryReadBatteryPercent(ushort productId, out int batteryPercent)
        {
            int value = -1;
            bool success = RunExclusiveQuery(delegate
            {
                return TryReadBatteryPercentCore(productId, out value);
            });
            batteryPercent = value;
            return success;
        }

        /// <summary>
        /// 连接查询、电量查询和音频轮询共用同一独占入口：先暂停监听，再通信，最后恢复。
        /// 锁可重入，因此一次刷新中的内部电量查询不会重复启动监听抢走后续响应。
        /// </summary>
        internal T RunExclusiveQuery<T>(Func<T> query)
        {
            lock (HeadsetConnectionProbe.DeviceLock)
            {
                bool shouldRestart = PauseForExclusiveQuery();
                try
                {
                    return query();
                }
                finally
                {
                    if (shouldRestart)
                    {
                        Start();
                    }
                }
            }
        }

        /// <summary>
        /// 使用 openbarracuda PR 验证过的 0550 PA 查询路径读取连接状态。
        /// 该入口只发送 Remote Mode 和 class 0x03 的只读寄存器请求，不写入设备设置。
        /// </summary>
        internal static bool TryReadConnectionStatus0550(out bool headsetConnected)
        {
            return TryReadConnectionStatus(0x0550, out headsetConnected);
        }

        /// <summary>
        /// 按接收器实际 PID 尝试读取 2.4G 连接状态。
        ///
        /// PID 仅决定初始顺序；优先协议失败后尝试另一已知布局，并复用成功结果。
        /// 若设备协议不同，调用方会得到“协议未识别”，
        /// 而不是错误地得到“没有接收器”。
        /// </summary>
        internal static bool TryReadConnectionStatus(
            ushort productId,
            out bool headsetConnected)
        {
            headsetConnected = false;
            HidDeviceInfo device = FindTargetCollection(productId);
            if (device == null || device.OutputReportByteLength < HidPacketLength)
            {
                return false;
            }

            using (SafeFileHandle handle = OpenReadWriteHandle(device.DevicePath, true))
            {
                if (handle == null || handle.IsInvalid)
                {
                    return false;
                }

                return TryReadConnectionStatus(device.DevicePath, productId,
                    delegate(ReceiverProtocolLayout layout, out int value)
                    {
                        byte raw;
                        bool read = layout == ReceiverProtocolLayout.Layout0550
                            ? TryRead0550Register(handle, ConnectionRegister, out raw)
                            : TryRead0552Register(handle, ConnectionRegister, out raw);
                        value = raw;
                        return read;
                    }, out headsetConnected);
            }
        }

        /// <summary>生产与离线回放共用选择入口，仅用读取器替换硬件边界。</summary>
        internal static bool TryReadConnectionStatus(string devicePath, ushort productId,
            ReceiverProtocolSelector.LayoutReader read, out bool connected)
        {
            return ProtocolSelector.TryReadConnection(devicePath, productId, read, out connected);
        }

        /// <summary>电量复用同一接口已确认的布局；失败后允许重新探测另一协议。</summary>
        internal bool TryReadBatteryPercent(string devicePath, ushort productId,
            ReceiverProtocolSelector.LayoutReader read, out int percent)
        {
            return ProtocolSelector.TryReadBattery(devicePath, productId, read, out percent);
        }

        /// <summary>
        /// 为未知型号接收器生成只读协议诊断报告。
        ///
        /// 报告包含实际 HID 属性、0552/0550 两种候选协议的发送与响应字节，以及
        /// 查询后短时间内收到的被动输入报告。这样拿不到设备时，也可以根据朋友电脑
        /// 上的真实数据判断它是否沿用现有协议，而不是凭型号名称猜测。
        /// </summary>
        internal static void WriteProtocolDiagnostics(string outputPath)
        {
            var lines = new StringBuilder();
            lines.AppendLine("PROTOCOL_TEST_VERSION=1");
            lines.AppendLine("APP_VERSION=" + typeof(ChargingStatusMonitor).Assembly.GetName().Version);
            lines.AppendLine("TIMESTAMP_LOCAL=" + DateTime.Now.ToString("O"));
            lines.AppendLine("VENDOR_ID=1532");
            lines.AppendLine("TARGET_USAGE_PAGE=FF00");
            lines.AppendLine("READ_ONLY_SCOPE=Remote Mode and register reads only");

            HidDeviceInfo device = FindTargetCollection();
            if (device == null)
            {
                lines.AppendLine("RECEIVER_FOUND=False");
                lines.AppendLine("PROTOCOL_TEST=PASS");
                lines.AppendLine("ERROR=没有找到 VID_1532 且 Usage Page 为 FF00 的 HID 接收器");
                File.WriteAllText(outputPath, lines.ToString(), Encoding.UTF8);
                return;
            }

            lines.AppendLine("RECEIVER_FOUND=True");
            lines.AppendLine("RECEIVER_PID=" + device.ProductId.ToString("X4"));
            lines.AppendLine("USAGE_PAGE=" + device.UsagePage.ToString("X4"));
            lines.AppendLine("INPUT_REPORT_LENGTH=" + device.InputReportByteLength);
            lines.AppendLine("OUTPUT_REPORT_LENGTH=" + device.OutputReportByteLength);

            using (SafeFileHandle handle = OpenReadWriteHandle(device.DevicePath, true))
            {
                if (handle == null || handle.IsInvalid)
                {
                    lines.AppendLine("HANDLE_OPENED=False");
                    lines.AppendLine("PROTOCOL_TEST=PASS");
                    lines.AppendLine("ERROR=无法以只读诊断所需的读写句柄打开 HID 接口");
                    File.WriteAllText(outputPath, lines.ToString(), Encoding.UTF8);
                    return;
                }

                lines.AppendLine("HANDLE_OPENED=True");
                Action<string, byte[]> trace = delegate(string label, byte[] data)
                {
                    lines.AppendLine(label + "_LENGTH=" + (data == null ? 0 : data.Length));
                    lines.AppendLine(label + "_HEX=" + ToHex(data));
                };

                ProbeDiagnosticLayout(
                    lines,
                    handle,
                    "0552",
                    delegate(byte registerId, out byte value)
                    {
                        return TryRead0552Register(handle, registerId, out value, trace);
                    });

                ProbeDiagnosticLayout(
                    lines,
                    handle,
                    "0550",
                    delegate(byte registerId, out byte value)
                    {
                        return TryRead0550Register(handle, registerId, out value, trace);
                    });

                // 查询完成后继续被动读取几秒，记录设备主动上报的充电/连接帧。
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                int passiveIndex = 0;
                while (DateTime.UtcNow < deadline && passiveIndex < 40)
                {
                    byte[] response = ReadQueryPacket(handle, 250);
                    if (response == null)
                    {
                        continue;
                    }

                    passiveIndex++;
                    trace("PASSIVE_" + passiveIndex.ToString("D2"), response);
                }
                lines.AppendLine("PASSIVE_REPORT_COUNT=" + passiveIndex);
            }

            lines.AppendLine("PROTOCOL_TEST=PASS");
            File.WriteAllText(outputPath, lines.ToString(), Encoding.UTF8);
        }

        /// <summary>执行一种候选布局的三个只读寄存器探测，并记录成功值或错误。</summary>
        private static void ProbeDiagnosticLayout(
            StringBuilder lines,
            SafeFileHandle handle,
            string layoutName,
            RegisterReader readRegister)
        {
            lines.AppendLine("LAYOUT_" + layoutName + "_START=True");
            foreach (byte registerId in new[] { ConnectionRegister, BatteryRegister, ChargingRegister })
            {
                try
                {
                    byte value;
                    bool success = readRegister(registerId, out value);
                    lines.AppendLine(
                        "LAYOUT_" + layoutName + "_REG_" + registerId.ToString("X2") +
                        "=" + (success ? "SUCCESS:" + value.ToString("X2") : "NO_MATCH"));
                }
                catch (Exception ex)
                {
                    lines.AppendLine(
                        "LAYOUT_" + layoutName + "_REG_" + registerId.ToString("X2") +
                        "=ERROR:" + ex.GetType().Name + ":" + ex.Message);
                }
            }
            lines.AppendLine("LAYOUT_" + layoutName + "_END=True");
        }

        /// <summary>表示一次寄存器读取，out 参数返回协议解析出的原始值。</summary>
        private delegate bool RegisterReader(byte registerId, out byte value);

        /// <summary>把原始 HID 字节转换成便于复制和比对的十六进制字符串。</summary>
        private static string ToHex(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder(data.Length * 3);
            for (int index = 0; index < data.Length; index++)
            {
                if (index > 0)
                {
                    builder.Append(' ');
                }
                builder.Append(data[index].ToString("X2"));
            }
            return builder.ToString();
        }

        /// <summary>
        /// 让上层在确认 2.4G 链路断开时作废旧观测值。
        ///
        /// 断线期间耳机可能发生插拔充电线但没有机会把帧送到接收器；重新连接后必须
        /// 等待一条新的验证帧，不能把断线前缓存的状态直接沿用到新连接。
        /// </summary>
        internal void ResetObservedStatus()
        {
            SetStatus(ChargingStatus.Unknown);
        }

        /// <summary>
        /// 启动后台监听线程。重复调用不会创建第二个 HID 读取线程。
        /// </summary>
        public void Start()
        {
            // 启动、暂停、恢复和释放共用事务锁，避免停止旧线程期间启动第二个读取者。
            lock (HeadsetConnectionProbe.DeviceLock)
            lock (stateLock)
            {
                if (disposed)
                {
                    throw new ObjectDisposedException("ChargingStatusMonitor");
                }

                if (started)
                {
                    return;
                }

                started = true;
                preserveStatusWhilePaused = false;
                stopSignal.Reset();
                workerThread = new Thread(delegate() { listenerLoop(stopSignal); })
                {
                    IsBackground = true,
                    Name = "BarracudaX-ChargingStatusMonitor"
                };
                workerThread.Start();
            }
        }

        /// <summary>
        /// 停止后台读取并清理当前状态。
        ///
        /// stopSignal 只影响本进程自己的等待请求；CancelIoEx 也只取消本进程发出的
        /// ReadFile，不会向接收器发送任何 HID 输出数据。
        /// </summary>
        public void Stop()
        {
            lock (HeadsetConnectionProbe.DeviceLock)
            {
                StopWorker(false);
                SetStatus(ChargingStatus.Unknown);
            }
        }

        /// <summary>
        /// 为一次电量事务释放常驻只读句柄，但保留最近验证过的充电状态，避免每次
        /// 自动刷新都让充电动画闪成 Unknown。返回 true 表示查询后需要恢复监听。
        /// </summary>
        private bool PauseForExclusiveQuery()
        {
            lock (stateLock)
            {
                if (disposed)
                {
                    throw new ObjectDisposedException("ChargingStatusMonitor");
                }
            }

            return StopWorker(true);
        }

        /// <summary>停止工作线程；preserveStatus=true 时只释放句柄，不改变状态。</summary>
        private bool StopWorker(bool preserveStatus)
        {
            Thread threadToJoin;
            bool wasStarted;
            lock (stateLock)
            {
                wasStarted = started;
                preserveStatusWhilePaused = preserveStatus;
                // 超时不能先清 started 或丢掉线程引用。下一轮仍须等待同一个旧线程，
                // 并保留查询后恢复监听的意图，不能在旧线程存活时假装独占已成立。
                stopSignal.Set();
                threadToJoin = workerThread;
            }

            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                // 超时后不能继续发查询，否则旧监听线程仍可能消费连接响应。
                // 保留线程资源并让本轮失败，下次重试，而不是假装已获得独占权。
                if (!threadToJoin.Join(2000))
                {
                    throw new TimeoutException("等待 HID 监听线程停止超时");
                }
            }

            lock (stateLock)
            {
                started = false;
                workerThread = null;
            }
            return wasStarted;
        }

        /// <summary>
        /// 释放停止事件和后台线程资源。
        /// </summary>
        public void Dispose()
        {
            lock (HeadsetConnectionProbe.DeviceLock)
            {
                if (disposed)
                {
                    return;
                }

                // 先确认线程已退出再释放停止事件；超时保留资源，后续 Dispose 可以重试。
                Stop();
                disposed = true;
                stopSignal.Dispose();
            }
        }

        /// <summary>
        /// 严格解析一条原始输入帧。
        ///
        /// 返回 false 表示该帧不是已验证的充电状态帧；调用方应忽略它，而不是把它解释
        /// 为未充电。这个方法不读取电压、不依赖时间戳，也不使用帧序号推测状态。
        /// </summary>
        /// <param name="frame">ReadFile 返回的原始 HID 输入缓冲区。</param>
        /// <param name="byteCount">本次 ReadFile 实际返回的字节数。</param>
        /// <param name="status">识别成功时的 Charging 或 NotCharging。</param>
        /// <returns>是否匹配已验证报告结构。</returns>
        internal static bool TryParseChargingFrame(
            byte[] frame,
            int byteCount,
            out ChargingStatus status)
        {
            status = ChargingStatus.Unknown;

            // 访问偏移 16 前必须先确认实际长度，避免异常输入造成越界或误判。
            if (frame == null || byteCount < ChargingFieldOffset + 4 || frame.Length < byteCount)
            {
                return false;
            }

            // 报告 ID 和三个固定标记共同组成协议签名；只匹配其中一部分会增加误报风险。
            if (frame[0] != ChargingReportId ||
                frame[ChargingFieldOffset] != ChargingCommandMarker ||
                frame[ChargingFieldOffset + 1] != ChargingSubMarker ||
                frame[ChargingFieldOffset + 2] != ChargingValueMarker)
            {
                return false;
            }

            // 0/1 是目前在插线和拔线测试中重复出现的两个合法值，其他值保留未知。
            if (frame[ChargingFieldOffset + 3] == 0x01)
            {
                status = ChargingStatus.Charging;
                return true;
            }

            if (frame[ChargingFieldOffset + 3] == 0x00)
            {
                status = ChargingStatus.NotCharging;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 后台工作循环：反复寻找目标 FF00 集合，读取输入帧，设备断开后自动重连。
        /// </summary>
        private void MonitorLoop()
        {
            while (!stopSignal.WaitOne(0))
            {
                try
                {
                    HidDeviceInfo device = FindTargetCollection();
                    if (device == null)
                    {
                        SetUnknownUnlessPaused();
                        stopSignal.WaitOne(DeviceRetryMilliseconds);
                        continue;
                    }

                    SafeFileHandle handle = OpenReadOnlyHandle(device.DevicePath, true);
                    if (handle == null || handle.IsInvalid)
                    {
                        SetUnknownUnlessPaused();
                        if (handle != null)
                        {
                            handle.Dispose();
                        }
                        stopSignal.WaitOne(DeviceRetryMilliseconds);
                        continue;
                    }

                    try
                    {
                        ListenOnHandle(handle, device.InputReportByteLength);
                    }
                    finally
                    {
                        // 句柄只属于本线程的只读输入流，离开本轮后立即释放，便于设备重枚举。
                        handle.Dispose();
                        SetUnknownUnlessPaused();
                    }
                }
                catch (Exception)
                {
                    // Windows 设备在拔插瞬间可能返回异常；保留 Unknown 并稍后重试，
                    // 防止一次驱动瞬态错误永久终止后台监听线程。
                    SetUnknownUnlessPaused();
                    stopSignal.WaitOne(DeviceRetryMilliseconds);
                }
            }

            SetUnknownUnlessPaused();
        }

        /// <summary>暂停做独占查询时保留上一条充电状态，正常停止时仍清为 Unknown。</summary>
        private void SetUnknownUnlessPaused()
        {
            bool preserve;
            lock (stateLock)
            {
                preserve = preserveStatusWhilePaused;
            }

            if (!preserve)
            {
                SetStatus(ChargingStatus.Unknown);
            }
        }

        /// <summary>
        /// 在一个已经打开的 FF00 HID 集合上持续读取输入报告。
        /// </summary>
        private void ListenOnHandle(SafeFileHandle handle, int inputReportLength)
        {
            if (inputReportLength < ChargingFieldOffset + 4)
            {
                return;
            }

            IntPtr eventHandle = CreateEvent(IntPtr.Zero, true, false, null);
            if (eventHandle == IntPtr.Zero || eventHandle == new IntPtr(-1))
            {
                return;
            }

            try
            {
                while (!stopSignal.WaitOne(0))
                {
                    byte[] frame;
                    int byteCount;
                    int readError;
                    ReadOutcome outcome = ReadOneInputReport(
                        handle,
                        eventHandle,
                        inputReportLength,
                        out frame,
                        out byteCount,
                        out readError);

                    if (outcome == ReadOutcome.Stopped)
                    {
                        return;
                    }

                    if (outcome == ReadOutcome.Error)
                    {
                        // 设备拔出、驱动重置等错误只会结束当前句柄；外层循环会重新枚举。
                        return;
                    }

                    ChargingStatus parsedStatus;
                    if (TryParseChargingFrame(frame, byteCount, out parsedStatus))
                    {
                        SetStatus(parsedStatus);
                    }
                }
            }
            finally
            {
                CloseHandle(eventHandle);
            }
        }

        /// <summary>
        /// 找到目标接口后按有效响应选择协议，不能仅根据 PID 固定电量分支。
        /// </summary>
        private bool TryReadBatteryPercentCore(ushort productId, out int batteryPercent)
        {
            batteryPercent = -1;
            HidDeviceInfo device = FindTargetCollection(
                productId == 0 ? (ushort?)null : productId);
            if (device == null || device.OutputReportByteLength < HidPacketLength)
            {
                return false;
            }

            using (SafeFileHandle handle = OpenReadWriteHandle(device.DevicePath, true))
            {
                if (handle == null || handle.IsInvalid)
                {
                    return false;
                }

                return TryReadBatteryPercent(device.DevicePath, device.ProductId,
                    delegate(ReceiverProtocolLayout layout, out int percent)
                    {
                        return layout == ReceiverProtocolLayout.Layout0550
                            ? TryRead0550BatteryAndCharging(handle, out percent)
                            : TryRead0552Battery(handle, out percent);
                    }, out batteryPercent);
            }
        }

        /// <summary>保留 0552 查询后关闭 Remote Mode、再读取排队 SOC 响应的原有顺序。</summary>
        private static bool TryRead0552Battery(SafeFileHandle handle, out int batteryPercent)
        {
            batteryPercent = -1;
            bool remoteOffSent = false;
            try
            {
                DrainQueryInput(handle);

                uint transaction = 4;
                if (!WriteQueryPacket(handle, BuildQueryPacket(0x0E, transaction++, 0x02, 0xE1, 0x01)))
                {
                    return false;
                }

                // 消费 Remote Mode On 的确认帧；没有确认也不立即失败，后续查询仍可继续。
                ReadQueryPacket(handle, 100);
                DrainQueryInput(handle);

                if (!WriteQueryPacket(handle, BuildQueryPacket(0x08, transaction + 1, 0x03, BatteryRegister)))
                {
                    return false;
                }

                // 0552 在这里通常不会立即返回，短暂等待避免无意义地阻塞 UI 后台任务。
                ReadQueryPacket(handle, 100);

                // 关闭临时路由会冲刷刚才排队的 0x21 响应；这不是设备设置写入。
                if (!WriteQueryPacket(handle, BuildQueryPacket(0x0E, transaction + 2, 0x02, 0xE1, 0x00)))
                {
                    return false;
                }
                remoteOffSent = true;

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(BatteryResponseWaitMilliseconds);
                while (DateTime.UtcNow < deadline)
                {
                    byte[] response = ReadQueryPacket(handle, 100);
                    if (TryParseBatteryFrame(response, response == null ? 0 : response.Length, out batteryPercent))
                    {
                        return true;
                    }
                }
            }

            finally
            {
                // 默认布局中途失败时先尽力关闭临时路由，再尝试备用协议；成功路径
                // 已经发送 Off 则不重复发送，以免改变原有 0552 查询时序。
                if (!remoteOffSent)
                {
                    WriteQueryPacket(handle, BuildQueryPacket(0x0E, 8, 0x02, 0xE1, 0x00));
                }
            }

            batteryPercent = -1;
            return false;
        }

        /// <summary>
        /// 使用 0552 兼容的 PA 报告布局读取一个寄存器。
        ///
        /// 这个方法只执行 Remote Mode 和寄存器读取命令，未知 PID 若不兼容会在
        /// 严格帧校验处失败，不会把任意 HID 数据当成连接状态。
        /// </summary>
        private static bool TryRead0552Register(
            SafeFileHandle handle,
            byte registerId,
            out byte value,
            Action<string, byte[]> trace = null)
        {
            value = 0;
            uint transaction = 4;
            // 备用协议可能紧接着使用同一接口；所有提前退出都必须进入 finally 清理。
            try
            {
                DrainQueryInput(handle);

                byte[] remoteOn = BuildQueryPacket(0x0E, transaction++, 0x02, 0xE1, 0x01);
                if (trace != null)
                {
                    trace("WRITE_0552_REMOTE_ON", remoteOn);
                }
                if (!WriteQueryPacket(handle, remoteOn))
                {
                    return false;
                }
                byte[] remoteOnResponse = ReadQueryPacket(handle, 100);
                if (trace != null && remoteOnResponse != null)
                {
                    trace("READ_0552_REMOTE_ON", remoteOnResponse);
                }
                DrainQueryInput(handle);

                byte[] readRegister = BuildQueryPacket(0x08, transaction + 1, 0x03, registerId);
                if (trace != null)
                {
                    trace("WRITE_0552_REG_" + registerId.ToString("X2"), readRegister);
                }
                if (!WriteQueryPacket(handle, readRegister))
                {
                    return false;
                }
                byte[] readResponse = ReadQueryPacket(handle, 100);
                if (trace != null && readResponse != null)
                {
                    trace("READ_0552_REG_" + registerId.ToString("X2"), readResponse);
                }

                byte[] remoteOff = BuildQueryPacket(0x0E, transaction + 2, 0x02, 0xE1, 0x00);
                if (trace != null)
                {
                    trace("WRITE_0552_REMOTE_OFF", remoteOff);
                }
                if (!WriteQueryPacket(handle, remoteOff))
                {
                    return false;
                }

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(BatteryResponseWaitMilliseconds);
                while (DateTime.UtcNow < deadline)
                {
                    byte[] response = ReadQueryPacket(handle, 100);
                    if (trace != null && response != null)
                    {
                        trace("READ_0552_REG_" + registerId.ToString("X2") + "_LATE", response);
                    }
                    if (TryParse0552RegisterFrame(
                        response,
                        response == null ? 0 : response.Length,
                        registerId,
                        out value))
                    {
                        return true;
                    }
                }
            }
            finally
            {
                // 即使响应失败也要尽力退出 Remote Mode，避免影响下一轮查询。
                byte[] cleanup = BuildQueryPacket(0x0E, transaction + 3, 0x02, 0xE1, 0x00);
                if (trace != null)
                {
                    trace("WRITE_0552_CLEANUP", cleanup);
                }
                WriteQueryPacket(handle, cleanup);
            }

            return false;
        }

        /// <summary>
        /// 0550 使用 openbarracuda PR 中记录的 HID 报告布局：报告 ID 0x02，
        /// PA 魔数位于 5/6，子命令位于 7，class/register 位于 9/10。
        /// </summary>
        private bool TryRead0550BatteryAndCharging(
            SafeFileHandle handle,
            out int batteryPercent)
        {
            batteryPercent = -1;
            byte batteryValue;
            bool batteryRead = TryRead0550Register(handle, BatteryRegister, out batteryValue);
            if (batteryRead && batteryValue <= 100)
            {
                batteryPercent = batteryValue;
            }

            byte chargingValue;
            if (TryRead0550Register(handle, ChargingRegister, out chargingValue))
            {
                if (chargingValue == 0x01)
                {
                    SetStatusFrom0550Query(ChargingStatus.Charging);
                }
                else if (chargingValue == 0x00)
                {
                    SetStatusFrom0550Query(ChargingStatus.NotCharging);
                }
            }

            return batteryRead && batteryValue <= 100;
        }

        private void SetStatusFrom0550Query(ChargingStatus status)
        {
            // 静态查询发生在电量事务暂停监听期间；沿用同一状态发布逻辑，
            // 让 0550 的充电状态与 0552 的输入报告状态保持相同 UI 语义。
            SetStatus(status);
        }

        private static bool TryRead0550Register(
            SafeFileHandle handle,
            byte registerId,
            out byte value,
            Action<string, byte[]> trace = null)
        {
            value = 0;
            try
            {
                DrainQueryInput(handle);

                byte[] remoteOn = Build0550RemoteModePacket(true);
                if (trace != null)
                {
                    trace("WRITE_0550_REMOTE_ON", remoteOn);
                }
                if (!WriteQueryPacket(handle, remoteOn))
                {
                    return false;
                }
                byte[] remoteOnResponse = ReadQueryPacket(handle, 100);
                if (trace != null && remoteOnResponse != null)
                {
                    trace("READ_0550_REMOTE_ON", remoteOnResponse);
                }
                DrainQueryInput(handle);

                byte[] readRegister = Build0550ReadPacket(registerId);
                if (trace != null)
                {
                    trace("WRITE_0550_REG_" + registerId.ToString("X2"), readRegister);
                }
                if (!WriteQueryPacket(handle, readRegister))
                {
                    return false;
                }

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(BatteryResponseWaitMilliseconds);
                while (DateTime.UtcNow < deadline)
                {
                    byte[] response = ReadQueryPacket(handle, 100);
                    if (trace != null && response != null)
                    {
                        trace("READ_0550_REG_" + registerId.ToString("X2"), response);
                    }
                    if (TryParse0550RegisterFrame(
                        response,
                        response == null ? 0 : response.Length,
                        registerId,
                        out value))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                // 与 openbarracuda.close() 一样退出 Remote Mode；这是协议清理，
                // 不是用户设置写入。
                byte[] cleanup = Build0550RemoteModePacket(false);
                if (trace != null)
                {
                    trace("WRITE_0550_REMOTE_OFF", cleanup);
                }
                WriteQueryPacket(handle, cleanup);
                byte[] cleanupResponse = ReadQueryPacket(handle, 50);
                if (trace != null && cleanupResponse != null)
                {
                    trace("READ_0550_REMOTE_OFF", cleanupResponse);
                }
            }
        }

        private static byte[] Build0550RemoteModePacket(bool enabled)
        {
            byte[] packet = new byte[HidPacketLength];
            packet[0] = 0x02;
            packet[1] = 0x80;
            packet[2] = 0x07;
            packet[5] = 0x50;
            packet[6] = 0x41;
            packet[7] = 0x0E;
            packet[9] = 0x02;
            packet[10] = 0xE1;
            packet[11] = enabled ? (byte)0x01 : (byte)0x00;
            return packet;
        }

        private static byte[] Build0550ReadPacket(byte registerId)
        {
            byte[] packet = new byte[HidPacketLength];
            packet[0] = 0x02;
            packet[1] = 0x80;
            packet[2] = 0x08;
            packet[5] = 0x50;
            packet[6] = 0x41;
            packet[7] = 0x08;
            packet[9] = 0x03;
            packet[10] = registerId;
            return packet;
        }

        internal static bool TryParse0550RegisterFrame(
            byte[] frame,
            int byteCount,
            byte registerId,
            out byte value)
        {
            value = 0;
            if (frame == null || byteCount < 7 || frame.Length < byteCount)
            {
                return false;
            }

            for (int index = 0; index + 6 < byteCount; index++)
            {
                if (frame[index] == 0x00 &&
                    frame[index + 1] >= 0x04 &&
                    frame[index + 2] == 0x00 &&
                    frame[index + 3] == registerId &&
                    frame[index + 4] < 0x02)
                {
                    value = frame[index + 6];
                    return true;
                }
            }

            return false;
        }

        /// <summary>解析 0552 兼容布局中的通用寄存器响应子帧。</summary>
        private static bool TryParse0552RegisterFrame(
            byte[] frame,
            int byteCount,
            byte registerId,
            out byte value)
        {
            value = 0;
            if (frame == null || byteCount < 7 || frame.Length < byteCount)
            {
                return false;
            }

            for (int index = 0; index + 6 < byteCount; index++)
            {
                if (frame[index] == 0x00 &&
                    frame[index + 1] == 0x04 &&
                    frame[index + 2] == 0x00 &&
                    frame[index + 3] == registerId &&
                    frame[index + 4] < 0x02)
                {
                    value = frame[index + 6];
                    return true;
                }
            }

            return false;
        }

        /// <summary>解析 0552 实机确认的 00 04 00 21 01 01 SOC 输入子帧。</summary>
        internal static bool TryParseBatteryFrame(
            byte[] frame,
            int byteCount,
            out int batteryPercent)
        {
            batteryPercent = -1;
            if (frame == null || byteCount < 7 || frame.Length < byteCount)
            {
                return false;
            }

            for (int index = 0; index + 6 < byteCount; index++)
            {
                if (frame[index] != 0x00 ||
                    frame[index + 1] != 0x04 ||
                    frame[index + 2] != 0x00 ||
                    frame[index + 3] != BatteryRegister ||
                    frame[index + 4] >= 0x02 ||
                    frame[index + 6] > 100)
                {
                    continue;
                }

                batteryPercent = frame[index + 6];
                return true;
            }

            return false;
        }

        private static byte[] BuildQueryPacket(
            byte subCommand,
            uint transaction,
            byte classId,
            params byte[] payload)
        {
            byte[] packet = new byte[HidPacketLength];
            packet[0] = ChargingReportId;
            packet[1] = 0x80;
            // 长度覆盖 PA、subcommand、transaction、class 和 payload。
            packet[2] = (byte)(5 + payload.Length);
            packet[3] = 0x50;
            packet[4] = 0x41;
            packet[5] = subCommand;
            packet[6] = (byte)(transaction & 0xFF);
            packet[7] = classId;
            for (int index = 0; index < payload.Length; index++)
            {
                packet[8 + index] = payload[index];
            }

            return packet;
        }

        private static void DrainQueryInput(SafeFileHandle handle)
        {
            while (ReadQueryPacket(handle, 1) != null)
            {
            }
        }

        private static SafeFileHandle OpenReadWriteHandle(string path, bool overlapped)
        {
            return CreateFile(
                path,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                overlapped ? FileFlagOverlapped : 0,
                IntPtr.Zero);
        }

        private static bool WriteQueryPacket(SafeFileHandle handle, byte[] packet)
        {
            GCHandle pinnedPacket = GCHandle.Alloc(packet, GCHandleType.Pinned);
            IntPtr overlappedPointer = IntPtr.Zero;
            IntPtr eventHandle = IntPtr.Zero;
            try
            {
                eventHandle = CreateEvent(IntPtr.Zero, true, false, null);
                if (eventHandle == IntPtr.Zero || eventHandle == new IntPtr(-1))
                {
                    return false;
                }

                overlappedPointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                Marshal.StructureToPtr(
                    new NativeOverlapped { EventHandle = eventHandle },
                    overlappedPointer,
                    false);

                bool startedWrite = WriteFile(
                    handle,
                    pinnedPacket.AddrOfPinnedObject(),
                    (uint)packet.Length,
                    IntPtr.Zero,
                    overlappedPointer);
                if (!startedWrite && Marshal.GetLastWin32Error() != ErrorIoPending)
                {
                    return false;
                }

                if (WaitForSingleObject(eventHandle, 500) != WaitObject0)
                {
                    CancelIoEx(handle, overlappedPointer);
                    return false;
                }

                uint transferred;
                return GetOverlappedResult(handle, overlappedPointer, out transferred, false);
            }
            finally
            {
                if (overlappedPointer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(overlappedPointer);
                }
                if (eventHandle != IntPtr.Zero && eventHandle != new IntPtr(-1))
                {
                    CloseHandle(eventHandle);
                }
                pinnedPacket.Free();
            }
        }

        private static byte[] ReadQueryPacket(SafeFileHandle handle, int timeoutMilliseconds)
        {
            byte[] buffer = new byte[HidPacketLength];
            GCHandle pinnedBuffer = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            IntPtr overlappedPointer = IntPtr.Zero;
            IntPtr eventHandle = IntPtr.Zero;
            try
            {
                eventHandle = CreateEvent(IntPtr.Zero, true, false, null);
                if (eventHandle == IntPtr.Zero || eventHandle == new IntPtr(-1))
                {
                    return null;
                }

                overlappedPointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                Marshal.StructureToPtr(
                    new NativeOverlapped { EventHandle = eventHandle },
                    overlappedPointer,
                    false);

                bool startedRead = ReadFile(
                    handle,
                    pinnedBuffer.AddrOfPinnedObject(),
                    (uint)buffer.Length,
                    IntPtr.Zero,
                    overlappedPointer);
                if (!startedRead && Marshal.GetLastWin32Error() != ErrorIoPending)
                {
                    return null;
                }

                if (WaitForSingleObject(eventHandle, (uint)Math.Max(1, timeoutMilliseconds)) != WaitObject0)
                {
                    CancelIoEx(handle, overlappedPointer);
                    return null;
                }

                uint transferred;
                if (!GetOverlappedResult(handle, overlappedPointer, out transferred, false) || transferred == 0)
                {
                    return null;
                }

                int count = (int)Math.Min((uint)buffer.Length, transferred);
                byte[] result = new byte[count];
                Buffer.BlockCopy(buffer, 0, result, 0, count);
                return result;
            }
            finally
            {
                if (overlappedPointer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(overlappedPointer);
                }
                if (eventHandle != IntPtr.Zero && eventHandle != new IntPtr(-1))
                {
                    CloseHandle(eventHandle);
                }
                pinnedBuffer.Free();
            }
        }

        /// <summary>
        /// 发起一次只读异步 ReadFile，并在输入、停止或设备错误之间做区分。
        /// </summary>
        private ReadOutcome ReadOneInputReport(
            SafeFileHandle handle,
            IntPtr eventHandle,
            int inputReportLength,
            out byte[] frame,
            out int byteCount,
            out int readError)
        {
            frame = new byte[inputReportLength];
            byteCount = 0;
            readError = 0;

            GCHandle pinnedFrame = GCHandle.Alloc(frame, GCHandleType.Pinned);
            IntPtr overlappedPointer = IntPtr.Zero;
            bool readWasIssued = false;

            try
            {
                ResetEvent(eventHandle);
                var overlapped = new NativeOverlapped { EventHandle = eventHandle };
                overlappedPointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                Marshal.StructureToPtr(overlapped, overlappedPointer, false);

                // 异步 ReadFile 的最后两个参数使用 OVERLAPPED；传入只读缓冲区，不存在输出路径。
                bool readStarted = ReadFile(
                    handle,
                    pinnedFrame.AddrOfPinnedObject(),
                    (uint)inputReportLength,
                    IntPtr.Zero,
                    overlappedPointer);
                readWasIssued = readStarted;

                if (!readStarted)
                {
                    int startError = Marshal.GetLastWin32Error();
                    if (startError != ErrorIoPending)
                    {
                        readError = startError;
                        return ReadOutcome.Error;
                    }

                    // ERROR_IO_PENDING 代表驱动正在等待下一条输入帧，是正常的异步状态。
                    readWasIssued = true;
                }

                while (true)
                {
                    if (stopSignal.WaitOne(0))
                    {
                        CancelPendingRead(handle, overlappedPointer);
                        return ReadOutcome.Stopped;
                    }

                    uint waitResult = WaitForSingleObject(
                        eventHandle,
                        (uint)ReadWaitSliceMilliseconds);
                    if (waitResult == WaitTimeout)
                    {
                        continue;
                    }

                    if (waitResult == WaitFailed)
                    {
                        readError = Marshal.GetLastWin32Error();
                        return ReadOutcome.Error;
                    }

                    if (waitResult != WaitObject0)
                    {
                        readError = unchecked((int)waitResult);
                        return ReadOutcome.Error;
                    }

                    uint transferred;
                    if (!GetOverlappedResult(handle, overlappedPointer, out transferred, false))
                    {
                        int completionError = Marshal.GetLastWin32Error();
                        if (completionError == ErrorOperationAborted && stopSignal.WaitOne(0))
                        {
                            return ReadOutcome.Stopped;
                        }

                        readError = completionError;
                        return ReadOutcome.Error;
                    }

                    byteCount = (int)Math.Min((uint)frame.Length, transferred);
                    return ReadOutcome.Data;
                }
            }
            finally
            {
                // 无论读取成功或失败，都先取消未完成请求，再释放被 Pin 的缓冲区。
                if (readWasIssued && overlappedPointer != IntPtr.Zero)
                {
                    CancelPendingRead(handle, overlappedPointer);
                }

                if (overlappedPointer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(overlappedPointer);
                }

                pinnedFrame.Free();
            }
        }

        /// <summary>
        /// 只取消本进程在指定句柄上的未完成输入请求。
        /// </summary>
        private static void CancelPendingRead(SafeFileHandle handle, IntPtr overlappedPointer)
        {
            if (handle == null || handle.IsInvalid || overlappedPointer == IntPtr.Zero)
            {
                return;
            }

            CancelIoEx(handle, overlappedPointer);
        }

        /// <summary>
        /// 枚举当前 HID 接口，并返回精确匹配 VID/PID/FF00 的第一个输入集合。
        /// </summary>
        private static HidDeviceInfo FindTargetCollection(ushort? requestedProductId = null)
        {
            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);

            IntPtr deviceInfoSet = SetupDiGetClassDevs(
                ref hidGuid,
                IntPtr.Zero,
                IntPtr.Zero,
                DigcfPresent | DigcfDeviceInterface);
            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
            {
                return null;
            }

            try
            {
                for (uint index = 0; ; index++)
                {
                    var interfaceData = new SpDeviceInterfaceData
                    {
                        Size = Marshal.SizeOf(typeof(SpDeviceInterfaceData))
                    };
                    if (!SetupDiEnumDeviceInterfaces(
                        deviceInfoSet,
                        IntPtr.Zero,
                        ref hidGuid,
                        index,
                        ref interfaceData))
                    {
                        break;
                    }

                    int requiredSize;
                    SetupDiGetDeviceInterfaceDetail(
                        deviceInfoSet,
                        ref interfaceData,
                        IntPtr.Zero,
                        0,
                        out requiredSize,
                        IntPtr.Zero);
                    if (requiredSize <= 0)
                    {
                        continue;
                    }

                    IntPtr detailData = Marshal.AllocHGlobal(requiredSize);
                    try
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA 的 cbSize 在 x86 下为 6，
                        // 当前正式程序固定以 x86 编译，仍保留 IntPtr.Size 判断以保证结构正确。
                        Marshal.WriteInt32(detailData, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(
                            deviceInfoSet,
                            ref interfaceData,
                            detailData,
                            requiredSize,
                            out requiredSize,
                            IntPtr.Zero))
                        {
                            continue;
                        }

                        string path = Marshal.PtrToStringAuto(IntPtr.Add(detailData, 4));
                        if (string.IsNullOrEmpty(path))
                        {
                            continue;
                        }

                        HidDeviceInfo description = DescribeReadOnly(path);
                        if (description != null &&
                            description.VendorId == TargetVendorId &&
                            description.ProductId != 0 &&
                            (!requestedProductId.HasValue || description.ProductId == requestedProductId.Value) &&
                            description.UsagePage == TargetUsagePage &&
                            description.InputReportByteLength >= ChargingFieldOffset + 4)
                        {
                            return description;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailData);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            return null;
        }

        /// <summary>
        /// 打开一个 HID 接口并读取静态属性，随后立即关闭描述句柄。
        /// </summary>
        private static HidDeviceInfo DescribeReadOnly(string path)
        {
            SafeFileHandle handle = OpenReadOnlyHandle(path, false);
            if (handle == null || handle.IsInvalid)
            {
                return null;
            }

            try
            {
                var attributes = new HidAttributes
                {
                    Size = Marshal.SizeOf(typeof(HidAttributes))
                };
                if (!HidD_GetAttributes(handle, ref attributes))
                {
                    return null;
                }

                IntPtr preparsedData;
                if (!HidD_GetPreparsedData(handle, out preparsedData) || preparsedData == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    HidpCaps capabilities;
                    if (HidP_GetCaps(preparsedData, out capabilities) < 0)
                    {
                        return null;
                    }

                    return new HidDeviceInfo
                    {
                        DevicePath = path,
                        VendorId = attributes.VendorId,
                        ProductId = attributes.ProductId,
                        UsagePage = capabilities.UsagePage,
                        InputReportByteLength = capabilities.InputReportByteLength,
                        OutputReportByteLength = capabilities.OutputReportByteLength
                    };
                }
                finally
                {
                    HidD_FreePreparsedData(preparsedData);
                }
            }
            finally
            {
                handle.Dispose();
            }
        }

        /// <summary>
        /// 只读打开 HID 路径。overlapped=true 仅表示允许异步 ReadFile，不增加写权限。
        /// </summary>
        private static SafeFileHandle OpenReadOnlyHandle(string path, bool overlapped)
        {
            return CreateFile(
                path,
                GenericRead,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                overlapped ? FileFlagOverlapped : 0,
                IntPtr.Zero);
        }

        /// <summary>
        /// 供 P/Invoke 使用的 HID 接口描述结构。
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct SpDeviceInterfaceData
        {
            public int Size;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        /// <summary>供 HidD_GetAttributes 使用的设备厂商/产品标识结构。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct HidAttributes
        {
            public int Size;
            public ushort VendorId;
            public ushort ProductId;
            public ushort VersionNumber;
        }

        /// <summary>
        /// HIDP_CAPS 的托管布局。保留字段不能删除，否则后续字段会错位。
        /// </summary>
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

        /// <summary>Windows 异步 ReadFile 使用的 OVERLAPPED 结构。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeOverlapped
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr EventHandle;
        }

        /// <summary>枚举到的目标 HID 集合静态信息。</summary>
        private sealed class HidDeviceInfo
        {
            public string DevicePath;
            public ushort VendorId;
            public ushort ProductId;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
        }

        /// <summary>ReadFile 一次读取的结果分类。</summary>
        private enum ReadOutcome
        {
            Data,
            Stopped,
            Error
        }

        /// <summary>
        /// 只有状态变化才通知订阅者，避免每个输入帧都触发 WinForms 重绘。
        /// </summary>
        private void SetStatus(ChargingStatus status)
        {
            EventHandler<ChargingStatusChangedEventArgs> handler = null;
            lock (stateLock)
            {
                if (currentStatus == status)
                {
                    return;
                }

                currentStatus = status;
                handler = StatusChanged;
            }

            if (handler != null)
            {
                handler(this, new ChargingStatusChangedEventArgs(status));
            }
        }

        // ===== Windows HID / SetupAPI / Kernel32 互操作声明 =====
        // 这里只声明枚举、读取、等待和取消读取所需的函数；没有 WriteFile、
        // HidD_SetFeature 或 SetOutputReport 等写入 API。

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(
            SafeFileHandle handle,
            ref HidAttributes attributes);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetPreparsedData(
            SafeFileHandle handle,
            out IntPtr preparsedData);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(
            IntPtr preparsedData,
            out HidpCaps capabilities);

        [DllImport("hid.dll")]
        private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(
            ref Guid classGuid,
            IntPtr enumerator,
            IntPtr parentWindow,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet,
            IntPtr deviceInfoData,
            ref Guid interfaceClassGuid,
            uint memberIndex,
            ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(
            IntPtr deviceInfoSet,
            ref SpDeviceInterfaceData deviceInterfaceData,
            IntPtr deviceInterfaceDetailData,
            int deviceInterfaceDetailDataSize,
            out int requiredSize,
            IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(
            SafeFileHandle handle,
            IntPtr buffer,
            uint numberOfBytesToRead,
            IntPtr numberOfBytesRead,
            IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(
            SafeFileHandle handle,
            IntPtr buffer,
            uint numberOfBytesToWrite,
            IntPtr numberOfBytesWritten,
            IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(
            SafeFileHandle handle,
            IntPtr overlapped,
            out uint numberOfBytesTransferred,
            bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(
            SafeFileHandle handle,
            IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr CreateEvent(
            IntPtr eventAttributes,
            bool manualReset,
            bool initialState,
            string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ResetEvent(IntPtr eventHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
