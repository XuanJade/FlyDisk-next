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

Write-Host "== W8.1 QD 扫描 ==" -ForegroundColor Cyan
Write-Host ("卷 {0}  工作集 {1} MiB  每档 {2} 秒  QD {3}" -f $volume, $SizeMB, $Seconds, ($Qd -join ', '))
Write-Host ("输出 {0}" -f $runDir)

$rows = @()
foreach ($depth in $Qd) {
    $raw = Join-Path $runDir ("qd{0}.txt" -f $depth)
    # -r 随机（不写就是顺序）；-Sh = 关软缓存 + 写透（等价 -Suw）；-L 时延；-W 预热（不计入统计）
    $diskspdArgs = @(
        "-b4K", "-o$depth", "-t1", "-d$Seconds", "-w0", "-r",
        "-Sh", "-L", "-W$WarmupSec", "$testFile"
    )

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

Remove-Item -Path $testFile -ErrorAction SilentlyContinue
Write-Host ("删除测试文件：{0}" -f $testFile)
