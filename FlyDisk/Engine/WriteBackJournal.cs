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
using System.IO;
using System.Text;
using FlyDisk.Localization;

namespace FlyDisk.Engine
{
    /// <summary>
    /// W6-3 的写回日志（每盘一个 `wb.journal`，放在该盘 L2 缓存目录里）。
    ///
    /// **写前日志**：写请求先把"合并后的整块数据"追加到日志并 `Flush(true)`，
    /// 成功后才放进 <see cref="WriteBackBuffer"/> 并向上层确认。掉电 / 强杀后下次启动
    /// 先重放日志到源盘，再让 target 开始服务——已确认的写不会因为 RAM 丢失而消失。
    ///
    /// 文件布局（小端）：
    /// <code>
    /// Header (32 B): "FDWB" | version(int32) | blockSize(int32) | diskSize(int64) | headerSize(int32) | reserved(int32)
    /// Record (24 B + data): firstBlock(int64) | blockCount(int32) | dataLength(int32) | crc32(uint) | reserved(int32)
    /// </code>
    /// 记录只在**尾部**追加。崩溃留下的半条记录（长度不足 / CRC 不符 / 字段非法）在重放时
    /// 直接视为日志终点并截掉——已确认的记录都在它之前，且每条记录都是一次完整写请求。
    ///
    /// 线程前提：只由 <see cref="CachedPhysicalDisk"/> 在 `_ioLock` 内调用（SCSI 工作线程 /
    /// 写回线程 / Drain 串行），不单独加锁。
    ///
    /// **性能口径（2026-12-07 修正）**：一条记录 = 若干次 Write + **一次** Flush(true)。
    /// 文件**绝不能**用 `FileOptions.WriteThrough` 打开——那样每个 Write 都是一次同步设备写，
    /// 1 MiB / 4 KiB 块就是 256 次，实测 4 MB/s 封顶（真机 CDM 掉速的根因）。
    /// </summary>
    internal sealed class WriteBackJournal : IDisposable
    {
        public const string FileName = "wb.journal";

        private const int HeaderSize = 32;
        private const int RecordHeaderSize = 24;
        private const int Version = 1;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("FDWB");

        /// <summary>单条记录上限（与 SCSI 单条写上限同量级；防止坏头导致一次性分配过大）。</summary>
        private const int MaxRecordBytes = 256 * 1024 * 1024;

        /// <summary>日志文件软上限；超过时先刷源盘、截断日志，再继续追加。</summary>
        public const long MaxJournalBytes = 256L * 1024 * 1024;

        private readonly FileStream _stream;
        private readonly int _blockSize;
        private readonly long _diskSize;

        public WriteBackJournal(string path, int blockSize, long diskSizeBytes)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
            _blockSize = blockSize;
            _diskSize = diskSizeBytes;

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // **刻意不用 FileOptions.WriteThrough**（2026-12-07 真机实测）：WriteThrough 是按**单次 Write 调用**
            // 生效的，而 Append 是一条记录里**每个块各调一次** Write。于是 4 KiB 块下一条 1 MiB 记录
            // = 256 次同步设备写，实测单条 250 ms（4.0 MB/s），把整条写路径的吞吐钉死在 ~4 MB/s ——
            // 真机 CDM 的 SEQ 写 3.3 MB/s、4K 写 1.0 MB/s 正是这个上限。
            // 耐久性由记录末尾的 Flush(true)（= FlushFileBuffers）保证：它同时落数据与文件长度，
            // 而且我们**只在它返回之后**才向 SCSI 确认。不开 WriteThrough 不放宽任何语义，
            // 只是把"每 4 KiB 落一次盘"还原成"一条记录落一次盘"。实测同一条 1 MiB 记录 3.2 ms（310 MB/s）。
            _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096,
                FileOptions.None);
            try
            {
                OpenOrCreateHeader();
            }
            catch
            {
                _stream.Dispose();
                throw;
            }
        }

        /// <summary>当前文件长度（字节）。</summary>
        public long Length => _stream.Length;

        /// <summary>路径（诊断用）。</summary>
        public string FilePath => _stream.Name;

        private void OpenOrCreateHeader()
        {
            long length = _stream.Length;
            if (length < HeaderSize)
            {
                // 新建 / 创建到一半就断电：写一份干净的空日志头。
                _stream.SetLength(0);
                WriteHeader();
                return;
            }

            _stream.Position = 0;
            byte[] header = new byte[HeaderSize];
            ReadExactly(header, 0, HeaderSize);
            if (!HeaderMatches(header))
            {
                throw new InvalidDataException(Locale.T("engine.journal.badHeader", _stream.Name));
            }

            _stream.Position = _stream.Length;
        }

        private bool HeaderMatches(byte[] header)
        {
            for (int i = 0; i < Magic.Length; i++)
            {
                if (header[i] != Magic[i]) return false;
            }
            int version = BitConverter.ToInt32(header, 4);
            int blockSize = BitConverter.ToInt32(header, 8);
            long diskSize = BitConverter.ToInt64(header, 12);
            int headerSize = BitConverter.ToInt32(header, 20);
            return version == Version && blockSize == _blockSize && diskSize == _diskSize && headerSize == HeaderSize;
        }

        private void WriteHeader()
        {
            byte[] header = new byte[HeaderSize];
            Array.Copy(Magic, header, Magic.Length);
            BitConverter.TryWriteBytes(header.AsSpan(4, 4), Version);
            BitConverter.TryWriteBytes(header.AsSpan(8, 4), _blockSize);
            BitConverter.TryWriteBytes(header.AsSpan(12, 8), _diskSize);
            BitConverter.TryWriteBytes(header.AsSpan(20, 4), HeaderSize);
            _stream.Position = 0;
            _stream.Write(header, 0, header.Length);
            _stream.SetLength(HeaderSize);
            _stream.Position = HeaderSize;
            _stream.Flush(true);
        }

        /// <summary>
        /// 追加一条记录：<paramref name="blocks"/> 必须是**连续块号升序**、每块一整块数据。
        /// 写失败会抛 IOException；调用方此时还没有修改 RAM 缓冲，可以把 SCSI 写判失败。
        /// </summary>
        public void Append(IReadOnlyList<(long BlockIndex, byte[] Data)> blocks)
        {
            if (blocks.Count == 0) return;
            if (blocks.Count > int.MaxValue / Math.Max(1, _blockSize)) throw new IOException("写回日志记录过大");

            long dataLength = (long)blocks.Count * _blockSize;
            if (dataLength > MaxRecordBytes) throw new IOException("写回日志单条记录超过 256 MiB");

            long firstBlock = blocks[0].BlockIndex;
            for (int i = 0; i < blocks.Count; i++)
            {
                if (blocks[i].BlockIndex != firstBlock + i)
                    throw new ArgumentException("写回日志要求连续块号", nameof(blocks));
                if (blocks[i].Data.Length != _blockSize)
                    throw new ArgumentException("写回日志块大小不一致", nameof(blocks));
            }

            byte[] header = new byte[RecordHeaderSize];
            BitConverter.TryWriteBytes(header.AsSpan(0, 8), firstBlock);
            BitConverter.TryWriteBytes(header.AsSpan(8, 4), blocks.Count);
            BitConverter.TryWriteBytes(header.AsSpan(12, 4), (int)dataLength);

            // CRC 覆盖“块号 + 块数 + 数据长度”和整块数据：只校验数据的话，块号被翻转
            // 仍会通过，重放就会把好数据写到错误的块上。
            uint crc = Crc32.Start();
            crc = Crc32.Update(crc, header, 0, 16);
            foreach ((long _, byte[] data) in blocks)
            {
                crc = Crc32.Update(crc, data, 0, data.Length);
            }
            crc = Crc32.Finish(crc);
            BitConverter.TryWriteBytes(header.AsSpan(16, 4), crc);

            _stream.Position = _stream.Length;
            _stream.Write(header, 0, header.Length);
            foreach ((long _, byte[] data) in blocks)
            {
                _stream.Write(data, 0, data.Length);
            }
            // 写前日志必须真正落盘后才能向上层确认。Flush(true) 会把这个文件的全部缓冲（含刚写入的整条记录）
            // 连同文件长度一起落到设备；**确认在它返回之后**，所以掉电语义与"每条记录一次 fsync"完全一致。
            _stream.Flush(true);
        }

        /// <summary>
        /// 重放日志：把每条记录写到源盘，并让调用方作废对应的缓存块（L1/L2 可能还是旧值）。
        /// 返回重放的块数。重放成功后把日志截回只有文件头——调用前源盘写入必须已成功。
        /// </summary>
        public int Replay(IBlockSource source, Action<long, int> invalidateCache)
        {
            if (source.SizeBytes != _diskSize)
                throw new InvalidDataException(Locale.T("engine.journal.badHeader", _stream.Name));

            _stream.Position = HeaderSize;
            long length = _stream.Length;
            int replayedBlocks = 0;

            while (_stream.Position + RecordHeaderSize <= length)
            {
                long recordStart = _stream.Position;
                byte[] header = new byte[RecordHeaderSize];
                if (!TryReadExactly(header, 0, RecordHeaderSize)) break;

                long firstBlock = BitConverter.ToInt64(header, 0);
                int blockCount = BitConverter.ToInt32(header, 8);
                int dataLength = BitConverter.ToInt32(header, 12);
                uint expectedCrc = BitConverter.ToUInt32(header, 16);

                if (firstBlock < 0 || blockCount <= 0 || dataLength <= 0 ||
                    dataLength != (long)blockCount * _blockSize || dataLength > MaxRecordBytes)
                {
                    break;   // 坏头 = 日志终点
                }
                if (recordStart + RecordHeaderSize + dataLength > length) break;   // 半条记录

                byte[] data = new byte[dataLength];
                if (!TryReadExactly(data, 0, dataLength)) break;

                uint crc = Crc32.Start();
                crc = Crc32.Update(crc, header, 0, 16);
                crc = Crc32.Update(crc, data, 0, data.Length);
                crc = Crc32.Finish(crc);
                if (crc != expectedCrc) break;   // CRC 不符 = 日志终点

                for (int i = 0; i < blockCount; i++)
                {
                    long blockIndex = firstBlock + i;
                    long offset = blockIndex * (long)_blockSize;
                    if (offset < 0 || offset >= source.SizeBytes) continue;
                    int valid = (int)Math.Min(_blockSize, source.SizeBytes - offset);
                    if (valid <= 0) continue;
                    source.Write(offset, data, i * _blockSize, valid);
                }

                invalidateCache(firstBlock, blockCount);
                replayedBlocks += blockCount;
            }

            // 有效记录已全部写到源盘：日志可以整体清空（含崩溃留下的半条尾巴）。
            // 若在“写源盘之后、截断之前”再次崩溃，下次重放同一批块是幂等的。
            if (_stream.Length != HeaderSize)
            {
                _stream.SetLength(HeaderSize);
                _stream.Flush(true);
            }
            _stream.Position = _stream.Length;
            return replayedBlocks;
        }

        /// <summary>清空日志（源盘已全部落盘后调用）。失败只记录，不影响已落盘的数据。</summary>
        public void Reset()
        {
            try
            {
                _stream.SetLength(HeaderSize);
                _stream.Position = HeaderSize;
                _stream.Flush(true);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"写回日志截断失败（下次启动会重放；数据已落盘）：{ex.Message}");
            }
        }

        private void ReadExactly(byte[] buffer, int offset, int count)
        {
            if (!TryReadExactly(buffer, offset, count))
                throw new EndOfStreamException(Locale.T("engine.journal.badHeader", _stream.Name));
        }

        private bool TryReadExactly(byte[] buffer, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = _stream.Read(buffer, offset + read, count - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        public void Dispose()
        {
            _stream.Dispose();
        }

        /// <summary>小型 CRC-32（IEEE 802.3），避免为了日志再引第三方实现。</summary>
        private static class Crc32
        {
            private static readonly uint[] Table = BuildTable();

            private static uint[] BuildTable()
            {
                var table = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    uint value = i;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                    }
                    table[i] = value;
                }
                return table;
            }

            public static uint Start() => 0xFFFFFFFFu;

            public static uint Update(uint crc, byte[] data, int offset, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
                }
                return crc;
            }

            public static uint Finish(uint crc) => ~crc;
        }
    }
}
