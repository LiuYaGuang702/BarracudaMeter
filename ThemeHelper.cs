using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace BarracudaXControl
{
    /// <summary>
    /// 读取 Windows 的应用主题，并向 WPF 动态资源写入对应颜色。
    /// 这样同一套布局可以同时服务 Windows 10/11 深色、浅色和高对比度模式。
    /// </summary>
    internal static class ThemeHelper
    {
        public static bool IsWindows11
        {
            get { return Environment.OSVersion.Version.Build >= 22000; }
        }

        public static bool IsLightTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object value = key == null ? null : key.GetValue("AppsUseLightTheme");
                    return value is int && (int)value != 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void Apply(ResourceDictionary resources)
        {
            if (SystemParameters.HighContrast)
            {
                resources["MeterSurfaceBrush"] = SystemColors.WindowBrush;
                resources["MeterBorderBrush"] = SystemColors.WindowTextBrush;
                resources["MeterTextBrush"] = SystemColors.WindowTextBrush;
                resources["MeterMutedBrush"] = SystemColors.GrayTextBrush;
                resources["MeterTrackBrush"] = SystemColors.ControlDarkBrush;
                resources["MeterIconSurfaceBrush"] = SystemColors.ControlBrush;
                resources["MeterAccentBrush"] = SystemColors.HighlightBrush;
                return;
            }

            bool light = IsLightTheme();
            resources["MeterSurfaceBrush"] = BrushFrom(light ? "#F4F6F4" : "#171B18");
            resources["MeterBorderBrush"] = BrushFrom(light ? "#D7DCD7" : "#2A312B");
            resources["MeterTextBrush"] = BrushFrom(light ? "#151915" : "#F3F6F3");
            resources["MeterMutedBrush"] = BrushFrom(light ? "#667066" : "#969E96");
            resources["MeterTrackBrush"] = BrushFrom(light ? "#D8DDD8" : "#303630");
            resources["MeterIconSurfaceBrush"] = BrushFrom(light ? "#E6F5E4" : "#203622");
            resources["MeterAccentBrush"] = BrushFrom("#44D62C");
        }

        private static SolidColorBrush BrushFrom(string value)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
            brush.Freeze();
            return brush;
        }
    }
}

