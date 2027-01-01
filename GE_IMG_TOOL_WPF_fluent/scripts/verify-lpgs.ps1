# Test a published build in an isolated session. Does not change the desktop profile.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Exe,
    [string] $Plugin,
    [string] $Output = (Join-Path (Get-Location) 'out/verify-lpgs')
)
$ErrorActionPreference = 'Stop'
$programPath = (Resolve-Path -LiteralPath $Exe).Path
$work = Join-Path ([IO.Path]::GetFullPath($Output)) ([guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Force -Path $work)
$appDir = Split-Path -Parent $programPath
# dotnet publish retains res/, while existing release archives store the logo beside the executable.
$source = Join-Path $appDir 'res/GEIMG LOGO.png'
if (!(Test-Path -LiteralPath $source -PathType Leaf)) { $source = Join-Path $appDir 'GEIMG LOGO.png' }
if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing GE logo fixture under $appDir" }
$previousPlugin, $previousCore = $env:GEIMG_LPGS_PLUGIN, $env:GEIMG_LPGS_CORE
$previousSeed = $env:GEIMG_LPGS_SEED
function Invoke-PreviewCheck {
    param([string[]] $Command)
    $json = & $programPath --no-gui --session-dir $work --session smoke --json --quiet @Command | Out-String
    if ($LASTEXITCODE -ne 0) { throw "CLI failure: $($Command -join ' ') $json" }
    $result = $json | ConvertFrom-Json
    if (!$result.ok) { throw "Command failed: $json" }
    return $result.data
}
$savedEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $env:GEIMG_LPGS_SEED = '20261020'
    if ($Plugin) {
        $env:GEIMG_LPGS_PLUGIN = (Resolve-Path -LiteralPath $Plugin).Path
        $env:GEIMG_LPGS_CORE = 'plugin'
    } else {
        $env:GEIMG_LPGS_PLUGIN = $null
        $env:GEIMG_LPGS_CORE = 'builtin'
    }
    $core = Invoke-PreviewCheck @('lpgs.selftest')
    if ($core.version -ne '1.4.0' -or $core.contract -ne 2 -or $core.shapes -ne 300) { throw 'Unexpected active core' }
    if (!$Plugin -and $core.source -ne 'built-in') { throw 'Bundled core was not selected' }
    if ($Plugin -and $core.source -ne 'plugin') { throw 'Plugin was not selected' }
    $suggest = Invoke-PreviewCheck @('fit','recommend','--input',$source)
    if ($suggest.recommend.mode.value -ne 'transparent' -or $suggest.recommend.kernel.value -ne 'aa') {
        throw 'Actual alpha detection or recommended kernel failed'
    }
    $null = Invoke-PreviewCheck @('next')
    $null = Invoke-PreviewCheck @('image','add',$source)
    $null = Invoke-PreviewCheck @('next')
    if ((Invoke-PreviewCheck @('advanced','get','kernel')).value -ne 'aa') { throw 'New session kernel' }
    $mode = Invoke-PreviewCheck @('fit','mode','transparent')
    if ($mode.alpha_model -ne 'black_white_joint' -or $mode.warning_kind) { throw 'Expected joint matte' }
    $null = Invoke-PreviewCheck @('advanced','set','edge-aware','on')
    $null = Invoke-PreviewCheck @('advanced','set','max-dim','320')
    $null = Invoke-PreviewCheck @('advanced','set','speed','100')
    $null = Invoke-PreviewCheck @('fit','shapes','1100')
    $run = Invoke-PreviewCheck @('fit','start','--until','full','--timeout','90')
    if ($run.shape_count -ne 1100 -or $run.timed_out) { throw 'Fit budget mismatch' }
    $null = Invoke-PreviewCheck @('advanced','set','max-dim','320')
    $null = Invoke-PreviewCheck @('region','add','detail','300,300,400,400')
    $sessionShapes = $run.shapes_file
    $originalHash = (Get-FileHash -LiteralPath $sessionShapes).Hash
    $previewPath = Join-Path $work 'preview.png'
    $plan = Invoke-PreviewCheck @('region','refocus','detail','--ratio','0.05','--dry-run','--out',$previewPath)
    if ($plan.applied -or $plan.transferred -ne 55 -or $plan.shape_count -ne 1100 -or
        (Get-FileHash -LiteralPath $sessionShapes).Hash -ne $originalHash) { throw 'Refocus preview modified the session' }
    $actualPath = Join-Path $work 'applied.png'
    $commit = Invoke-PreviewCheck @('region','refocus','detail','--ratio','0.05','--out',$actualPath)
    if (!$commit.applied -or $commit.transferred -ne 55 -or $commit.shape_count -ne 1100 -or
        $commit.region_score_after -ne $plan.region_score_after -or $commit.full_score_after -ne $plan.full_score_after -or
        (Get-FileHash -LiteralPath $previewPath).Hash -ne (Get-FileHash -LiteralPath $actualPath).Hash -or
        (Get-FileHash -LiteralPath $sessionShapes).Hash -eq $originalHash) { throw 'Refocus apply differs from preview' }
    Write-Host "PASS fixed budget $($commit.shape_count), regional $($commit.region_score_before) -> $($commit.region_score_after)"
    $null = Invoke-PreviewCheck @('region','optimize','detail','--ratio','0.3')
    $null = Invoke-PreviewCheck @('region','fit','detail','--shapes','1180')
    $null = Invoke-PreviewCheck @('next')
    foreach ($variant in @('detail','compact','raw')) {
        $dst = Join-Path $work $variant
        $opts = if ($variant -eq 'raw') { @('--pack','off','--alpha-max','192') } else { @('--pack-quality',$variant) }
        $export = Invoke-PreviewCheck (@('export','dataset','--out',$dst)+$opts)
        if ($export.shape_count -ne 1180) { throw 'Region count mismatch' }
        $metrics = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $dst 'metrics.json') | ConvertFrom-Json
        if ($metrics.kernel -ne 'aa' -or $null -eq $metrics.perceptual.score -or $null -eq $metrics.lua_perceptual.score) {
            throw 'Missing evaluation'
        }
        foreach ($file in @('lua/geimg_render.lua','preview.png','lua_preview.png','perceptual_diff.png','shapes.json')) {
            if (!(Test-Path -LiteralPath (Join-Path $dst $file))) { throw "Missing file: $file" }
        }
        if ($variant -eq 'detail') {
            $baseline = $export.quality.perceptual
            if ($export.lua.q_pos -ne .0625 -or $export.lua.q_size -ne .0625) { throw 'Unexpected fine grid' }
        } elseif ($variant -eq 'compact') {
            if ($export.lua.q_pos -ne .5 -or $export.lua.q_size -ne .25) { throw 'Unexpected compact grid' }
        } elseif ($export.lua.pack_mode -ne 'off' -or $export.lua.q_pos -or $export.quality.lua_perceptual -ge $baseline) {
            throw 'Alpha cap did not change the Lua preview'
        }
        if ($export.quality.perceptual -ne $baseline) { throw 'Packing modified fitted shapes' }
        Write-Host "PASS $variant, visual $baseline, Lua $($export.quality.lua_perceptual), grid $($export.lua.q_pos)"
    }
    Write-Host "PASS $($core.source) $($core.version). Output: $work"
} finally {
    [Console]::OutputEncoding = $savedEncoding
    $env:GEIMG_LPGS_PLUGIN = $previousPlugin
    $env:GEIMG_LPGS_CORE = $previousCore
    $env:GEIMG_LPGS_SEED = $previousSeed
}
