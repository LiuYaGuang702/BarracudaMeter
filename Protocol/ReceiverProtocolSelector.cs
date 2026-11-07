// 根据有效响应选择已知的只读协议布局，而不是把 USB PID 当成协议本身。
// 缓存只保存在当前进程，并以 HID 接口路径区分设备；不缓存电量或连接数值。
using System;
using System.Collections.Generic;

namespace BarracudaXControl
{
    internal enum ReceiverProtocolLayout
    {
        Layout0552,
        Layout0550
    }

    /// <summary>为连接和电量共用协议探测结果；通信失败时允许重新探测另一布局。</summary>
    internal sealed class ReceiverProtocolSelector
    {
        private readonly object selectionLock = new object();
        private readonly Dictionary<string, ReceiverProtocolLayout> layouts =
            new Dictionary<string, ReceiverProtocolLayout>(StringComparer.OrdinalIgnoreCase);

        // read 只负责一种布局的实际通信，返回值须先通过帧解析器，再由本类检查取值。
        internal delegate bool LayoutReader(ReceiverProtocolLayout layout, out int value);

        /// <summary>连接只接受 0/1；明确离线也是有效响应，不再尝试另一协议。</summary>
        internal bool TryReadConnection(string devicePath, ushort productId, LayoutReader read,
            out bool connected)
        {
            int value;
            bool success = TryRead(devicePath, productId, read,
                delegate(int candidate) { return candidate == 0 || candidate == 1; }, out value);
            connected = success && value == 1;
            return success;
        }

        /// <summary>电量必须处于 0..100，失败返回 -1，不把错误显示成零电量。</summary>
        internal bool TryReadBattery(string devicePath, ushort productId, LayoutReader read,
            out int percent)
        {
            return TryRead(devicePath, productId, read,
                delegate(int candidate) { return candidate >= 0 && candidate <= 100; }, out percent);
        }

        private bool TryRead(string devicePath, ushort productId, LayoutReader read,
            Predicate<int> valid, out int value)
        {
            lock (selectionLock)
            {
                // PID 仅影响首次顺序。054E 必须能在 0552 失败后使用 0550 布局；
                // 成功过的接口优先复用，避免每次刷新都重复超时。
                ReceiverProtocolLayout first;
                if (!layouts.TryGetValue(devicePath, out first))
                {
                    first = productId == 0x0550
                        ? ReceiverProtocolLayout.Layout0550 : ReceiverProtocolLayout.Layout0552;
                }
                ReceiverProtocolLayout second = first == ReceiverProtocolLayout.Layout0550
                    ? ReceiverProtocolLayout.Layout0552 : ReceiverProtocolLayout.Layout0550;

                foreach (ReceiverProtocolLayout layout in new[] { first, second })
                {
                    int candidate;
                    if (read(layout, out candidate) && valid(candidate))
                    {
                        layouts[devicePath] = layout;
                        value = candidate;
                        return true;
                    }
                }

                // 两种协议均失败时丢弃旧选择，下次重新识别；不宣称所有设备都兼容，
                // 也不复用上次电量伪装成新响应。
                layouts.Remove(devicePath);
                value = -1;
                return false;
            }
        }
    }
}
