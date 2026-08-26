using System;
using System.Threading;

namespace BarracudaXControl
{
    internal sealed class BatteryMonitorService : IDisposable
    {
        private const int RefreshIntervalMilliseconds = 30000;
        private const int ManualRefreshThrottleMilliseconds = 5000;
        private const int FailuresBeforeUnavailable = 3;

        private readonly object stateLock = new object();
        private readonly ChargingStatusMonitor chargingMonitor = new ChargingStatusMonitor();
        private readonly BatterySampleSmoother smoother = new BatterySampleSmoother();
        private MeterState state = new MeterState();
        private Timer refreshTimer;
        private DateTime lastManualRefreshUtc = DateTime.MinValue;
        private int refreshInProgress;
        private bool started;
        private bool disposed;

        public event EventHandler<MeterStateChangedEventArgs> StateChanged;

        public MeterState CurrentState
        {
            get
            {
                lock (stateLock)
                {
                    return state.Clone();
                }
            }
        }

        public void Start()
        {
            if (started)
            {
                return;
            }

            started = true;
            chargingMonitor.StatusChanged += OnChargingStatusChanged;
            chargingMonitor.Start();
            refreshTimer = new Timer(
                delegate { RequestRefresh(false); },
                null,
                0,
                RefreshIntervalMilliseconds);
        }

        public bool RequestRefresh(bool manual)
        {
            if (disposed)
            {
                return false;
            }

            if (manual)
            {
                lock (stateLock)
                {
                    if ((DateTime.UtcNow - lastManualRefreshUtc).TotalMilliseconds <
                        ManualRefreshThrottleMilliseconds)
                    {
                        return false;
                    }
                    lastManualRefreshUtc = DateTime.UtcNow;
                }
            }

            if (Interlocked.CompareExchange(ref refreshInProgress, 1, 0) != 0)
            {
                return false;
            }

            lock (stateLock)
            {
                state.IsRefreshing = true;
            }
            PublishState();
            ThreadPool.QueueUserWorkItem(RefreshWorker);
            return true;
        }

        private void RefreshWorker(object ignored)
        {
            try
            {
                // 从 DLL 初始化、连接确认到真实 SOC 查询必须作为一个不可穿插的事务。
                // HeadsetConnectionProbe.Read 内部会重入同一把 Monitor 锁，这是 C# 支持的；
                // 音频轮询线程则会等待整个电量事务结束后再读取连接状态。
                lock (HeadsetConnectionProbe.DeviceLock)
                {
                    HeadsetLinkSnapshot link = HeadsetConnectionProbe.Read();
                    if (!link.ReceiverConnected || !link.HeadsetConnected)
                    {
                        smoother.Reset();
                        chargingMonitor.ResetObservedStatus();
                        lock (stateLock)
                        {
                            state.ReceiverConnected = link.ReceiverConnected;
                            state.HeadsetConnected = false;
                            state.BatteryAvailable = false;
                            state.RawBatteryPercent = -1;
                            state.DisplayBatteryPercent = -1;
                            state.ChargingStatus = ChargingStatus.Unknown;
                            state.ConsecutiveFailures = 0;
                        }
                        return;
                    }

                    int rawPercent;
                    bool batteryRead = chargingMonitor.TryReadBatteryPercent(out rawPercent);
                    lock (stateLock)
                    {
                        state.ReceiverConnected = true;
                        state.ChargingStatus = chargingMonitor.CurrentStatus;

                        if (batteryRead)
                        {
                            // 真实 SOC 响应只能来自已连接且可通信的耳机，因此它同时
                            // 是原生 HID 方案下最可靠的耳机在线确认。
                            state.HeadsetConnected = true;
                            state.RawBatteryPercent = rawPercent;
                            state.DisplayBatteryPercent = smoother.AddSample(rawPercent);
                            state.BatteryAvailable = true;
                            state.ConsecutiveFailures = 0;
                            state.LastSuccessfulUpdate = DateTime.Now;
                        }
                        else
                        {
                            // 连接探测已经确认接收器和耳机在线；SOC 查询失败只代表
                            // 当前电量不可用，不能把已在线的耳机误报成断开。
                            state.HeadsetConnected = link.HeadsetConnected;
                            state.ConsecutiveFailures++;
                            if (state.ConsecutiveFailures >= FailuresBeforeUnavailable)
                            {
                                state.BatteryAvailable = false;
                                state.RawBatteryPercent = -1;
                                state.DisplayBatteryPercent = -1;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 第三方 HID 库或设备热插拔可能在任意一步抛出异常。
                // 刷新线程不能把未处理异常带出 ThreadPool；把本轮读数标记为失败，
                // 连续失败达到阈值后由现有逻辑显示 --%，下一轮仍可自动恢复。
                lock (stateLock)
                {
                    state.ConsecutiveFailures++;
                    if (state.ConsecutiveFailures >= FailuresBeforeUnavailable)
                    {
                        state.BatteryAvailable = false;
                        state.RawBatteryPercent = -1;
                        state.DisplayBatteryPercent = -1;
                        state.ChargingStatus = ChargingStatus.Unknown;
                    }
                }
            }
            finally
            {
                lock (stateLock)
                {
                    state.IsRefreshing = false;
                }
                Interlocked.Exchange(ref refreshInProgress, 0);
                PublishState();
            }
        }

        private void OnChargingStatusChanged(
            object sender,
            ChargingStatusChangedEventArgs eventArgs)
        {
            lock (stateLock)
            {
                if (!state.HeadsetConnected && eventArgs.Status != ChargingStatus.Unknown)
                {
                    state.ReceiverConnected = true;
                    state.HeadsetConnected = true;
                }
                state.ChargingStatus = eventArgs.Status;
            }
            PublishState();
        }

        private void PublishState()
        {
            EventHandler<MeterStateChangedEventArgs> handler = StateChanged;
            if (handler != null)
            {
                handler(this, new MeterStateChangedEventArgs(CurrentState));
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;

            if (refreshTimer != null)
            {
                refreshTimer.Dispose();
                refreshTimer = null;
            }

            // 设备读取在 ThreadPool 上执行。先等待当前一轮结束，再释放协议对象，
            // 避免后台线程在 Dispose 后继续访问 HID 或第三方 DLL。
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (Interlocked.CompareExchange(ref refreshInProgress, 0, 0) != 0 &&
                   DateTime.UtcNow < deadline)
            {
                Thread.Sleep(10);
            }
            chargingMonitor.StatusChanged -= OnChargingStatusChanged;
            chargingMonitor.Dispose();
        }
    }
}
