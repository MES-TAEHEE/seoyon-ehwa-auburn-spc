/*
  040. 알람  (FR-AL-01~06, FR-MD-07)

  흐름: 측정·불량 저장 → 엔진이 룰 평가 → alm.Alarm 1건 → 라우팅에 따라 alm.Notification(아웃박스) 생성
        → 발송 워커가 메일(SMTP)·Teams(웹훅) 전송 후 결과 기록 → 관리자가 확인·메모
  - DedupeKey: 같은 원인으로 알람이 반복 생성되지 않게 한다 (예: 같은 부분군의 같은 룰)
  - 알람 상태 변경은 temporal 이력, 메모는 추가 전용 → 발생·발송·확인 이력 전부 보존 (FR-AL-05)
*/

/* ---------- 룰 ---------- */
IF OBJECT_ID(N'alm.AlarmRule', N'U') IS NULL
CREATE TABLE alm.AlarmRule
(
    RuleCode        VARCHAR(20)   NOT NULL CONSTRAINT PK_AlarmRule PRIMARY KEY,
    NameEn          NVARCHAR(100) NOT NULL,
    NameKo          NVARCHAR(100) NOT NULL,
    Category        VARCHAR(10)   NOT NULL CONSTRAINT CK_AlarmRule_Category CHECK (Category IN ('SPC', 'DEFECT', 'CAPABILITY', 'SYSTEM')),
    DefaultSeverity VARCHAR(10)   NOT NULL CONSTRAINT CK_AlarmRule_Severity CHECK (DefaultSeverity IN ('CRITICAL', 'WARNING', 'INFO')),
    IsEnabled       BIT           NOT NULL CONSTRAINT DF_AlarmRule_Enabled DEFAULT (1),
    Description     NVARCHAR(400) NULL
);
GO
MERGE alm.AlarmRule AS t
USING (VALUES
    ('OUT_OF_CONTROL', N'Outside control limits',  N'관리한계 이탈',   'SPC',        'CRITICAL', 1, N'Xbar/I 또는 R/S/MR 이 UCL/LCL 을 벗어남'),
    ('OUT_OF_SPEC',    N'Outside specification',   N'규격 이탈',       'SPC',        'CRITICAL', 1, N'측정값이 LSL/USL 을 벗어남'),
    ('RUN_RULE',       N'Run / trend rule',        N'런·트렌드 룰',    'SPC',        'WARNING',  0, N'연속 한쪽 치우침·연속 상승/하강 (선택 적용, FR-SPC-02)'),
    ('DEFECT_SURGE',   N'Defect surge',            N'불량 급증',       'DEFECT',     'CRITICAL', 1, N'같은 설비·유형이 SURGE_WINDOW_MIN 안에 SURGE_COUNT 이상'),
    ('CPK_BELOW',      N'Cpk below target',        N'Cpk 목표 미달',   'CAPABILITY', 'WARNING',  1, N'일 Cpk 가 CPK_TARGET 미만'),
    ('DEFECT_RATE',    N'Defect rate over target', N'불량률 목표 초과', 'DEFECT',     'WARNING',  1, N'일 불량률이 DEFECT_RATE_TARGET 초과'),
    ('INTERFACE_FAIL', N'Interface failure',       N'연동 장애',       'SYSTEM',     'WARNING',  1, N'MES/SIS 적재 또는 발송 연속 실패')
) AS s (RuleCode, NameEn, NameKo, Category, DefaultSeverity, IsEnabled, Description)
   ON t.RuleCode = s.RuleCode
WHEN MATCHED THEN UPDATE SET NameEn = s.NameEn, NameKo = s.NameKo, Category = s.Category, Description = s.Description
WHEN NOT MATCHED THEN INSERT (RuleCode, NameEn, NameKo, Category, DefaultSeverity, IsEnabled, Description)
     VALUES (s.RuleCode, s.NameEn, s.NameKo, s.Category, s.DefaultSeverity, s.IsEnabled, s.Description);
GO

/* ---------- 알람 ---------- */
IF OBJECT_ID(N'alm.Alarm', N'U') IS NULL
CREATE TABLE alm.Alarm
(
    AlarmId             BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Alarm PRIMARY KEY,
    AlarmGuid           UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_Alarm_Guid DEFAULT (NEWID()) CONSTRAINT UQ_Alarm_Guid UNIQUE,   -- 외부 API 식별자
    DedupeKey           VARCHAR(200)  NOT NULL,
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_Alarm_Plant REFERENCES mst.Plant (PlantCode),
    RuleCode            VARCHAR(20)   NOT NULL CONSTRAINT FK_Alarm_Rule REFERENCES alm.AlarmRule (RuleCode),
    Severity            VARCHAR(10)   NOT NULL CONSTRAINT CK_Alarm_Severity CHECK (Severity IN ('CRITICAL', 'WARNING', 'INFO')),
    LineId              INT           NULL CONSTRAINT FK_Alarm_Line REFERENCES mst.Line (LineId),
    MachineId           INT           NULL CONSTRAINT FK_Alarm_Machine REFERENCES mst.Machine (MachineId),
    PartId              INT           NULL CONSTRAINT FK_Alarm_Part REFERENCES mst.Part (PartId),
    CtqId               INT           NULL CONSTRAINT FK_Alarm_Ctq REFERENCES mst.Ctq (CtqId),
    CavityNo            TINYINT       NULL,
    DefectCode          VARCHAR(10)   NULL,
    InspectionId        BIGINT        NULL CONSTRAINT FK_Alarm_Inspection REFERENCES spc.Inspection (InspectionId),
    ControlLimitId      INT           NULL CONSTRAINT FK_Alarm_ControlLimit REFERENCES spc.ControlLimit (ControlLimitId),
    ProductionDate      DATE          NULL,
    ObservedValue       DECIMAL(18, 6) NULL,
    LimitValue          DECIMAL(18, 6) NULL,
    Message             NVARCHAR(400) NOT NULL,          -- 영문 기본 메시지 (메일·Teams 본문)
    OccurredAt          DATETIME2(3)  NOT NULL,
    Status              VARCHAR(10)   NOT NULL CONSTRAINT DF_Alarm_Status DEFAULT ('OPEN')
                                      CONSTRAINT CK_Alarm_Status CHECK (Status IN ('OPEN', 'ACK', 'CLOSED')),
    AssigneeUserId      INT           NULL CONSTRAINT FK_Alarm_Assignee REFERENCES sec.AppUser (UserId),
    AckBy               INT           NULL CONSTRAINT FK_Alarm_AckBy REFERENCES sec.AppUser (UserId),
    AckAt               DATETIME2(3)  NULL,
    ClosedBy            INT           NULL CONSTRAINT FK_Alarm_ClosedBy REFERENCES sec.AppUser (UserId),
    ClosedAt            DATETIME2(3)  NULL,
    UpdatedBy           INT           NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_Alarm_Dedupe UNIQUE (PlantCode, DedupeKey),
    CONSTRAINT FK_Alarm_DefectCode FOREIGN KEY (PlantCode, DefectCode) REFERENCES mst.DefectCode (PlantCode, DefectCode),
    CONSTRAINT CK_Alarm_Ack CHECK (Status = 'OPEN' OR (AckBy IS NOT NULL AND AckAt IS NOT NULL)),
    CONSTRAINT CK_Alarm_Closed CHECK (Status <> 'CLOSED' OR (ClosedBy IS NOT NULL AND ClosedAt IS NOT NULL))
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = alm.Alarm_History));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Alarm_Open')
    CREATE INDEX IX_Alarm_Open ON alm.Alarm (PlantCode, Status, OccurredAt DESC) INCLUDE (RuleCode, Severity, MachineId, PartId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Alarm_Machine')
    CREATE INDEX IX_Alarm_Machine ON alm.Alarm (MachineId, OccurredAt DESC);
GO

CREATE OR ALTER TRIGGER alm.TR_Alarm_NoDelete ON alm.Alarm AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted) THROW 50020, N'alm.Alarm rows cannot be deleted.', 1;
END
GO

/* ---------- 알람 메모 (추가 전용) ---------- */
IF OBJECT_ID(N'alm.AlarmNote', N'U') IS NULL
CREATE TABLE alm.AlarmNote
(
    AlarmNoteId     BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AlarmNote PRIMARY KEY,
    AlarmId         BIGINT        NOT NULL CONSTRAINT FK_AlarmNote_Alarm REFERENCES alm.Alarm (AlarmId),
    NoteText        NVARCHAR(1000) NOT NULL,
    CreatedBy       INT           NOT NULL CONSTRAINT FK_AlarmNote_User REFERENCES sec.AppUser (UserId),
    CreatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_AlarmNote_CreatedAt DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AlarmNote_Alarm')
    CREATE INDEX IX_AlarmNote_Alarm ON alm.AlarmNote (AlarmId, CreatedAt);
GO
CREATE OR ALTER TRIGGER alm.TR_AlarmNote_AppendOnly ON alm.AlarmNote INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50021, N'alm.AlarmNote is append-only.', 1;
END
GO

/* ---------- 수신자 그룹 ---------- */
IF OBJECT_ID(N'alm.RecipientGroup', N'U') IS NULL
CREATE TABLE alm.RecipientGroup
(
    GroupId         INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_RecipientGroup PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_RecipientGroup_Plant REFERENCES mst.Plant (PlantCode),
    GroupCode       VARCHAR(30)   NOT NULL,
    GroupName       NVARCHAR(100) NOT NULL,
    TeamsWebhookRef VARCHAR(100)  NULL,                  -- 웹훅 URL 자체는 서버 비밀 설정에 두고 키 이름만 저장
    IsActive        BIT           NOT NULL CONSTRAINT DF_RecipientGroup_IsActive DEFAULT (1),
    UpdatedBy       INT           NULL,
    ValidFrom       DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_RecipientGroup_Code UNIQUE (PlantCode, GroupCode)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = alm.RecipientGroup_History));
GO

IF OBJECT_ID(N'alm.RecipientGroupMember', N'U') IS NULL
CREATE TABLE alm.RecipientGroupMember
(
    MemberId        INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_RecipientGroupMember PRIMARY KEY,
    GroupId         INT           NOT NULL CONSTRAINT FK_RecipientGroupMember_Group REFERENCES alm.RecipientGroup (GroupId),
    UserId          INT           NULL CONSTRAINT FK_RecipientGroupMember_User REFERENCES sec.AppUser (UserId),
    ExternalEmail   NVARCHAR(256) NULL,                  -- 계정 없는 수신자 (예: 공용 메일함)
    AddedBy         INT           NULL,
    AddedAt         DATETIME2(3)  NOT NULL CONSTRAINT DF_RecipientGroupMember_AddedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_RecipientGroupMember_Target CHECK ((UserId IS NOT NULL AND ExternalEmail IS NULL) OR (UserId IS NULL AND ExternalEmail IS NOT NULL))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_RecipientGroupMember_User')
    CREATE UNIQUE INDEX UX_RecipientGroupMember_User ON alm.RecipientGroupMember (GroupId, UserId) WHERE UserId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_RecipientGroupMember_Email')
    CREATE UNIQUE INDEX UX_RecipientGroupMember_Email ON alm.RecipientGroupMember (GroupId, ExternalEmail) WHERE ExternalEmail IS NOT NULL;
GO

/* ---------- 라우팅: 룰(+심각도·라인) → 그룹 × 채널 ---------- */
IF OBJECT_ID(N'alm.AlarmRouting', N'U') IS NULL
CREATE TABLE alm.AlarmRouting
(
    RoutingId       INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AlarmRouting PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_AlarmRouting_Plant REFERENCES mst.Plant (PlantCode),
    RuleCode        VARCHAR(20)   NOT NULL CONSTRAINT FK_AlarmRouting_Rule REFERENCES alm.AlarmRule (RuleCode),
    MinSeverity     VARCHAR(10)   NOT NULL CONSTRAINT CK_AlarmRouting_Severity CHECK (MinSeverity IN ('CRITICAL', 'WARNING', 'INFO')),
    LineId          INT           NULL CONSTRAINT FK_AlarmRouting_Line REFERENCES mst.Line (LineId),   -- NULL = 전체 라인
    GroupId         INT           NOT NULL CONSTRAINT FK_AlarmRouting_Group REFERENCES alm.RecipientGroup (GroupId),
    Channel         VARCHAR(10)   NOT NULL CONSTRAINT CK_AlarmRouting_Channel CHECK (Channel IN ('EMAIL', 'TEAMS')),
    IsActive        BIT           NOT NULL CONSTRAINT DF_AlarmRouting_IsActive DEFAULT (1),
    UpdatedBy       INT           NULL,
    ValidFrom       DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo         DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = alm.AlarmRouting_History));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AlarmRouting')
    CREATE UNIQUE INDEX UX_AlarmRouting ON alm.AlarmRouting (PlantCode, RuleCode, LineId, GroupId, Channel);
GO

/* ---------- 발송 아웃박스 + 이력 ----------
   알람과 같은 트랜잭션에서 PENDING 으로 넣고, 워커가 꺼내 발송 → SENT / FAILED(재시도) / DEAD */
IF OBJECT_ID(N'alm.Notification', N'U') IS NULL
CREATE TABLE alm.Notification
(
    NotificationId  BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Notification PRIMARY KEY,
    AlarmId         BIGINT        NOT NULL CONSTRAINT FK_Notification_Alarm REFERENCES alm.Alarm (AlarmId),
    RoutingId       INT           NULL CONSTRAINT FK_Notification_Routing REFERENCES alm.AlarmRouting (RoutingId),
    Channel         VARCHAR(10)   NOT NULL CONSTRAINT CK_Notification_Channel CHECK (Channel IN ('EMAIL', 'TEAMS')),
    Target          NVARCHAR(400) NOT NULL,              -- 메일 주소 목록 또는 웹훅 키 이름
    Status          VARCHAR(10)   NOT NULL CONSTRAINT DF_Notification_Status DEFAULT ('PENDING')
                                  CONSTRAINT CK_Notification_Status CHECK (Status IN ('PENDING', 'SENDING', 'SENT', 'FAILED', 'DEAD')),
    Attempts        INT           NOT NULL CONSTRAINT DF_Notification_Attempts DEFAULT (0),
    NextAttemptAt   DATETIME2(3)  NOT NULL CONSTRAINT DF_Notification_Next DEFAULT (SYSUTCDATETIME()),
    LastError       NVARCHAR(1000) NULL,
    ProviderMessageId NVARCHAR(200) NULL,
    CreatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_Notification_CreatedAt DEFAULT (SYSUTCDATETIME()),
    SentAt          DATETIME2(3)  NULL,
    CONSTRAINT CK_Notification_Sent CHECK (Status <> 'SENT' OR SentAt IS NOT NULL)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Notification_Queue')
    CREATE INDEX IX_Notification_Queue ON alm.Notification (Status, NextAttemptAt) WHERE Status IN ('PENDING', 'FAILED');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Notification_Alarm')
    CREATE INDEX IX_Notification_Alarm ON alm.Notification (AlarmId);
GO
