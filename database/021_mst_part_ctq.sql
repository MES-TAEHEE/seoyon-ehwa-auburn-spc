/*
  021. 품번 · 설비별 생산 품번 · CTQ 컨트롤플랜  (FR-MD-02, FR-MD-03)
  - 품번은 SIS 마스터가 원천 (ExternalCode). SPC 는 1차 대상 여부만 관리
  - 설비별 현재 생산 품번: MES 작업지시 연동 또는 수동 지정 (8장 #6 미확정 → Source 로 둘 다 수용)
  - CTQ: 품번별 관리 항목. 부분군 크기(n)·관리도 종류를 항목마다 갖는다 (8장 #4: n=1 이면 I-MR)
  - 측정값은 저장 시점의 규격(LSL/USL)을 스냅샷으로 함께 저장하므로, 여기 규격이 바뀌어도 과거 판정은 변하지 않는다
*/

/* ---------- 품번 ---------- */
IF OBJECT_ID(N'mst.Part', N'U') IS NULL
CREATE TABLE mst.Part
(
    PartId          INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Part PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_Part_Plant REFERENCES mst.Plant (PlantCode),
    PartNo          VARCHAR(40)   NOT NULL,
    PartName        NVARCHAR(200) NOT NULL,
    CustomerCode    VARCHAR(20)   NULL,                  -- 예: HMMA
    CarModel        NVARCHAR(50)  NULL,
    ExternalCode    VARCHAR(50)   NULL,                  -- SIS 품번 키
    IsSpcTarget     BIT           NOT NULL CONSTRAINT DF_Part_SpcTarget DEFAULT (0),   -- 1차 CTQ 대상 품번 (8장 #5)
    IsActive        BIT           NOT NULL CONSTRAINT DF_Part_IsActive DEFAULT (1),
    UpdatedBy       INT           NULL,
    ValidFrom       DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_Part_No UNIQUE (PlantCode, PartNo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = mst.Part_History));
GO

/* ---------- 설비별 생산 품번 (현재 + 이력) ----------
   EndedAt IS NULL 인 행이 현재 생산 중. 패밀리 금형은 한 설비에 여러 품번이 동시에 열릴 수 있다.
   QR 스캔 시: 열린 행이 1개면 자동 세팅, 여러 개면 검사원이 선택, 없으면 품번 검색 */
IF OBJECT_ID(N'mst.MachinePartRun', N'U') IS NULL
CREATE TABLE mst.MachinePartRun
(
    RunId           BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_MachinePartRun PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_MachinePartRun_Plant REFERENCES mst.Plant (PlantCode),
    MachineId       INT           NOT NULL CONSTRAINT FK_MachinePartRun_Machine REFERENCES mst.Machine (MachineId),
    PartId          INT           NOT NULL CONSTRAINT FK_MachinePartRun_Part REFERENCES mst.Part (PartId),
    MoldCode        VARCHAR(40)   NULL,
    CavityCount     TINYINT       NULL CONSTRAINT CK_MachinePartRun_Cavity CHECK (CavityCount BETWEEN 1 AND 64),
    StartedAt       DATETIME2(3)  NOT NULL,
    EndedAt         DATETIME2(3)  NULL,
    Source          VARCHAR(10)   NOT NULL CONSTRAINT CK_MachinePartRun_Source CHECK (Source IN ('MES', 'MANUAL')),
    SourceKey       VARCHAR(100)  NULL,                  -- MES 작업지시 번호 등
    CreatedBy       INT           NULL CONSTRAINT FK_MachinePartRun_User REFERENCES sec.AppUser (UserId),
    CreatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_MachinePartRun_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_MachinePartRun_Period CHECK (EndedAt IS NULL OR EndedAt > StartedAt)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_MachinePartRun_Open')
    CREATE UNIQUE INDEX UX_MachinePartRun_Open ON mst.MachinePartRun (MachineId, PartId) WHERE EndedAt IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MachinePartRun_Machine')
    CREATE INDEX IX_MachinePartRun_Machine ON mst.MachinePartRun (MachineId, StartedAt DESC) INCLUDE (PartId, EndedAt);
GO

/* ---------- CTQ 컨트롤플랜 ---------- */
IF OBJECT_ID(N'mst.Ctq', N'U') IS NULL
CREATE TABLE mst.Ctq
(
    CtqId               INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Ctq PRIMARY KEY,
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_Ctq_Plant REFERENCES mst.Plant (PlantCode),
    PartId              INT           NOT NULL CONSTRAINT FK_Ctq_Part REFERENCES mst.Part (PartId),
    CtqCode             VARCHAR(20)   NOT NULL,          -- 예: WEIGHT, DIM-A
    CtqName             NVARCHAR(100) NOT NULL,          -- 영문
    CtqNameLocal        NVARCHAR(100) NULL,              -- 한글
    CtqType             VARCHAR(10)   NOT NULL CONSTRAINT CK_Ctq_Type CHECK (CtqType IN ('WEIGHT', 'DIMENSION', 'OTHER')),
    Unit                VARCHAR(10)   NOT NULL,          -- g, mm
    DecimalPlaces       TINYINT       NOT NULL CONSTRAINT DF_Ctq_Decimals DEFAULT (2) CONSTRAINT CK_Ctq_Decimals CHECK (DecimalPlaces <= 6),
    TargetValue         DECIMAL(18, 6) NULL,
    Lsl                 DECIMAL(18, 6) NULL,             -- 편측 규격이면 한쪽 NULL
    Usl                 DECIMAL(18, 6) NULL,
    SubgroupSize        TINYINT       NOT NULL CONSTRAINT CK_Ctq_Subgroup CHECK (SubgroupSize BETWEEN 1 AND 25),
    ChartType           VARCHAR(10)   NOT NULL CONSTRAINT CK_Ctq_Chart CHECK (ChartType IN ('XBAR_R', 'XBAR_S', 'I_MR')),
    SampleIntervalMin   INT           NULL CONSTRAINT CK_Ctq_Interval CHECK (SampleIntervalMin > 0),   -- 검사주기(분)
    DataSource          VARCHAR(10)   NOT NULL CONSTRAINT CK_Ctq_Source CHECK (DataSource IN ('TABLET', 'MES', 'BOTH')),
    PerCavity           BIT           NOT NULL CONSTRAINT DF_Ctq_PerCavity DEFAULT (0),   -- 캐비티별 관리도 (8장 #7)
    Gauge               NVARCHAR(100) NULL,              -- 측정기
    DisplayOrder        INT           NOT NULL CONSTRAINT DF_Ctq_Order DEFAULT (0),
    IsActive            BIT           NOT NULL CONSTRAINT DF_Ctq_IsActive DEFAULT (1),
    UpdatedBy           INT           NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_Ctq_Code UNIQUE (PartId, CtqCode),
    CONSTRAINT CK_Ctq_Spec CHECK (Lsl IS NULL OR Usl IS NULL OR Lsl < Usl),
    CONSTRAINT CK_Ctq_SpecAny CHECK (Lsl IS NOT NULL OR Usl IS NOT NULL),
    CONSTRAINT CK_Ctq_Target CHECK (TargetValue IS NULL
                                    OR ((Lsl IS NULL OR TargetValue >= Lsl) AND (Usl IS NULL OR TargetValue <= Usl))),
    CONSTRAINT CK_Ctq_ChartN CHECK ((ChartType = 'I_MR' AND SubgroupSize = 1) OR (ChartType <> 'I_MR' AND SubgroupSize >= 2))
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = mst.Ctq_History));
GO
