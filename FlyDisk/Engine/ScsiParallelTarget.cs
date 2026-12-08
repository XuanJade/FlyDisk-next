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
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 【W8.1】SCSI 命令队列：**读并行 + 其余串行**，同时是可观测外壳。
    ///
    /// **P0 阶段**只做同构外壳（单 worker、严格 FIFO）与计时；**P1 起**按命令类型分流：
    ///
    /// * **READ（0x08/0x28/0xA8/0x88）** → K 个读 worker（K = <c>ParallelWorkers</c>，默认 4）。
    ///   读-读之间没有共享状态，可以真并行。
    /// * **其余一切（写、SYNCHRONIZE CACHE、INQUIRY…）** → **同一个串行 worker**（严格 FIFO）。
    ///   写序、FLUSH 屏障、登录期的杂项命令全部保持今天的语义，一条都不改。
    ///
    /// **read-after-write 保护**：读在入队时记下"此刻已经入队了几条非读命令"，执行前等到这些命令
    /// **全部完成**才动手（<see cref="WaitForWritesBefore"/>）。否则一条读可能越过它前面那条写，
    /// 从缓存里拿到写之前的旧值——那是数据正确性问题，不是性能问题。
    ///
    /// **队列不排空**：停止时仍靠 <see cref="CachedPhysicalDisk.Close"/> 让残余命令快速失败并正常递减
    /// <c>RunningSCSICommands</c>；若在这里 Stop 队列，未执行的命令永远不会回调，
    /// 登出时的 <c>WaitUntilZero</c> 会白等 10 秒（见 <c>TargetService.StopCore</c> 的注释）。
    /// <see cref="Stop"/> 只给测试与将来的受控收尾用。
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
            /// <summary>入队那一刻已经入队了几条非读命令（读要等它们全部完成）</summary>
            public long WritesEnqueuedBefore;
        }

        /// <summary>
        /// 多消费者安全的小队列。
        ///
        /// **不能用库里的 <c>BlockingQueue</c>**：它只在"空 → 非空"那一下 Pulse 一次，
        /// 一次压进 4 条命令只会唤醒 1 个 worker，其余 3 条躺在队列里等下一次入队——
        /// 读并行会被悄悄吃掉（W8.1 的回归测试逮到过：4 条 120 ms 的读花了 514 ms）。
        /// 这里用 PulseAll，空转醒来的 worker 发现队列空就继续睡，代价只是几次无谓唤醒。
        /// </summary>
        private sealed class CommandQueue
        {
            private readonly Queue<WorkItem> _queue = new Queue<WorkItem>();
            private readonly object _lock = new object();
            private bool _stopped;

            public void Enqueue(WorkItem item)
            {
                lock (_lock)
                {
                    if (_stopped) return;
                    _queue.Enqueue(item);
                    // **只唤醒一个**：每次入队恰好一条命令，配一个 pulse。
                    // 之前用 PulseAll 是惊群——4 个 worker 每次全被叫醒、抢同一把锁再发现有 3 个没活干，
                    // 实测排队 106 µs vs 执行 23 µs（4.6 倍），比不加并行还慢。
                    // 丢 pulse 也不会卡住：pulse 丢失只发生在"没有 worker 在等"的时刻，
                    // 那种情况下队列非空，worker 干完活回来会直接拿到，不进 Wait。
                    Monitor.Pulse(_lock);
                }
            }

            public bool TryDequeue(out WorkItem? item)
            {
                lock (_lock)
                {
                    while (_queue.Count == 0)
                    {
                        if (_stopped)
                        {
                            item = null;
                            return false;
                        }
                        Monitor.Wait(_lock);
                    }
                    item = _queue.Dequeue();
                    return true;
                }
            }

            public void Stop()
            {
                lock (_lock)
                {
                    _stopped = true;
                    Monitor.PulseAll(_lock);
                }
            }
        }

        /// <summary>【W8.1 P2】内联执行的单条请求上限（字节）。超过就走 worker，别让接收线程等一次拷贝。</summary>
        private const int InlineMaxBytes = 64 * 1024;

        private readonly VirtualSCSITarget _inner;
        private readonly CachedPhysicalDisk? _disk;
        private long _inlineHits;
        private readonly CommandQueue _readQueue = new CommandQueue();
        private readonly CommandQueue _serialQueue = new CommandQueue();
        private readonly List<Thread> _workers = new List<Thread>();
        private readonly int _readWorkers;

        // 计时
        private long _commands;
        private long _queueWaitTicks;
        private long _execTicks;
        private long _queueDepth;
        private long _peakQueueDepth;

        // read-after-write 栅栏
        private readonly object _writeGate = new object();
        private long _writesEnqueued;
        private long _writesCompleted;

        /// <param name="inner">真正干活的 SCSI 目标（<see cref="VirtualSCSITarget"/> 在 FlyDisk 里就是 LUN 后端）</param>
        /// <param name="readWorkers">读 worker 数（1 = 退化成单 worker，与 P0 同构）</param>
        /// <param name="disk">
        /// 可选：LUN 后端。给了就启用**接收线程内联快路**（判断整段在 L1 后直接执行，
        /// 省掉"入队 + 唤醒 worker"两跳）。为 null 时行为与之前完全一致。
        /// </param>
        public ScsiParallelTarget(VirtualSCSITarget inner, int readWorkers = 1, CachedPhysicalDisk? disk = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _disk = disk;
            _readWorkers = Math.Clamp(readWorkers, 1, 16);

            // INQUIRY 三个事件由内层产生，这里原样转出去（ISCSITarget 会订这层）。
            _inner.OnStandardInquiry += (_, args) => OnStandardInquiry(this, args);
            _inner.OnUnitSerialNumberInquiry += (_, args) => OnUnitSerialNumberInquiry(this, args);
            _inner.OnDeviceIdentificationInquiry += (_, args) => OnDeviceIdentificationInquiry(this, args);

            for (int i = 0; i < _readWorkers; i++)
            {
                Thread worker = new Thread(() => ProcessReadQueue(i))
                {
                    IsBackground = true,
                    Name = _readWorkers == 1 ? "FlyDisk.ScsiTarget" : $"FlyDisk.ScsiRead{i}",
                };
                _workers.Add(worker);
                worker.Start();
            }

            Thread serial = new Thread(ProcessSerialQueue)
            {
                IsBackground = true,
                Name = "FlyDisk.ScsiSerial",
            };
            _workers.Add(serial);
            serial.Start();
        }

        #region 队列与执行

        /// <summary>READ(6/10/12/16) 的 CDB 首字节</summary>
        private static bool IsReadCommand(byte[] commandBytes)
        {
            if (commandBytes == null || commandBytes.Length == 0) return false;
            switch (commandBytes[0])
            {
                case 0x08: // READ(6)
                case 0x28: // READ(10)
                case 0xA8: // READ(12)
                case 0x88: // READ(16)
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 入队（由接收线程调用——**单线程**，所以这里的顺序就是 CmdSN 顺序）。
        /// 读与"其余"分流；读要记住自己前面排了几条非读命令，执行前等它们完成。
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

            // 【W8.1 P2】内联快路：纯 L1 命中的小读直接在接收线程上做完（不排队、不唤醒）。
            if (IsReadCommand(commandBytes) && TryExecuteInline(item)) return;

            long depth = Interlocked.Increment(ref _queueDepth);
            NotePeakDepth(depth);

            if (IsReadCommand(commandBytes))
            {
                item.WritesEnqueuedBefore = Volatile.Read(ref _writesEnqueued);
                _readQueue.Enqueue(item);
            }
            else
            {
                Interlocked.Increment(ref _writesEnqueued);
                _serialQueue.Enqueue(item);
            }
        }

        /// <summary>读 worker：等它前面的非读命令全部完成，再执行</summary>
        private void ProcessReadQueue(int index)
        {
            while (true)
            {
                WorkItem? item;
                if (!_readQueue.TryDequeue(out item) || item == null) return;

                WaitForWritesBefore(item.WritesEnqueuedBefore);
                ExecuteOne(item);
            }
        }

        /// <summary>串行 worker：写、FLUSH、以及其它一切非读命令，严格 FIFO</summary>
        private void ProcessSerialQueue()
        {
            while (true)
            {
                WorkItem? item;
                if (!_serialQueue.TryDequeue(out item) || item == null) return;

                ExecuteOne(item);

                lock (_writeGate)
                {
                    _writesCompleted++;
                    Monitor.PulseAll(_writeGate);
                }
            }
        }

        /// <summary>取一条、执行一条、回调一条（与库的 <c>ProcessCommandQueue</c> 同构）</summary>
        private void ExecuteOne(WorkItem item)
        {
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

        /// <summary>
        /// 等到"本读入队之前排进去的非读命令"全部执行完。
        /// 没有这条，读就可能越过它前面那条写，从缓存里拿到写之前的旧值（read-after-write 冒险）。
        /// </summary>
        private void WaitForWritesBefore(long writesEnqueuedBefore)
        {
            if (writesEnqueuedBefore <= 0) return;
            lock (_writeGate)
            {
                while (Volatile.Read(ref _writesCompleted) < writesEnqueuedBefore)
                {
                    Monitor.Wait(_writeGate, 1000);
                }
            }
        }

        /// <summary>放行所有在等写的读（只给停止/测试用，免得收尾时挂住）</summary>
        private void ReleaseWaitingReads()
        {
            lock (_writeGate)
            {
                _writesCompleted = Volatile.Read(ref _writesEnqueued);
                Monitor.PulseAll(_writeGate);
            }
        }


        #region 内联快路（W8.1 P2）

        /// <summary>
        /// 这条读能不能在**接收线程上**直接做完。
        /// 三个条件都满足才做，否则原样入队：
        /// ① 不超过 <see cref="InlineMaxBytes"/>（最坏情况下也就一次小拷贝）；
        /// ② 它之前入队的非读命令都已完成（read-after-write 不能靠接收线程去等）；
        /// ③ LUN 后端确认**整段在 L1 里**（写回缓冲为空 + 每块都在）。
        /// </summary>
        private bool TryExecuteInline(WorkItem item)
        {
            if (_disk == null) return false;
            if (!TryParseRead(item.CommandBytes, out long lba, out int sectors)) return false;
            if ((long)sectors * _disk.BytesPerSector > InlineMaxBytes) return false;
            if (Volatile.Read(ref _writesCompleted) < Volatile.Read(ref _writesEnqueued)) return false;
            if (!_disk.IsRangeCached(lba, sectors)) return false;

            try
            {
                ExecuteInline(item);
                return true;
            }
            catch (Exception ex)
            {
                // 预判与执行之间块被淘汰、或设备报错：交回 worker 走正常路径（那里会翻成 SCSI 状态）。
                LogService.DebugFile($"[W8.1] 内联执行失败，改走 worker（{ex.GetType().Name}）：{ex.Message}");
                return false;
            }
        }

        private void ExecuteInline(WorkItem item)
        {
            long begin = Stopwatch.GetTimestamp();
            SCSIStatusCodeName status = _inner.ExecuteCommand(item.CommandBytes, item.Lun, item.Data, out byte[] response);
            Interlocked.Add(ref _execTicks, Stopwatch.GetTimestamp() - begin);
            Interlocked.Increment(ref _commands);
            Interlocked.Increment(ref _inlineHits);
            item.Callback?.Invoke(status, response, item.Task!);
        }

        /// <summary>从 CDB 里取出 LBA 与传输块数（READ 6/10/12/16）。</summary>
        private static bool TryParseRead(byte[] cdb, out long lba, out int sectors)
        {
            lba = 0;
            sectors = 0;
            if (cdb == null || cdb.Length < 6) return false;

            switch (cdb[0])
            {
                case 0x08:   // READ(6)
                    lba = (long)(((cdb[1] & 0x1F) << 16) | (cdb[2] << 8) | cdb[3]);
                    sectors = cdb[4] == 0 ? 256 : cdb[4];
                    return true;

                case 0x28:   // READ(10)
                    if (cdb.Length < 10) return false;
                    lba = ((long)cdb[2] << 24) | ((long)cdb[3] << 16) | ((long)cdb[4] << 8) | cdb[5];
                    sectors = (cdb[7] << 8) | cdb[8];
                    return sectors > 0;

                case 0xA8:   // READ(12)
                    if (cdb.Length < 12) return false;
                    lba = ((long)cdb[2] << 24) | ((long)cdb[3] << 16) | ((long)cdb[4] << 8) | cdb[5];
                    sectors = (cdb[6] << 24) | (cdb[7] << 16) | (cdb[8] << 8) | cdb[9];
                    return sectors > 0;

                case 0x88:   // READ(16)
                    if (cdb.Length < 16) return false;
                    lba = ((long)cdb[2] << 56) | ((long)cdb[3] << 48) | ((long)cdb[4] << 40) | ((long)cdb[5] << 32) |
                          ((long)cdb[6] << 24) | ((long)cdb[7] << 16) | ((long)cdb[8] << 8) | cdb[9];
                    sectors = (cdb[10] << 24) | (cdb[11] << 16) | (cdb[12] << 8) | cdb[13];
                    return sectors > 0;

                default:
                    return false;
            }
        }

        /// <summary>在接收线程上直接执行完的读命令数</summary>
        public long InlineHitCount => Interlocked.Read(ref _inlineHits);

        #endregion

        /// <summary>停掉两条队列（**测试与受控收尾用**；正常停止流程不要调，见类注释）</summary>
        public void Stop()
        {
            ReleaseWaitingReads();
            _readQueue.Stop();
            _serialQueue.Stop();
        }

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

        /// <summary>读 worker 数（1 = 单 worker，与 P0 同构）</summary>
        public int ReadWorkerCount => _readWorkers;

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
