# 发布一条龙：publish 单文件 exe → 打 zip → 建/更新 GitHub Release → 传附件。
#
#   tools\release.ps1                     版本号取自 src\LyricIsland\LyricIsland.csproj 的 <Version>
#   tools\release.ps1 -SkipBuild          直接用 out\ 里现成的 exe 重新打包上传
#   tools\release.ps1 -Notes notes.md     用这个 markdown 当 release 说明（可选）
#
# 前提：tag 已经推上去（git push origin v$version）。
# 凭据：优先 $env:GITHUB_TOKEN，否则用 git 已存的凭据 —— 和 git push 用的是同一份
# （Git Credential Manager 里那条，git credential fill 取出来，不落盘、不打印）。
param(
    [switch]$SkipBuild,
    [string]$Notes
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'src\LyricIsland\LyricIsland.csproj'
$outDir = Join-Path $root 'out'

$version = ([regex]'<Version>([^<]+)</Version>').Match((Get-Content $proj -Raw)).Groups[1].Value
if (-not $version) { throw 'csproj 里没有 <Version>' }

$exe = Join-Path $outDir 'LyricIsland.exe'
$zip = Join-Path $outDir "LyricIsland-$version-win-x64.zip"

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'dotnet.cmd') publish $proj -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -o $outDir --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }
}
if (-not (Test-Path $exe)) { throw "没有 $exe" }

Compress-Archive -Path $exe, (Join-Path $root 'pkg\使用说明.md') -DestinationPath $zip -Force

# ---- GitHub ----
$remote = git -C $root remote get-url origin
if ($remote -notmatch 'github\.com[:/](?<owner>[^/]+)/(?<repo>[^/.]+)') { throw "看不懂的 remote: $remote" }
$owner, $repo = $Matches.owner, $Matches.repo
$tag = "v$version"
$api = "https://api.github.com/repos/$owner/$repo"

$token = $env:GITHUB_TOKEN
if (-not $token) {
    $cred = "protocol=https`nhost=github.com`n`n" | git -c credential.interactive=false credential fill
    $token = ($cred | Where-Object { $_ -like 'password=*' } | Select-Object -First 1) -replace '^password=', ''
}
if (-not $token) { throw '没有凭据：设 GITHUB_TOKEN，或先 git push 一次把凭据存进 Credential Manager' }
$auth = "Authorization: Bearer $token"

function Invoke-Gh([string[]]$Arguments) { curl.exe -s -H $auth -H 'Accept: application/vnd.github+json' @Arguments }

# 用 ReadAllText 而不是 Get-Content -Raw：后者返回的字符串带 PSPath/PSDrive 等 ETS 附加属性，
# ConvertTo-Json 会把它序列化成 {"value": ..., "PSDrive": ...}，塞进 release 说明里就是一堆垃圾。
$body = if ($Notes) { [IO.File]::ReadAllText((Resolve-Path $Notes), [Text.Encoding]::UTF8) } else { $null }

# 同 tag 的 release 已存在就复用，没有就用 tag 建
$rawRelease = Invoke-Gh @("$api/releases/tags/$tag")
$release = $rawRelease | ConvertFrom-Json
if (-not $release.id) {
    $payload = @{ tag_name = $tag; name = "LyricIsland $version"; body = $body; draft = $false } |
        ConvertTo-Json -Depth 3
    $file = Join-Path $env:TEMP "release-$version.json"
    [IO.File]::WriteAllText($file, $payload, (New-Object Text.UTF8Encoding($false)))
    $rawRelease = Invoke-Gh @('-X', 'POST', '-H', 'Content-Type: application/json', '--data-binary', "@$file", "$api/releases")
    $release = $rawRelease | ConvertFrom-Json
    Remove-Item $file -Force
} elseif ($body) {
    $payload = @{ body = $body } | ConvertTo-Json -Depth 3
    $file = Join-Path $env:TEMP "release-$version.json"
    [IO.File]::WriteAllText($file, $payload, (New-Object Text.UTF8Encoding($false)))
    $rawRelease = Invoke-Gh @('-X', 'PATCH', '-H', 'Content-Type: application/json', '--data-binary', "@$file", "$api/releases/$($release.id)")
    $release = $rawRelease | ConvertFrom-Json
    Remove-Item $file -Force
}
if (-not $release.id) { throw "建 release 失败（tag 推上去了吗？）: $rawRelease" }

# 同名附件先删掉，脚本可以反复跑
$name = Split-Path $zip -Leaf
foreach ($asset in $release.assets) {
    if ($asset.name -eq $name) {
        Invoke-Gh @('-X', 'DELETE', "$api/releases/assets/$($asset.id)") | Out-Null
    }
}

$rawUpload = Invoke-Gh @('-H', 'Content-Type: application/zip', '--data-binary', "@$zip",
    "https://uploads.github.com/repos/$owner/$repo/releases/$($release.id)/assets?name=$([uri]::EscapeDataString($name))")
$uploaded = $rawUpload | ConvertFrom-Json
if (-not $uploaded.id) { throw "上传附件失败 $name : $rawUpload" }

"release: $($release.html_url)"
"asset:   $($uploaded.name)  $($uploaded.size) bytes"
