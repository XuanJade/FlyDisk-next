# FlyDisk.ISCSI

FlyDisk 自用的 iSCSI 协议层 fork，源码取自 **TalAloni/iSCSIConsole** 的 `ISCSI/` 与 `Utilities/`，
版本 **1.5.6**（`RevisionHistory.txt` 最新条目为 1.5.6；拉取时 master 与该版本一致）。

- 上游：https://github.com/TalAloni/iSCSIConsole
- 许可证：**LGPL-3.0-or-later**（见本目录 `LICENSE.txt`；每个源文件保留原始版权头）
- 为什么单独一个类库：第三方代码与 FlyDisk 的 `Nullable` / `ImplicitUsings` / 警告策略隔离，
  主程序以 `ProjectReference` 引用，仍然可以按 LGPL 的要求替换 `FlyDisk.ISCSI.dll`。

## 为什么 fork

上游 1.5.6 的 SCSI 目标层在“写透传”下够用，但 W6-2 要开 RAM 写回，必须先补齐这些语义：

| 位置 | 上游行为 | FlyDisk 改动 |
| --- | --- | --- |
| `SCSITarget/VirtualSCSITarget.SynchronizeCache10` | 直接返回 Good，从不落盘 | 调用 `IFlushableBlockDevice.Flush()/FlushRange()` |
| `SynchronizeCache16`（0x91） | 没有解析/分发分支 | 补 CDB 解析与分发 |
| `Write6/10/16` 的 FUA 位 | 忽略 | 解析 FUA；写完成后刷该范围 |
| `ModeSense6` Caching 页 | 硬编码 `RCD=true` | `WCE`/`RCD` 可配置（默认写透传 WCE=0、RCD=1） |
| `ISCSISession.IsFirstCmdSNPreceding` | `2 ^ 31 - 1`（C# 的 `^` 是异或，实际 28） | `(1u << 31) - 1` |
| `CountdownLatch.WaitUntilZero()` | 无超时 | 新增 `WaitUntilZero(int)`；登出/连接释放最多等 10 秒 |

新增文件 `ISCSI/SCSITarget/IFlushableBlockDevice.cs`：`DiskAccessLibrary.Disk` 没有 Flush，
用接口旁挂，`CachedPhysicalDisk` 实现它。写透传下 `Flush` 是空操作（每次写都带
`FILE_FLAG_WRITE_THROUGH`）；W6-2 写回时在同一把 `_ioLock` 下 drain 写回缓冲。

改动处全部带“FlyDisk 增量”中文注释，便于与上游 diff。

## 构建

由主项目 `FlyDisk/FlyDisk.csproj` 以 `ProjectReference` 自动构建：

```powershell
dotnet build ..\FlyDisk\FlyDisk.csproj -c Debug
```

目标框架 `net10.0-windows`；`Nullable` / `ImplicitUsings` 关闭，仅为了让上游代码不产生大量无关警告。
