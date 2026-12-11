<#
.SYNOPSIS
  database\*.sql 을 번호 순서대로 실행한다 (GO 단위로 분할).
.EXAMPLE
  .\deploy.ps1                                  # localhost, SEauSpc_Dev, Windows 인증
  .\deploy.ps1 -IncludeDevSeed                  # 개발 DB + 샘플 데이터
  .\deploy.ps1 -Server "spc-db01" -Database SEauSpc
  .\deploy.ps1 -Server "spc-devdb01" -IncludeDevSeed -SqlUser spc_admin   # 공용 개발 DB (SQL 계정)
.NOTES
  Windows PowerShell 5.1 기준 (System.Data.SqlClient). 000_ 스크립트는 master 에서, 나머지는 대상 DB 에서 실행한다.
  모든 스크립트는 다시 실행해도 안전하도록(idempotent) 작성한다.
#>
param(
    [string]$Server = "localhost",
    [string]$Database = "SEauSpc_Dev",
    [switch]$IncludeDevSeed,         # database\dev\*.sql (개발·데모용 샘플). 운영 배포에서는 쓰지 않는다
    [string]$SqlUser                 # SQL 계정으로 접속할 때 (비밀번호는 입력창에서). 없으면 Windows 인증
)

$ErrorActionPreference = "Stop"

function Invoke-SqlBatches([string]$connectionString, [string]$sql, [string]$label) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $connectionString
    $conn.Open()
    try {
        $batches = [regex]::Split($sql, '^\s*GO\s*$', [System.Text.RegularExpressions.RegexOptions]::Multiline -bor [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        $n = 0
        foreach ($batch in $batches) {
            if ([string]::IsNullOrWhiteSpace($batch)) { continue }
            $n++
            $cmd = $conn.CreateCommand()
            $cmd.CommandText = $batch
            $cmd.CommandTimeout = 120
            try { [void]$cmd.ExecuteNonQuery() }
            catch {
                $msg = if ($_.Exception.InnerException) { $_.Exception.InnerException.Message } else { $_.Exception.Message }
                throw "[$label] batch $n failed: $msg"
            }
        }
        Write-Host ("  {0,-32} {1} batch(es)" -f $label, $n)
    }
    finally { $conn.Close() }
}

$base = "Server=$Server;TrustServerCertificate=true;Connect Timeout=10"
if ($SqlUser) {
    $secure = Read-Host "SQL password ($SqlUser)" -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { $base += ";User ID=$SqlUser;Password=" + [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
} else {
    $base += ";Integrated Security=true"
}
$scripts = @(Get-ChildItem -Path $PSScriptRoot -Filter "*.sql" | Sort-Object Name)
if ($IncludeDevSeed) {
    $scripts += @(Get-ChildItem -Path (Join-Path $PSScriptRoot "dev") -Filter "*.sql" | Sort-Object Name)
}

Write-Host "Deploying to $Server / $Database"
foreach ($file in $scripts) {
    $sql = (Get-Content $file.FullName -Raw -Encoding UTF8).Replace('$(DatabaseName)', $Database)
    $target = if ($file.Name -like "000_*") { "master" } else { $Database }
    Invoke-SqlBatches "$base;Database=$target" $sql $file.Name
}
Write-Host "Done."
