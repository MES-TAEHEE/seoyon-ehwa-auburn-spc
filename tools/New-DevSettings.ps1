<#
.SYNOPSIS
  개발용 appsettings.Development.json 을 만든다 (깃에는 올라가지 않는 파일).
  appsettings.Development.example.json 을 복사해 서명 키·지문 템플릿 키를 무작위로 넣고,
  데모 사용자(1001 검사원, 1002 검사원, 9001 QA 관리자)의 PIN 을 무작위 4자리로 정해 화면에 보여 준다.
.EXAMPLE
  .\tools\New-DevSettings.ps1
  .\tools\New-DevSettings.ps1 -Server "localhost\SQLEXPRESS"
#>
param(
  [string]$Server = "localhost",
  [switch]$Force
)
$ErrorActionPreference = "Stop"
$web = Join-Path $PSScriptRoot "..\src\SEau.Spc.Web"
$target = Join-Path $web "appsettings.Development.json"
if ((Test-Path $target) -and -not $Force) {
  Write-Host "이미 있습니다: $target  (덮어쓰려면 -Force)"
  exit 0
}

function New-Key { $b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b) }
function New-Pin {
  do { $p = "{0:D4}" -f (Get-Random -Minimum 0 -Maximum 10000) }
  while ($p -match '^(\d)\1{3}$' -or "0123456789".Contains($p) -or "9876543210".Contains($p))
  $p
}

$json = Get-Content (Join-Path $web "appsettings.Development.example.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$json.ConnectionStrings.SpcDb = "Server=$Server;Database=SEauSpc_Dev;Integrated Security=true;TrustServerCertificate=true"
$json.Auth.SigningKey = New-Key
$json.Biometrics.TemplateProtection.Keys."1" = New-Key
$pins = [ordered]@{}
foreach ($no in "1001", "1002", "9001") { $pins[$no] = New-Pin; $json.DevSeed.Pins.$no = $pins[$no] }

$utf8 = New-Object Text.UTF8Encoding $false
[IO.File]::WriteAllText((Resolve-Path $web).Path + "\appsettings.Development.json", ($json | ConvertTo-Json -Depth 10), $utf8)

Write-Host "만들었습니다: $target"
Write-Host "개발 DB 데모 사용자 PIN (처음 실행할 때 PIN 이 없는 사용자에게만 설정됩니다):"
$pins.GetEnumerator() | ForEach-Object { Write-Host ("  {0} : {1}" -f $_.Key, $_.Value) }
