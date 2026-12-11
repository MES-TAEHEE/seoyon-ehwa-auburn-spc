# 제약·트리거·뷰 검증. 각 테스트는 트랜잭션 안에서 실행 후 롤백하므로 데이터가 남지 않는다 (deploy.ps1 -IncludeDevSeed 선행)
param([string]$Server = "localhost", [string]$Database = "SEauSpc_Dev")
$ErrorActionPreference = "Stop"
$cs = "Server=$Server;Database=$Database;Integrated Security=true;TrustServerCertificate=true"

$setup = @"
SET NOCOUNT ON;
DECLARE @M INT = (SELECT MachineId FROM mst.Machine WHERE MachineCode='S1-IM-01');
DECLARE @L INT = (SELECT LineId FROM mst.Machine WHERE MachineId=@M);
DECLARE @P INT = (SELECT PartId FROM mst.Part WHERE PartNo='DEV-84710-AA000');
DECLARE @W INT = (SELECT CtqId FROM mst.Ctq WHERE PartId=@P AND CtqCode='WEIGHT');
DECLARE @D INT = (SELECT CtqId FROM mst.Ctq WHERE PartId=@P AND CtqCode='DIM-A');
DECLARE @U INT = (SELECT UserId FROM sec.AppUser WHERE EmployeeNo='1001');
DECLARE @Q INT = (SELECT UserId FROM sec.AppUser WHERE EmployeeNo='9001');
INSERT spc.Inspection (ClientGuid, PlantCode, LineId, MachineId, PartId, ShiftCode, ProductionDate, InspectedAt, Source, ProductionType, InspectorUserId)
VALUES (NEWID(), 'SEAU', @L, @M, @P, 'DAY', '2026-12-04', SYSUTCDATETIME(), 'TABLET', 'MASS', @U);
DECLARE @I BIGINT = SCOPE_IDENTITY();
INSERT spc.Measurement (InspectionId, CtqId, SampleNo, Value, LslSnapshot, UslSnapshot) VALUES
 (@I, @D, 1, 420.10, 419.20, 420.80), (@I, @D, 2, 420.30, 419.20, 420.80), (@I, @D, 3, 421.00, 419.20, 420.80),
 (@I, @W, 1, 1251.0, 1235.0, 1265.0);
"@

$tests = @(
  @{ Name = "AA without reason is rejected";     Expect = 50017; Sql = "INSERT spc.DefectEntry (InspectionId, PlantCode, DefectCode, Qty) VALUES (@I,'SEAU','AA',2);" },
  @{ Name = "AA with reason saves + vOtherReason"; Expect = 0; Sql = "INSERT spc.DefectEntry (InspectionId, PlantCode, DefectCode, Qty, Reason) VALUES (@I,'SEAU','AA',2,N'Gate mark'),(@I,'SEAU','D',1,NULL); SELECT CONCAT('reasons=', COUNT(*)) FROM spc.vOtherReason WHERE ReasonKey='gate mark';" },
  @{ Name = "Subgroup view (n, mean, range, OOS)"; Expect = 0; Sql = "SELECT CONCAT('n=',SampleCount,' mean=',CAST(MeanValue AS DECIMAL(9,3)),' R=',RangeValue,' oos=',OutOfSpecCount) FROM spc.vSubgroup WHERE InspectionId=@I AND CtqId=@D;" },
  @{ Name = "Measurement delete blocked";        Expect = 50013; Sql = "DELETE spc.Measurement WHERE InspectionId=@I;" },
  @{ Name = "Measurement update w/o reason blocked"; Expect = 50014; Sql = "UPDATE spc.Measurement SET Value=420.5 WHERE InspectionId=@I AND SampleNo=3 AND CtqId=@D;" },
  @{ Name = "Measurement update with reason keeps original"; Expect = 0; Sql = "UPDATE spc.Measurement SET Value=420.5, UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@Q, ChangeReason=N'Typo' WHERE InspectionId=@I AND SampleNo=3 AND CtqId=@D; SELECT CONCAT('history=', COUNT(*), ' original=', MAX(Value)) FROM spc.Measurement_History WHERE InspectionId=@I;" },
  @{ Name = "Spec snapshot immutable";           Expect = 50015; Sql = "UPDATE spc.Measurement SET UslSnapshot=999, UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@Q, ChangeReason=N'x' WHERE InspectionId=@I AND CtqId=@W;" },
  @{ Name = "Voided inspection leaves SPC views"; Expect = 0; Sql = "UPDATE spc.Inspection SET IsVoided=1, VoidReason=N'Wrong machine', UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@Q WHERE InspectionId=@I; SELECT CONCAT('subgroups=', COUNT(*)) FROM spc.vSubgroup WHERE InspectionId=@I;" },
  @{ Name = "Void cannot be undone";             Expect = 50012; Sql = "UPDATE spc.Inspection SET IsVoided=1, VoidReason=N'x', UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@Q WHERE InspectionId=@I; UPDATE spc.Inspection SET IsVoided=0, ChangeReason=N'undo', UpdatedAt=DATEADD(SECOND,1,SYSUTCDATETIME()), UpdatedBy=@Q WHERE InspectionId=@I;" },
  @{ Name = "Inspection delete blocked";         Expect = 50010; Sql = "INSERT spc.Inspection (ClientGuid, PlantCode, LineId, MachineId, PartId, ShiftCode, ProductionDate, InspectedAt, Source, ProductionType, InspectorUserId) VALUES (NEWID(),'SEAU',@L,@M,@P,'DAY','2026-12-04',SYSUTCDATETIME(),'TABLET','MASS',@U); DELETE spc.Inspection WHERE InspectionId=SCOPE_IDENTITY();" },
  @{ Name = "Duplicate ClientGuid rejected";     Expect = 2627;  Sql = "DECLARE @g UNIQUEIDENTIFIER=(SELECT ClientGuid FROM spc.Inspection WHERE InspectionId=@I); INSERT spc.Inspection (ClientGuid, PlantCode, LineId, MachineId, PartId, ShiftCode, ProductionDate, InspectedAt, Source, ProductionType, InspectorUserId) VALUES (@g,'SEAU',@L,@M,@P,'DAY','2026-12-04',SYSUTCDATETIME(),'TABLET','MASS',@U);" },
  @{ Name = "Non-mass excluded from subgroups";  Expect = 0; Sql = "INSERT spc.Inspection (ClientGuid, PlantCode, LineId, MachineId, PartId, ShiftCode, ProductionDate, InspectedAt, Source, ProductionType, InspectorUserId) VALUES (NEWID(),'SEAU',@L,@M,@P,'DAY','2026-12-04',SYSUTCDATETIME(),'TABLET','FIRST',@U); DECLARE @J BIGINT=SCOPE_IDENTITY(); INSERT spc.Measurement (InspectionId, CtqId, SampleNo, Value) VALUES (@J,@W,1,1250); SELECT CONCAT('first-article subgroups=', COUNT(*)) FROM spc.vSubgroup WHERE InspectionId=@J;" },
  @{ Name = "I-MR with n=3 rejected";            Expect = 547;   Sql = "INSERT mst.Ctq (PlantCode, PartId, CtqCode, CtqName, CtqType, Unit, Lsl, Usl, SubgroupSize, ChartType, DataSource) VALUES ('SEAU',@P,'BAD','Bad','OTHER','mm',1,2,3,'I_MR','TABLET');" },
  @{ Name = "Two current limits per stream rejected"; Expect = 2601; Sql = "INSERT spc.ControlLimit (PlantCode, PartId, CtqId, MachineId, ChartType, SubgroupSize, CenterX, UclX, LclX, CenterDispersion, UclDispersion, LclDispersion, Method, EffectiveFrom, Status, ApprovedBy, ApprovedAt) VALUES ('SEAU',@P,@D,@M,'XBAR_R',3,420,420.6,419.4,0.5,1.3,0,'MANUAL',SYSUTCDATETIME(),'APPROVED',@Q,SYSUTCDATETIME()),('SEAU',@P,@D,@M,'XBAR_R',3,420,420.7,419.3,0.5,1.3,0,'MANUAL',SYSUTCDATETIME(),'APPROVED',@Q,SYSUTCDATETIME());" },
  @{ Name = "Machine limit beats common limit";  Expect = 0; Sql = "INSERT spc.ControlLimit (PlantCode, PartId, CtqId, MachineId, ChartType, SubgroupSize, CenterX, UclX, LclX, CenterDispersion, UclDispersion, LclDispersion, Method, EffectiveFrom, Status, ApprovedBy, ApprovedAt) VALUES ('SEAU',@P,@D,NULL,'XBAR_R',3,420,420.9,419.1,0.5,1.3,0,'MANUAL',SYSUTCDATETIME(),'APPROVED',@Q,SYSUTCDATETIME()),('SEAU',@P,@D,@M,'XBAR_R',3,420,420.6,419.4,0.5,1.3,0,'MANUAL',SYSUTCDATETIME(),'APPROVED',@Q,SYSUTCDATETIME()); SELECT CONCAT('UCL=', UclX) FROM spc.fnCurrentControlLimit(@D,@M,NULL);" },
  @{ Name = "Threshold override by machine";     Expect = 0; Sql = "INSERT mst.Threshold (PlantCode, ThresholdCode, MachineId, Value) VALUES ('SEAU','CPK_TARGET',@M,1.33); SELECT CONCAT('plant=', (SELECT Value FROM mst.fnThreshold('SEAU','CPK_TARGET',@L,NULL,@P)), ' machine=', (SELECT Value FROM mst.fnThreshold('SEAU','CPK_TARGET',@L,@M,@P)));" },
  @{ Name = "Defect rate view";                  Expect = 0; Sql = "INSERT spc.DefectEntry (InspectionId, PlantCode, DefectCode, Qty) VALUES (@I,'SEAU','D',3); INSERT spc.ProductionOutput (PlantCode, ProductionDate, ShiftCode, LineId, MachineId, PartId, ProducedQty, Source) VALUES ('SEAU','2026-12-04','DAY',@L,@M,@P,1500,'SIS'); SELECT CONCAT('produced=',ProducedQty,' defects=',DefectQty,' rate%=',DefectRatePct) FROM spc.vDefectRateDaily WHERE MachineId=@M AND ProductionDate='2026-12-04';" },
  @{ Name = "Manual output needs reason";        Expect = 547;   Sql = "INSERT spc.ProductionOutput (PlantCode, ProductionDate, ShiftCode, LineId, MachineId, PartId, ProducedQty, Source) VALUES ('SEAU','2026-12-05','DAY',@L,@M,@P,10,'MANUAL');" },
  @{ Name = "Alarm dedupe";                      Expect = 2627;  Sql = "INSERT alm.Alarm (DedupeKey, PlantCode, RuleCode, Severity, MachineId, Message, OccurredAt) VALUES ('OOC:x','SEAU','OUT_OF_CONTROL','CRITICAL',@M,N'm',SYSUTCDATETIME()),('OOC:x','SEAU','OUT_OF_CONTROL','CRITICAL',@M,N'm',SYSUTCDATETIME());" },
  @{ Name = "Alarm ack needs who/when";          Expect = 547;   Sql = "INSERT alm.Alarm (DedupeKey, PlantCode, RuleCode, Severity, Message, OccurredAt, Status) VALUES ('k','SEAU','CPK_BELOW','WARNING',N'm',SYSUTCDATETIME(),'ACK');" },
  @{ Name = "Alarm note append-only";            Expect = 50021; Sql = "INSERT alm.Alarm (DedupeKey, PlantCode, RuleCode, Severity, Message, OccurredAt) VALUES ('k2','SEAU','CPK_BELOW','WARNING',N'm',SYSUTCDATETIME()); INSERT alm.AlarmNote (AlarmId, NoteText, CreatedBy) VALUES (SCOPE_IDENTITY(), N'checked', @Q); UPDATE alm.AlarmNote SET NoteText=N'edited';" },
  @{ Name = "Outbound event must be JSON";       Expect = 547;   Sql = "INSERT ifc.OutboundEvent (PlantCode, EventType, AggregateId, PayloadJson) VALUES ('SEAU','alarm.created','x',N'not json');" },
  @{ Name = "Recipient needs exactly one target"; Expect = 547;  Sql = "INSERT alm.RecipientGroupMember (GroupId) SELECT TOP 1 GroupId FROM alm.RecipientGroup;" }
)

$pass = 0; $fail = 0
foreach ($t in $tests) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    $conn.Open()
    $tx = $conn.BeginTransaction()
    $cmd = $conn.CreateCommand(); $cmd.Transaction = $tx
    $cmd.CommandText = $setup + "`n" + $t.Sql
    $got = 0; $out = @()
    try {
        $r = $cmd.ExecuteReader()
        do { while ($r.Read()) { $out += $r.GetValue(0) } } while ($r.NextResult())
        $r.Close()
    } catch {
        $ex = $_.Exception
        while ($ex -and -not ($ex -is [System.Data.SqlClient.SqlException])) { $ex = $ex.InnerException }
        if ($ex) { $got = $ex.Number } else { $got = -1; $out += $_.Exception.Message }
    }
    try { $tx.Rollback() } catch {}
    $conn.Close()
    $ok = ($got -eq $t.Expect)
    if ($ok) { $pass++ } else { $fail++ }
    "{0} {1,-48} expected={2,-6} got={3,-6} {4}" -f ($(if ($ok) {'PASS'} else {'FAIL'})), $t.Name, $t.Expect, $got, ($out -join ' ')
}
"`n$pass passed, $fail failed"
