<#
.SYNOPSIS
  데모 공장 DB(개발 DB) 를 GitHub Pages 데모용 스냅샷으로 내보낸다.
  src\SEau.Spc.Demo\wwwroot\data\snapshot.json  (표 단위: columns + rows)

  - 시각 값은 모두 "exportedAt(내보낸 날 UTC 자정, epoch 초)" 기준 초. DATE 는 그날 자정.
  - 큰 표는 상수·파생 컬럼을 빼고 보낸다 (LineId·MoldCode·ReceivedAt·SourceKey·스펙 스냅샷은 브라우저에서 다시 만든다).
    MASS / false 같은 기본값은 null 로 보낸다.
  - PIN 해시·지문 템플릿·키 같은 비밀 값은 내보내지 않는다.

  브라우저 데모는 이 스냅샷을 읽고 "지금" 기준으로 7일 단위로 시각을 옮긴 뒤,
  모자란 구간과 실시간 검사는 같은 공정 모델(DemoPlantModel)로 이어서 만든다.

.EXAMPLE
  .\tools\Export-DemoSnapshot.ps1                       # appsettings.Development.json 의 DB
  .\tools\Export-DemoSnapshot.ps1 -Server spc-devdb01   # 다른 서버의 SEauSpc_Dev
#>
param(
  [string]$Server,
  [string]$Database = "SEauSpc_Dev",
  [string]$Plant = "SEAU"
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ($Server) {
  $cs = "Server=$Server;Database=$Database;Integrated Security=true;TrustServerCertificate=true"
} else {
  $cfg = Get-Content (Join-Path $root "src\SEau.Spc.Web\appsettings.Development.json") -Raw | ConvertFrom-Json
  $cs = $cfg.ConnectionStrings.SpcDb
}

$tables = [ordered]@{
  "Plant"                = "SELECT * FROM mst.Plant WHERE PlantCode = @p"
  "Line"                = "SELECT LineId, LineCode, LineName, ProcessType, ExternalCode, DisplayOrder, IsActive FROM mst.Line WHERE PlantCode = @p"
  "Machine"              = "SELECT MachineId, LineId, MachineCode, MachineName, QrCode, Tonnage, ExternalCode, DisplayOrder, IsSpcTarget, IsActive, UpdatedBy FROM mst.Machine WHERE PlantCode = @p"
  "Shift"                = "SELECT ShiftCode, ShiftName, DATEDIFF(MINUTE, '00:00', StartLocal) AS StartMin, DATEDIFF(MINUTE, '00:00', EndLocal) AS EndMin, EndsNextDay, DisplayOrder, IsActive FROM mst.Shift WHERE PlantCode = @p"
  "Part"                 = "SELECT PartId, PartNo, PartName, CustomerCode, CarModel, ExternalCode, IsSpcTarget, IsActive, UpdatedBy FROM mst.Part WHERE PlantCode = @p"
  "MachinePartRun"       = "SELECT RunId, MachineId, PartId, MoldCode, CavityCount, StartedAt, EndedAt, Source, SourceKey, CreatedBy, CreatedAt FROM mst.MachinePartRun WHERE PlantCode = @p"
  "Ctq"                  = "SELECT CtqId, PartId, CtqCode, CtqName, CtqNameLocal, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl, SubgroupSize, ChartType, SampleIntervalMin, DataSource, PerCavity, Gauge, DisplayOrder, IsActive, UpdatedBy FROM mst.Ctq WHERE PlantCode = @p"
  "DefectCodeRevision"   = "SELECT RevisionNo, EffectiveDate, Summary, ApprovedBy, CreatedAt FROM mst.DefectCodeRevision WHERE PlantCode = @p"
  "DefectCode"           = "SELECT DefectCode, NameEn, NameKo, DisplayOrder, ColorHex, RequiresReason, IntroducedRevision, PromotedFromReason, IsActive, UpdatedBy FROM mst.DefectCode WHERE PlantCode = @p"
  "ThresholdCode"        = "SELECT ThresholdCode, Unit, Description FROM mst.ThresholdCode"
  "Threshold"            = "SELECT ThresholdId, ThresholdCode, LineId, MachineId, PartId, Value, Note, UpdatedBy, ValidFrom FROM mst.Threshold WHERE PlantCode = @p"
  "ProductionTypeCode"   = "SELECT ProductionType, NameEn, NameKo, IsMass, DisplayOrder FROM spc.ProductionTypeCode"
  "Role"                 = "SELECT RoleCode, RoleName, Description FROM sec.Role"
  "AppUser"              = "SELECT UserId, EmployeeNo, DisplayName, DisplayNameLocal, Email, PreferredLanguage, IsActive, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy FROM sec.AppUser WHERE PlantCode = @p"
  "UserRole"             = "SELECT r.UserId, r.RoleCode, r.GrantedAt, r.GrantedBy FROM sec.UserRole AS r JOIN sec.AppUser AS u ON u.UserId = r.UserId WHERE u.PlantCode = @p"
  "UserCredential"       = "SELECT c.UserId, c.CredentialType, c.UpdatedAt, c.MustChange, c.FailedCount, c.LockedUntil FROM sec.UserCredential AS c JOIN sec.AppUser AS u ON u.UserId = c.UserId WHERE u.PlantCode = @p"
  "Device"               = "SELECT DeviceId, DeviceType, DeviceName, Model, SerialNo, AppVersion, IsBlocked, BlockedAt, BlockedReason, RegisteredAt, RegisteredBy, LastSeenAt, LastTemplateSyncAt FROM sec.Device WHERE PlantCode = @p"
  "LoginSession"         = "SELECT SessionId, UserId, DeviceId, Method, StartedAt, LastActivityAt, EndedAt, EndReason, IsOfflineStart FROM sec.LoginSession WHERE PlantCode = @p"
  "AlarmRule"            = "SELECT RuleCode, NameEn, NameKo, Category, DefaultSeverity, IsEnabled, Description FROM alm.AlarmRule"
  "RecipientGroup"       = "SELECT GroupId, GroupCode, GroupName, TeamsWebhookRef, IsActive, UpdatedBy FROM alm.RecipientGroup WHERE PlantCode = @p"
  "RecipientGroupMember" = "SELECT m.MemberId, m.GroupId, m.UserId, m.ExternalEmail, m.AddedBy, m.AddedAt FROM alm.RecipientGroupMember AS m JOIN alm.RecipientGroup AS g ON g.GroupId = m.GroupId WHERE g.PlantCode = @p"
  "AlarmRouting"         = "SELECT RoutingId, RuleCode, MinSeverity, LineId, GroupId, Channel, IsActive FROM alm.AlarmRouting WHERE PlantCode = @p"
  "Inspection"           = "SELECT InspectionId, MachineId, PartId, RunId, ShiftCode, ProductionDate, InspectedAt, Source, NULLIF(ProductionType, 'MASS') AS ProductionType, InspectorUserId, SessionId, DeviceId, NULLIF(IsOfflineCaptured, 0) AS IsOfflineCaptured, Note, NULLIF(IsVoided, 0) AS IsVoided, VoidReason, UpdatedAt, UpdatedBy, ChangeReason FROM spc.Inspection WHERE PlantCode = @p ORDER BY InspectedAt, InspectionId"
  "Measurement"          = "SELECT m.InspectionId, m.CtqId, m.SampleNo, m.CavityNo, m.Value, NULLIF(m.OutOfSpecConfirmed, 0) AS OutOfSpecConfirmed FROM spc.Measurement AS m JOIN spc.Inspection AS i ON i.InspectionId = m.InspectionId WHERE i.PlantCode = @p ORDER BY m.MeasurementId"
  "DefectEntry"          = "SELECT InspectionId, DefectCode, Qty, CavityNo, Reason FROM spc.DefectEntry WHERE PlantCode = @p ORDER BY DefectEntryId"
  "ControlLimit"         = "SELECT ControlLimitId, PartId, CtqId, MachineId, CavityNo, ChartType, SubgroupSize, CenterX, UclX, LclX, CenterDispersion, UclDispersion, LclDispersion, SigmaWithin, Method, BasisFrom, BasisTo, BasisSubgroups, EffectiveFrom, EffectiveTo, Status, ApprovedBy, ApprovedAt, Note, CreatedBy, CreatedAt FROM spc.ControlLimit WHERE PlantCode = @p"
  "ProductionOutput"     = "SELECT OutputId, ProductionDate, ShiftCode, LineId, MachineId, PartId, ProducedQty, Source, SourceKey, LoadedAt FROM spc.ProductionOutput WHERE PlantCode = @p"
  "Event4M"              = "SELECT EventId, MachineId, PartId, Category, EventType, OccurredAt, Description, Source, CreatedBy, CreatedAt FROM spc.Event4M WHERE PlantCode = @p"
  "ReportNote"           = "SELECT ReportNoteId, ProductionDate, LineId, Note, UpdatedBy, UpdatedAt FROM spc.ReportNote WHERE PlantCode = @p"
  "Alarm"                = "SELECT AlarmId, DedupeKey, RuleCode, Severity, LineId, MachineId, PartId, CtqId, CavityNo, DefectCode, InspectionId, ControlLimitId, ProductionDate, ObservedValue, LimitValue, Message, OccurredAt, Status, AssigneeUserId, AckBy, AckAt, ClosedBy, ClosedAt FROM alm.Alarm WHERE PlantCode = @p"
  "AlarmNote"            = "SELECT n.AlarmNoteId, n.AlarmId, n.NoteText, n.CreatedBy, n.CreatedAt FROM alm.AlarmNote AS n JOIN alm.Alarm AS a ON a.AlarmId = n.AlarmId WHERE a.PlantCode = @p"
  "Notification"         = "SELECT n.NotificationId, n.AlarmId, n.RoutingId, n.Channel, n.Target, n.Status, n.Attempts, n.NextAttemptAt, n.LastError, n.CreatedAt, n.SentAt FROM alm.Notification AS n JOIN alm.Alarm AS a ON a.AlarmId = n.AlarmId WHERE a.PlantCode = @p"
}

# 시각 기준 = 내보낸 날 UTC 자정
$epoch = [DateTime]::new(1970, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
$base = [DateTime]::UtcNow.Date
$exportedAt = [long](($base - $epoch).TotalSeconds)

function Format-Value($v) {
  if ($v -is [DBNull] -or $null -eq $v) { return "null" }
  if ($v -is [bool]) { if ($v) { return "true" } else { return "false" } }
  if ($v -is [DateTime]) { return [string][long][Math]::Round(($v - $base).TotalSeconds) }
  if ($v -is [Guid]) { return '"' + $v.ToString() + '"' }
  if ($v -is [decimal] -or $v -is [double] -or $v -is [single]) { return ([decimal]$v).ToString("0.#########", [Globalization.CultureInfo]::InvariantCulture) }
  if ($v -is [byte] -or $v -is [int16] -or $v -is [int32] -or $v -is [int64]) { return [string]$v }
  $s = [string]$v
  $sb = New-Object Text.StringBuilder ($s.Length + 2)
  [void]$sb.Append('"')
  foreach ($ch in $s.ToCharArray()) {
    switch ($ch) {
      '"' { [void]$sb.Append('\"') } '\' { [void]$sb.Append('\\') }
      "`n" { [void]$sb.Append('\n') } "`r" { [void]$sb.Append('\r') } "`t" { [void]$sb.Append('\t') }
      default { if ([int]$ch -lt 32) { [void]$sb.AppendFormat('\u{0:x4}', [int]$ch) } else { [void]$sb.Append($ch) } }
    }
  }
  [void]$sb.Append('"')
  return $sb.ToString()
}

$conn = New-Object System.Data.SqlClient.SqlConnection $cs
$conn.Open()
$out = New-Object Text.StringBuilder (20MB)
[void]$out.Append('{"plant":"' + $Plant + '","exportedAt":' + $exportedAt + ',"tables":{')
$first = $true
foreach ($name in $tables.Keys) {
  $cmd = $conn.CreateCommand(); $cmd.CommandTimeout = 300
  $cmd.CommandText = $tables[$name]; [void]$cmd.Parameters.AddWithValue("@p", $Plant)
  $r = $cmd.ExecuteReader()
  if (-not $first) { [void]$out.Append(',') }; $first = $false
  $cols = @(for ($i = 0; $i -lt $r.FieldCount; $i++) { '"' + $r.GetName($i) + '"' })
  [void]$out.Append('"' + $name + '":{"columns":[' + ($cols -join ',') + '],"rows":[')
  $n = 0
  $vals = New-Object object[] $r.FieldCount
  while ($r.Read()) {
    [void]$r.GetValues($vals)
    if ($n -gt 0) { [void]$out.Append(',') }
    [void]$out.Append('[')
    for ($i = 0; $i -lt $vals.Length; $i++) { if ($i -gt 0) { [void]$out.Append(',') }; [void]$out.Append((Format-Value $vals[$i])) }
    [void]$out.Append(']')
    $n++
  }
  $r.Close()
  [void]$out.Append(']}')
  Write-Host ("{0,-22} {1,8}" -f $name, $n)
}
[void]$out.Append('}}')
$conn.Close()

$dir = Join-Path $root "src\SEau.Spc.Demo\wwwroot\data"
New-Item -ItemType Directory -Force $dir | Out-Null
$file = Join-Path $dir "snapshot.json"
[IO.File]::WriteAllText($file, $out.ToString(), (New-Object Text.UTF8Encoding $false))
Write-Host ("Saved {0} ({1:N1} MB)" -f $file, ((Get-Item $file).Length / 1MB))
