using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;
using Forms = System.Windows.Forms;

namespace BarracudaXControl
{
    /// <summary>
    /// 托盘左键打开的轻量状态浮窗。
    /// 所有显示内容都来自 MeterState，不在窗口内直接访问 HID。
    /// </summary>
    public partial class StatusFlyout : Window
    {
        private readonly BatteryMonitorService monitor;
        private readonly DispatcherTimer closeTimer;
        private bool reduceMotion;

        internal StatusFlyout(BatteryMonitorService monitor)
        {
            InitializeComponent();
            this.monitor = monitor;
            closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
            closeTimer.Tick += delegate
            {
                closeTimer.Stop();
                Hide();
            };
            Loaded += delegate
            {
                reduceMotion = SystemParameters.MenuAnimation == false;
                Surface.CornerRadius = new CornerRadius(ThemeHelper.IsWindows11 ? 8 : 2);
            };
            Deactivated += delegate { closeTimer.Start(); };
        }

        internal void Present(MeterState state, System.Drawing.Point screenPoint)
        {
            closeTimer.Stop();
            UpdateState(state);
            PositionNearTaskbar(screenPoint);
            Show();
            Activate();

            if (reduceMotion)
            {
                Opacity = 1;
                return;
            }

            Opacity = 0;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        }

        internal void UpdateState(MeterState state)
        {
            bool available = state.BatteryAvailable && state.DisplayBatteryPercent >= 0;
            ConnectionText.Text = state.HeadsetConnected
                ? "2.4G 在线"
                : state.ReceiverConnected ? "接收器已识别" : "未连接";
            ConnectionDot.Opacity = state.HeadsetConnected ? 1 : state.ReceiverConnected ? 0.68 : 0.32;
            PercentText.Text = available ? state.DisplayBatteryPercent.ToString() : "--";
            EnergyLevel.Width = available ? 276 * state.DisplayBatteryPercent / 100.0 : 0;
            ChargingText.Text = "充电中";
            ChargingPanel.Visibility = state.ChargingStatus == ChargingStatus.Charging ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = !state.HeadsetConnected
                ? state.ReceiverConnected ? "等待耳机" : "未连接"
                : state.ChargingStatus == ChargingStatus.Charging ? "正在充电" : state.ChargingStatus == ChargingStatus.NotCharging ? "未充电" : "状态未知";
            UpdatedText.Text = state.IsRefreshing
                ? "正在刷新"
                : state.LastSuccessfulUpdate == default(DateTime)
                    ? "等待设备"
                    : "更新于 " + state.LastSuccessfulUpdate.ToString("HH:mm");
            ChargeScan.Visibility = state.ChargingStatus == ChargingStatus.Charging ? Visibility.Visible : Visibility.Collapsed;
            if (state.ChargingStatus == ChargingStatus.Charging && !reduceMotion)
            {
                ChargeScan.Opacity = 0.72;
                var animation = new ThicknessAnimation
                {
                    From = new Thickness(-24, 0, 0, 0),
                    To = new Thickness(280, 0, 0, 0),
                    Duration = TimeSpan.FromSeconds(2.4),
                    RepeatBehavior = RepeatBehavior.Forever
                };
                ChargeScan.BeginAnimation(MarginProperty, animation);
            }
            else
            {
                ChargeScan.BeginAnimation(MarginProperty, null);
                ChargeScan.Opacity = 0;
            }
        }

        /// <summary>
        /// 将实际WPF浮窗渲染到PNG，供离线UI自检使用。
        /// 这不是另一套原型，而是正式控件本身的像素输出。
        /// </summary>
        internal void RenderTestImage(string outputPath, MeterState state)
        {
            ThemeHelper.Apply(System.Windows.Application.Current.Resources);
            UpdateState(state);
            Width = 320;
            Height = 218;
            Opacity = 1;
            Surface.Width = 320;
            Surface.Height = 218;
            Surface.Measure(new Size(320, 218));
            Surface.Arrange(new Rect(0, 0, 320, 218));
            Surface.UpdateLayout();

            var bitmap = new RenderTargetBitmap(320, 218, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(Surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream stream = File.Create(outputPath))
            {
                encoder.Save(stream);
            }
        }

        private void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            monitor.RequestRefresh(true);
        }

        /// <summary>
        /// 根据光标所在显示器的工作区和DPI定位浮窗。
        /// 用户点击的正是托盘图标，因此光标位置比猜测固定任务栏方向更可靠。
        /// </summary>
        private void PositionNearTaskbar(System.Drawing.Point point)
        {
            Forms.Screen screen = Forms.Screen.FromPoint(point);
            double scale = GetMonitorScale(point);
            double widthPixels = Width * scale;
            double heightPixels = Height * scale;
            System.Drawing.Rectangle work = screen.WorkingArea;
            System.Drawing.Rectangle bounds = screen.Bounds;

            double leftPixels;
            double topPixels;
            if (work.Bottom < bounds.Bottom)
            {
                leftPixels = Clamp(point.X - widthPixels + 18, work.Left + 8, work.Right - widthPixels - 8);
                topPixels = work.Bottom - heightPixels - 10;
            }
            else if (work.Top > bounds.Top)
            {
                leftPixels = Clamp(point.X - widthPixels + 18, work.Left + 8, work.Right - widthPixels - 8);
                topPixels = work.Top + 10;
            }
            else if (work.Left > bounds.Left)
            {
                leftPixels = work.Left + 10;
                topPixels = Clamp(point.Y - heightPixels + 18, work.Top + 8, work.Bottom - heightPixels - 8);
            }
            else
            {
                leftPixels = work.Right - widthPixels - 10;
                topPixels = Clamp(point.Y - heightPixels + 18, work.Top + 8, work.Bottom - heightPixels - 8);
            }

            Left = leftPixels / scale;
            Top = topPixels / scale;
        }

        private static double GetMonitorScale(System.Drawing.Point point)
        {
            try
            {
                var nativePoint = new NativeMethods.POINT { X = point.X, Y = point.Y };
                IntPtr monitor = NativeMethods.MonitorFromPoint(nativePoint, 2);
                uint dpiX;
                uint dpiY;
                if (monitor != IntPtr.Zero && NativeMethods.GetDpiForMonitor(monitor, 0, out dpiX, out dpiY) == 0)
                {
                    return Math.Max(1.0, dpiX / 96.0);
                }
            }
            catch
            {
            }
            return 1.0;
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        protected override void OnDeactivated(EventArgs e)
        {
            base.OnDeactivated(e);
            closeTimer.Start();
        }
    }
}
