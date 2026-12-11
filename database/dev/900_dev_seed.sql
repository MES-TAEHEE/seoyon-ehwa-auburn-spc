/*
  900. 개발·데모용 샘플 데이터  ※ 운영 DB 에는 넣지 않는다 (deploy.ps1 -IncludeDevSeed 일 때만 실행)
  - 설비·품번·CTQ·부적합 코드는 화면 개발용 가짜 값이다. 실제 값은 품질팀 엑셀(설비 목록, 컨트롤플랜, 코드표 Rev.02)로 교체
  - 데모 사용자 1001/1002 는 MAUI Debug 빌드의 지문 시뮬레이터와 같은 사번을 쓴다
*/
SET NOCOUNT ON;

DECLARE @S1 INT = (SELECT LineId FROM mst.Line WHERE PlantCode = 'SEAU' AND LineCode = 'S1');
DECLARE @S2 INT = (SELECT LineId FROM mst.Line WHERE PlantCode = 'SEAU' AND LineCode = 'S2');

/* 설비: S1 3대, S2 3대 */
MERGE mst.Machine AS t
USING (VALUES (@S1, 'S1-IM-01', N'S1 #01 (850T)', 'SEAU:M:S1-IM-01', 850, 'DEV-S1-01', 1),
              (@S1, 'S1-IM-02', N'S1 #02 (650T)', 'SEAU:M:S1-IM-02', 650, 'DEV-S1-02', 2),
              (@S1, 'S1-IM-03', N'S1 #03 (450T)', 'SEAU:M:S1-IM-03', 450, 'DEV-S1-03', 3),
              (@S2, 'S2-IM-01', N'S2 #01 (1300T)', 'SEAU:M:S2-IM-01', 1300, 'DEV-S2-01', 1),
              (@S2, 'S2-IM-02', N'S2 #02 (1000T)', 'SEAU:M:S2-IM-02', 1000, 'DEV-S2-02', 2),
              (@S2, 'S2-IM-03', N'S2 #03 (850T)', 'SEAU:M:S2-IM-03', 850, 'DEV-S2-03', 3))
      AS s (LineId, MachineCode, MachineName, QrCode, Tonnage, ExternalCode, DisplayOrder)
   ON t.PlantCode = 'SEAU' AND t.MachineCode = s.MachineCode
WHEN NOT MATCHED THEN INSERT (PlantCode, LineId, MachineCode, MachineName, QrCode, Tonnage, ExternalCode, DisplayOrder)
     VALUES ('SEAU', s.LineId, s.MachineCode, s.MachineName, s.QrCode, s.Tonnage, s.ExternalCode, s.DisplayOrder);

/* 품번 */
MERGE mst.Part AS t
USING (VALUES ('DEV-84710-AA000', N'Sample crash pad lower', 'SAMPLE', 1),
              ('DEV-86511-BB000', N'Sample bumper cover',    'SAMPLE', 1),
              ('DEV-84750-CC000', N'Sample glove box',       'SAMPLE', 0))
      AS s (PartNo, PartName, CustomerCode, IsSpcTarget)
   ON t.PlantCode = 'SEAU' AND t.PartNo = s.PartNo
WHEN NOT MATCHED THEN INSERT (PlantCode, PartNo, PartName, CustomerCode, ExternalCode, IsSpcTarget)
     VALUES ('SEAU', s.PartNo, s.PartName, s.CustomerCode, s.PartNo, s.IsSpcTarget);

DECLARE @P1 INT = (SELECT PartId FROM mst.Part WHERE PlantCode = 'SEAU' AND PartNo = 'DEV-84710-AA000');
DECLARE @P2 INT = (SELECT PartId FROM mst.Part WHERE PlantCode = 'SEAU' AND PartNo = 'DEV-86511-BB000');

/* CTQ: 중량은 I-MR(MES 1개 측정 가정), 치수는 Xbar-R n=3 */
MERGE mst.Ctq AS t
USING (VALUES (@P1, 'WEIGHT', N'Weight',      N'중량',    'WEIGHT',    'g',  1, 1250.0, 1235.0, 1265.0, 1, 'I_MR',   60, 'BOTH',   N'Scale',   1),
              (@P1, 'DIM-A',  N'Length A',    N'길이 A',  'DIMENSION', 'mm', 2, 420.00, 419.20, 420.80, 3, 'XBAR_R', 120, 'TABLET', N'Caliper', 2),
              (@P2, 'WEIGHT', N'Weight',      N'중량',    'WEIGHT',    'g',  1, 3180.0, 3150.0, 3210.0, 1, 'I_MR',   60, 'BOTH',   N'Scale',   1),
              (@P2, 'DIM-B',  N'Clip pitch',  N'클립 피치', 'DIMENSION', 'mm', 2, 85.00,  84.70,  85.30,  3, 'XBAR_R', 120, 'TABLET', N'Gauge',   2))
      AS s (PartId, CtqCode, CtqName, CtqNameLocal, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl, SubgroupSize, ChartType, SampleIntervalMin, DataSource, Gauge, DisplayOrder)
   ON t.PartId = s.PartId AND t.CtqCode = s.CtqCode
WHEN NOT MATCHED THEN INSERT (PlantCode, PartId, CtqCode, CtqName, CtqNameLocal, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl, SubgroupSize, ChartType, SampleIntervalMin, DataSource, Gauge, DisplayOrder)
     VALUES ('SEAU', s.PartId, s.CtqCode, s.CtqName, s.CtqNameLocal, s.CtqType, s.Unit, s.DecimalPlaces, s.TargetValue, s.Lsl, s.Usl, s.SubgroupSize, s.ChartType, s.SampleIntervalMin, s.DataSource, s.Gauge, s.DisplayOrder);

/* 부적합 코드 샘플 (실제 A~Z 명칭은 코드표 Rev.02 로 교체) */
MERGE mst.DefectCode AS t
USING (VALUES ('A', N'Short shot (sample)', N'미성형(샘플)', 1),
              ('B', N'Flash (sample)',      N'버(샘플)',     2),
              ('C', N'Sink mark (sample)',  N'수축(샘플)',   3),
              ('D', N'Scratch (sample)',    N'스크래치(샘플)', 4),
              ('E', N'Burn mark (sample)',  N'탄화(샘플)',   5))
      AS s (DefectCode, NameEn, NameKo, DisplayOrder)
   ON t.PlantCode = 'SEAU' AND t.DefectCode = s.DefectCode
WHEN NOT MATCHED THEN INSERT (PlantCode, DefectCode, NameEn, NameKo, DisplayOrder, IntroducedRevision)
     VALUES ('SEAU', s.DefectCode, s.NameEn, s.NameKo, s.DisplayOrder, 'Rev.02');

/* 현재 생산 품번 */
INSERT INTO mst.MachinePartRun (PlantCode, MachineId, PartId, MoldCode, CavityCount, StartedAt, Source)
SELECT 'SEAU', m.MachineId, p.PartId, 'DEV-MOLD-' + m.MachineCode, 1, DATEADD(DAY, -7, SYSUTCDATETIME()), 'MANUAL'
FROM (VALUES ('S1-IM-01', @P1), ('S1-IM-02', @P1), ('S2-IM-01', @P2), ('S2-IM-02', @P2), ('S2-IM-03', @P1)) AS v (MachineCode, PartId)
JOIN mst.Machine AS m ON m.PlantCode = 'SEAU' AND m.MachineCode = v.MachineCode
JOIN mst.Part AS p ON p.PartId = v.PartId
WHERE NOT EXISTS (SELECT 1 FROM mst.MachinePartRun r WHERE r.MachineId = m.MachineId AND r.PartId = p.PartId AND r.EndedAt IS NULL);

/* 데모 사용자 (지문 시뮬레이터와 같은 사번) */
MERGE sec.AppUser AS t
USING (VALUES ('1001', N'Kim Minsu', N'김민수', 'ko'),
              ('1002', N'Jordan Smith', NULL, 'en'),
              ('9001', N'QA Manager (demo)', NULL, 'en'))
      AS s (EmployeeNo, DisplayName, DisplayNameLocal, PreferredLanguage)
   ON t.PlantCode = 'SEAU' AND t.EmployeeNo = s.EmployeeNo
WHEN NOT MATCHED THEN INSERT (PlantCode, EmployeeNo, DisplayName, DisplayNameLocal, PreferredLanguage)
     VALUES ('SEAU', s.EmployeeNo, s.DisplayName, s.DisplayNameLocal, s.PreferredLanguage);

INSERT INTO sec.UserRole (UserId, RoleCode)
SELECT u.UserId, v.RoleCode
FROM (VALUES ('1001', 'INSPECTOR'), ('1002', 'INSPECTOR'), ('9001', 'QA_MANAGER')) AS v (EmployeeNo, RoleCode)
JOIN sec.AppUser AS u ON u.PlantCode = 'SEAU' AND u.EmployeeNo = v.EmployeeNo
WHERE NOT EXISTS (SELECT 1 FROM sec.UserRole r WHERE r.UserId = u.UserId AND r.RoleCode = v.RoleCode);

/* 알람 수신 그룹 + 라우팅 */
MERGE alm.RecipientGroup AS t
USING (VALUES ('QA_TEAM', N'Quality team', 'Teams:QualityChannel')) AS s (GroupCode, GroupName, TeamsWebhookRef)
   ON t.PlantCode = 'SEAU' AND t.GroupCode = s.GroupCode
WHEN NOT MATCHED THEN INSERT (PlantCode, GroupCode, GroupName, TeamsWebhookRef) VALUES ('SEAU', s.GroupCode, s.GroupName, s.TeamsWebhookRef);

INSERT INTO alm.AlarmRouting (PlantCode, RuleCode, MinSeverity, GroupId, Channel)
SELECT 'SEAU', r.RuleCode, 'WARNING', g.GroupId, c.Channel
FROM alm.AlarmRule AS r
CROSS JOIN (VALUES ('EMAIL'), ('TEAMS')) AS c (Channel)
JOIN alm.RecipientGroup AS g ON g.PlantCode = 'SEAU' AND g.GroupCode = 'QA_TEAM'
WHERE r.Category IN ('SPC', 'DEFECT', 'CAPABILITY')
  AND NOT EXISTS (SELECT 1 FROM alm.AlarmRouting x WHERE x.PlantCode = 'SEAU' AND x.RuleCode = r.RuleCode
                  AND x.LineId IS NULL AND x.GroupId = g.GroupId AND x.Channel = c.Channel);
GO
