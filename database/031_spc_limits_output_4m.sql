/*
  031. 관리한계 · 생산실적 · 4M 이벤트  (FR-MD-03, FR-DC-03, FR-SPC-01·04·06)

  관리도 스트림 = 품번 × CTQ × 설비 × (캐비티)
  - 관리한계는 스트림별로 버전을 쌓는다. EffectiveTo IS NULL 인 행이 현재 한계
  - MachineId / CavityNo 가 NULL 이면 "해당 품번·CTQ 의 모든 설비 / 캐비티 공통" 한계
  - AUTO: 양산 부분군 20~25 개로 엔진이 산출 → 품질팀 승인 후 확정. MANUAL: 품질팀이 고정값 입력
*/

/* ---------- 관리한계 ---------- */
IF OBJECT_ID(N'spc.ControlLimit', N'U') IS NULL
CREATE TABLE spc.ControlLimit
(
    ControlLimitId      INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_ControlLimit PRIMARY KEY,
    PlantCode           VARCHAR(10)    NOT NULL CONSTRAINT FK_ControlLimit_Plant REFERENCES mst.Plant (PlantCode),
    PartId              INT            NOT NULL CONSTRAINT FK_ControlLimit_Part REFERENCES mst.Part (PartId),
    CtqId               INT            NOT NULL CONSTRAINT FK_ControlLimit_Ctq REFERENCES mst.Ctq (CtqId),
    MachineId           INT            NULL CONSTRAINT FK_ControlLimit_Machine REFERENCES mst.Machine (MachineId),
    CavityNo            TINYINT        NULL,
    ChartType           VARCHAR(10)    NOT NULL CONSTRAINT CK_ControlLimit_Chart CHECK (ChartType IN ('XBAR_R', 'XBAR_S', 'I_MR')),
    SubgroupSize        TINYINT        NOT NULL,
    -- 위치 관리도 (Xbar 또는 I)
    CenterX             DECIMAL(18, 6) NOT NULL,
    UclX                DECIMAL(18, 6) NOT NULL,
    LclX                DECIMAL(18, 6) NOT NULL,
    -- 산포 관리도 (R, S 또는 MR)
    CenterDispersion    DECIMAL(18, 6) NOT NULL,
    UclDispersion       DECIMAL(18, 6) NOT NULL,
    LclDispersion       DECIMAL(18, 6) NOT NULL,
    SigmaWithin         DECIMAL(18, 6) NULL,             -- Rbar/d2 등 군내 표준편차 (Cp/Cpk 계산용)
    Method              VARCHAR(10)    NOT NULL CONSTRAINT CK_ControlLimit_Method CHECK (Method IN ('AUTO', 'MANUAL')),
    BasisFrom           DATETIME2(3)   NULL,             -- AUTO 산출에 쓴 데이터 구간
    BasisTo             DATETIME2(3)   NULL,
    BasisSubgroups      INT            NULL,
    EffectiveFrom       DATETIME2(3)   NOT NULL,
    EffectiveTo         DATETIME2(3)   NULL,
    Status              VARCHAR(10)    NOT NULL CONSTRAINT DF_ControlLimit_Status DEFAULT ('DRAFT')
                                       CONSTRAINT CK_ControlLimit_Status CHECK (Status IN ('DRAFT', 'APPROVED', 'RETIRED')),
    ApprovedBy          INT            NULL CONSTRAINT FK_ControlLimit_ApprovedBy REFERENCES sec.AppUser (UserId),
    ApprovedAt          DATETIME2(3)   NULL,
    Note                NVARCHAR(400)  NULL,
    CreatedBy           INT            NULL CONSTRAINT FK_ControlLimit_CreatedBy REFERENCES sec.AppUser (UserId),
    CreatedAt           DATETIME2(3)   NOT NULL CONSTRAINT DF_ControlLimit_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_ControlLimit_X CHECK (LclX <= CenterX AND CenterX <= UclX),
    CONSTRAINT CK_ControlLimit_D CHECK (LclDispersion >= 0 AND LclDispersion <= CenterDispersion AND CenterDispersion <= UclDispersion),
    CONSTRAINT CK_ControlLimit_Basis CHECK (Method = 'MANUAL' OR (BasisFrom IS NOT NULL AND BasisTo IS NOT NULL AND BasisSubgroups IS NOT NULL)),
    CONSTRAINT CK_ControlLimit_Approved CHECK (Status <> 'APPROVED' OR (ApprovedBy IS NOT NULL AND ApprovedAt IS NOT NULL)),
    CONSTRAINT CK_ControlLimit_Period CHECK (EffectiveTo IS NULL OR EffectiveTo > EffectiveFrom)
);
GO
/* 스트림당 현재(승인·미종료) 한계는 1개 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_ControlLimit_Current')
    CREATE UNIQUE INDEX UX_ControlLimit_Current ON spc.ControlLimit (CtqId, MachineId, CavityNo)
        WHERE EffectiveTo IS NULL AND Status = 'APPROVED';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ControlLimit_Stream')
    CREATE INDEX IX_ControlLimit_Stream ON spc.ControlLimit (CtqId, MachineId, CavityNo, EffectiveFrom DESC);
GO

/* ---------- 생산실적 (불량률 분모) ----------
   SIS 에서 적재 (IF-03). 누락·오류는 관리자가 보정하고 사유를 남긴다 (temporal) */
IF OBJECT_ID(N'spc.ProductionOutput', N'U') IS NULL
CREATE TABLE spc.ProductionOutput
(
    OutputId            BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_ProductionOutput PRIMARY KEY,
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_ProductionOutput_Plant REFERENCES mst.Plant (PlantCode),
    ProductionDate      DATE          NOT NULL,
    ShiftCode           VARCHAR(10)   NOT NULL,
    LineId              INT           NOT NULL CONSTRAINT FK_ProductionOutput_Line REFERENCES mst.Line (LineId),
    MachineId           INT           NOT NULL CONSTRAINT FK_ProductionOutput_Machine REFERENCES mst.Machine (MachineId),
    PartId              INT           NOT NULL CONSTRAINT FK_ProductionOutput_Part REFERENCES mst.Part (PartId),
    ProducedQty         INT           NOT NULL CONSTRAINT CK_ProductionOutput_Qty CHECK (ProducedQty >= 0),
    Source              VARCHAR(10)   NOT NULL CONSTRAINT CK_ProductionOutput_Source CHECK (Source IN ('SIS', 'MANUAL')),
    SourceKey           VARCHAR(100)  NULL,
    LoadedAt            DATETIME2(3)  NOT NULL CONSTRAINT DF_ProductionOutput_LoadedAt DEFAULT (SYSUTCDATETIME()),
    UpdatedAt           DATETIME2(3)  NULL,
    UpdatedBy           INT           NULL CONSTRAINT FK_ProductionOutput_UpdatedBy REFERENCES sec.AppUser (UserId),
    ChangeReason        NVARCHAR(200) NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT FK_ProductionOutput_Shift FOREIGN KEY (PlantCode, ShiftCode) REFERENCES mst.Shift (PlantCode, ShiftCode),
    CONSTRAINT UQ_ProductionOutput UNIQUE (PlantCode, ProductionDate, ShiftCode, MachineId, PartId),
    CONSTRAINT CK_ProductionOutput_Manual CHECK (Source = 'SIS' OR (UpdatedBy IS NOT NULL AND ChangeReason IS NOT NULL))
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = spc.ProductionOutput_History));
GO

/* ---------- 4M 변경 이벤트 (관리도 마커) ---------- */
IF OBJECT_ID(N'spc.Event4M', N'U') IS NULL
CREATE TABLE spc.Event4M
(
    EventId             BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Event4M PRIMARY KEY,
    ClientGuid          UNIQUEIDENTIFIER NOT NULL CONSTRAINT UQ_Event4M_ClientGuid UNIQUE,
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_Event4M_Plant REFERENCES mst.Plant (PlantCode),
    MachineId           INT           NOT NULL CONSTRAINT FK_Event4M_Machine REFERENCES mst.Machine (MachineId),
    PartId              INT           NULL CONSTRAINT FK_Event4M_Part REFERENCES mst.Part (PartId),
    Category            VARCHAR(10)   NOT NULL CONSTRAINT CK_Event4M_Category CHECK (Category IN ('MAN', 'MACHINE', 'MATERIAL', 'METHOD')),
    EventType           VARCHAR(20)   NOT NULL,          -- MOLD_CHANGE, MATERIAL_LOT, REPAIR, CONDITION, OPERATOR, OTHER
    OccurredAt          DATETIME2(3)  NOT NULL,
    Description         NVARCHAR(400) NULL,
    Source              VARCHAR(10)   NOT NULL CONSTRAINT CK_Event4M_Source CHECK (Source IN ('TABLET', 'WEB', 'MES')),
    CreatedBy           INT           NULL CONSTRAINT FK_Event4M_CreatedBy REFERENCES sec.AppUser (UserId),
    CreatedAt           DATETIME2(3)  NOT NULL CONSTRAINT DF_Event4M_CreatedAt DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Event4M_Machine')
    CREATE INDEX IX_Event4M_Machine ON spc.Event4M (MachineId, OccurredAt);
GO
