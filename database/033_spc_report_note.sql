/*
  033. 일일 불량률 보고 특이사항 메모 (W-06, FR-SPC-04)
  - 생산일자 × 라인(NULL = 공장 전체) 당 1건. 수정하면 temporal 이력에 원문이 남는다 (FR-AU-02)
*/
IF OBJECT_ID(N'spc.ReportNote', N'U') IS NULL
CREATE TABLE spc.ReportNote
(
    ReportNoteId    INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_ReportNote PRIMARY KEY,
    PlantCode       VARCHAR(10)    NOT NULL CONSTRAINT FK_ReportNote_Plant REFERENCES mst.Plant (PlantCode),
    ProductionDate  DATE           NOT NULL,
    LineId          INT            NULL CONSTRAINT FK_ReportNote_Line REFERENCES mst.Line (LineId),
    Note            NVARCHAR(1000) NOT NULL,
    UpdatedBy       INT            NOT NULL CONSTRAINT FK_ReportNote_User REFERENCES sec.AppUser (UserId),
    UpdatedAt       DATETIME2(3)   NOT NULL CONSTRAINT DF_ReportNote_UpdatedAt DEFAULT (SYSUTCDATETIME()),
    ValidFrom       DATETIME2(3)   GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)   GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = spc.ReportNote_History));
GO
/* 같은 날·같은 라인에 1건 (NULL 라인 = 공장 전체도 1건) */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_ReportNote_Day')
    CREATE UNIQUE INDEX UX_ReportNote_Day ON spc.ReportNote (PlantCode, ProductionDate, LineId);
GO
