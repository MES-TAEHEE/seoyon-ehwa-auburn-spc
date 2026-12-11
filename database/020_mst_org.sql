/*
  020. 조직 기준정보: 라인 · 설비 · 교대  (FR-MD-01, FR-MD-07, NFR-07)
  - 계층: 법인(Plant.CorpCode) > 공장(Plant) > 라인(Line) > 설비(Machine)
  - SIS/MES 설비 마스터가 원천. SPC 는 ExternalCode 로 참조하고 SPC 전용 속성(QR, 표시순서 등)만 추가한다 (IF-01)
  - 기준정보 변경 이력은 temporal 로 자동 보존 (FR-AU-02). UpdatedBy 는 앱이 채운다
*/

/* ---------- 라인 ---------- */
IF OBJECT_ID(N'mst.Line', N'U') IS NULL
CREATE TABLE mst.Line
(
    LineId          INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Line PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_Line_Plant REFERENCES mst.Plant (PlantCode),
    LineCode        VARCHAR(20)   NOT NULL,              -- 예: S1, S2
    LineName        NVARCHAR(100) NOT NULL,
    ProcessType     VARCHAR(20)   NOT NULL CONSTRAINT DF_Line_Process DEFAULT ('INJECTION')
                                  CONSTRAINT CK_Line_Process CHECK (ProcessType IN ('INJECTION', 'BLOW', 'ASSEMBLY')),
    ExternalCode    VARCHAR(50)   NULL,                  -- SIS/MES 라인 코드
    DisplayOrder    INT           NOT NULL CONSTRAINT DF_Line_Order DEFAULT (0),
    IsActive        BIT           NOT NULL CONSTRAINT DF_Line_IsActive DEFAULT (1),
    UpdatedBy       INT           NULL,
    ValidFrom       DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_Line_Code UNIQUE (PlantCode, LineCode)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = mst.Line_History));
GO

MERGE mst.Line AS t
USING (VALUES ('SEAU', 'S1', N'S1 Injection (Plant 1)', 1),
              ('SEAU', 'S2', N'S2 Injection (Plant 2)', 2)) AS s (PlantCode, LineCode, LineName, DisplayOrder)
   ON t.PlantCode = s.PlantCode AND t.LineCode = s.LineCode
WHEN NOT MATCHED THEN INSERT (PlantCode, LineCode, LineName, DisplayOrder) VALUES (s.PlantCode, s.LineCode, s.LineName, s.DisplayOrder);
GO

/* ---------- 설비 (사출기) ----------
   QrCode: 설비에 부착하는 QR 내용. 태블릿은 QR → MachineId 로 식별 (FR-TB-02) */
IF OBJECT_ID(N'mst.Machine', N'U') IS NULL
CREATE TABLE mst.Machine
(
    MachineId       INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Machine PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_Machine_Plant REFERENCES mst.Plant (PlantCode),
    LineId          INT           NOT NULL CONSTRAINT FK_Machine_Line REFERENCES mst.Line (LineId),
    MachineCode     VARCHAR(30)   NOT NULL,              -- 예: S1-IM-07
    MachineName     NVARCHAR(100) NOT NULL,
    QrCode          VARCHAR(100)  NOT NULL,
    Tonnage         INT           NULL,
    ExternalCode    VARCHAR(50)   NULL,                  -- SIS/MES 설비 코드 (중량·실적 연동 키)
    DisplayOrder    INT           NOT NULL CONSTRAINT DF_Machine_Order DEFAULT (0),
    IsSpcTarget     BIT           NOT NULL CONSTRAINT DF_Machine_SpcTarget DEFAULT (1),   -- 1차 대상 여부 (8장 #1)
    IsActive        BIT           NOT NULL CONSTRAINT DF_Machine_IsActive DEFAULT (1),
    UpdatedBy       INT           NULL,
    ValidFrom       DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_Machine_Code UNIQUE (PlantCode, MachineCode),
    CONSTRAINT UQ_Machine_Qr UNIQUE (QrCode)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = mst.Machine_History));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Machine_External')
    CREATE UNIQUE INDEX UX_Machine_External ON mst.Machine (PlantCode, ExternalCode) WHERE ExternalCode IS NOT NULL;
GO

/* ---------- 교대 ----------
   시각은 공장 현지 시각. 야간조가 자정을 넘기면 EndsNextDay = 1.
   생산일자(ProductionDate)는 교대 시작일 기준으로 계산한다 (일일불량율 보고와 동일) */
IF OBJECT_ID(N'mst.Shift', N'U') IS NULL
CREATE TABLE mst.Shift
(
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_Shift_Plant REFERENCES mst.Plant (PlantCode),
    ShiftCode       VARCHAR(10)   NOT NULL,              -- DAY, NIGHT
    ShiftName       NVARCHAR(50)  NOT NULL,
    StartLocal      TIME(0)       NOT NULL,
    EndLocal        TIME(0)       NOT NULL,
    EndsNextDay     BIT           NOT NULL,
    DisplayOrder    INT           NOT NULL CONSTRAINT DF_Shift_Order DEFAULT (0),
    IsActive        BIT           NOT NULL CONSTRAINT DF_Shift_IsActive DEFAULT (1),
    CONSTRAINT PK_Shift PRIMARY KEY (PlantCode, ShiftCode)
);
GO

/* 초기값(가정): 주간 07:00–19:00, 야간 19:00–07:00. 품질팀 확인 후 수정 */
MERGE mst.Shift AS t
USING (VALUES ('SEAU', 'DAY',   N'Day',   '07:00', '19:00', 0, 1),
              ('SEAU', 'NIGHT', N'Night', '19:00', '07:00', 1, 2)) AS s (PlantCode, ShiftCode, ShiftName, StartLocal, EndLocal, EndsNextDay, DisplayOrder)
   ON t.PlantCode = s.PlantCode AND t.ShiftCode = s.ShiftCode
WHEN NOT MATCHED THEN INSERT (PlantCode, ShiftCode, ShiftName, StartLocal, EndLocal, EndsNextDay, DisplayOrder)
     VALUES (s.PlantCode, s.ShiftCode, s.ShiftName, s.StartLocal, s.EndLocal, s.EndsNextDay, s.DisplayOrder);
GO
