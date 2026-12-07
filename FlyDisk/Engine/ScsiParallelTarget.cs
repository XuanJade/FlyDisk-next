// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Diagnostics;
using System.Threading;
using SCSI;
using Utilities;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 【W8.1 P0】SCSI 命令队列的**可观测外壳**：单 worker、严格 FIFO，行为与库里的
    /// <c>SCSITarget</c> 一致，只是多记两段时间。
    ///
    /// **为什么需要这一层**：库的 <c>ProcessCommandQueue</c> 是私有方法，命令从"入队"到
    /// "开始执行"等了多久、执行本身花了多久，外面一概看不见。而 W8.1 要回答的第一个问题是
    /// "4K 命中 154 µs 里，有多少是我们的层（缓存查找 + 拷贝），多少是排队与线程跳"——
    /// 没有这两个数，后面的拆锁与并行只能靠猜。
    ///
    /// **P0 刻意不改变任何行为**：
    /// * 单线程、FIFO —— 与库里一模一样（同 LBA 写序、read-after-write 的既有语义原样保留）；
    /// * 队列**不排空** —— 停止时仍靠 <see cref="CachedPhysicalDisk.Close"/> 让残余命令快速失败并
    ///   正常递减 <c>RunningSCSICommands</c>；若在这里 Stop 队列，未执行的命令永远不会回调，
    ///   登出时的 <c>WaitUntilZero</c> 会白等 10 秒（见 <c>TargetService.StopCore</c> 的注释）。
    ///
    /// 后续阶段会在这层上加东西（P1：读路径出锁 + 源盘 OVERLAPPED 通道；P2：命中快路内联），
    /// 所以从 P0 起就把它做成独立类型，**不去改 fork**（<see cref="SCSITargetInterface"/> 是公开的，
    /// <see cref="ISCSITarget"/> 接受任意实现）。
    /// </summary>
    public sealed class ScsiParallelTarget : SCSITargetInterface
    {
        /// <summary>一条待执行命令：库的 <c>SCSICommand</c> 是私有的，这里另建一份同样的载荷</summary>
        private sealed class WorkItem
        {
            public byte[] CommandBytes = Array.Empty<byte>();
            public LUNStructure Lun;
            public byte[] Data = Array.Empty<byte>();
            public object? Task;
            public OnCommandCompleted? Callback;
            public long EnqueuedTicks;
        }

        private readonly VirtualSCSITarget _inner;
        private readonly BlockingQueue<WorkItem> _queue = new BlockingQueue<WorkItem>();
        private readonly Thread _worker;

        // 计时（Stopwatch 时间戳，报告时再换算成微秒）
        private long _commands;
        private long _queueWaitTicks;
        private long _execTicks;
        private long _queueDepth;
        private long _peakQueueDepth;

        /// <param name="inner">真正干活的 SCSI 目标（<see cref="VirtualSCSITarget"/> 在 FlyDisk 里就是 LUN 后端）</param>
        public ScsiParallelTarget(VirtualSCSITarget inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));

            // INQUIRY 三个事件由内层产生，这里原样转出去（ISCSITarget 会订这层）。
            // 事件声明里已经给了空委托，所以不需要判空。
            _inner.OnStandardInquiry += (_, args) => OnStandardInquiry(this, args);
            _inner.OnUnitSerialNumberInquiry += (_, args) => OnUnitSerialNumberInquiry(this, args);
            _inner.OnDeviceIdentificationInquiry += (_, args) => OnDeviceIdentificationInquiry(this, args);

            _worker = new Thread(ProcessQueue)
            {
                IsBackground = true,
                Name = "FlyDisk.ScsiTarget",
            };
            _worker.Start();
        }

        #region 队列与执行

        /// <summary>
        /// 入队（由接收线程调用）。**不在接收线程上执行**：读未命中会阻塞几十毫秒，
        /// 那样会把整条连接后面的命令一起堵住（正是 issue #18 的形态）。
        /// </summary>
        public void QueueCommand(byte[] commandBytes, LUNStructure lun, byte[] data, object task,
            OnCommandCompleted OnCommandCompleted)
        {
            var item = new WorkItem
            {
                CommandBytes = commandBytes,
                Lun = lun,
                Data = data,
                Task = task,
                Callback = OnCommandCompleted,
                EnqueuedTicks = Stopwatch.GetTimestamp(),
            };

            long depth = Interlocked.Increment(ref _queueDepth);
            NotePeakDepth(depth);
            _queue.Enqueue(item);
        }

        /// <summary>worker：取一条、执行一条、回调一条。与库的 <c>ProcessCommandQueue</c> 同构</summary>
        private void ProcessQueue()
        {
            while (true)
            {
                WorkItem? item;
                if (!_queue.TryDequeue(out item) || item == null) return;   // 队列被 Stop

                Interlocked.Decrement(ref _queueDepth);
                long begin = Stopwatch.GetTimestamp();
                Interlocked.Add(ref _queueWaitTicks, begin - item.EnqueuedTicks);

                byte[] response;
                SCSIStatusCodeName status;
                try
                {
                    status = _inner.ExecuteCommand(item.CommandBytes, item.Lun, item.Data, out response);
                }
                catch (Exception ex)
                {
                    // 与库的行为一致：这条线程上的异常会带走进程（上层只兜底 IOException /
                    // ArgumentOutOfRangeException）。这里只补一条现场，然后原样抛出。
                    LogService.DebugFile($"[W8.1] SCSI 命令执行异常（{ex.GetType().Name}）：{ex.Message}");
                    throw;
                }

                Interlocked.Add(ref _execTicks, Stopwatch.GetTimestamp() - begin);
                Interlocked.Increment(ref _commands);
                item.Callback?.Invoke(status, response, item.Task!);
            }
        }

        /// <summary>停掉队列（**测试与将来的受控收尾用**；正常停止流程不要调，见类注释）</summary>
        public void Stop() => _queue.Stop();

        /// <summary>同步执行一条命令（接口要求；服务器自己不调这条，测试用）</summary>
        public SCSIStatusCodeName ExecuteCommand(byte[] commandBytes, LUNStructure lun, byte[] data,
            out byte[] response)
            => _inner.ExecuteCommand(commandBytes, lun, data, out response);

        /// <summary>
        /// 向发起端报告的写缓存标志（Caching 页 WCE）。
        /// **必须转发**：<c>ISCSITarget.WriteCacheEnabled</c> 的 setter 只认内部的
        /// <c>VirtualSCSITarget</c>，包了一层以后它会静默变成空操作——极速模式下那等于
        /// 我们做 RAM 写回却告诉 Windows "没有写缓存"，FLUSH 会被当成不必等待。
        /// </summary>
        public bool WriteCacheEnabled
        {
            get => _inner.WriteCacheEnabled;
            set => _inner.WriteCacheEnabled = value;
        }

        private void NotePeakDepth(long depth)
        {
            long peak = Interlocked.Read(ref _peakQueueDepth);
            while (depth > peak)
            {
                long observed = Interlocked.CompareExchange(ref _peakQueueDepth, depth, peak);
                if (observed == peak) return;
                peak = observed;
            }
        }

        #endregion

        #region 统计

        /// <summary>已执行完的命令数（回调之前计一次）</summary>
        public long CommandCount => Interlocked.Read(ref _commands);

        /// <summary>排队等待的平均微秒数（入队 → 开始执行）</summary>
        public double AverageQueueWaitMicroseconds => AverageMicroseconds(ref _queueWaitTicks);

        /// <summary>执行的平均微秒数（开始执行 → 出结果，含缓存查找与回源）</summary>
        public double AverageExecMicroseconds => AverageMicroseconds(ref _execTicks);

        /// <summary>观测到的队列深度峰值（≈ 发起端压进来的未完成命令数）</summary>
        public long PeakQueueDepth => Interlocked.Read(ref _peakQueueDepth);

        /// <summary>当前积压的命令数</summary>
        public long CurrentQueueDepth => Interlocked.Read(ref _queueDepth);

        private double AverageMicroseconds(ref long ticksField)
        {
            long count = CommandCount;
            if (count <= 0) return 0;
            return Interlocked.Read(ref ticksField) * 1_000_000.0 / Stopwatch.Frequency / count;
        }

        #endregion

        #region SCSI 事件（转发内层）

        public event EventHandler<StandardInquiryEventArgs> OnStandardInquiry = delegate { };
        public event EventHandler<UnitSerialNumberInquiryEventArgs> OnUnitSerialNumberInquiry = delegate { };
        public event EventHandler<DeviceIdentificationInquiryEventArgs> OnDeviceIdentificationInquiry = delegate { };

        #endregion
    }
}
