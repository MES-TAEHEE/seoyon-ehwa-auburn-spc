<#
.SYNOPSIS
  브라우저 데모(src\SEau.Spc.Demo)를 GitHub Pages 에 올릴 정적 파일로 만든다.

  1) (선택) -RefreshSnapshot: 개발 DB 에서 snapshot.json 을 다시 내보낸다
  2) dotnet publish -c Release
  3) <base href> 를 Pages 경로(/저장소이름/)로 바꾸고, 404.html(새로고침·직접 링크용)과 .nojekyll(_framework 폴더 허용)을 만든다

  결과 폴더(기본 artifacts\demo-site)를 Pages 저장소의 루트(또는 gh-pages 브랜치)에 그대로 올리면 된다.

.EXAMPLE
  .\tools\Publish-Demo.ps1 -BasePath /seoyon-ehwa-auburn-spc-demo/
  .\tools\Publish-Demo.ps1 -BasePath /seoyon-ehwa-auburn-spc-demo/ -RefreshSnapshot
#>
param(
  [Parameter(Mandatory = $true)][string]$BasePath,
  [string]$Output,
  [switch]$RefreshSnapshot
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if (-not $Output) { $Output = Join-Path $root "artifacts\demo-site" }
if (-not $BasePath.StartsWith("/")) { $BasePath = "/" + $BasePath }
if (-not $BasePath.EndsWith("/")) { $BasePath += "/" }

if ($RefreshSnapshot) {
  & (Join-Path $PSScriptRoot "Export-DemoSnapshot.ps1")
}

$publish = Join-Path $root "artifacts\demo-publish"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish (Join-Path $root "src\SEau.Spc.Demo\SEau.Spc.Demo.csproj") -c Release -o $publish -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

if (Test-Path $Output) { Remove-Item -Recurse -Force $Output }
Copy-Item -Recurse (Join-Path $publish "wwwroot") $Output

$index = Join-Path $Output "index.html"
$html = [IO.File]::ReadAllText($index)
$html = $html.Replace('<base href="/" />', "<base href=`"$BasePath`" />")
[IO.File]::WriteAllText($index, $html, (New-Object Text.UTF8Encoding $false))
# Pages 는 없는 경로에 404.html 을 준다 → 같은 앱을 띄우면 /dashboard 같은 직접 링크·새로고침도 동작한다
Copy-Item $index (Join-Path $Output "404.html")
# _framework 처럼 밑줄로 시작하는 폴더를 Jekyll 이 숨기지 않게 한다
New-Item -ItemType File -Force (Join-Path $Output ".nojekyll") | Out-Null

$size = (Get-ChildItem -Recurse -File $Output | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Demo site: {0} ({1:N1} MB, base {2})" -f $Output, $size, $BasePath)
