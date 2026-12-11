/*
  050. 외부 연동 적재  (IF-02 MES 중량, IF-03 SIS 생산실적, FR-AL-06 알람 이벤트 API)
  - 원천 테이블 구조가 아직 확정되지 않아(8장 #4·#6) 원본 행을 그대로 받는 Raw 테이블 + 워터마크로 설계
  - 적재기: 원천을 폴링 → ifc.*Raw 에 INSERT (SourceKey 로 중복 차단) → 변환해 spc.* 로 적재 → LoadStatus 갱신
  - 설비·품번은 ExternalCode 로 매칭. 매칭 실패 행은 REJECTED 로 남겨 관리자 화면에서 원인 확인
*/

/* ---------- 연동 상태 (워터마크) ---------- */
IF OBJECT_ID(N'ifc.SyncState', N'U') IS NULL
CREATE TABLE ifc.SyncState
(
    SourceName              VARCHAR(30)   NOT NULL CONSTRAINT PK_SyncState PRIMARY KEY,   -- MES_WEIGHT, SIS_OUTPUT, MES_WORKORDER
    LastKey                 VARCHAR(100)  NULL,
    LastSourceTime          DATETIME2(3)  NULL,
    LastRunAt               DATETIME2(3)  NULL,
    LastSuccessAt           DATETIME2(3)  NULL,
    ConsecutiveFailures     INT           NOT NULL CONSTRAINT DF_SyncState_Failures DEFAULT (0),
    LastError               NVARCHAR(1000) NULL,
    IsEnabled               BIT           NOT NULL CONSTRAINT DF_SyncState_Enabled DEFAULT (0)
);
GO
MERGE ifc.SyncState AS t
USING (VALUES ('MES_WEIGHT'), ('SIS_OUTPUT'), ('MES_WORKORDER')) AS s (SourceName)
   ON t.SourceName = s.SourceName
WHEN NOT MATCHED THEN INSERT (SourceName) VALUES (s.SourceName);
GO

IF OBJECT_ID(N'ifc.SyncRun', N'U') IS NULL
CREATE TABLE ifc.SyncRun
(
    SyncRunId       BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_SyncRun PRIMARY KEY,
    SourceName      VARCHAR(30)   NOT NULL CONSTRAINT FK_SyncRun_State REFERENCES ifc.SyncState (SourceName),
    StartedAt       DATETIME2(3)  NOT NULL,
    EndedAt         DATETIME2(3)  NULL,
    RowsRead        INT           NOT NULL CONSTRAINT DF_SyncRun_Read DEFAULT (0),
    RowsLoaded      INT           NOT NULL CONSTRAINT DF_SyncRun_Loaded DEFAULT (0),
    RowsRejected    INT           NOT NULL CONSTRAINT DF_SyncRun_Rejected DEFAULT (0),
    Status          VARCHAR(10)   NOT NULL CONSTRAINT CK_SyncRun_Status CHECK (Status IN ('RUNNING', 'OK', 'FAILED')),
    Error           NVARCHAR(1000) NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SyncRun_Source')
    CREATE INDEX IX_SyncRun_Source ON ifc.SyncRun (SourceName, StartedAt DESC);
GO

/* ---------- MES 자주검사 중량 원본 ---------- */
IF OBJECT_ID(N'ifc.MesWeightRaw', N'U') IS NULL
CREATE TABLE ifc.MesWeightRaw
(
    RawId               BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_MesWeightRaw PRIMARY KEY,
    PlantCode           VARCHAR(10)    NOT NULL,
    SourceKey           VARCHAR(100)   NOT NULL,         -- MES 레코드 키 (없으면 품번+설비+측정시각+순번 조합)
    MachineExternalCode VARCHAR(50)    NOT NULL,
    PartExternalCode    VARCHAR(50)    NOT NULL,
    MeasuredAt          DATETIME2(3)   NOT NULL,         -- UTC 로 변환해 저장
    SampleNo            TINYINT        NOT NULL CONSTRAINT DF_MesWeightRaw_Sample DEFAULT (1),
    CavityNo            TINYINT        NULL,
    Value               DECIMAL(18, 6) NOT NULL,
    Unit                VARCHAR(10)    NULL,
    ReceivedAt          DATETIME2(3)   NOT NULL CONSTRAINT DF_MesWeightRaw_ReceivedAt DEFAULT (SYSUTCDATETIME()),
    SyncRunId           BIGINT         NULL CONSTRAINT FK_MesWeightRaw_Run REFERENCES ifc.SyncRun (SyncRunId),
    LoadStatus          VARCHAR(10)    NOT NULL CONSTRAINT DF_MesWeightRaw_Status DEFAULT ('NEW')
                                       CONSTRAINT CK_MesWeightRaw_Status CHECK (LoadStatus IN ('NEW', 'LOADED', 'REJECTED', 'SKIPPED')),
    LoadedInspectionId  BIGINT         NULL CONSTRAINT FK_MesWeightRaw_Inspection REFERENCES spc.Inspection (InspectionId),
    RejectReason        NVARCHAR(200)  NULL,
    CONSTRAINT UQ_MesWeightRaw UNIQUE (PlantCode, SourceKey, SampleNo)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MesWeightRaw_New')
    CREATE INDEX IX_MesWeightRaw_New ON ifc.MesWeightRaw (LoadStatus, RawId) WHERE LoadStatus IN ('NEW', 'REJECTED');
GO

/* ---------- SIS 생산실적 원본 ---------- */
IF OBJECT_ID(N'ifc.SisOutputRaw', N'U') IS NULL
CREATE TABLE ifc.SisOutputRaw
(
    RawId               BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_SisOutputRaw PRIMARY KEY,
    PlantCode           VARCHAR(10)   NOT NULL,
    SourceKey           VARCHAR(100)  NOT NULL,
    ProductionDate      DATE          NOT NULL,
    ShiftExternalCode   VARCHAR(20)   NOT NULL,
    MachineExternalCode VARCHAR(50)   NOT NULL,
    PartExternalCode    VARCHAR(50)   NOT NULL,
    ProducedQty         INT           NOT NULL,
    SourceUpdatedAt     DATETIME2(3)  NULL,              -- SIS 쪽 수정 시각 (재적재 판단)
    ReceivedAt          DATETIME2(3)  NOT NULL CONSTRAINT DF_SisOutputRaw_ReceivedAt DEFAULT (SYSUTCDATETIME()),
    SyncRunId           BIGINT        NULL CONSTRAINT FK_SisOutputRaw_Run REFERENCES ifc.SyncRun (SyncRunId),
    LoadStatus          VARCHAR(10)   NOT NULL CONSTRAINT DF_SisOutputRaw_Status DEFAULT ('NEW')
                                      CONSTRAINT CK_SisOutputRaw_Status CHECK (LoadStatus IN ('NEW', 'LOADED', 'REJECTED', 'SKIPPED')),
    LoadedOutputId      BIGINT        NULL CONSTRAINT FK_SisOutputRaw_Output REFERENCES spc.ProductionOutput (OutputId),
    RejectReason        NVARCHAR(200) NULL
);
GO
/* SIS 가 같은 키를 수정해 다시 보내면 새 행으로 받는다 (원본 이력 보존) */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_SisOutputRaw')
    CREATE UNIQUE INDEX UX_SisOutputRaw ON ifc.SisOutputRaw (PlantCode, SourceKey, SourceUpdatedAt);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SisOutputRaw_New')
    CREATE INDEX IX_SisOutputRaw_New ON ifc.SisOutputRaw (LoadStatus, RawId) WHERE LoadStatus IN ('NEW', 'REJECTED');
GO

/* ---------- 외부 시스템 코드 매핑 (교대 등 ExternalCode 컬럼이 없는 기준정보) ---------- */
IF OBJECT_ID(N'ifc.CodeMap', N'U') IS NULL
CREATE TABLE ifc.CodeMap
(
    PlantCode       VARCHAR(10)   NOT NULL,
    SourceSystem    VARCHAR(10)   NOT NULL CONSTRAINT CK_CodeMap_System CHECK (SourceSystem IN ('MES', 'SIS')),
    CodeType        VARCHAR(20)   NOT NULL,              -- SHIFT, UNIT ...
    ExternalCode    VARCHAR(50)   NOT NULL,
    InternalCode    VARCHAR(50)   NOT NULL,
    CONSTRAINT PK_CodeMap PRIMARY KEY (PlantCode, SourceSystem, CodeType, ExternalCode)
);
GO

/* ---------- 알람 이벤트 아웃박스 (FR-AL-06, 향후 Case Management 연계) ---------- */
IF OBJECT_ID(N'ifc.OutboundEvent', N'U') IS NULL
CREATE TABLE ifc.OutboundEvent
(
    EventId         BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_OutboundEvent PRIMARY KEY,
    EventGuid       UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_OutboundEvent_Guid DEFAULT (NEWID()) CONSTRAINT UQ_OutboundEvent_Guid UNIQUE,
    PlantCode       VARCHAR(10)   NOT NULL,
    EventType       VARCHAR(50)   NOT NULL,              -- alarm.created, alarm.acknowledged, alarm.closed
    AggregateId     VARCHAR(50)   NOT NULL,              -- 예: AlarmGuid
    PayloadJson     NVARCHAR(MAX) NOT NULL CONSTRAINT CK_OutboundEvent_Json CHECK (ISJSON(PayloadJson) = 1),
    CreatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_OutboundEvent_CreatedAt DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_OutboundEvent_Cursor')
    CREATE INDEX IX_OutboundEvent_Cursor ON ifc.OutboundEvent (PlantCode, EventId) INCLUDE (EventType, CreatedAt);
GO
