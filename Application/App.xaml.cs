using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using Microsoft.Win32;

namespace BarracudaXControl
{
    /// <summary>
    /// Barracuda Meter 的后台应用入口。
    /// 应用没有传统主窗口，生命周期由托盘图标和显式“退出”菜单管理。
    /// </summary>
    public partial class App : System.Windows.Application
    {
        private static Mutex singleInstanceMutex;
        private static EventWaitHandle activationEvent;
        private Thread activationThread;
        private HwndSource trayMessageSource;
        private uint taskbarCreatedMessage;
        private volatile bool shuttingDown;
        private NotifyIcon trayIcon;
        private ContextMenuStrip trayMenu;
        private BatteryMonitorService monitor;
        private MeterSettings settings;
        private StatusFlyout flyout;
        private MeterState lastState = new MeterState();
        private NotificationTracker notificationTracker = new NotificationTracker();
        private ToolStripMenuItem connectionItem;
        private ToolStripMenuItem batteryItem;
        private ToolStripMenuItem chargingItem;
        private ToolStripMenuItem lowBatteryItem;
        private ToolStripMenuItem autoAudioSwitchItem;
        private readonly AutomaticAudioSwitcher automaticAudioSwitcher =
            new AutomaticAudioSwitcher();
        private System.Windows.Threading.DispatcherTimer audioSwitchTimer;
        private bool audioSwitchPollInProgress;
        private string lastAudioSwitchError = string.Empty;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            string offlineTestPath = FindOutputArgument(e.Args, "--self-test-output=");
            if (!string.IsNullOrEmpty(offlineTestPath))
            {
                SelfTests.RunOffline(offlineTestPath);
                Shutdown();
                return;
            }

            string deviceTestPath = FindOutputArgument(e.Args, "--device-test-output=");
            if (!string.IsNullOrEmpty(deviceTestPath))
            {
                SelfTests.RunDevice(deviceTestPath);
                Shutdown();
                return;
            }

            string protocolTestPath = FindOutputArgument(
                e.Args,
                "--protocol-test-output=");
            if (!string.IsNullOrEmpty(protocolTestPath))
            {
                SelfTests.RunProtocolDiagnostics(protocolTestPath);
                Shutdown();
                return;
            }

            string audioDeviceTestPath = FindOutputArgument(
                e.Args,
                "--audio-device-test-output=");
            if (!string.IsNullOrEmpty(audioDeviceTestPath))
            {
                SelfTests.RunAudioDeviceReadOnly(audioDeviceTestPath);
                Shutdown();
                return;
            }

            string uiTestPath = FindOutputArgument(e.Args, "--ui-test-output=");
            if (!string.IsNullOrEmpty(uiTestPath))
            {
                BatteryMonitorService testMonitor = null;
                StatusFlyout testFlyout = null;
                try
                {
                    ThemeHelper.Apply(Resources);
                    testMonitor = new BatteryMonitorService();
                    testFlyout = new StatusFlyout(testMonitor);
                    testFlyout.RenderTestImage(
                        uiTestPath,
                        new MeterState
                        {
                            ReceiverConnected = true,
                            HeadsetConnected = true,
                            BatteryAvailable = true,
                            RawBatteryPercent = 88,
                            DisplayBatteryPercent = 88,
                            ChargingStatus = ChargingStatus.Charging,
                            LastSuccessfulUpdate = DateTime.Now
                        });
                    // 输出一个确定的标记，便于无控制台的 WinExe 被脚本验证。
                    File.WriteAllText(
                        uiTestPath + ".result",
                        "UI_TEST=PASS",
                        Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    // UI 渲染失败时也必须落盘，否则调用方只能看到“没有截图”，
                    // 无法区分参数错误、WPF 环境问题和真正的控件回归。
                    try
                    {
                        File.WriteAllText(
                            uiTestPath + ".result",
                            "UI_TEST=FAIL\r\n" + ex,
                            Encoding.UTF8);
                    }
                    catch
                    {
                    }
                }
                finally
                {
                    if (testFlyout != null)
                    {
                        testFlyout.Close();
                    }
                    if (testMonitor != null)
                    {
                        testMonitor.Dispose();
                    }
                }
                Shutdown();
                return;
            }

            const string mutexName = "Personal.BarracudaMeter.SingleInstance";
            bool createdNew;
            singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
            if (!createdNew)
            {
                // 第二个进程只打开了现有互斥体，并没有取得所有权。这里只关闭自己的
                // 句柄，让 OnExit 不再调用 ReleaseMutex，否则正常重复启动也会崩溃。
                singleInstanceMutex.Dispose();
                singleInstanceMutex = null;
                try
                {
                    using (EventWaitHandle existing = EventWaitHandle.OpenExisting(
                        "Personal.BarracudaMeter.ShowFlyout"))
                    {
                        existing.Set();
                    }
                }
                catch
                {
                }
                Shutdown();
                return;
            }

            activationEvent = new EventWaitHandle(
                false,
                EventResetMode.AutoReset,
                "Personal.BarracudaMeter.ShowFlyout");

            // Windows 10/11 的按显示器 DPI 缩放需要在创建任何窗口前设置。
            NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4));
            ThemeHelper.Apply(Resources);
            settings = MeterSettings.Load();
            monitor = new BatteryMonitorService();
            flyout = new StatusFlyout(monitor);
            BuildTrayMenu();
            // NotifyIcon 必须先拿到有效图标，再注册到通知区域。若先设置 Visible，
            // 某些 Windows 任务栏版本会忽略这次注册，但进程仍会正常留在后台。
            trayIcon = new NotifyIcon
            {
                Text = "梭鱼 X 电量助手",
                Icon = TrayIconRenderer.Create(lastState),
                ContextMenuStrip = trayMenu
            };
            trayIcon.MouseClick += TrayIcon_MouseClick;
            trayIcon.Visible = true;

            CreateTrayMessageWindow();

            // 等 WPF 消息循环进入空闲状态后重新提交一次图标。这样可以处理 Explorer
            // 尚未准备好通知区域时应用已经启动的情况，且不会创建普通任务栏窗口。
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(EnsureTrayIconRegistered));
            SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            monitor.StateChanged += Monitor_StateChanged;
            monitor.Start();

            // 电量保持 30 秒刷新；音频切换只额外读取轻量连接状态，2.5 秒响应耳机开关机。
            // DispatcherTimer 的 Tick 在 WPF UI 线程执行，真正的 USB 查询会转到后台任务，
            // 因此官方 DLL 的等待时间不会卡住托盘菜单和浮窗动画。
            audioSwitchTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(2500)
            };
            audioSwitchTimer.Tick += AudioSwitchTimer_Tick;
            audioSwitchTimer.Start();
            Dispatcher.BeginInvoke(new Action(PollAudioSwitchAsync));
            ApplyMenuTheme();
            activationThread = new Thread(ActivationLoop)
            {
                IsBackground = true,
                Name = "BarracudaMeter-Activation"
            };
            activationThread.Start();
        }

        private void CreateTrayMessageWindow()
        {
            taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");
            var parameters = new HwndSourceParameters("BarracudaMeterTrayHost")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ExtendedWindowStyle = NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate
            };
            trayMessageSource = new HwndSource(parameters);
            trayMessageSource.AddHook(TrayMessageWindowProc);
        }

        private IntPtr TrayMessageWindowProc(
            IntPtr hwnd,
            int message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if ((uint)message == taskbarCreatedMessage)
            {
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    new Action(EnsureTrayIconRegistered));
            }
            return IntPtr.Zero;
        }

        private void EnsureTrayIconRegistered()
        {
            if (trayIcon == null || shuttingDown)
            {
                return;
            }

            trayIcon.Visible = false;
            trayIcon.Visible = true;
        }

        /// <summary>
        /// 第二次启动只发送一个本机命名事件；已有实例收到后在UI线程显示浮窗。
        /// 这样既保持单实例，也不会让用户误以为第二次双击没有反应。
        /// </summary>
        private void ActivationLoop()
        {
            while (!shuttingDown && activationEvent != null)
            {
                if (!activationEvent.WaitOne(500))
                {
                    continue;
                }
                if (shuttingDown)
                {
                    return;
                }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (flyout != null)
                    {
                        flyout.Present(lastState, Cursor.Position);
                    }
                }));
            }
        }

        private static string FindOutputArgument(string[] arguments, string prefix)
        {
            foreach (string argument in arguments)
            {
                if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return argument.Substring(prefix.Length).Trim('"');
                }
            }
            return null;
        }

        private void BuildTrayMenu()
        {
            trayMenu = new ContextMenuStrip();
            connectionItem = new ToolStripMenuItem("梭鱼 X · 未连接") { Enabled = false };
            batteryItem = new ToolStripMenuItem("电量：--%") { Enabled = false };
            chargingItem = new ToolStripMenuItem("状态未知") { Enabled = false };
            ToolStripMenuItem refreshItem = new ToolStripMenuItem("立即刷新");
            refreshItem.Click += delegate { monitor.RequestRefresh(true); };
            lowBatteryItem = new ToolStripMenuItem("低电量通知") { CheckOnClick = true, Checked = settings.LowBatteryNotificationsEnabled };
            lowBatteryItem.CheckedChanged += delegate
            {
                settings.LowBatteryNotificationsEnabled = lowBatteryItem.Checked;
                settings.Save();
            };
            autoAudioSwitchItem = new ToolStripMenuItem("自动切换音频")
            {
                CheckOnClick = true,
                Checked = settings.AutoSwitchAudioDevice
            };
            autoAudioSwitchItem.CheckedChanged += delegate
            {
                settings.AutoSwitchAudioDevice = autoAudioSwitchItem.Checked;
                settings.Save();

                // 关闭开关时也必须执行一次状态机，让仍由本程序控制的三个音频角色
                // 立即恢复到连接耳机前的设备，而不是等耳机真正断开。
                PollAudioSwitchAsync();
            };
            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += delegate { Shutdown(); };
            trayMenu.Items.Add(connectionItem);
            trayMenu.Items.Add(batteryItem);
            trayMenu.Items.Add(chargingItem);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(refreshItem);
            trayMenu.Items.Add(lowBatteryItem);
            trayMenu.Items.Add(autoAudioSwitchItem);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(exitItem);
        }

        private void TrayIcon_MouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || flyout == null)
            {
                return;
            }

            System.Drawing.Point point = Cursor.Position;
            flyout.Present(lastState, point);
        }

        private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                ThemeHelper.Apply(Resources);
                ApplyMenuTheme();
                ApplyState(lastState);
            }));
        }

        private void ApplyMenuTheme()
        {
            if (trayMenu == null)
            {
                return;
            }

            bool light = ThemeHelper.IsLightTheme();
            trayMenu.BackColor = light ? System.Drawing.Color.FromArgb(248, 249, 248) : System.Drawing.Color.FromArgb(31, 34, 31);
            trayMenu.ForeColor = light ? System.Drawing.Color.FromArgb(25, 30, 25) : System.Drawing.Color.FromArgb(240, 243, 240);
            trayMenu.Font = new Font("Segoe UI", 9.0f, System.Drawing.FontStyle.Regular);
            foreach (ToolStripItem item in trayMenu.Items)
            {
                item.BackColor = trayMenu.BackColor;
                item.ForeColor = item.Enabled ? trayMenu.ForeColor : (light ? System.Drawing.Color.FromArgb(95, 103, 95) : System.Drawing.Color.FromArgb(155, 163, 155));
            }
        }

        private void Monitor_StateChanged(object sender, MeterStateChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action<MeterState>(ApplyState), e.State);
        }

        /// <summary>
        /// 音频定时器只负责启动一次异步轮询。上一轮未完成时跳过本轮，避免 USB 查询堆积。
        /// </summary>
        private void AudioSwitchTimer_Tick(object sender, EventArgs e)
        {
            PollAudioSwitchAsync();
        }

        /// <summary>
        /// 读取真实 2.4G 连接状态，再让自动切换状态机决定接管、恢复或尊重手动选择。
        /// </summary>
        private async void PollAudioSwitchAsync()
        {
            if (shuttingDown || audioSwitchPollInProgress || settings == null)
            {
                return;
            }

            // 功能关闭且没有遗留恢复现场时完全停止查询，避免不必要地访问接收器。
            if (!settings.AutoSwitchAudioDevice &&
                !settings.AudioSwitchSessionActive &&
                !settings.AudioSwitchManualOverrideActive)
            {
                return;
            }

            audioSwitchPollInProgress = true;
            try
            {
                HeadsetLinkSnapshot link = await Task.Run(
                    delegate { return monitor.ReadConnectionStatus(); });
                // 超时或未知状态不是断线证据，不应来回恢复/接管声音输出；
                // 退出后的异步结果也不能再次更改用户默认播放设备。
                if (shuttingDown || (link.ReceiverConnected && !link.ConnectionStatusKnown))
                {
                    return;
                }
                bool usbHeadsetConnected =
                    link.ReceiverConnected && link.HeadsetConnected;

                // await 后回到 WPF Dispatcher，PolicyConfig COM 调用因此在 STA UI 线程执行。
                AutomaticAudioSwitchResult result = automaticAudioSwitcher.Poll(
                    usbHeadsetConnected,
                    settings);
                if (result.SettingsChanged)
                {
                    settings.Save();
                }

                // 自动切换失败不能影响电量监控；相同错误只通知一次，避免每轮弹窗。
                if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                {
                    if (!string.Equals(
                        lastAudioSwitchError,
                        result.ErrorMessage,
                        StringComparison.Ordinal))
                    {
                        lastAudioSwitchError = result.ErrorMessage;
                        if (trayIcon != null)
                        {
                            trayIcon.ShowBalloonTip(
                                3500,
                                "梭鱼 X",
                                result.ErrorMessage,
                                ToolTipIcon.Warning);
                        }
                    }
                }
                else
                {
                    lastAudioSwitchError = string.Empty;
                }
            }
            catch (Exception ex)
            {
                // async void 事件中的异常不能向 Dispatcher 泄漏，否则会结束整个托盘程序。
                lastAudioSwitchError = "自动切换音频失败：" + ex.Message;
            }
            finally
            {
                audioSwitchPollInProgress = false;
            }
        }

        private void ApplyState(MeterState state)
        {
            lastState = state;
            if (trayIcon != null)
            {
                Icon oldIcon = trayIcon.Icon;
                trayIcon.Icon = TrayIconRenderer.Create(state);
                if (oldIcon != null)
                {
                    oldIcon.Dispose();
                }
                trayIcon.Text = BuildTooltip(state);
            }

            if (connectionItem != null)
            {
                connectionItem.Text = state.HeadsetConnected
                    ? "梭鱼 X · 2.4G 在线"
                    : state.ReceiverConnected ? "梭鱼 X · 接收器已识别" : "梭鱼 X · 未连接";
                batteryItem.Text = state.BatteryAvailable ? "电量：" + state.DisplayBatteryPercent + "%" : "电量：--%";
                chargingItem.Text = state.ChargingStatus == ChargingStatus.Charging ? "正在充电" : state.ChargingStatus == ChargingStatus.NotCharging ? "未充电" : "状态未知";
            }

            if (flyout != null && flyout.IsVisible)
            {
                flyout.UpdateState(state);
            }

            MeterNotificationKind notification = notificationTracker.Evaluate(state, settings.LowBatteryNotificationsEnabled);
            if (notification != MeterNotificationKind.None)
            {
                ShowNotification(notification, state);
            }
        }

        private void ShowNotification(MeterNotificationKind kind, MeterState state)
        {
            if (trayIcon == null)
            {
                return;
            }

            string title = "梭鱼 X";
            string message;
            if (kind == MeterNotificationKind.LowBattery)
            {
                message = "电量低于 20%，请及时充电。";
            }
            else if (kind == MeterNotificationKind.ChargingStarted)
            {
                message = "已开始充电。";
            }
            else
            {
                message = "电量已充满。";
            }
            trayIcon.ShowBalloonTip(3500, title, message, ToolTipIcon.Info);
        }

        private static string BuildTooltip(MeterState state)
        {
            string connection = state.HeadsetConnected
                ? "2.4G 在线"
                : state.ReceiverConnected ? "接收器已识别" : "未连接";
            string battery = state.BatteryAvailable ? state.DisplayBatteryPercent + "%" : "--%";
            string charging = state.ChargingStatus == ChargingStatus.Charging ? "正在充电" : state.ChargingStatus == ChargingStatus.NotCharging ? "未充电" : "状态未知";
            return "梭鱼 X | " + connection + " | " + battery + " | " + charging;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            shuttingDown = true;
            if (audioSwitchTimer != null)
            {
                audioSwitchTimer.Stop();
                audioSwitchTimer.Tick -= AudioSwitchTimer_Tick;
                audioSwitchTimer = null;
            }
            if (activationEvent != null)
            {
                activationEvent.Set();
            }
            if (monitor != null)
            {
                monitor.StateChanged -= Monitor_StateChanged;
                monitor.Dispose();
                monitor = null;
            }
            SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            if (trayMenu != null)
            {
                trayMenu.Dispose();
                trayMenu = null;
            }
            if (trayMessageSource != null)
            {
                trayMessageSource.RemoveHook(TrayMessageWindowProc);
                trayMessageSource.Dispose();
                trayMessageSource = null;
            }
            if (singleInstanceMutex != null)
            {
                singleInstanceMutex.ReleaseMutex();
                singleInstanceMutex.Dispose();
                singleInstanceMutex = null;
            }
            if (activationThread != null && activationThread != Thread.CurrentThread)
            {
                activationThread.Join(1200);
                activationThread = null;
            }
            if (activationEvent != null)
            {
                activationEvent.Dispose();
                activationEvent = null;
            }
            base.OnExit(e);
        }
    }
}
