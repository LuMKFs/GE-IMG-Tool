# 装一个提交前钩子：每次 commit 前跑 check-no-secrets.ps1，脏了就拦住。
#
# 用法（仓库根目录）：
#   powershell -ExecutionPolicy Bypass -File scripts/install-hooks.ps1
#
# 卸载：
#   git config --unset core.hooksPath

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $root) { $root = (Get-Location).Path }

if (-not (Test-Path (Join-Path $root '.git'))) {
    Write-Host "这里还不是 git 仓库（没有 .git）。先 git init，再跑这个脚本。" -ForegroundColor Yellow
    exit 1
}

$hooksDir = Join-Path $root '.githooks'
New-Item -ItemType Directory -Force -Path $hooksDir | Out-Null

$preCommit = @'
#!/bin/sh
# 提交前自查：拦住服务端地址、接口路径、凭证。
# 由 scripts/install-hooks.ps1 生成，改这里也要改那边。
root=$(git rev-parse --show-toplevel)
powershell -NoProfile -ExecutionPolicy Bypass -File "$root/scripts/check-no-secrets.ps1" || {
    echo ""
    echo "提交被拦下：仓库里出现了不该有的内容（见上面的清单）。"
    echo "确认是误报可以 git commit --no-verify 强行提交。"
    exit 1
}
'@

[System.IO.File]::WriteAllText((Join-Path $hooksDir 'pre-commit'), ($preCommit -replace "`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))

Push-Location $root
try {
    git config core.hooksPath .githooks
    if ($LASTEXITCODE -ne 0) { throw "git config 失败" }
}
finally {
    Pop-Location
}

Write-Host "已装好：.githooks/pre-commit（core.hooksPath = .githooks）" -ForegroundColor Green
Write-Host "先手动跑一次看看：powershell -ExecutionPolicy Bypass -File scripts/check-no-secrets.ps1"
