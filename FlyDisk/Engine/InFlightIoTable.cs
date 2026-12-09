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
using System.Threading;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 【W8.1 P1】在途读登记表：让"写在源盘上动手"之前能等到**同一片 LBA 上的读**离开。
    ///
    /// 为什么需要它：P1 把读路径拆成"锁内查缓存 / 锁外回源 / 锁内回填"以后，源盘上可能出现
    /// **写与读同时在飞**（写在 <c>_ioLock</c> 里写盘时，早先挂起的读正在锁外读盘）。同一片 LBA 上
    /// 读写交错会让读返回一次被写穿了一半的数据——虽然调用方通常不在乎（SCSI 允许乱序），
    /// 但我们会拿这份数据回填缓存，那就把"撕裂的数据"永久留在了缓存里。
    ///
    /// 规则只有一条：**写源盘之前，等所有与它重叠的在途读注销**。
    /// 注销路径（<see cref="EndRead"/>）**绝不取 <c>_ioLock</c>** —— 写是在 <c>_ioLock</c> 里等的，
    /// 若注销也要那把锁，就构成死锁。
    ///
    /// 反向保护（读等写）不在这里做：写从进 <c>_ioLock</c> 到释放都持着锁，新的读连相 1 都进不来；
    /// 已经在飞的读由本表等它退场。**写代次**另外由 <see cref="Generation"/> 负责：
    /// 读回填前对一下代次，变了就放弃回填（宁可少一次命中，不留陈旧副本）。
    /// </summary>
    public sealed class InFlightIoTable
    {
        private sealed class ReadEntry
        {
            public long StartBlock;
            public long EndBlock;
        }

        // FlyDisk 增量（W8.1）：**最近写过的区间**环形表。
        // 之前只有一个全局"写代次"：任何一次源盘写都会让所有读放弃回填，
        // 于是写回线程一落盘，缓存就再也不热（真机实测：顺序读真实路径 53 MB/s，
        // 比裸盘的 127 还慢，因为每个读都在回源）。改成按区间判定后，
        // 只有"与本次读重叠"的写才让这次回填作废。
        private const int RecentWriteCapacity = 1024;
        private readonly (long Seq, long Start, long End)[] _recentWrites = new (long, long, long)[RecentWriteCapacity];
        private int _recentWritePos;

        private readonly object _lock = new();
        private readonly List<ReadEntry> _reads = new();
        private long _generation;

        /// <summary>源盘每完成一次写递增；读回填前与它比对（唯一用途）</summary>
        public long Generation
        {
            get { lock (_lock) return _generation; }
        }

        /// <summary>当前在途的读区间数（诊断/测试用）</summary>
        public int InFlightReads
        {
            get { lock (_lock) return _reads.Count; }
        }

        /// <summary>登记一段即将在锁外回源的读区间，返回句柄（交给 <see cref="EndRead"/>）</summary>
        public object BeginRead(long startBlock, long endBlock)
        {
            var entry = new ReadEntry { StartBlock = startBlock, EndBlock = endBlock };
            lock (_lock) _reads.Add(entry);
            return entry;
        }

        /// <summary>
        /// 读离开源盘（**必须在拿 <c>_ioLock</c> 之前调用**）。
        /// 无论成功失败都要调用，否则写会一直等它。
        /// </summary>
        public void EndRead(object handle)
        {
            if (handle is not ReadEntry entry) return;
            lock (_lock)
            {
                if (!_reads.Remove(entry)) return;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// 等到**没有与 [startBlock, endBlock] 重叠的在途读**。
        /// </summary>
        /// <returns>true = 可以安全写源盘；false = 超时（调用方按"无法保证顺序"失败处理）</returns>
        public bool WaitForOverlappingReads(long startBlock, long endBlock, int timeoutMs)
        {
            long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            lock (_lock)
            {
                while (true)
                {
                    bool overlapping = false;
                    foreach (ReadEntry entry in _reads)
                    {
                        if (entry.StartBlock <= endBlock && entry.EndBlock >= startBlock)
                        {
                            overlapping = true;
                            break;
                        }
                    }
                    if (!overlapping) return true;

                    int remaining = (int)(deadline - Environment.TickCount64);
                    if (remaining <= 0) return false;
                    Monitor.Wait(_lock, remaining);
                }
            }
        }

        /// <summary>源盘写完一次（在 <c>_ioLock</c> 内调用）后递增代次（不记区间；兼容旧调用）</summary>
        public void BumpGeneration()
        {
            lock (_lock)
            {
                _generation++;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// 记录一段刚写完的源盘区间（在 <c>_ioLock</c> 内调用）。
        /// 读回填前用 <see cref="HasOverlappingWriteSince"/> 判断"这期间有没有写过我这片"。
        /// </summary>
        public void RecordWrite(long startBlock, long endBlock)
        {
            lock (_lock)
            {
                _generation++;
                _recentWrites[_recentWritePos] = (_generation, startBlock, endBlock);
                _recentWritePos = (_recentWritePos + 1) % RecentWriteCapacity;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// 自 <paramref name="generation"/> 之后，是否有写区间与 [startBlock, endBlock] 重叠。
        /// 有 ⇒ 这次读拿到的数据可能已被覆盖，**不要回填**；没有 ⇒ 正常回填。
        /// </summary>
        public bool HasOverlappingWriteSince(long generation, long startBlock, long endBlock)
        {
            lock (_lock)
            {
                foreach ((long Seq, long Start, long End) entry in _recentWrites)
                {
                    if (entry.Seq == 0 || entry.Seq <= generation) continue;
                    if (entry.Start <= endBlock && entry.End >= startBlock) return true;
                }
                return false;
            }
        }
    }
}
