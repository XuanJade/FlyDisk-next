/* Copyright (C) 2026 youke1686 (https://github.com/youke1686)
 *
 * 本文件是 FlyDisk 对 iSCSI fork 的增量（不属于上游 TalAloni/iSCSIConsole 1.5.6）。
 * 许可证：LGPL-3.0-or-later，与同目录的上游代码一致。
 */
using System;

namespace SCSI
{
    /// <summary>
    /// 可选能力：块设备能把"写缓存"刷到稳定介质。
    ///
    /// 上游 <see cref="DiskAccessLibrary.Disk"/> 抽象类**没有** Flush/FlushRange，
    /// 而 SCSI 的 SYNCHRONIZE CACHE 与 FUA 写都要求这个语义。W6-2 的 RAM 写回如果
    /// 不实现它，Windows 会在"刷盘完成"之后仍然丢数据——所以用接口旁挂，不动 Disk 基类
    /// （DiskAccessLibrary 仍是 NuGet 依赖，不 fork）。
    ///
    /// 写透传形态下 <c>Flush</c> 可以是空操作（每次写都带 FILE_FLAG_WRITE_THROUGH），
    /// 但 <see cref="VirtualSCSITarget"/> 仍然会调用它，保证写回形态无缝接入。
    /// </summary>
    public interface IFlushableBlockDevice
    {
        /// <summary>把该设备上所有未落盘的写刷到稳定介质。</summary>
        void Flush();

        /// <summary>
        /// 把 [<paramref name="lba"/>, <paramref name="lba"/> + <paramref name="sectorCount"/>) 范围刷到稳定介质。
        /// 参数是 **SCSI 逻辑块（扇区）**，与 SYNCHRONIZE CACHE / FUA 的 CDB 字段同口径；
        /// 实现方按自己的块几何换算。<paramref name="sectorCount"/> = 0 表示"到设备末尾"。
        /// </summary>
        void FlushRange(long lba, long sectorCount);
    }
}
