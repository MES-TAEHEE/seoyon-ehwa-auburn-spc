/*
  022. 부적합 코드 · 임계값  (FR-MD-04, FR-MD-05, FR-MD-06)
  - 부적합 코드 27종(A~AA, Rev.02). 실제 코드표는 품질팀 엑셀로 적재한다. 여기서는 AA(기타)만 시드
  - RequiresReason = 1 인 코드(AA)는 상세 사유 없이 저장 불가 (FR-TB-05, spc.DefectEntry 트리거)
  - AA 사유 중 반복되는 것은 새 코드로 승격하고, 코드표 개정 이력을 DefectCodeRevision 에 남긴다
  - 임계값은 공장 → 라인 → 설비 → 품번 순으로 더 구체적인 값이 우선 (NULL = 해당 수준 전체)
*/

/* ---------- 부적합 코드표 개정 ---------- */
IF OBJECT_ID(N'mst.DefectCodeRevision', N'U') IS NULL
CREATE TABLE mst.DefectCodeRevision
(
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_DefectCodeRevision_Plant REFERENCES mst.Plant (PlantCode),
    RevisionNo      VARCHAR(10)   NOT NULL,              -- Rev.02
    EffectiveDate   DATE          NOT NULL,
    Summary         NVARCHAR(400) NULL,
    ApprovedBy      INT           NULL CONSTRAINT FK_DefectCodeRevision_User REFERENCES sec.AppUser (UserId),
    CreatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_DefectCodeRevision_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_DefectCodeRevision PRIMARY KEY (PlantCode, RevisionNo)
);
GO
MERGE mst.DefectCodeRevision AS t
USING (VALUES ('SEAU', 'Rev.02', CAST('2026-08-15' AS DATE), N'Initial 27 codes (A~AA)')) AS s (PlantCode, RevisionNo, EffectiveDate, Summary)
   ON t.PlantCode = s.PlantCode AND t.RevisionNo = s.RevisionNo
WHEN NOT MATCHED THEN INSERT (PlantCode, RevisionNo, EffectiveDate, Summary) VALUES (s.PlantCode, s.RevisionNo, s.EffectiveDate, s.Summary);
GO

/* ---------- 부적합 코드 ---------- */
IF OBJECT_ID(N'mst.DefectCode', N'U') IS NULL
CREATE TABLE mst.DefectCode
(
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_DefectCode_Plant REFERENCES mst.Plant (PlantCode),
    DefectCode          VARCHAR(10)   NOT NULL,          -- A, B, ... AA, 승격 코드
    NameEn              NVARCHAR(100) NOT NULL,
    NameKo              NVARCHAR(100) NULL,
    DisplayOrder        INT           NOT NULL,          -- 태블릿 버튼 순서
    ColorHex            CHAR(7)       NULL,              -- 버튼·파레토 색 (선택)
    RequiresReason      BIT           NOT NULL CONSTRAINT DF_DefectCode_RequiresReason DEFAULT (0),
    IntroducedRevision  VARCHAR(10)   NOT NULL,
    PromotedFromReason  NVARCHAR(200) NULL,              -- AA 사유에서 승격된 경우 원 사유
    IsActive            BIT           NOT NULL CONSTRAINT DF_DefectCode_IsActive DEFAULT (1),
    UpdatedBy           INT           NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT PK_DefectCode PRIMARY KEY (PlantCode, DefectCode),
    CONSTRAINT FK_DefectCode_Revision FOREIGN KEY (PlantCode, IntroducedRevision) REFERENCES mst.DefectCodeRevision (PlantCode, RevisionNo),
    CONSTRAINT CK_DefectCode_Color CHECK (ColorHex IS NULL OR ColorHex LIKE '#[0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f]')
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = mst.DefectCode_History));
GO
MERGE mst.DefectCode AS t
USING (VALUES ('SEAU', 'AA', N'Other', N'기타', 999, 1, 'Rev.02')) AS s (PlantCode, DefectCode, NameEn, NameKo, DisplayOrder, RequiresReason, IntroducedRevision)
   ON t.PlantCode = s.PlantCode AND t.DefectCode = s.DefectCode
WHEN NOT MATCHED THEN INSERT (PlantCode, DefectCode, NameEn, NameKo, DisplayOrder, RequiresReason, IntroducedRevision)
     VALUES (s.PlantCode, s.DefectCode, s.NameEn, s.NameKo, s.DisplayOrder, s.RequiresReason, s.IntroducedRevision);
GO

/* ---------- 임계값 ---------- */
IF OBJECT_ID(N'mst.ThresholdCode', N'U') IS NULL
CREATE TABLE mst.ThresholdCode
(
    ThresholdCode   VARCHAR(30)   NOT NULL CONSTRAINT PK_ThresholdCode PRIMARY KEY,
    Unit            VARCHAR(10)   NOT NULL,
    Description     NVARCHAR(200) NOT NULL
);
GO
MERGE mst.ThresholdCode AS t
USING (VALUES
    ('CPK_TARGET',          'ratio', N'Cpk 목표. 미달 시 적색·알람 (초기 1.00 → 1.33 단계 상향)'),
    ('CPK_WARN',            'ratio', N'Cpk 경계. 목표 이상 ~ 경계 미만이면 황색'),
    ('DEFECT_RATE_TARGET',  'pct',   N'불량률 목표(%). 초과 시 적색'),
    ('SURGE_COUNT',         'ea',    N'불량 급증: 같은 설비·유형이 창(window) 안에서 이 건수 이상이면 알람'),
    ('SURGE_WINDOW_MIN',    'min',   N'불량 급증 판정 창(분)'),
    ('MIN_SUBGROUPS_LIMIT', 'ea',    N'관리한계 자동 산출에 필요한 최소 부분군 수 (20~25)'),
    ('TV_ROTATE_SEC',       'sec',   N'TV 5-Panel 자동 순환 주기')
) AS s (ThresholdCode, Unit, Description)
   ON t.ThresholdCode = s.ThresholdCode
WHEN MATCHED THEN UPDATE SET Unit = s.Unit, Description = s.Description
WHEN NOT MATCHED THEN INSERT (ThresholdCode, Unit, Description) VALUES (s.ThresholdCode, s.Unit, s.Description);
GO

IF OBJECT_ID(N'mst.Threshold', N'U') IS NULL
CREATE TABLE mst.Threshold
(
    ThresholdId     INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Threshold PRIMARY KEY,
    PlantCode       VARCHAR(10)    NOT NULL CONSTRAINT FK_Threshold_Plant REFERENCES mst.Plant (PlantCode),
    ThresholdCode   VARCHAR(30)    NOT NULL CONSTRAINT FK_Threshold_Code REFERENCES mst.ThresholdCode (ThresholdCode),
    LineId          INT            NULL CONSTRAINT FK_Threshold_Line REFERENCES mst.Line (LineId),
    MachineId       INT            NULL CONSTRAINT FK_Threshold_Machine REFERENCES mst.Machine (MachineId),
    PartId          INT            NULL CONSTRAINT FK_Threshold_Part REFERENCES mst.Part (PartId),
    Value           DECIMAL(18, 6) NOT NULL,
    Note            NVARCHAR(200)  NULL,
    UpdatedBy       INT            NULL,
    ValidFrom       DATETIME2(3)   GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)   GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = mst.Threshold_History));
GO
/* 같은 범위에 같은 임계값은 1개. 유니크 인덱스에서 NULL 끼리는 같은 값으로 취급된다 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Threshold_Scope')
    CREATE UNIQUE INDEX UX_Threshold_Scope ON mst.Threshold (PlantCode, ThresholdCode, LineId, MachineId, PartId);
GO

/* 요구사항 정의서 FR-MD-06 에 적힌 값만 시드. 나머지는 품질팀 확정 후 입력 */
MERGE mst.Threshold AS t
USING (VALUES ('SEAU', 'CPK_TARGET', 1.00),
              ('SEAU', 'CPK_WARN', 1.10),
              ('SEAU', 'MIN_SUBGROUPS_LIMIT', 25)) AS s (PlantCode, ThresholdCode, Value)
   ON t.PlantCode = s.PlantCode AND t.ThresholdCode = s.ThresholdCode
  AND t.LineId IS NULL AND t.MachineId IS NULL AND t.PartId IS NULL
WHEN NOT MATCHED THEN INSERT (PlantCode, ThresholdCode, Value) VALUES (s.PlantCode, s.ThresholdCode, s.Value);
GO

/* 적용 임계값 조회: 가장 구체적인 범위가 우선 */
CREATE OR ALTER FUNCTION mst.fnThreshold
(
    @PlantCode VARCHAR(10), @ThresholdCode VARCHAR(30), @LineId INT, @MachineId INT, @PartId INT
)
RETURNS TABLE
AS
RETURN
    SELECT TOP (1) t.Value, t.ThresholdId
    FROM mst.Threshold AS t
    WHERE t.PlantCode = @PlantCode
      AND t.ThresholdCode = @ThresholdCode
      AND (t.LineId IS NULL OR t.LineId = @LineId)
      AND (t.MachineId IS NULL OR t.MachineId = @MachineId)
      AND (t.PartId IS NULL OR t.PartId = @PartId)
    ORDER BY CASE WHEN t.PartId IS NOT NULL THEN 4 ELSE 0 END
           + CASE WHEN t.MachineId IS NOT NULL THEN 2 ELSE 0 END
           + CASE WHEN t.LineId IS NOT NULL THEN 1 ELSE 0 END DESC;
GO
