/*
  010. 사용자·역할·자격증명·기기
  - 사용자 마스터는 시스템 버전 관리(temporal) 테이블 → 변경 이력 자동 보존 (FR-AU-02, 감사 증적)
  - 시각은 모두 UTC
*/

/* ---------- 역할 ---------- */
IF OBJECT_ID(N'sec.Role', N'U') IS NULL
CREATE TABLE sec.Role
(
    RoleCode        VARCHAR(20)   NOT NULL CONSTRAINT PK_Role PRIMARY KEY,
    RoleName        NVARCHAR(50)  NOT NULL,
    Description     NVARCHAR(200) NULL
);
GO

MERGE sec.Role AS t
USING (VALUES
    ('INSPECTOR',  N'Inspector',      N'태블릿·PDA 입력'),
    ('QA_MANAGER', N'QA manager',     N'조회·알람 확인·기준정보 관리·지문 등록'),
    ('SYS_ADMIN',  N'System admin',   N'설정·계정·기기 관리'),
    ('VIEWER',     N'Viewer',         N'대시보드·파레토 조회 전용'),
    ('KIOSK',      N'Kiosk',          N'사무실 TV 상시 표출 전용 계정')
) AS s (RoleCode, RoleName, Description)
   ON t.RoleCode = s.RoleCode
WHEN MATCHED THEN UPDATE SET RoleName = s.RoleName, Description = s.Description
WHEN NOT MATCHED THEN INSERT (RoleCode, RoleName, Description) VALUES (s.RoleCode, s.RoleName, s.Description);
GO

/* ---------- 사용자 ---------- */
IF OBJECT_ID(N'sec.AppUser', N'U') IS NULL
CREATE TABLE sec.AppUser
(
    UserId              INT IDENTITY(1000, 1) NOT NULL CONSTRAINT PK_AppUser PRIMARY KEY,
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_AppUser_Plant REFERENCES mst.Plant (PlantCode),
    EmployeeNo          VARCHAR(20)   NOT NULL,
    DisplayName         NVARCHAR(100) NOT NULL,          -- 화면 표시명 (영문 기본)
    DisplayNameLocal    NVARCHAR(100) NULL,              -- 한글 이름 등
    Email               NVARCHAR(256) NULL,              -- 알람 메일 수신용
    PreferredLanguage   VARCHAR(10)   NOT NULL CONSTRAINT DF_AppUser_Lang DEFAULT ('en'),
    IsActive            BIT           NOT NULL CONSTRAINT DF_AppUser_IsActive DEFAULT (1),
    CreatedAt           DATETIME2(3)  NOT NULL CONSTRAINT DF_AppUser_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CreatedBy           INT           NULL,
    UpdatedAt           DATETIME2(3)  NULL,
    UpdatedBy           INT           NULL,
    ValidFrom           DATETIME2(3)  GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
    ValidTo             DATETIME2(3)  GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo),
    CONSTRAINT UQ_AppUser_PlantEmp UNIQUE (PlantCode, EmployeeNo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = sec.AppUser_History));
GO

IF OBJECT_ID(N'sec.UserRole', N'U') IS NULL
CREATE TABLE sec.UserRole
(
    UserId      INT          NOT NULL CONSTRAINT FK_UserRole_User REFERENCES sec.AppUser (UserId),
    RoleCode    VARCHAR(20)  NOT NULL CONSTRAINT FK_UserRole_Role REFERENCES sec.Role (RoleCode),
    GrantedAt   DATETIME2(3) NOT NULL CONSTRAINT DF_UserRole_GrantedAt DEFAULT (SYSUTCDATETIME()),
    GrantedBy   INT          NULL,
    CONSTRAINT PK_UserRole PRIMARY KEY (UserId, RoleCode)
);
GO

/*
  자격증명 (PIN·비밀번호). 해시만 저장한다.
  - Algorithm: 'PBKDF2-SHA256' 기본. 사내 계정(SSO) 연동 시 CredentialType='EXTERNAL' 로 확장
  - 연속 실패 시 LockedUntil 까지 잠금
*/
IF OBJECT_ID(N'sec.UserCredential', N'U') IS NULL
CREATE TABLE sec.UserCredential
(
    UserId          INT           NOT NULL CONSTRAINT FK_UserCredential_User REFERENCES sec.AppUser (UserId),
    CredentialType  VARCHAR(10)   NOT NULL CONSTRAINT CK_UserCredential_Type CHECK (CredentialType IN ('PIN', 'PASSWORD')),
    Algorithm       VARCHAR(30)   NOT NULL,
    Iterations      INT           NOT NULL,
    Salt            VARBINARY(32) NOT NULL,
    Hash            VARBINARY(64) NOT NULL,
    UpdatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_UserCredential_UpdatedAt DEFAULT (SYSUTCDATETIME()),
    MustChange      BIT           NOT NULL CONSTRAINT DF_UserCredential_MustChange DEFAULT (1),
    FailedCount     INT           NOT NULL CONSTRAINT DF_UserCredential_Failed DEFAULT (0),
    LockedUntil     DATETIME2(3)  NULL,
    CONSTRAINT PK_UserCredential PRIMARY KEY (UserId, CredentialType)
);
GO

/* ---------- 기기 (태블릿·PDA·PC·TV) ---------- */
IF OBJECT_ID(N'sec.Device', N'U') IS NULL
CREATE TABLE sec.Device
(
    DeviceId            UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Device PRIMARY KEY,
    PlantCode           VARCHAR(10)   NOT NULL CONSTRAINT FK_Device_Plant REFERENCES mst.Plant (PlantCode),
    DeviceType          VARCHAR(10)   NOT NULL CONSTRAINT CK_Device_Type CHECK (DeviceType IN ('TABLET', 'PDA', 'PC', 'TV')),
    DeviceName          NVARCHAR(100) NOT NULL,          -- 예: S1-TAB-01
    Model               NVARCHAR(100) NULL,
    SerialNo            NVARCHAR(100) NULL,
    AppVersion          VARCHAR(20)   NULL,
    IsBlocked           BIT           NOT NULL CONSTRAINT DF_Device_IsBlocked DEFAULT (0),   -- 분실·도난 시 원격 차단
    BlockedAt           DATETIME2(3)  NULL,
    BlockedReason       NVARCHAR(200) NULL,
    RegisteredAt        DATETIME2(3)  NOT NULL CONSTRAINT DF_Device_RegisteredAt DEFAULT (SYSUTCDATETIME()),
    RegisteredBy        INT           NULL CONSTRAINT FK_Device_RegisteredBy REFERENCES sec.AppUser (UserId),
    LastSeenAt          DATETIME2(3)  NULL,
    LastTemplateSyncAt  DATETIME2(3)  NULL,              -- 지문 템플릿 캐시 마지막 동기화
    CONSTRAINT CK_Device_Blocked CHECK (IsBlocked = 0 OR BlockedAt IS NOT NULL)
);
GO
