# 提交前自查：扫一遍仓库里有没有"不该进仓库"的东西。
#
# 为什么需要它：这个仓库的卖点之一是"不含服务端信息"。一旦某个地址被提交，
# 就算下一次提交删掉，它仍然留在历史里（要洗历史得重写全部 commit）。
#
# 手动跑：
#   powershell -ExecutionPolicy Bypass -File scripts/check-no-secrets.ps1
#
# 退出码 0 = 干净；1 = 发现可疑内容（会列出 文件:行号）。

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $root) { $root = (Get-Location).Path }

$exclude = @('\\bin\\', '\\obj\\', '\\.git\\', '\\.vs\\', '\\node_modules\\', '\\check-no-secrets\.ps1$')
$exts = @('.cs', '.xaml', '.csproj', '.md', '.txt', '.json', '.ps1', '.sh', '.py', '.html', '.yml', '.yaml', '.props', '.targets')

# 允许行内写 `secret-scan: allow` 显式豁免（用于"公开文档站链接"这类确实是公开地址的场合）。
# 刻意要求写明理由：豁免应该是少数、可审计的。
$allowMarker = 'secret-scan:\s*allow'

$patterns = @(
    @{ Name = '服务端域名/IP'; Regex = 'rxcdjg|mkfsge|lumkfs|\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b' },
    @{ Name = '接口路径';      Regex = '/api/[A-Za-z0-9_\-/{}$]' },
    @{ Name = '认证头';        Regex = 'X-(UID|Device-ID|Api-Key|Token)' },
    @{ Name = '疑似密钥';      Regex = '\b(?:sk|ghp|gho|glpat|xox[baprs])[-_][A-Za-z0-9_\-]{12,}\b' },
    @{ Name = '私钥块';        Regex = 'BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY' }
)

# 明确的噪声：本地回环（自测脚本用的假服务端）不算泄露
$noise = '127\.0\.0\.1|localhost|0\.0\.0\.0'

$hits = New-Object System.Collections.ArrayList
$files = Get-ChildItem -Path $root -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object {
        $p = $_.FullName
        foreach ($e in $exclude) { if ($p -match $e) { return $false } }
        return ($exts -contains $_.Extension.ToLower())
    }

foreach ($f in $files) {
    $lineNo = 0
    $prev = ''
    foreach ($line in [System.IO.File]::ReadLines($f.FullName)) {
        $lineNo++
        # 豁免标记写在本行或上一行都算（便于"注释在上、代码在下"的写法）
        if ($line -match $allowMarker -or $prev -match $allowMarker) { $prev = $line; continue }
        if ($line -match $noise) { $prev = $line; continue }   # 本地回环等噪声

        foreach ($p in $patterns) {
            if ($line -match $p.Regex) {
                # 图片文件名里常出现 "…19.18.47.78" 这种被省略号截断的点分数字，不算地址
                if ($p.Name -eq '服务端域名/IP' -and
                    ($line -match '\d\.(png|jpg|jpeg|webp|bmp)' -or $line -match '…\s*\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}')) { continue }
                [void]$hits.Add(("{0}:{1}: [{2}] {3}" -f $f.FullName.Replace($root, '.'), $lineNo, $p.Name, $line.Trim()))
            }
        }

        $prev = $line
    }
}

if ($hits.Count -gt 0) {
    Write-Host "发现可疑内容（$($hits.Count) 处）：" -ForegroundColor Red
    $hits | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    Write-Host ""
    Write-Host "如果是误报（例如文档里举协议例子），请改写成中性描述；" -ForegroundColor Yellow
    Write-Host "确实需要保留就移出仓库，或加进 .gitignore。" -ForegroundColor Yellow
    exit 1
}

Write-Host "干净：没有发现服务端地址、接口路径或凭证。" -ForegroundColor Green
exit 0
