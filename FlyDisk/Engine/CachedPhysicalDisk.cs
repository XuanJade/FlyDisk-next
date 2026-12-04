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
using System.IO;
using System.Threading;
using DiskAccessLibrary;
using FlyDisk.Localization;
using FlyDisk.Models;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>
    /// LUN 后端：把"两级缓存 + 写透传"插在 SCSI 命令与物理盘原始扇区之间。
    /// 只需实现大库 <see cref="Disk"/> 抽象类的 4 个成员（<see cref="ReadSectors"/> / <see cref="WriteSectors"/> /
    /// <see cref="BytesPerSector"/> / <see cref="Size"/>）——PDU 编解码、登录协商、SCSI 命令分发全部由 ISCSI 包负责。
    ///
    /// **读路径**：按块逐块查缓存（L1 → L2）；未命中才回源，回源读到整块就回填。
    /// 极速模式还会在"连续未命中段 ≥32 块且已到请求末尾"时 read-around 多读一段，只填 L1。
    /// 请求可能与块边界不对齐（MBR 那 512 字节就是一个典型），此时缓存照样可用（只拷需要的那一段），
    /// 未命中时读整块、只把请求覆盖的部分拷给上层。
    ///
    /// **写路径**：直透物理盘原始扇区，然后逐块处置缓存——**整块被写请求完整覆盖**的块用写数据就地刷新
    /// （写命中刷新，W1），残缺的首尾块才作废（见 后续待办.md 的 W1 定稿）。
    /// 不做 WriteBack（延迟写回）：MVP 保持"写已落盘"，断电安全天然满足。
    /// 与阶段一"写一字节 ⇒ 整份文件缓存失效"相比，这是块设备形态带来的架构红利。
    ///
    /// 线程前提：本类的调用者是库的 target 工作线程（每个 target 一个后台线程串行执行命令），
    /// 因此 <see cref="_scratch"/> 可以复用、<see cref="PhysicalDiskHandle"/> 可以共用文件指针。
    /// </summary>
    public sealed class CachedPhysicalDisk : Disk, IFlushableBlockDevice
    {
        private readonly int BlockSize;   // 本次会话的实际块大小（见 Models.BlockGeometry，不再固定 4096）

        /// <summary>
        /// 单条 SCSI READ/WRITE 的字节上限。协商的 MaxTransferLength 只有 32768 扇区（16MB），
        /// 这里给一个很宽的硬上限，只为挡住"异常长度把 int 搞溢出"——超了按越界拒绝，而不是崩线程。
        /// </summary>
        private const int MaxSingleRequestBytes = 256 * 1024 * 1024;

        /// <summary>
        /// 单次**合并回源**的字节上限。
        ///
        /// 逐块回源时，上层一个 64 KB 的读会变成 16 次源读——机械盘上是 16 次寻道，
        /// 远端形态下更是 16 次网络往返（见 后续待办.md 第一节的"回源粒度"）。
        /// 所以把**连续未命中的块合并成一次读**；这个上限同时约束中转缓冲的大小与单次读的延迟。
        /// </summary>
        private const int MaxMergedReadBytes = 1024 * 1024;
        private readonly int MaxMergedBlocks;

        // read-around：本次请求的连续未命中段够长、且已读到请求末尾时，再多读 K 块**只填 L1**。
        // 触发阈值 32 块 = 128 KiB @4K（评审报告 B3 的建议值）；read-around 本身只给极速模式。
        private const int ReadAroundTriggerBlocks = 32;
        private readonly bool _readAround;
        private readonly int _readAroundBlocks;

        private readonly IBlockSource _raw;
        private readonly CacheService _cache;
        private readonly byte[] _scratch;               // 单工作线程串行 ⇒ 可复用
        private readonly byte[] _readBuffer;            // 合并回源的中转缓冲（同上，可复用）

        private long _readCommands;
        private long _readSectors;
        private long _readFullHitCommands;
        private long _writeCommands;
        private long _writeSectors;
        private long _inFlight;
        private volatile bool _closed;
        // 双写守卫：源盘被系统联机 / 发现同签名盘同时在线时，由 TargetService 置上；
        // 之后所有写命令都以 IOException 拒绝（库会翻成 SCSI Medium Error），读继续放行。
        private string? _writeFault;
        private readonly object _lifecycleLock = new();
        private readonly ManualResetEventSlim _idle = new(true);
        // SCSI 读写与预热共用：预热是后台线程，必须在同一把锁内访问 CacheService/L2。
        private readonly object _ioLock = new();

        public CachedPhysicalDisk(IBlockSource raw, CacheService cache, int blockSize, CachePolicy policy)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));

            _raw = raw;
            _cache = cache;
            BlockSize = blockSize;
            _readAround = policy.ReadAround;
            _readAroundBlocks = Math.Max(0, policy.ReadAroundBlocks);
            // 块可以大到 1 MiB：合并上限至少装得下一块，否则这类配置会退化成"永远不合并"
            MaxMergedBlocks = Math.Max(1, MaxMergedReadBytes / BlockSize);
            _scratch = new byte[blockSize];
            _readBuffer = new byte[MaxMergedBlocks * BlockSize];
        }

        public override int BytesPerSector => _raw.BytesPerSector;

        public override long Size => _raw.SizeBytes;

        #region 统计

        public long ReadCommandsTotal => Interlocked.Read(ref _readCommands);
        public long ReadSectorsTotal => Interlocked.Read(ref _readSectors);

        /// <summary>整条 READ 命令全部命中缓存（一个扇区都没回源）的次数</summary>
        public long ReadFullHitCommandsTotal => Interlocked.Read(ref _readFullHitCommands);

        public long WriteCommandsTotal => Interlocked.Read(ref _writeCommands);
        public long WriteSectorsTotal => Interlocked.Read(ref _writeSectors);

        /// <summary>正在执行中的 SCSI 命令数（0 或 1：命令是串行执行的）</summary>
        public bool IsIdle => Interlocked.Read(ref _inFlight) == 0;

        /// <summary>
        /// 停服序列：之后的命令一律以 <see cref="IOException"/> 拒绝。
        /// **必须是库认识的异常类型**——<c>SCSITarget</c> 的工作线程没有兜底 catch，
        /// 而它只把 <see cref="IOException"/> 与 <see cref="ArgumentOutOfRangeException"/> 翻成 SCSI 错误码；
        /// 别的异常（例如盘句柄已释放时的 ObjectDisposedException）会直接顺着那条线程把进程带走。
        /// 这一步防的是"target 停了但命令还在队列里"的尾巴：那些命令会在盘句柄关闭之后才被执行。
        /// </summary>
        public void Close()
        {
            lock (_lifecycleLock) _closed = true;
        }

        /// <summary>
        /// SCSI SYNCHRONIZE CACHE / FUA 的落盘点。
        ///
        /// 现在是写透传：物理盘句柄带 <c>FILE_FLAG_WRITE_THROUGH</c>，每次写完成即已落盘，
        /// 所以这里只确认“没有关闭”。W6-2 开写回后，在同一把 <see cref="_ioLock"/> 下
        /// drain <c>WriteBackBuffer</c>；接口与 SCSI 侧的调用点都不再变。
        /// </summary>
        public void Flush()
        {
            EnterCommand();
            try
            {
                lock (_ioLock)
                {
                    if (_closed) throw new IOException(Locale.T("engine.disk.stopped"));
                }
            }
            finally
            {
                ExitCommand();
            }
        }

        /// <summary>SYNCHRONIZE CACHE(10/16) 的范围版本；写透传下与 <see cref="Flush"/> 等价。</summary>
        public void FlushRange(long lba, long blockCount) => Flush();

        /// <summary>写是否已被双写守卫冻结（源盘被联机 / 同签名盘在线）。</summary>
        public bool WritesBlocked => Volatile.Read(ref _writeFault) != null;

        /// <summary>冻结原因（已本地化）；未冻结时为 null。</summary>
        public string? WriteBlockMessage => Volatile.Read(ref _writeFault);

        /// <summary>
        /// 冻结写路径。**只置一次**：第一条原因保留下来，后续重复告警不覆盖现场。
        /// 返回 false = 之前已经冻结过。
        /// </summary>
        public bool BlockWrites(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) message = Locale.T("engine.guard.writeBlocked");
            return Interlocked.CompareExchange(ref _writeFault, message, null) == null;
        }

        private void EnterCommand()
        {
            lock (_lifecycleLock)
            {
                if (_closed) throw new IOException(Locale.T("engine.disk.stopped"));
                _idle.Reset();
                Interlocked.Increment(ref _inFlight);
            }
        }

        private void ExitCommand()
        {
            lock (_lifecycleLock)
            {
                if (Interlocked.Decrement(ref _inFlight) == 0) _idle.Set();
            }
        }

        /// <summary>
        /// 等所有在途命令跑完（停服序列用）。停 target 之后要靠它确认"没有命令正在跑"，
        /// 才敢把 L2 账本写出去——账本必须在缓存表不再变化的那一刻序列化。
        /// </summary>
        public bool WaitForIdle(int timeoutMs)
        {
            return _idle.Wait(timeoutMs);
        }

        #endregion

        #region 读

        /// <summary>
        /// 预热一块：**只查 L1/L2 并填 L1，绝不回源、绝不写 L2**。
        /// 与 SCSI 读写共用 _ioLock，避免后台线程与 target 工作线程同时碰非线程安全的 L2。
        /// </summary>
        public bool TryPreheatBlock(long blockIndex)
        {
            lock (_ioLock)
            {
                if (_closed) return false;
                return _cache.TryPreheatBlock(blockIndex, _scratch, 0);
            }
        }

        public override byte[] ReadSectors(long lba, int sectorCount)
        {
            EnterCommand();
            lock (_ioLock)
            {
            try
            {
                int bytesPerSector = BytesPerSector;
                long totalSectors = Size / bytesPerSector;
                if (lba < 0 || sectorCount <= 0 || lba > totalSectors - sectorCount)
                    throw new ArgumentOutOfRangeException(nameof(lba), $"读越界：LBA {lba} + {sectorCount} 扇区，盘共 {totalSectors} 扇区");

                long requestStart = lba * bytesPerSector;
                // 先在 long 上算清楚再判上限，最后才转 int：绝不能让它溢出（OverflowException 不在
                // 库的 catch 名单里，会顺着 target 工作线程抛出去把进程带走）
                long totalBytesLong = sectorCount * (long)bytesPerSector;
                if (totalBytesLong > MaxSingleRequestBytes)
                    throw new ArgumentOutOfRangeException(nameof(sectorCount), $"单条读请求 {totalBytesLong} 字节超出上限");
                int totalBytes = (int)totalBytesLong;
                long requestEnd = requestStart + totalBytes;

                var result = new byte[totalBytes];
                long firstBlock = requestStart / BlockSize;
                long lastBlock = (requestEnd - 1) / BlockSize;
                bool fullHit = true;

                // 连续未命中的块**攒成一段、一次源读**（见 MaxMergedReadBytes 的说明）。
                long runStart = -1;
                int runBlocks = 0;

                for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
                {
                    // 命中：只把请求真正覆盖的那一段拷回去（边界块也一样）
                    if (_cache.TryGetBlock(blockIndex, _scratch, 0))
                    {
                        if (runBlocks > 0)
                        {
                            ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);
                            runBlocks = 0;
                        }
                        CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
                        continue;
                    }

                    fullHit = false;
                    if (runBlocks == 0) runStart = blockIndex;
                    runBlocks++;

                    // 攒不下就先把这一段发出去（中转缓冲有上限）
                    if (runBlocks >= MaxMergedBlocks)
                    {
                        ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);
                        runBlocks = 0;
                    }
                }

                if (runBlocks > 0) ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);

                Interlocked.Increment(ref _readCommands);
                Interlocked.Add(ref _readSectors, sectorCount);
                if (fullHit) Interlocked.Increment(ref _readFullHitCommands);
                return result;
            }
            finally
            {
                ExitCommand();
            }
            }
        }

        /// <summary>
        /// 把 <paramref name="runBlocks"/> 个**连续未命中**的块一次性从源读进来：
        /// 读到真值的块写进缓存、并把请求覆盖的那一段拷进结果；源上不存在的盘尾残块补零、**不回填**。
        ///
        /// 合并的前提是"这整段在源上都是完整块"——盘容量不是 4 KB 整数倍时最后一块只有一部分在源上，
        /// 所以先按 <c>Size / BlockSize</c> 裁掉尾部，剩下的（最多一块）退回单块处理。
        /// </summary>
        private void ReadMissedRun(long runStart, int runBlocks, byte[] result, long requestStart, long requestEnd,
                                   long requestLastBlock)
        {
            long wholeBlocks = Size / BlockSize;
            int readable = (int)Math.Min(runBlocks, Math.Max(0, wholeBlocks - runStart));

            if (readable > 0)
            {
                // 一次源读：本地形态 = 一次 ReadFile，远端形态 = 一次协议往返
                _raw.Read(runStart * BlockSize, _readBuffer, 0, readable * BlockSize);

                for (int i = 0; i < readable; i++)
                {
                    long blockIndex = runStart + i;
                    _cache.SetBlock(blockIndex, _readBuffer, i * BlockSize);
                    CopyBlockToResult(_readBuffer, i * BlockSize, blockIndex, result, requestStart, requestEnd);
                }
            }

            // 尾部（只可能是盘尾那一块）：补零、不回填
            for (long blockIndex = runStart + readable; blockIndex < runStart + runBlocks; blockIndex++)
            {
                ReadWholeBlockFromDisk(blockIndex, _scratch);
                CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
            }

            // read-around：只在"这段未命中一直延伸到本次请求末尾"时预读，避免中途分段时
            // 与请求后面的块重复回源。预读块只进 L1（SetBlockL1Only），不进 L2。
            if (_readAround && runBlocks >= ReadAroundTriggerBlocks && runStart + runBlocks > requestLastBlock)
            {
                TryReadAround(runStart + runBlocks);
            }
        }

        /// <summary>
        /// 顺序读预读：从 <paramref name="startBlock"/> 起再多读一段，**只填 L1**。
        /// 失败只落诊断日志，绝不影响本次真实读请求——预读是猜测，不能把用户读拖下水。
        /// </summary>
        private void TryReadAround(long startBlock)
        {
            if (_readAroundBlocks <= 0) return;

            long wholeBlocks = Size / BlockSize;
            if (startBlock >= wholeBlocks) return;
            if (!_cache.CanCache()) return;   // L1 已停收（内存水位 / 被关闭）⇒ 预读没有意义

            try
            {
                int blocks = (int)Math.Min(wholeBlocks - startBlock, Math.Min(_readAroundBlocks, MaxMergedBlocks));
                if (blocks <= 0) return;

                _raw.Read(startBlock * BlockSize, _readBuffer, 0, blocks * BlockSize);
                for (int i = 0; i < blocks; i++)
                {
                    _cache.SetBlockL1Only(startBlock + i, _readBuffer, i * BlockSize);
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"read-around 预读失败（已忽略，不影响本次读）：{ex.Message}");
            }
        }

        /// <summary>把一块里"请求真正覆盖的那一段"拷进结果缓冲（块与请求都可能只是部分重叠）</summary>
        private void CopyBlockToResult(byte[] buffer, int bufferOffset, long blockIndex,
                                              byte[] result, long requestStart, long requestEnd)
        {
            long blockStart = blockIndex * BlockSize;
            long copyStart = Math.Max(blockStart, requestStart);
            long copyEnd = Math.Min(blockStart + BlockSize, requestEnd);
            if (copyEnd <= copyStart) return;
            Buffer.BlockCopy(buffer, bufferOffset + (int)(copyStart - blockStart),
                             result, (int)(copyStart - requestStart), (int)(copyEnd - copyStart));
        }

        /// <summary>
        /// 从源读**一整块**到 <paramref name="buffer"/>——只用于**盘尾残块**（容量不是 4 KB 整数倍时的最后一块）。
        /// 返回 false 表示"这不是源上那一块的真值"（补了零），调用方据此不回填缓存——
        /// 回填一块掺了零的数据会让后续读到错内容。常规回源走 <see cref="ReadMissedRun"/>（合并读）。
        /// </summary>
        private bool ReadWholeBlockFromDisk(long blockIndex, byte[] buffer)
        {
            long offset = blockIndex * BlockSize;
            long remaining = Size - offset;
            if (remaining >= BlockSize)
            {
                _raw.Read(offset, buffer, 0, BlockSize);
                return true;
            }

            // 盘容量不是 4KB 整数倍时，最后那一块只有一部分在盘上：多出来的部分补零、且不回填
            Array.Clear(buffer);
            if (remaining <= 0) return false;
            _raw.Read(offset, buffer, 0, (int)remaining);
            return false;
        }

        #endregion

        #region 写

        public override void WriteSectors(long lba, byte[] data)
        {
            EnterCommand();
            lock (_ioLock)
            {
            try
            {
                // 双写守卫：源盘可能已经被系统联机（同签名盘同时在线）。任何写都不能再下发，
                // 否则卷会被两份页缓存/两个文件系统交叉覆盖，损坏级别远高于"写失败"。
                string? writeFault = Volatile.Read(ref _writeFault);
                if (writeFault != null) throw new IOException(writeFault);

                int bytesPerSector = BytesPerSector;
                if (data.Length == 0) return;
                if (data.Length % bytesPerSector != 0)
                    throw new IOException($"写长度 {data.Length} 字节不是扇区大小 {bytesPerSector} 的整数倍");

                long sectorCount = data.Length / bytesPerSector;
                long totalSectors = Size / bytesPerSector;
                if (lba < 0 || lba > totalSectors - sectorCount)
                    throw new ArgumentOutOfRangeException(nameof(lba), $"写越界：LBA {lba} + {sectorCount} 扇区，盘共 {totalSectors} 扇区");
                if (data.Length > MaxSingleRequestBytes)
                    throw new ArgumentOutOfRangeException(nameof(data), $"单条写请求 {data.Length} 字节超出上限");

                long offset = lba * bytesPerSector;
                long firstBlock = offset / BlockSize;
                long lastBlock = (offset + data.Length - 1) / BlockSize;

                // ① 先落盘（写透传，不经缓存）
                try
                {
                    _raw.Write(offset, data, 0, data.Length);
                }
                catch
                {
                    // 源写失败也可能已完成部分扇区（分段写/远程回复丢失）。
                    // 无法确认哪些字节变过，整个请求范围都必须作废，然后报告原错误。
                    // 作废自身若再抛（例如缓存已停服），绝不能把源写失败的原始异常盖掉——那才是上层要看到的错误码。
                    try { _cache.InvalidateRange(firstBlock, lastBlock - firstBlock + 1); }
                    catch (Exception ex) { LogService.DebugFile($"源写失败后作废缓存范围又出错（已忽略，保留源写错误）：{ex.Message}"); }
                    throw;
                }

                // ② 逐块处置被覆盖到的块。**必须在写盘之后**：刷新以"源盘已是新数据"为前提；
                //    若反过来，中间这段窗口里别的读可能把"写之前的旧块"又读回来。
                //    刷新与作废是同一位置的两个选择，两者都保证缓存里不留陈旧副本，区别只在下次读要不要回源：
                //    · 整块被完整覆盖 ⇒ 写数据就是盘上这一块的新值，直接刷进缓存（W1，省掉下次读的回源）；
                //    · 只被覆盖一部分（写请求未必块对齐，MBR 那 512 字节就是）⇒ 块内其余字节还是盘上旧值，
                //      拿写数据当整块填进去就是脏数据，因此退回作废。
                for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
                {
                    long blockStart = blockIndex * BlockSize;
                    long copyStart = Math.Max(blockStart, offset);
                    long copyEnd = Math.Min(blockStart + BlockSize, offset + data.Length);
                    if (copyStart == blockStart && copyEnd == blockStart + BlockSize)
                    {
                        _cache.UpdateBlock(blockIndex, data, (int)(copyStart - offset));
                    }
                    else
                    {
                        _cache.InvalidateRange(blockIndex, 1);
                    }
                }

                Interlocked.Increment(ref _writeCommands);
                Interlocked.Add(ref _writeSectors, sectorCount);
            }
            finally
            {
                ExitCommand();
            }
            }
        }

        #endregion
    }
}
