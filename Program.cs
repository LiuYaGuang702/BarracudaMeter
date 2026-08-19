using System;
using System.Windows;

namespace BarracudaXControl
{
    /// <summary>
    /// Windows 入口点。WPF 应用会接管消息循环，托盘图标保持后台常驻。
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            var application = new App();
            application.InitializeComponent();
            application.Run();
        }
    }
}

