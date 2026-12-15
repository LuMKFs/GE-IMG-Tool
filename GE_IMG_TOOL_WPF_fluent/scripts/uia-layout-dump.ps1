# 用 UI Automation 导出某个应用的界面元素清单（控件类型 / 名称 / 位置尺寸）。
#
# 用途：把改造前后的两个版本各导出一份，逐元素比对位置，用来证明
#      “只换了外观、没有动布局”。比肉眼看截图可靠，也不受 DPI 缩放干扰。
#
# 用法：
#   ./scripts/uia-layout-dump.ps1 -Out artifacts/layout-flunet.json
#   ./scripts/uia-layout-dump.ps1 -ProcessName GE_IMG_Tool -WaitMs 3000 -Out x.json
param(
    [string]$ProcessName = "GE_IMG_Tool",
    [Parameter(Mandatory = $true)][string]$Out,
    [int]$WaitMs = 0
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if ($WaitMs -gt 0) { Start-Sleep -Milliseconds $WaitMs }

$proc = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { Write-Error "没有找到窗口: $ProcessName"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
$win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
if (-not $win) { Write-Error "未找到主窗口: $ProcessName"; exit 2 }

$all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                    [System.Windows.Automation.Condition]::TrueCondition)

$rows = New-Object System.Collections.ArrayList
foreach ($e in $all) {
    $r = $e.Current.BoundingRectangle
    # 有些元素的 BoundingRectangle 是 Empty（Rect.Empty 的 X/Y 是 ∞），
    # 直接取整会抛 Int32 溢出，所以先判空。
    if ($r.IsEmpty) {
        $x = -1; $y = -1; $w = 0; $h = 0
    } else {
        $x = [int][math]::Round($r.X)
        $y = [int][math]::Round($r.Y)
        $w = [int][math]::Round($r.Width)
        $h = [int][math]::Round($r.Height)
    }
    $null = $rows.Add([pscustomobject]@{
        type = ($e.Current.ControlType.ProgrammaticName -replace 'ControlType\.', '')
        name = $e.Current.Name
        id   = $e.Current.AutomationId
        x    = $x
        y    = $y
        w    = $w
        h    = $h
        off  = [bool]$e.Current.IsOffscreen
    })
}

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$rows | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $Out -Encoding UTF8
Write-Output "$($rows.Count) 个元素 -> $Out"
