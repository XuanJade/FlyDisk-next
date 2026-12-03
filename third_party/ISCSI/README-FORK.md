# third_party/ISCSI — 上游 iSCSI 库 fork（基线）

## 来源

| 项 | 值 |
|---|---|
| 上游仓库 | <https://github.com/TalAloni/iSCSIConsole> |
| 版本标签 | `v1.5.6` |
| 提交 | `6f7b3796be39487e3dac1dfe5c807d688a741106`（2026-06-26，commit message: `iSCSI Console v1.5.6`） |
| 库版本 | `ISCSI.csproj` → `<Version>1.5.6.0</Version>` |
| 引入日期 | 2026-12-03 |
| 许可证 | LGPL-3.0-or-later（全文见同目录 `License.txt`） |
| 版权 | Copyright © Tal Aloni 2012-2024 |

上游没有独立的 `TalAloni/ISCSI` 仓库；NuGet 包 `ISCSI` 1.5.6 由 `iSCSIConsole` 仓库的 `ISCSI/` 工程构建，因此取其 `v1.5.6` 标签源码。

## 目录结构

```text
third_party/ISCSI/
├── ISCSI/                 # 库工程（ISCSI.csproj，TargetFrameworks: net20;net40;netstandard2.0）
│   ├── ISCSI.Client/
│   ├── ISCSI.Common/
│   ├── ISCSI.Logging/
│   ├── ISCSI.PDU/
│   ├── ISCSI.Server/
│   ├── SCSI/
│   ├── SCSITarget/        # VirtualSCSITarget.cs 等
│   ├── Utilities/
│   ├── Win32/
│   └── RevisionHistory.txt
├── Utilities/             # Utilities.csproj，被 ISCSI.csproj 以 ..\Utilities\Utilities.csproj 引用
├── License.txt            # LGPL-3.0 全文（原样保留）
├── UPSTREAM-README.md     # 上游 Readme.md 原样保留
└── README-FORK.md         # 本文件
```

`ISCSI/` 与 `Utilities/` 的相对位置**必须保持同级**，否则 `ISCSI.csproj` 里的 `ProjectReference Include="..\Utilities\Utilities.csproj"` 会断。

## 当前状态：未修改的基线

- 源码与上游 `v1.5.6` **逐字节一致**，未应用任何补丁；
- 同目录 `.gitattributes` 声明 `* -text`，禁止 Git 做行尾转换，保证仓库里存的就是上游原始字节（CRLF）——否则 `git diff` 对比上游会被整文件行尾噪声淹没，看不出真正改了哪几行；
- `ISCSI.csproj` 仍以 `PackageReference` 引用 `DiskAccessLibrary` 1.6.3；
- `FlyDisk/FlyDisk.csproj` 目前仍引用 NuGet 包 `ISCSI`，**尚未**改成指向本目录的 `ProjectReference`。

## 待应用的补丁（P1，尚未落地）

按《双模式设计_安全与极速》§5.3，计划只 fork 这 8 处：

| # | 补丁 | 位置 |
|---|---|---|
| F1 | `SynchronizeCache10` 调 `(disk as IFlushableBlockDevice)?.Flush()` | `ISCSI/SCSITarget/VirtualSCSITarget.cs:399` |
| F2 | 新增 `SynchronizeCache16`（0x91）同一处理 | dispatch `:110` |
| F3 | `Write()` 解析 FUA；FUA 写走 `WriteSectors(..., fua)` 或写后立即 `FlushRange` | `:423` |
| F4 | Caching 页：`WCE = 设备有写缓存`、`RCD = false`；`DPOFUA` 仅在 F3 落地后为 true | `:280-300` |
| F5 | `commandWindow` 改 `0x7FFFFFFF` | `ISCSI/ISCSI.Server/ISCSISession.cs:126` |
| F6 | `WaitUntilZero` 加超时（5–10 s） | `ConnectionManager` |
| F7 | `SCSITarget` 改 N worker（P2） | `ISCSI/SCSITarget/SCSITarget.cs:36` |
| F8 | Flush 异常 → Medium Error sense，不吞 | F1/F2 |

另需在 fork 内新增 `SCSI.IFlushableBlockDevice` 接口（见 §5.3），避免再 fork DiskAccessLibrary。

## LGPL 合规要求（分发前必须做到）

1. **公开修改后的库源码**：一旦对外分发包含本 fork 编译产物的二进制（Release 安装包），必须同时提供本 `third_party/ISCSI/` 的完整修改后源码；补丁只改上面列出的文件，其余保持上游原样；
2. **保留版权头**：不得删除或改写源文件头部版权声明；
3. **可替换性**：FlyDisk 以 .NET 程序集形式引用本库（非静态链接），用户可自行替换 `ISCSI.dll` 重新构建；
4. **声明同步**：在根目录 `THIRD-PARTY-NOTICES.md` 中增加「fork 自 TalAloni/iSCSIConsole v1.5.6 + 补丁清单」的说明；
5. 本仓库自身为 GPL-3.0-or-later，与 LGPL-3.0-or-later 组合方向兼容。

## 升级策略

只 fork 1.5.6 这一个版本，不追踪上游后续提交；补丁集中在上述表格范围内，便于把改动量维持在可审计的最小集合。
