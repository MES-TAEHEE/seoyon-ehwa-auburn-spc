/*
  011. 생체정보(지문) 동의·템플릿
  설계: docs/design/02-fingerprint.md
  - 지문 이미지는 저장하지 않는다. 템플릿(특징점)만 애플리케이션에서 AES-256-GCM 으로 암호화한 암호문을 저장한다.
  - 암호화 키는 DB 밖에 두고 KeyVersion 으로 교체 이력을 남긴다.
  - 동의 기록 없이 템플릿을 등록할 수 없다 (ConsentId NOT NULL FK).
*/

/* 코드표: C# enum 과 값이 같아야 한다 (SEau.Spc.Biometrics.Models / AuthEvents) */
IF OBJECT_ID(N'sec.FingerPositionCode', N'U') IS NULL
CREATE TABLE sec.FingerPositionCode
(
    FingerPosition  TINYINT      NOT NULL CONSTRAINT PK_FingerPositionCode PRIMARY KEY,
    Name            VARCHAR(20)  NOT NULL
);
GO
MERGE sec.FingerPositionCode AS t
USING (VALUES (0,'Unknown'),(1,'RightThumb'),(2,'RightIndex'),(3,'RightMiddle'),(4,'RightRing'),(5,'RightLittle'),
              (6,'LeftThumb'),(7,'LeftIndex'),(8,'LeftMiddle'),(9,'LeftRing'),(10,'LeftLittle')) AS s (FingerPosition, Name)
   ON t.FingerPosition = s.FingerPosition
WHEN NOT MATCHED THEN INSERT (FingerPosition, Name) VALUES (s.FingerPosition, s.Name);
GO

IF OBJECT_ID(N'sec.TemplateFormatCode', N'U') IS NULL
CREATE TABLE sec.TemplateFormatCode
(
    TemplateFormat  TINYINT      NOT NULL CONSTRAINT PK_TemplateFormatCode PRIMARY KEY,
    Name            VARCHAR(20)  NOT NULL
);
GO
MERGE sec.TemplateFormatCode AS t
USING (VALUES (1,'Iso19794_2'),(2,'Ansi378'),(99,'Vendor')) AS s (TemplateFormat, Name)
   ON t.TemplateFormat = s.TemplateFormat
WHEN NOT MATCHED THEN INSERT (TemplateFormat, Name) VALUES (s.TemplateFormat, s.Name);
GO

/*
  생체정보 수집·이용 동의 (추가 전용). 철회도 새 행으로 남긴다.
  최신 행의 Decision 이 GRANTED 인 사용자만 템플릿을 사용할 수 있다.
*/
IF OBJECT_ID(N'sec.BiometricConsent', N'U') IS NULL
CREATE TABLE sec.BiometricConsent
(
    ConsentId       BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_BiometricConsent PRIMARY KEY,
    UserId          INT           NOT NULL CONSTRAINT FK_BiometricConsent_User REFERENCES sec.AppUser (UserId),
    ConsentVersion  VARCHAR(20)   NOT NULL,              -- 동의서 양식 버전 (법무·HR 확정본)
    Decision        VARCHAR(10)   NOT NULL CONSTRAINT CK_BiometricConsent_Decision CHECK (Decision IN ('GRANTED', 'DECLINED', 'WITHDRAWN')),
    DecidedAt       DATETIME2(3)  NOT NULL,
    RecordedBy      INT           NOT NULL CONSTRAINT FK_BiometricConsent_RecordedBy REFERENCES sec.AppUser (UserId),
    DocumentRef     NVARCHAR(200) NULL,                  -- 서명 문서 보관 위치
    Note            NVARCHAR(400) NULL,
    RecordedAt      DATETIME2(3)  NOT NULL CONSTRAINT DF_BiometricConsent_RecordedAt DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_BiometricConsent_User')
    CREATE INDEX IX_BiometricConsent_User ON sec.BiometricConsent (UserId, DecidedAt DESC, ConsentId DESC);
GO

/* 지문 템플릿 (암호문). 변경 이력은 temporal 로 보존 */
IF OBJECT_ID(N'sec.FingerprintTemplate', N'U') IS NULL
CREATE TABLE sec.FingerprintTemplate
(
    TemplateId          UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_FingerprintTemplate PRIMARY KEY
                        CONSTRAINT DF_FingerprintTemplate_Id DEFAULT (NEWSEQUENTIALID()),
    UserId              INT            NOT NULL CONSTRAINT FK_FingerprintTemplate_User REFERENCES sec.AppUser (UserId),
    FingerPosition      TINYINT        NOT NULL CONSTRAINT FK_FingerprintTemplate_Finger REFERENCES sec.FingerPositionCode (FingerPosition),
    TemplateFormat      TINYINT        NOT NULL CONSTRAINT FK_FingerprintTemplate_Format REFERENCES sec.TemplateFormatCode (TemplateFormat),
    Quality             TINYINT        NOT NULL CONSTRAINT CK_FingerprintTemplate_Quality CHECK (Quality BETWEEN 0 AND 100),
    TemplateCipher      VARBINARY(MAX) NOT NULL,         -- [nonce][tag][ciphertext], AES-256-GCM
    KeyVersion          INT            NOT NULL,
    ReaderVendor        NVARCHAR(100)  NULL,
    ReaderModel         NVARCHAR(100)  NULL,
    ConsentId           BIGINT         NOT NULL CONSTRAINT FK_FingerprintTemplate_Consent REFERENCES sec.BiometricConsent (ConsentId),
    EnrolledAt          DATETIME2(3)   NOT NULL CONSTRAINT DF_FingerprintTemplate_EnrolledAt DEFAULT (SYSUTCDATETIME()),
    EnrolledBy          INT            NOT NULL CONSTRAINT FK_FingerprintTemplate_EnrolledBy REFERENCES sec.AppUser (UserId),
    EnrolledDeviceId    UNIQUEIDENTIFIER NULL CONSTRAINT FK_FingerprintTemplate_Device REFERENCES sec.Device (DeviceId),
    RevokedAt           DATETIME2(3)   NULL,
    RevokedBy           INT            NULL CONSTRAINT FK_FingerprintTemplate_RevokedBy REFERENCES sec.AppUser (UserId),
    RevokeReason        NVARCHAR(200)  NULL,
    ValidFrom           DATETIME2(3)   GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)   GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT CK_FingerprintTemplate_Revoke CHECK ((RevokedAt IS NULL AND RevokedBy IS NULL) OR (RevokedAt IS NOT NULL AND RevokedBy IS NOT NULL))
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = sec.FingerprintTemplate_History));
GO

/* 사용자·손가락당 활성 템플릿은 1개 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_FingerprintTemplate_ActiveFinger')
    CREATE UNIQUE INDEX UX_FingerprintTemplate_ActiveFinger
        ON sec.FingerprintTemplate (UserId, FingerPosition)
        WHERE RevokedAt IS NULL;
GO

/*
  기기 동기화 대상: 활성 사용자 + 템플릿 미폐기 + 최신 동의가 GRANTED.
  기기 API 는 이 뷰만 읽는다.
*/
CREATE OR ALTER VIEW sec.vSyncableFingerprintTemplate
AS
SELECT  t.TemplateId,
        u.PlantCode,
        u.UserId,
        u.EmployeeNo,
        u.DisplayName,
        t.FingerPosition,
        t.TemplateFormat,
        t.Quality,
        t.TemplateCipher,
        t.KeyVersion
FROM    sec.FingerprintTemplate AS t
JOIN    sec.AppUser AS u ON u.UserId = t.UserId
CROSS APPLY (
        SELECT TOP (1) c.Decision
        FROM   sec.BiometricConsent AS c
        WHERE  c.UserId = t.UserId
        ORDER BY c.DecidedAt DESC, c.ConsentId DESC
) AS latest
WHERE   t.RevokedAt IS NULL
  AND   u.IsActive = 1
  AND   latest.Decision = 'GRANTED';
GO
