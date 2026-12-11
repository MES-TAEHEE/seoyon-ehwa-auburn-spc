/*
  030. 검사 · 측정값 · 불량 · 사진  (FR-TB-02~09, FR-DC-01·02, FR-AU-02·03)

  구조
    spc.Inspection   : 검사 1회 (QR 스캔 → 저장 1번). 태블릿·MES·웹 공통 헤더
    spc.Measurement  : 측정값 (CTQ × 샘플 번호 × 캐비티). 검사 1회의 같은 CTQ 값들이 부분군 1개
    spc.DefectEntry  : 불량 유형별 수량 (AA 는 상세 사유 필수)
    spc.Attachment   : 불량 사진 메타데이터. 파일은 사내 스토리지에 두고 경로만 저장 (8장 #3)

  감사 규칙 (FR-AU-03)
    - 물리 삭제 금지: DELETE 시 오류. 잘못 입력한 검사는 IsVoided = 1 + 사유로 무효 처리
    - 값 수정은 ChangeReason · UpdatedBy · UpdatedAt 을 함께 바꿔야 한다. 원값은 temporal 이력에 남는다
    - 오프라인 재전송 중복은 기기가 만든 ClientGuid 로 막는다 (FR-TB-09)

  INSTEAD OF 트리거는 temporal 테이블에 쓸 수 없으므로 AFTER 트리거에서 THROW 로 롤백한다
*/

/* ---------- 코드 ---------- */
IF OBJECT_ID(N'spc.ProductionTypeCode', N'U') IS NULL
CREATE TABLE spc.ProductionTypeCode
(
    ProductionType  VARCHAR(12)   NOT NULL CONSTRAINT PK_ProductionTypeCode PRIMARY KEY,
    NameEn          NVARCHAR(50)  NOT NULL,
    NameKo          NVARCHAR(50)  NOT NULL,
    IsMass          BIT           NOT NULL,              -- 1 인 것만 SPC 계산 대상 (FR-TB-07)
    DisplayOrder    INT           NOT NULL
);
GO
MERGE spc.ProductionTypeCode AS t
USING (VALUES ('MASS',        N'Mass production', N'양산',      1, 1),
              ('FIRST',       N'First article',   N'초품',      0, 2),
              ('LAST',        N'Last article',    N'종품',      0, 3),
              ('MOLD_CHANGE', N'Mold change',     N'금형 교체', 0, 4),
              ('TEST',        N'Test',            N'테스트',    0, 5)) AS s (ProductionType, NameEn, NameKo, IsMass, DisplayOrder)
   ON t.ProductionType = s.ProductionType
WHEN MATCHED THEN UPDATE SET NameEn = s.NameEn, NameKo = s.NameKo, IsMass = s.IsMass, DisplayOrder = s.DisplayOrder
WHEN NOT MATCHED THEN INSERT (ProductionType, NameEn, NameKo, IsMass, DisplayOrder) VALUES (s.ProductionType, s.NameEn, s.NameKo, s.IsMass, s.DisplayOrder);
GO

/* ---------- 검사 헤더 ---------- */
IF OBJECT_ID(N'spc.Inspection', N'U') IS NULL
CREATE TABLE spc.Inspection
(
    InspectionId        BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Inspection PRIMARY KEY,
    ClientGuid          UNIQUEIDENTIFIER NOT NULL CONSTRAINT UQ_Inspection_ClientGuid UNIQUE,   -- 기기·적재기가 생성
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_Inspection_Plant REFERENCES mst.Plant (PlantCode),
    LineId              INT           NOT NULL CONSTRAINT FK_Inspection_Line REFERENCES mst.Line (LineId),
    MachineId           INT           NOT NULL CONSTRAINT FK_Inspection_Machine REFERENCES mst.Machine (MachineId),
    PartId              INT           NOT NULL CONSTRAINT FK_Inspection_Part REFERENCES mst.Part (PartId),
    RunId               BIGINT        NULL CONSTRAINT FK_Inspection_Run REFERENCES mst.MachinePartRun (RunId),
    MoldCode            VARCHAR(40)   NULL,
    ShiftCode           VARCHAR(10)   NOT NULL,
    ProductionDate      DATE          NOT NULL,          -- 교대 시작일 기준 생산일자 (공장 현지)
    InspectedAt         DATETIME2(3)  NOT NULL,          -- 측정 시각 (UTC, 기기 시각)
    ReceivedAt          DATETIME2(3)  NOT NULL CONSTRAINT DF_Inspection_ReceivedAt DEFAULT (SYSUTCDATETIME()),
    Source              VARCHAR(10)   NOT NULL CONSTRAINT CK_Inspection_Source CHECK (Source IN ('TABLET', 'MES', 'WEB')),
    SourceKey           VARCHAR(100)  NULL,              -- MES 자주검사 레코드 키
    ProductionType      VARCHAR(12)   NOT NULL CONSTRAINT FK_Inspection_ProdType REFERENCES spc.ProductionTypeCode (ProductionType),
    InspectorUserId     INT           NULL CONSTRAINT FK_Inspection_Inspector REFERENCES sec.AppUser (UserId),
    SessionId           UNIQUEIDENTIFIER NULL CONSTRAINT FK_Inspection_Session REFERENCES sec.LoginSession (SessionId),
    DeviceId            UNIQUEIDENTIFIER NULL CONSTRAINT FK_Inspection_Device REFERENCES sec.Device (DeviceId),
    IsOfflineCaptured   BIT           NOT NULL CONSTRAINT DF_Inspection_Offline DEFAULT (0),
    Note                NVARCHAR(400) NULL,
    IsVoided            BIT           NOT NULL CONSTRAINT DF_Inspection_IsVoided DEFAULT (0),
    VoidReason          NVARCHAR(200) NULL,
    UpdatedAt           DATETIME2(3)  NULL,
    UpdatedBy           INT           NULL CONSTRAINT FK_Inspection_UpdatedBy REFERENCES sec.AppUser (UserId),
    ChangeReason        NVARCHAR(200) NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT FK_Inspection_Shift FOREIGN KEY (PlantCode, ShiftCode) REFERENCES mst.Shift (PlantCode, ShiftCode),
    CONSTRAINT CK_Inspection_Inspector CHECK (Source = 'MES' OR InspectorUserId IS NOT NULL),
    CONSTRAINT CK_Inspection_SourceKey CHECK (Source <> 'MES' OR SourceKey IS NOT NULL),
    CONSTRAINT CK_Inspection_Void CHECK (IsVoided = 0 OR (VoidReason IS NOT NULL AND UpdatedBy IS NOT NULL))
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = spc.Inspection_History));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Inspection_SourceKey')
    CREATE UNIQUE INDEX UX_Inspection_SourceKey ON spc.Inspection (PlantCode, Source, SourceKey) WHERE SourceKey IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Inspection_Stream')
    CREATE INDEX IX_Inspection_Stream ON spc.Inspection (PartId, MachineId, InspectedAt) INCLUDE (ProductionType, IsVoided, ShiftCode, ProductionDate);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Inspection_Date')
    CREATE INDEX IX_Inspection_Date ON spc.Inspection (PlantCode, ProductionDate, LineId) INCLUDE (MachineId, PartId, ShiftCode, ProductionType, IsVoided, InspectorUserId);
GO

/* ---------- 측정값 ---------- */
IF OBJECT_ID(N'spc.Measurement', N'U') IS NULL
CREATE TABLE spc.Measurement
(
    MeasurementId       BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Measurement PRIMARY KEY,
    InspectionId        BIGINT        NOT NULL CONSTRAINT FK_Measurement_Inspection REFERENCES spc.Inspection (InspectionId),
    CtqId               INT           NOT NULL CONSTRAINT FK_Measurement_Ctq REFERENCES mst.Ctq (CtqId),
    SampleNo            TINYINT       NOT NULL CONSTRAINT CK_Measurement_SampleNo CHECK (SampleNo BETWEEN 1 AND 25),
    CavityNo            TINYINT       NULL CONSTRAINT CK_Measurement_Cavity CHECK (CavityNo BETWEEN 1 AND 64),
    Value               DECIMAL(18, 6) NOT NULL,
    LslSnapshot         DECIMAL(18, 6) NULL,             -- 저장 시점 규격
    UslSnapshot         DECIMAL(18, 6) NULL,
    IsOutOfSpec         AS CAST(CASE WHEN Value < LslSnapshot OR Value > UslSnapshot THEN 1 ELSE 0 END AS BIT) PERSISTED,
    OutOfSpecConfirmed  BIT           NOT NULL CONSTRAINT DF_Measurement_Confirmed DEFAULT (0),   -- 재확인 팝업 확인 (FR-TB-03)
    UpdatedAt           DATETIME2(3)  NULL,
    UpdatedBy           INT           NULL CONSTRAINT FK_Measurement_UpdatedBy REFERENCES sec.AppUser (UserId),
    ChangeReason        NVARCHAR(200) NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = spc.Measurement_History));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Measurement_Sample')
    CREATE UNIQUE INDEX UX_Measurement_Sample ON spc.Measurement (InspectionId, CtqId, CavityNo, SampleNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Measurement_Ctq')
    CREATE INDEX IX_Measurement_Ctq ON spc.Measurement (CtqId, InspectionId) INCLUDE (Value, CavityNo, SampleNo);
GO

/* ---------- 불량 ---------- */
IF OBJECT_ID(N'spc.DefectEntry', N'U') IS NULL
CREATE TABLE spc.DefectEntry
(
    DefectEntryId       BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_DefectEntry PRIMARY KEY,
    InspectionId        BIGINT        NOT NULL CONSTRAINT FK_DefectEntry_Inspection REFERENCES spc.Inspection (InspectionId),
    PlantCode           VARCHAR(10)   NOT NULL,
    DefectCode          VARCHAR(10)   NOT NULL,
    Qty                 INT           NOT NULL CONSTRAINT CK_DefectEntry_Qty CHECK (Qty >= 0),   -- 0 = 수정으로 취소
    CavityNo            TINYINT       NULL CONSTRAINT CK_DefectEntry_Cavity CHECK (CavityNo BETWEEN 1 AND 64),
    Reason              NVARCHAR(400) NULL,              -- AA 상세 사유
    UpdatedAt           DATETIME2(3)  NULL,
    UpdatedBy           INT           NULL CONSTRAINT FK_DefectEntry_UpdatedBy REFERENCES sec.AppUser (UserId),
    ChangeReason        NVARCHAR(200) NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT FK_DefectEntry_Code FOREIGN KEY (PlantCode, DefectCode) REFERENCES mst.DefectCode (PlantCode, DefectCode)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = spc.DefectEntry_History));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DefectEntry_Inspection')
    CREATE INDEX IX_DefectEntry_Inspection ON spc.DefectEntry (InspectionId) INCLUDE (DefectCode, Qty);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DefectEntry_Code')
    CREATE INDEX IX_DefectEntry_Code ON spc.DefectEntry (PlantCode, DefectCode) INCLUDE (InspectionId, Qty);
GO

/* ---------- 사진 ---------- */
IF OBJECT_ID(N'spc.Attachment', N'U') IS NULL
CREATE TABLE spc.Attachment
(
    AttachmentId        BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Attachment PRIMARY KEY,
    ClientGuid          UNIQUEIDENTIFIER NOT NULL CONSTRAINT UQ_Attachment_ClientGuid UNIQUE,
    InspectionId        BIGINT        NOT NULL CONSTRAINT FK_Attachment_Inspection REFERENCES spc.Inspection (InspectionId),
    DefectEntryId       BIGINT        NULL CONSTRAINT FK_Attachment_DefectEntry REFERENCES spc.DefectEntry (DefectEntryId),
    StorageKey          NVARCHAR(400) NOT NULL,          -- 스토리지 루트 기준 상대 경로
    ContentType         VARCHAR(50)   NOT NULL CONSTRAINT CK_Attachment_Type CHECK (ContentType IN ('image/jpeg', 'image/webp', 'image/png')),
    SizeBytes           INT           NOT NULL CONSTRAINT CK_Attachment_Size CHECK (SizeBytes > 0),
    Sha256              BINARY(32)    NOT NULL,          -- 위변조 확인
    WidthPx             INT           NULL,
    HeightPx            INT           NULL,
    CapturedAt          DATETIME2(3)  NOT NULL,
    UploadedAt          DATETIME2(3)  NOT NULL CONSTRAINT DF_Attachment_UploadedAt DEFAULT (SYSUTCDATETIME()),
    UploadedBy          INT           NOT NULL CONSTRAINT FK_Attachment_UploadedBy REFERENCES sec.AppUser (UserId),
    PurgedAt            DATETIME2(3)  NULL               -- 보존기간 경과로 파일 삭제 (행은 남긴다)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Attachment_Inspection')
    CREATE INDEX IX_Attachment_Inspection ON spc.Attachment (InspectionId);
GO

/* ---------- 감사 트리거 ---------- */
CREATE OR ALTER TRIGGER spc.TR_Inspection_NoDelete ON spc.Inspection AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted) THROW 50010, N'spc.Inspection rows cannot be deleted. Void them instead.', 1;
END
GO

CREATE OR ALTER TRIGGER spc.TR_Inspection_Update ON spc.Inspection AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.InspectionId = i.InspectionId
               WHERE (i.UpdatedAt IS NULL OR i.UpdatedAt = ISNULL(d.UpdatedAt, '0001-01-01'))
                  OR i.UpdatedBy IS NULL
                  OR (i.IsVoided = 0 AND i.ChangeReason IS NULL))
        THROW 50011, N'spc.Inspection updates need UpdatedAt, UpdatedBy and ChangeReason (or VoidReason).', 1;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.InspectionId = i.InspectionId
               WHERE d.IsVoided = 1 AND i.IsVoided = 0)
        THROW 50012, N'A voided inspection cannot be restored. Enter a new inspection.', 1;
END
GO

CREATE OR ALTER TRIGGER spc.TR_Measurement_NoDelete ON spc.Measurement AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted) THROW 50013, N'spc.Measurement rows cannot be deleted.', 1;
END
GO

CREATE OR ALTER TRIGGER spc.TR_Measurement_Update ON spc.Measurement AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.MeasurementId = i.MeasurementId
               WHERE i.UpdatedAt IS NULL OR i.UpdatedAt = ISNULL(d.UpdatedAt, '0001-01-01')
                  OR i.UpdatedBy IS NULL OR i.ChangeReason IS NULL)
        THROW 50014, N'spc.Measurement updates need UpdatedAt, UpdatedBy and ChangeReason.', 1;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.MeasurementId = i.MeasurementId
               WHERE i.InspectionId <> d.InspectionId OR i.CtqId <> d.CtqId
                  OR ISNULL(i.LslSnapshot, -1) <> ISNULL(d.LslSnapshot, -1) OR ISNULL(i.UslSnapshot, -1) <> ISNULL(d.UslSnapshot, -1))
        THROW 50015, N'Measurement keys and spec snapshots are immutable.', 1;
END
GO

CREATE OR ALTER TRIGGER spc.TR_DefectEntry_NoDelete ON spc.DefectEntry AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted) THROW 50016, N'spc.DefectEntry rows cannot be deleted. Set Qty to 0 with a reason.', 1;
END
GO

/* AA 등 RequiresReason 코드는 상세 사유 3자 이상 필수 (FR-TB-05). 수정 시 사유 필수 (FR-AU-03) */
CREATE OR ALTER TRIGGER spc.TR_DefectEntry_Validate ON spc.DefectEntry AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i
               JOIN mst.DefectCode c ON c.PlantCode = i.PlantCode AND c.DefectCode = i.DefectCode
               WHERE c.RequiresReason = 1 AND i.Qty > 0 AND LEN(LTRIM(RTRIM(ISNULL(i.Reason, N'')))) < 3)
        THROW 50017, N'This defect code requires a detailed reason.', 1;
    IF EXISTS (SELECT 1 FROM deleted)
       AND EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.DefectEntryId = i.DefectEntryId
                   WHERE i.UpdatedAt IS NULL OR i.UpdatedAt = ISNULL(d.UpdatedAt, '0001-01-01')
                      OR i.UpdatedBy IS NULL OR i.ChangeReason IS NULL
                      OR i.InspectionId <> d.InspectionId)
        THROW 50018, N'spc.DefectEntry updates need UpdatedAt, UpdatedBy and ChangeReason.', 1;
END
GO
