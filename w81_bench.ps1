<#
.SYNOPSIS
  W8.1 P0 基准：对"加速后"的卷做 4K 随机读的 QD 扫描（diskspd），结果落 CSV + 原始文本。

.DESCRIPTION
  为什么不用 CDM：CDM 是图形界面、默认 128 MiB、还会被 Windows 文件缓存放大；
  diskspd 可脚本化、能用 -Sh 同时关掉软/硬缓存、还能用 -L 给出时延分位。

  典型用法（先在 config.json 里把 ParallelTarget 设成 true / false 各跑一次）：

    # 命中路径：工作集 64 MiB，小于 L1
    .\w81_bench.ps1 -Drive F -SizeMB 64 -Seconds 30 -Tag hit-on

    # 未命中路径：工作集 4 GiB，明显大于 L1+L2（每换一个 QD 最好重启一次加速，否则上一轮已把热数据填满）
    .\w81_bench.ps1 -Drive F -SizeMB 4096 -Seconds 30 -Tag cold-on

  ⚠ 这个脚本会在目标卷上建一个测试文件（-SizeMB 那么大），跑完自己删。

.PARAMETER Drive
  加速后的盘符，只写字母（如 F）。脚本会拼成 F:\。

.PARAMETER SizeMB
  测试文件大小（MiB）。命中路径取 64；未命中路径取"明显大于 L1+L2"的值（如 4096）。

.PARAMETER Seconds
  每个 QD 的测量时长（秒）。

.PARAMETER Qd
  要扫的队列深度。

.PARAMETER WarmupSec
  每档之前的预热秒数（不计入统计）。命中路径用它把工作集读进 L1。

.PARAMETER Tag
  这一轮的标签（写进 CSV 与目录名），例如 hit-on / hit-off / cold-on。

.PARAMETER OutDir
  报告目录，默认仓库下的 docs\测试报告\W8.1。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z]$')][string]$Drive,
    [int]$SizeMB = 64,
    [int]$Seconds = 30,
    [int[]]$Qd = @(1, 2, 4, 8, 16, 32, 64),
    [int]$WarmupSec = 2,
    # 正式测之前的预热：用 diskspd 自己**顺序读**整个文件（-Sh 绕过 Windows 文件缓存），把工作集灌进 L1。
    # 三个坑都踩过了：
    # ① 用 .NET FileStream 顺序读没用——刚写过的文件会被系统文件缓存直接命中，FlyDisk 看不到读；
    # ② 只靠 diskspd 的 -W 也不行——QD1 时几秒只读到几百个块，1.6 万块的文件根本没热；
    # ③ 用 4K 随机读预热太慢——冷的时候只有 ~190 IOPS，25 秒才覆盖 2/3。
    # 顺序读为什么可以：L2 的顺序流采样（1/16）只挡 L2，**L1 是全收的**，而命中路径主要看 L1。
    # 预热秒数。**不要设 0**：QD1 下 10 秒只能读约 9 MB，16 MiB 工作集根本热不起来，
    # 测出来的就是冷读盘（4K 约 4.3 ms/次 ≈ 231 IOPS），曾把它误判成代码回归。
    [int]$WarmSeconds = 3,
    # 单次 I/O 大小（KiB）。4 = 看 IOPS 上限；64 = 看"每命令固定开销"是不是瓶颈（IOPS 不变、MB/s 翻倍）
    [int]$BlockKb = 4,
    # 顺序读（不加 -r）。测大块顺序吞吐时用。
    [switch]$Seq,
    # 走 Windows 文件缓存（不加 -Sh）。用来区分"系统缓存命中"与"真实路径"。
    [switch]$UseOsCache,
    # 建完文件后先等一会儿：极速模式的写回窗口是 2 秒，落盘期间会推进"写代次"，
    # 把预热阶段的缓存回填全部丢掉（实测会让 QD1 在 38–59 MB/s 之间跳）。
    [int]$SettleSeconds = 8,
    # 复用已存在的测试文件（不再重建）。重建会触发写回排空与杀软扫描，实测让结果多出 ±25% 抖动。
    [switch]$ReuseFile,
    [string]$Tag = 'run',
    [string]$OutDir,
    # 测试文件放哪个目录（必须在该卷上）。默认放在卷根；卷根不可写（非管理员 / 系统卷）时传一个可写目录。
    [string]$TestDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
# diskspd 在仓库里或仓库上一级（本工作区就是 ..\diskspd\amd64\diskspd.exe）
$diskspdCandidates = @(
    (Join-Path $repoRoot 'diskspd\amd64\diskspd.exe'),
    (Join-Path (Split-Path $repoRoot -Parent) 'diskspd\amd64\diskspd.exe')
)
$diskspd = $diskspdCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $diskspd) { throw "找不到 diskspd，试过：$($diskspdCandidates -join '；')" }

if (-not $OutDir) { $OutDir = Join-Path $repoRoot 'docs\测试报告\W8.1' }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$runDir = Join-Path $OutDir ("{0}-{1}" -f $Tag, $stamp)
New-Item -ItemType Directory -Force -Path $runDir | Out-Null

$volume = "$($Drive.TrimEnd(':')):"
if ($TestDir) {
    New-Item -ItemType Directory -Force -Path $TestDir | Out-Null
    $testFile = Join-Path $TestDir 'flydisk_w81_bench.dat'
} else {
    $testFile = Join-Path "$volume\" 'flydisk_w81_bench.dat'
}
$sizeBytes = [int64]$SizeMB * 1MB

# 自己预建测试文件，**不用 diskspd 的 -c**：它的创建路径在部分卷（实测 F: 便携机械盘）
# 会返回 error 5，而预建好的文件它能正常读写。
# ⚠ 必须**真的写一遍**：只 SetLength 的话文件有效数据长度仍是 0，NTFS 对未写过的地方直接补零返回，
#   配上 -Su/-Sh 就成了"内存速度"的假数据（实测 4K QD1 报出 17.6 万 IOPS / 690 MB/s）。
$needCreate = $true
if ($ReuseFile -and (Test-Path $testFile)) {
    $len = (Get-Item $testFile).Length
    if ($len -eq $sizeBytes) {
        $needCreate = $false
        Write-Host ("复用测试文件 {0}（{1} MiB）" -f $testFile, $SizeMB)
    }
}

if (-not $needCreate) { $SettleSeconds = 0 }
else {
Write-Host ("准备测试文件 {0} ({1} MiB，这一步会真的写到盘上)…" -f $testFile, $SizeMB)
$stream = [System.IO.File]::Open($testFile, [System.IO.FileMode]::Create,
                                 [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
try
{
    $chunk = New-Object byte[] (1MB)
    [long]$remaining = $sizeBytes
    while ($remaining -gt 0)
    {
        $n = [int][Math]::Min([long]$chunk.Length, $remaining)
        $stream.Write($chunk, 0, $n)
        $remaining -= $n
    }
    $stream.Flush($true)
}
finally
{
    $stream.Dispose()
}
}

if ($SettleSeconds -gt 0) {
    Write-Host ("等写回排空：{0} 秒…" -f $SettleSeconds) -NoNewline
    Start-Sleep -Seconds $SettleSeconds
    Write-Host ' 好'
}

if ($WarmSeconds -gt 0) {
    Write-Host ("预热：{0} 秒 64K 顺序读（-Sh，绕过系统缓存），把工作集灌进 L1…" -f $WarmSeconds) -NoNewline
    $warmArgs = @("-b64K", "-o8", "-t1", "-d$WarmSeconds", "-w0", "-Sh", "$testFile")
    # 预热固定用 64K 顺序读：与测量的块大小无关，只负责把工作集读进 L1
    $warmOut = & $diskspd @warmArgs 2>&1 | Out-String
    $warmIops = '?'
    foreach ($line in ($warmOut -split "\r?\n")) {
        if ($line -match '^\s*total:\s*(.*)$') {
            $cells = ($Matches[1] -split '\|') | ForEach-Object { $_.Trim() }
            if ($cells.Count -ge 4) { $warmIops = $cells[3] }
            break
        }
    }
    Write-Host (" 预热 {0} IOPS" -f $warmIops)
    Start-Sleep -Seconds 2
}

Write-Host "== W8.1 QD 扫描 ==" -ForegroundColor Cyan
Write-Host ("卷 {0}  工作集 {1} MiB  每档 {2} 秒  QD {3}" -f $volume, $SizeMB, $Seconds, ($Qd -join ', '))
Write-Host ("输出 {0}" -f $runDir)

$rows = @()
foreach ($depth in $Qd) {
    $raw = Join-Path $runDir ("qd{0}.txt" -f $depth)
    # -r 随机（不写就是顺序）；-Sh = 关软缓存 + 写透（等价 -Suw）；-L 时延；-W 预热（不计入统计）
    $ioPattern = if ($Seq) { @() } else { @("-r") }
    $cacheFlags = if ($UseOsCache) { @() } else { @("-Sh") }
    $diskspdArgs = @("-b$($BlockKb)K", "-o$depth", "-t1", "-d$Seconds", "-w0") +
                   $ioPattern + $cacheFlags + @("-L", "-W$WarmupSec", "$testFile")

    Write-Host ("  跑 QD={0} ..." -f $depth) -NoNewline
    $out = & $diskspd @diskspdArgs 2>&1 | Out-String
    Set-Content -Path $raw -Value $out -Encoding UTF8

    $mbps = $null; $iops = $null; $avgLat = $null; $p99 = $null
    # diskspd 会打三张表（Total / Read / Write），每张都以 total: 结尾。
    # 只认第一张（Total IO）——取最后一张会拿到 Write 表的全零。
    $sawTotal = $false
    foreach ($line in ($out -split "\r?\n")) {
        if (-not $sawTotal -and $line -match '^\s*total:\s*(.*)$') {
            $sawTotal = $true
            $parts = ($Matches[1] -split '\|') | ForEach-Object { $_.Trim() }
            if ($parts.Count -ge 5) {
                $iops = [double]$parts[3]
                $mbps = [double]$parts[2]
                $avgLat = [double]$parts[4]
            }
            continue
        }
        # 时延分位表：  %-ile |  Read (ms) | Write (ms) | Total (ms)
        if ($line -match '^\s*99th\s*\|') {
            $cells = ($line -split '\|') | ForEach-Object { $_.Trim() }
            $nums = @($cells | Where-Object { $_ -match '^[0-9.]+$' })
            if ($nums.Count -gt 0) { $p99 = [double]$nums[-1] }
        }
    }

    if ($null -eq $mbps) {
        Write-Host ' 解析失败（原始输出已保存）' -ForegroundColor Yellow
    } else {
        Write-Host (" {0,8:F1} MB/s  {1,10:F0} IOPS  avg {2:F3} ms" -f $mbps, $iops, $avgLat)
    }

    $rows += [pscustomobject]@{
        Tag       = $Tag
        QD        = $depth
        SizeMiB   = $SizeMB
        Seconds   = $Seconds
        MBps      = $mbps
        IOPS      = $iops
        AvgLatMs  = $avgLat
        P99LatMs  = $p99
        Raw       = (Split-Path $raw -Leaf)
    }
}

$csv = Join-Path $runDir 'summary.csv'
$rows | Export-Csv -Path $csv -Encoding UTF8

Write-Host ""
$rows | Format-Table -AutoSize Tag, QD, SizeMiB, MBps, IOPS, AvgLatMs, P99LatMs
Write-Host ("CSV: {0}" -f $csv) -ForegroundColor Green

# 顺手把本次会话的 [W8.1 perf] 行打出来（停止加速之后才有）
$log = Join-Path $env:ProgramData 'FlyDisk\debug-security.log'
if (Test-Path $log) {
    $perf = Select-String -Path $log -Pattern '\[W8\.1 perf\]' | Select-Object -Last 3
    if ($perf) {
        Write-Host ""
        Write-Host '最近 [W8.1 perf] 行（停止加速时才写）：' -ForegroundColor Cyan
        $perf | ForEach-Object { Write-Host ('  ' + $_.Line) }
    } else {
        Write-Host ""
        Write-Host '（还没有 [W8.1 perf] 行：需要先点一次「停止加速」才会写）' -ForegroundColor Yellow
    }
}

if ($ReuseFile) {
    Write-Host ("保留测试文件（-ReuseFile）：{0}" -f $testFile)
} else {
    Remove-Item -Path $testFile -ErrorAction SilentlyContinue
    Write-Host ("删除测试文件：{0}" -f $testFile)
}
