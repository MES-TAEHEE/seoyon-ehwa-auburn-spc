<#
.SYNOPSIS
  개발용 src\SEau.Spc.Web\appsettings.Development.json 을 만든다 (깃에 올라가지 않는 각자 PC 의 파일).

  이 파일에는 공용 개발 DB 접속 정보와 키만 들어간다. 로그인 계정·PIN 은 DB 에서 관리하고 설정 파일에 넣지 않는다.
  - 서명 키(Auth:SigningKey): PC 마다 새로 만든다 (그 PC 의 웹 서버가 발급한 로그인 토큰에만 쓰인다).
  - 지문 템플릿 키: 공용 DB 의 지문 데이터를 같이 읽어야 하므로 관리자에게 받은 값을 모두 같이 쓴다.

.EXAMPLE
  .\tools\New-DevSettings.ps1 -Server spc-devdb01                    # Windows 인증
  .\tools\New-DevSettings.ps1 -Server spc-devdb01 -SqlUser spc_dev   # SQL 계정 (비밀번호는 입력창에서)
  .\tools\New-DevSettings.ps1 -Server spc-devdb01 -Demo              # 데모 공장을 돌릴 PC 한 대에서만
  .\tools\New-DevSettings.ps1 -Server "(localdb)\MSSQLLocalDB"       # 혼자 쓰는 로컬 DB
#>
param(
  [Parameter(Mandatory = $true)][string]$Server,
  [string]$Database = "SEauSpc_Dev",
  [string]$SqlUser,
  [switch]$Demo,
  [switch]$Force
)
$ErrorActionPreference = "Stop"
$web = (Resolve-Path (Join-Path $PSScriptRoot "..\src\SEau.Spc.Web")).Path
$target = Join-Path $web "appsettings.Development.json"
if ((Test-Path $target) -and -not $Force) {
  Write-Host "이미 있습니다: $target  (다시 만들려면 -Force)"
  exit 0
}

function ConvertFrom-Secure([Security.SecureString]$s) {
  $p = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($s)
  try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($p) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($p) }
}
function New-Key { $b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b) }

# 1) DB 접속
$cs = "Server=$Server;Database=$Database;TrustServerCertificate=true"
if ($SqlUser) {
  $pw = ConvertFrom-Secure (Read-Host "SQL 비밀번호 ($SqlUser)" -AsSecureString)
  $cs += ";User ID=$SqlUser;Password=$pw"
} else {
  $cs += ";Integrated Security=true"
}
try {
  $conn = New-Object System.Data.SqlClient.SqlConnection "$cs;Connect Timeout=10"
  $conn.Open()
  $cmd = $conn.CreateCommand(); $cmd.CommandText = "SELECT COUNT(*) FROM sec.AppUser"
  $users = $cmd.ExecuteScalar()
  $conn.Close()
  Write-Host "DB 연결 확인: $Server / $Database (사용자 $users 명)"
} catch {
  Write-Warning "DB 에 연결하지 못했습니다: $($_.Exception.Message)"
  Write-Warning "서버 이름·권한을 확인하세요. 파일은 그대로 만들어 둡니다."
}

# 2) 지문 템플릿 키 (공용)
$key = ConvertFrom-Secure (Read-Host "지문 템플릿 키 (관리자에게 받은 값, 혼자 쓰는 로컬 DB 면 Enter)" -AsSecureString)
if ([string]::IsNullOrWhiteSpace($key)) {
  $key = New-Key
  Write-Host "새 지문 템플릿 키를 만들었습니다 (이 PC 전용). 공용 DB 라면 관리자에게 받은 키로 다시 만드세요."
}

$json = [ordered]@{
  Logging           = @{ LogLevel = [ordered]@{ Default = "Information"; "Microsoft.AspNetCore" = "Warning" } }
  ConnectionStrings = @{ SpcDb = $cs }
  Auth              = @{ SigningKey = New-Key }
  Biometrics        = @{ TemplateProtection = [ordered]@{ CurrentKeyVersion = 1; Keys = @{ "1" = $key } } }
  Demo              = @{ Enabled = [bool]$Demo }
}
[IO.File]::WriteAllText($target, ($json | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding $false))

Write-Host "만들었습니다: $target"
if ($Demo) { Write-Host "데모 공장: 켬 (공용 DB 에서는 한 PC 에서만 실제로 돌고, 나머지는 대기합니다)" }
Write-Host "로그인 계정과 PIN 은 관리자에게 따로 받으세요 (Users & devices 화면에서 관리)."
