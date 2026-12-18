#上传更新到自有对象桶：mods 桶 Mayday-Host-Control/ 文件夹
# 用法（项目根目录执行）：powershell -NoProfile -ExecutionPolicy Bypass -File .\upload.ps1
# 动作：① PUT dist 的 .maydaymod 到 mods/Mayday-Host-Control/<包名>
#      ② 读 manifest.json 的 version，PUT version.json {version,file,sha256,updated}
#      ③ HEAD 复核两个对象
# 只能走 curl --aws-sigv4（本项目手写 SigV4 在雨云网关反复 SignatureDoesNotMatch，见 ReportMod.cs 注释）。
# 注意：curl 的 -w %{http_code} 输出到 stdout，-o 输出正文，必须分开捕获。

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$manifest = Join-Path $root 'manifest.json'
$dist = Join-Path $root 'dist'
$errLog = Join-Path $env:TEMP 'mayday-upload-err.log'

$ak = 'TD1NV03I0Y8N14SRWUDK'
$sk = '7a0jJh1JRoqV0v91KjTTZoHeEUaaatn0znkaFH47'
$endpoint = 'https://cn-nb1.rains3.com'
$region = 'cn-nb1'
$bucket = 'mods'
$prefix = 'Mayday-Host-Control/'

# manifest 带 UTF-8 BOM，必须 -Encoding utf8 才能读出中文（GBK 会乱码）
$version = ((Get-Content -Raw -Encoding utf8 $manifest | ConvertFrom-Json).version)
if ($version -notmatch '^\d+(\.\d+)*$') { throw "bad manifest version: '$version'" }
$pkgName = "Mayday-Host-Control-$version.maydaymod"
$pkgPath = Join-Path $dist $pkgName
if (-not (Test-Path -LiteralPath $pkgPath)) { throw "package not found: $pkgPath" }
$sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $pkgPath).Hash.ToLowerInvariant()
$pkgKey = $prefix + $pkgName
$vjKey = $prefix + 'version.json'
$vj = @{ version = $version; file = $pkgName; sha256 = $sha; updated = (Get-Date).ToUniversalTime().ToString('o') } | ConvertTo-Json -Compress

function Invoke-Curl([string[]] $CurlArgs) {
    $all = @('--aws-sigv4', ('aws:amz:' + $region + ':s3'), '--user', ($ak + ':' + $sk),
              '--silent', '--show-error') + $CurlArgs
    $out = & curl.exe @all
    $exit = $LASTEXITCODE
    $text = ''
    if ($null -ne $out) { $text = (@($out) -join '') }
    return @{ Exit = $exit; Out = $text.Trim() }
}

# ① 上传包（--data-binary 保持二进制原样；-o 收正文，-w 的状态码走 stdout）
Write-Host "PUT $pkgKey ($sha)"
$pkgUrl = $endpoint + '/' + $bucket + '/' + $pkgKey
$vjUrl = $endpoint + '/' + $bucket + '/' + $vjKey
$pkgBodyOut = Join-Path $env:TEMP 'up_pkg_body.txt'
$vjBodyOut = Join-Path $env:TEMP 'up_vj_body.txt'
$h1Out = Join-Path $env:TEMP 'up_h1.txt'
$h2Out = Join-Path $env:TEMP 'up_h2.txt'
$r = Invoke-Curl @('-X', 'PUT', '--data-binary', ('@' + $pkgPath), '-w', '%{http_code}', '-o', $pkgBodyOut, $pkgUrl)
if ($r.Exit -ne 0) { throw "package curl exit $($r.Exit)" }
if ($r.Out -ne '200') { throw "package PUT HTTP '$($r.Out)'" }

# ② 上传 version.json
Write-Host "PUT $vjKey -> $vj"
$vjTmp = Join-Path $env:TEMP 'mayday-version.json'
[System.IO.File]::WriteAllText($vjTmp, $vj, (New-Object System.Text.UTF8Encoding($false)))
$r = Invoke-Curl @('-X', 'PUT', '-H', 'Content-Type: application/json', '--data-binary', ('@' + $vjTmp), '-w', '%{http_code}', '-o', $vjBodyOut, $vjUrl)
if ($r.Exit -ne 0) { throw "version.json curl exit $($r.Exit)" }
if ($r.Out -ne '200') { throw "version.json PUT HTTP '$($r.Out)'" }

# ③ HEAD 复核（-I 时头进 -o 文件，状态码仍在 stdout；偶发空输出，重试一次）
$r1 = Invoke-Curl @('-I', '-w', '%{http_code}', '-o', $h1Out, $pkgUrl)
if ($r1.Out -eq '') { $r1 = Invoke-Curl @('-I', '-w', '%{http_code}', '-o', $h1Out, $pkgUrl) }
$r2 = Invoke-Curl @('-I', '-w', '%{http_code}', '-o', $h2Out, $vjUrl)
if ($r2.Out -eq '') { $r2 = Invoke-Curl @('-I', '-w', '%{http_code}', '-o', $h2Out, $vjUrl) }
if ($r1.Out -ne '200' -or $r2.Out -ne '200') { throw "HEAD verify failed: pkg='$($r1.Out)' vj='$($r2.Out)'" }

Write-Host 'UPLOAD OK'
Write-Host ('  ' + $endpoint + '/' + $bucket + '/' + $pkgKey)
Write-Host ('  ' + $endpoint + '/' + $bucket + '/' + $vjKey + '  (' + $vj + ')')
