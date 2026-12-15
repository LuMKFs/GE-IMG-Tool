# 截取 GE_IMG_Tool 主窗口，用来核对界面（自测用）。
#
# 为什么不用 Graphics.CopyFromScreen：被遮挡的窗口截回来是别的窗口的内容
# （实测截到过一整屏纯灰色）。PrintWindow + PW_RENDERFULLCONTENT(2) 让窗口
# 自己渲染一遍，遮挡与否都能拿到正确内容。
param(
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$ProcessName = "GE_IMG_Tool",
    [int]$WaitMs = 0
)

Add-Type -AssemblyName System.Drawing

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class WinShot {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

# 必须在任何取尺寸之前：否则拿到的是虚拟（缩放后）尺寸，位图会比真实内容小
# PerMonitorV2(-4) 优先；老的 SetProcessDPIAware 只能拿到系统 DPI，200% 缩放下会把窗口
# 当成虚拟尺寸（1100x780），PrintWindow 便只渲染出窗口左上角一块。
[void][WinShot]::SetProcessDPIAware()
try { [void][WinShot]::SetProcessDpiAwarenessContext([IntPtr](-4)) } catch { }

if ($WaitMs -gt 0) { Start-Sleep -Milliseconds $WaitMs }

$proc = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { Write-Error "没有找到窗口: $ProcessName"; exit 1 }

$hwnd = $proc.MainWindowHandle
[void][WinShot]::SetForegroundWindow($hwnd)
Start-Sleep -Milliseconds 350

$wr = New-Object WinShot+RECT
[void][WinShot]::GetWindowRect($hwnd, [ref]$wr)
$cr = New-Object WinShot+RECT
[void][WinShot]::GetClientRect($hwnd, [ref]$cr)
$w = $wr.Right - $wr.Left
$h = $wr.Bottom - $wr.Top
Write-Output "window $($wr.Right-$wr.Left)x$($wr.Bottom-$wr.Top) client ${w}x${h}"

$bmp = New-Object System.Drawing.Bitmap($w, $h)
$gfx = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $gfx.GetHdc()
# 0 = 只渲染客户区，尺寸就按客户区给（不要把标题栏也算进来，否则底部会被挤出画布）
$ok = [WinShot]::PrintWindow($hwnd, $hdc, 2)
$gfx.ReleaseHdc($hdc)
$gfx.Dispose()

if (-not $ok) { Write-Error "PrintWindow 失败"; exit 2 }

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "$Out  ($w x $h)"
