using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace BarracudaXControl
{
    /// <summary>
    /// 负责生成托盘中使用的16×16像素图标。
    /// 图标直接显示数字，让用户不用打开浮窗就能看到电量。
    /// </summary>
    internal static class TrayIconRenderer
    {
        public static Icon Create(MeterState state)
        {
            int percent = state.BatteryAvailable ? state.DisplayBatteryPercent : -1;
            bool charging = state.ChargingStatus == ChargingStatus.Charging;
            bool low = percent >= 0 && percent <= 20;

            using (Bitmap bitmap = new Bitmap(32, 32))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    // 托盘图标带透明背景，ClearType 的彩色子像素会让缩小后的数字
                    // 发虚甚至近似不可见；AntiAliasGridFit 在深浅任务栏上都更清楚。
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    graphics.Clear(Color.Transparent);

                    Color normalColor = ThemeHelper.IsLightTheme()
                        ? Color.FromArgb(24, 30, 24)
                        : Color.White;
                    Color color = percent < 0
                        ? Color.FromArgb(155, 165, 155)
                        : (charging ? Color.FromArgb(68, 214, 44) : (low ? Color.FromArgb(240, 92, 78) : normalColor));

                    string text = percent < 0 ? "--" : Math.Min(100, percent).ToString();
                    // 32px 位图最终通常按 16px 显示，因此这里使用接近两倍的字号。
                    // 旧值缩放后只有约 5px 高，是用户几乎看不到图标的主要原因。
                    using (Font font = new Font("Segoe UI", text.Length > 2 ? 14.5f : 19.0f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (Brush brush = new SolidBrush(color))
                    {
                        SizeF size = graphics.MeasureString(text, font);
                        graphics.DrawString(text, font, brush, (32 - size.Width) / 2f, (32 - size.Height) / 2f - 1f);
                    }

                    // 充电点是唯一的附加装饰，用于在不扩大图标的情况下表达充电状态。
                    if (charging)
                    {
                        using (Brush brush = new SolidBrush(Color.FromArgb(68, 214, 44)))
                        {
                            graphics.FillEllipse(brush, 25, 24, 5, 5);
                        }
                    }
                }

                IntPtr iconPointer = bitmap.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(iconPointer).Clone();
                }
                finally
                {
                    NativeMethods.DestroyIcon(iconPointer);
                }
            }
        }
    }
}
