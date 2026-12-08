// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify it under the terms of
// the GNU General Public License as published by the Free Software Foundation,
// either version 3 of the License, or (at your option) any later version.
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
    /// W6-2 的 RAM 写回缓冲：块号 → 一整块数据（块大小 = 本次会话的块几何）。
    ///
    /// **不是线程安全的**：所有访问都由 <see cref="CachedPhysicalDisk._ioLock"/> 串行化
    /// （SCSI 工作线程、写回线程、Flush/Drain 都拿同一把锁）。只有 <see cref="Count"/> /
    /// <see cref="Bytes"/> 用 Interlocked，供 UI 每秒读快照时无锁查看。
    ///
    /// 为什么存整块而不是"只存被写的字节"：写请求通常不按块对齐（MBR 512 字节就是典型），
    /// 落盘时必须补上块内其余字节的旧内容。整块缓冲让"读-改-写"只发生一次，
    /// 后续对同一块的部分写直接打补丁；落盘时再按 LBA 排序合并成连续段。
    /// </summary>
    internal sealed class WriteBackBuffer
    {
        private readonly int _blockSize;
        private readonly long _maxBytes;

        /// <summary>按块号升序保存；落盘时天然是 LBA 顺序，省掉每次 flush 的排序。</summary>
        private readonly SortedDictionary<long, byte[]> _blocks = new();

        private long _bytes;
        private int _count;

        public WriteBackBuffer(int blockSize, long maxBytes)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
            _blockSize = blockSize;
            _maxBytes = Math.Max(blockSize, maxBytes);
        }

        /// <summary>脏数据上限（字节）。超过后写路径同步落一批，形成背压。</summary>
        public long MaxBytes => _maxBytes;

        /// <summary>当前脏字节数（含整块缓冲，不是"被写过的字节数"）。</summary>
        public long Bytes => Interlocked.Read(ref _bytes);

        /// <summary>当前脏块数。</summary>
        public int Count => Volatile.Read(ref _count);

        public bool Contains(long blockIndex) => _blocks.ContainsKey(blockIndex);

        /// <summary>读取一整块脏数据；未命中返回 false。</summary>
        public bool TryGet(long blockIndex, byte[] buffer, int offset)
        {
            if (!_blocks.TryGetValue(blockIndex, out byte[]? data)) return false;
            Buffer.BlockCopy(data, 0, buffer, offset, _blockSize);
            return true;
        }

        /// <summary>取已有的脏块缓冲；未命中返回 false（写路径的两阶段准备用）。</summary>
        public bool TryGetBuffer(long blockIndex, out byte[] data)
        {
            return _blocks.TryGetValue(blockIndex, out data!);
        }

        /// <summary>
        /// 把一块已经准备好的缓冲加入脏表。**调用方已确认块号不存在**，且容量已预留；
        /// 本方法只做字典插入与计数，不分配、不读盘，因此不会半途失败。
        /// </summary>
        public void Add(long blockIndex, byte[] data)
        {
            _blocks.Add(blockIndex, data);
            Interlocked.Add(ref _bytes, data.Length);
            Interlocked.Increment(ref _count);
        }

        /// <summary>用一份新的整块数据替换已有脏块（同块号、同块大小）；不存在则直接加入。</summary>
        public void Replace(long blockIndex, byte[] data)
        {
            if (data.Length != _blockSize) throw new ArgumentException("块大小不一致", nameof(data));
            if (!_blocks.TryGetValue(blockIndex, out byte[]? old))
            {
                Add(blockIndex, data);
                return;
            }
            if (ReferenceEquals(old, data)) return;
            _blocks[blockIndex] = data;
        }

        /// <summary>按块号升序取最多 <paramref name="maxBlocks"/> 块（引用，不复制）。</summary>
        public List<KeyValuePair<long, byte[]>> Take(int maxBlocks)
        {
            var batch = new List<KeyValuePair<long, byte[]>>(Math.Min(maxBlocks, _blocks.Count));
            foreach (KeyValuePair<long, byte[]> entry in _blocks)
            {
                batch.Add(entry);
                if (batch.Count >= maxBlocks) break;
            }
            return batch;
        }

        /// <summary>按块号升序取指定区间内的最多 <paramref name="maxBlocks"/> 块。</summary>
        public List<KeyValuePair<long, byte[]>> TakeRange(long firstBlock, long lastBlock, int maxBlocks)
        {
            var batch = new List<KeyValuePair<long, byte[]>>(Math.Min(maxBlocks, _blocks.Count));
            foreach (KeyValuePair<long, byte[]> entry in _blocks)
            {
                if (entry.Key < firstBlock) continue;
                if (entry.Key > lastBlock) break;
                batch.Add(entry);
                if (batch.Count >= maxBlocks) break;
            }
            return batch;
        }

        /// <summary>丢弃全部脏块（仅在双写守卫已冻结、继续写源可能损坏数据时使用）。</summary>
        public void Clear()
        {
            _blocks.Clear();
            Interlocked.Exchange(ref _bytes, 0);
            Interlocked.Exchange(ref _count, 0);
        }

        /// <summary>落盘成功后移除。带 <paramref name="expected"/> 防止误删同块号的新缓冲。</summary>
        public void Remove(long blockIndex, byte[] expected) => TryRemove(blockIndex, expected);

        /// <summary>
        /// 落盘成功后移除，并告诉调用方"这块还是不是我刚写下去的那一份"。
        /// 返回 false = 期间同一块又被新的写替换过（预期不符），调用方**不能**拿旧数据去刷缓存。
        /// 现在源写是在 <c>_ioLock</c> 外做的，这个判定是必需的。
        /// </summary>
        public bool TryRemove(long blockIndex, byte[] expected)
        {
            if (!_blocks.TryGetValue(blockIndex, out byte[]? data)) return false;
            if (!ReferenceEquals(data, expected)) return false;
            _blocks.Remove(blockIndex);
            Interlocked.Add(ref _bytes, -_blockSize);
            Interlocked.Decrement(ref _count);
            return true;
        }
    }
}
