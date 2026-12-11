/*
  012. 로그인 세션·인증 이벤트
  - LoginSession: 측정·불량 레코드가 SessionId 를 참조 → "누가·어느 기기로·어떤 방식으로 로그인해 입력했는가"
  - AuthEvent: 모든 인증 시도(성공·실패). 추가 전용(수정·삭제 금지 트리거)
  - 기기에서 만든 EventGuid 로 오프라인 재전송 중복을 막는다
*/

IF OBJECT_ID(N'sec.AuthMethodCode', N'U') IS NULL
CREATE TABLE sec.AuthMethodCode
(
    Method  TINYINT     NOT NULL CONSTRAINT PK_AuthMethodCode PRIMARY KEY,
    Name    VARCHAR(20) NOT NULL
);
GO
MERGE sec.AuthMethodCode AS t
USING (VALUES (1,'Fingerprint'),(2,'Pin'),(3,'Password')) AS s (Method, Name)
   ON t.Method = s.Method
WHEN NOT MATCHED THEN INSERT (Method, Name) VALUES (s.Method, s.Name);
GO

IF OBJECT_ID(N'sec.AuthOutcomeCode', N'U') IS NULL
CREATE TABLE sec.AuthOutcomeCode
(
    Outcome     TINYINT     NOT NULL CONSTRAINT PK_AuthOutcomeCode PRIMARY KEY,
    Name        VARCHAR(30) NOT NULL,
    IsSuccess   BIT         NOT NULL
);
GO
MERGE sec.AuthOutcomeCode AS t
USING (VALUES (1,'Identified',1),(2,'NoMatch',0),(3,'Ambiguous',0),(4,'CaptureFailed',0),(5,'Cancelled',0),
              (6,'ReaderUnavailable',0),(7,'TemplateCacheExpired',0),(8,'FallbackRequired',0),
              (20,'PinAccepted',1),(21,'PinRejected',0),(22,'Locked',0)) AS s (Outcome, Name, IsSuccess)
   ON t.Outcome = s.Outcome
WHEN NOT MATCHED THEN INSERT (Outcome, Name, IsSuccess) VALUES (s.Outcome, s.Name, s.IsSuccess);
GO

IF OBJECT_ID(N'sec.LoginSession', N'U') IS NULL
CREATE TABLE sec.LoginSession
(
    SessionId       UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_LoginSession PRIMARY KEY,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_LoginSession_Plant REFERENCES mst.Plant (PlantCode),
    UserId          INT           NOT NULL CONSTRAINT FK_LoginSession_User REFERENCES sec.AppUser (UserId),
    DeviceId        UNIQUEIDENTIFIER NULL CONSTRAINT FK_LoginSession_Device REFERENCES sec.Device (DeviceId),   -- 웹 로그인은 NULL
    Method          TINYINT       NOT NULL CONSTRAINT FK_LoginSession_Method REFERENCES sec.AuthMethodCode (Method),
    StartedAt       DATETIME2(3)  NOT NULL,
    LastActivityAt  DATETIME2(3)  NULL,
    EndedAt         DATETIME2(3)  NULL,
    EndReason       VARCHAR(20)   NULL CONSTRAINT CK_LoginSession_EndReason CHECK (EndReason IN ('LOGOUT', 'IDLE', 'SHIFT', 'FORCED', 'EXPIRED')),
    IsOfflineStart  BIT           NOT NULL CONSTRAINT DF_LoginSession_Offline DEFAULT (0),   -- 오프라인 상태에서 기기가 만든 세션
    CONSTRAINT CK_LoginSession_End CHECK ((EndedAt IS NULL AND EndReason IS NULL) OR (EndedAt IS NOT NULL AND EndReason IS NOT NULL))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LoginSession_User')
    CREATE INDEX IX_LoginSession_User ON sec.LoginSession (UserId, StartedAt DESC);
GO

IF OBJECT_ID(N'sec.AuthEvent', N'U') IS NULL
CREATE TABLE sec.AuthEvent
(
    AuthEventId     BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AuthEvent PRIMARY KEY,
    EventGuid       UNIQUEIDENTIFIER NOT NULL CONSTRAINT UQ_AuthEvent_EventGuid UNIQUE,
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT FK_AuthEvent_Plant REFERENCES mst.Plant (PlantCode),
    DeviceId        UNIQUEIDENTIFIER NULL CONSTRAINT FK_AuthEvent_Device REFERENCES sec.Device (DeviceId),
    OccurredAt      DATETIME2(3)  NOT NULL,              -- 기기 시각 (UTC)
    ReceivedAt      DATETIME2(3)  NOT NULL CONSTRAINT DF_AuthEvent_ReceivedAt DEFAULT (SYSUTCDATETIME()),
    Method          TINYINT       NOT NULL CONSTRAINT FK_AuthEvent_Method REFERENCES sec.AuthMethodCode (Method),
    Outcome         TINYINT       NOT NULL CONSTRAINT FK_AuthEvent_Outcome REFERENCES sec.AuthOutcomeCode (Outcome),
    UserId          INT           NULL CONSTRAINT FK_AuthEvent_User REFERENCES sec.AppUser (UserId),
    SessionId       UNIQUEIDENTIFIER NULL CONSTRAINT FK_AuthEvent_Session REFERENCES sec.LoginSession (SessionId),
    MatchScore      INT           NULL,
    ReaderId        VARCHAR(100)  NULL,
    Detail          NVARCHAR(400) NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuthEvent_OccurredAt')
    CREATE INDEX IX_AuthEvent_OccurredAt ON sec.AuthEvent (PlantCode, OccurredAt DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuthEvent_User')
    CREATE INDEX IX_AuthEvent_User ON sec.AuthEvent (UserId, OccurredAt DESC) WHERE UserId IS NOT NULL;
GO

/* 감사 증적: 인증 이벤트는 수정·삭제할 수 없다. 보존기간 경과분 정리는 별도 승인 절차로 이 트리거를 비활성화해 수행 */
CREATE OR ALTER TRIGGER sec.TR_AuthEvent_AppendOnly
ON sec.AuthEvent
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50001, N'sec.AuthEvent is append-only.', 1;
END
GO
