/*
 * 文件名：BatterySampleSmoother.cs
 * 功能：把耳机 HID 返回的真实电量百分比变成更稳定的界面显示值。
 * 包含：
 *   1. 保存最近三次有效电量采样
 *   2. 使用三样本中位数过滤一次性的异常高值或低值
 *   3. 对相差 1% 的变化再做一次确认，减少 89%/90% 边界抖动
 *   4. 断线重连时清空旧样本，避免上一段连接污染新读数
 * 依赖：System、System.Collections.Generic。
 *
 * 设计边界：
 * - 这个类只平滑“显示值”，不会修改 DeviceController 读到的真实 SOC。
 * - 低电量通知继续使用原始百分比及原有的两次去抖，避免严重低电提醒被延迟。
 * - 算法不会把电量锁成只降不升，因此充电后的真实上升仍能显示出来。
 */

using System;
using System.Collections.Generic;

namespace BarracudaXControl
{
    /// <summary>
    /// 最近三次电量采样的滚动平滑器。
    /// 每个 MainForm 实例只创建一个对象，并在耳机断线时调用 Reset。
    /// </summary>
    internal sealed class BatterySampleSmoother
    {
        // 三个样本足以用中位数排除一次异常值，同时只带来较小的显示延迟。
        private const int WindowSize = 3;

        // Queue 按采样时间保存数值；达到三个后，每加入一个新值就移除最旧值。
        private readonly Queue<int> recentSamples = new Queue<int>(WindowSize);

        // displayedPercent 是目前已经交给主页、托盘和电量快捷键的稳定值。
        private int displayedPercent;

        // 1% 变化最容易由电压边界抖动造成。pending 字段要求相同方向的候选值
        // 连续出现两次后再更新，但 2% 以上的真实变化不会被这个规则锁住。
        private int pendingOnePercentValue = -1;
        private int pendingOnePercentCount;

        /// <summary>
        /// 当前窗口中的有效样本数。主要供离线单元测试确认 Reset 是否生效。
        /// </summary>
        internal int SampleCount
        {
            get { return recentSamples.Count; }
        }

        /// <summary>
        /// 加入一个 0～100 的原始百分比，并返回本次应显示的平滑值。
        /// 第一次采样立即显示；第二次先保留首值；从第三次开始使用滚动中位数。
        /// </summary>
        internal int AddSample(int rawPercent)
        {
            // 底层换算正常情况下已经限制范围，这里再次夹紧是为了防止测试数据、
            // 第三方库异常值或未来代码修改把负数/大于 100 的值送进界面。
            int safePercent = Math.Max(0, Math.Min(100, rawPercent));

            if (recentSamples.Count == 0)
            {
                // 第一次连接不能为了平滑而让用户空等 60 秒，所以立即采用首个读数。
                recentSamples.Enqueue(safePercent);
                displayedPercent = safePercent;
                ClearPendingOnePercentChange();
                return displayedPercent;
            }

            if (recentSamples.Count == 1)
            {
                recentSamples.Enqueue(safePercent);

                // 第二次只有两个数，还无法求真正的中位数。若只是相邻 1% 变化，
                // 先记作一次候选；第三个样本一致时即可确认，不必再多等一轮。
                if (Math.Abs(safePercent - displayedPercent) == 1)
                {
                    pendingOnePercentValue = safePercent;
                    pendingOnePercentCount = 1;
                }
                else
                {
                    ClearPendingOnePercentChange();
                }
                return displayedPercent;
            }

            // 保持窗口长度为三：先移除最旧值，再加入本次的新读数。
            if (recentSamples.Count >= WindowSize)
            {
                recentSamples.Dequeue();
            }
            recentSamples.Enqueue(safePercent);

            // 三个整数排序后的中间值就是中位数。一次偶发的 20% 或 100% 异常
            // 会落到两端，不会直接出现在用户看到的电量上。
            int[] orderedSamples = recentSamples.ToArray();
            Array.Sort(orderedSamples);
            int medianPercent = orderedSamples[1];

            return ApplyMedianCandidate(medianPercent);
        }

        /// <summary>
        /// 清空上一段连接的全部状态。
        /// 耳机重新连接后，下一次 AddSample 会像首次启动一样立即显示新读数。
        /// </summary>
        internal void Reset()
        {
            recentSamples.Clear();
            displayedPercent = 0;
            ClearPendingOnePercentChange();
        }

        /// <summary>
        /// 把三样本中位数转换为最终显示值。
        /// 只有 1% 的变化需要连续确认；更大的变化直接采用中位数，保留真实升降。
        /// </summary>
        private int ApplyMedianCandidate(int medianPercent)
        {
            int difference = Math.Abs(medianPercent - displayedPercent);
            if (difference == 0)
            {
                // 候选值回到当前显示值，说明上一次 1% 变化没有持续，应取消等待。
                ClearPendingOnePercentChange();
                return displayedPercent;
            }

            if (difference >= 2)
            {
                // 大于等于 2% 的变化已经通过三样本中位数确认，可能是真实耗电、
                // 充电或负载改变，不能为了“看起来稳定”而长期锁住旧值。
                displayedPercent = medianPercent;
                ClearPendingOnePercentChange();
                return displayedPercent;
            }

            // difference 只能是 1。相同候选连续出现就累加，否则重新开始确认。
            if (pendingOnePercentValue == medianPercent)
            {
                pendingOnePercentCount++;
            }
            else
            {
                pendingOnePercentValue = medianPercent;
                pendingOnePercentCount = 1;
            }

            if (pendingOnePercentCount >= 2)
            {
                displayedPercent = medianPercent;
                ClearPendingOnePercentChange();
            }
            return displayedPercent;
        }

        /// <summary>
        /// 清除相邻 1% 变化的临时候选，不影响最近三个原始样本。
        /// </summary>
        private void ClearPendingOnePercentChange()
        {
            pendingOnePercentValue = -1;
            pendingOnePercentCount = 0;
        }
    }
}
