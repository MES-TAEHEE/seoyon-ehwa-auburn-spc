/*
  001. 스키마 + 공장 마스터
  스키마 구분 (docs/design/01-architecture.md 5장)
    mst : 기준정보        sec : 사용자·권한·기기·생체정보·인증 이력
    spc : 측정·불량       alm : 알람               ifc : 외부 연동 적재
*/
IF SCHEMA_ID(N'mst') IS NULL EXEC (N'CREATE SCHEMA mst AUTHORIZATION dbo;');
IF SCHEMA_ID(N'sec') IS NULL EXEC (N'CREATE SCHEMA sec AUTHORIZATION dbo;');
IF SCHEMA_ID(N'spc') IS NULL EXEC (N'CREATE SCHEMA spc AUTHORIZATION dbo;');
IF SCHEMA_ID(N'alm') IS NULL EXEC (N'CREATE SCHEMA alm AUTHORIZATION dbo;');
IF SCHEMA_ID(N'ifc') IS NULL EXEC (N'CREATE SCHEMA ifc AUTHORIZATION dbo;');
GO

/* 공장. 타 공장·법인 확산을 위해 모든 업무 테이블이 PlantCode 를 가진다. */
IF OBJECT_ID(N'mst.Plant', N'U') IS NULL
CREATE TABLE mst.Plant
(
    PlantCode       VARCHAR(10)   NOT NULL CONSTRAINT PK_Plant PRIMARY KEY,
    CorpCode        VARCHAR(10)   NOT NULL,
    PlantName       NVARCHAR(100) NOT NULL,
    TimeZoneId      VARCHAR(64)   NOT NULL,   -- IANA (예: America/Chicago). 교대·일자 계산 기준
    IsActive        BIT           NOT NULL CONSTRAINT DF_Plant_IsActive DEFAULT (1),
    CreatedAt       DATETIME2(3)  NOT NULL CONSTRAINT DF_Plant_CreatedAt DEFAULT (SYSUTCDATETIME())
);
GO

MERGE mst.Plant AS t
USING (VALUES ('SEAU', 'SEOYON', N'Seoyon E-Hwa Auburn', 'America/Chicago')) AS s (PlantCode, CorpCode, PlantName, TimeZoneId)
   ON t.PlantCode = s.PlantCode
WHEN NOT MATCHED THEN
    INSERT (PlantCode, CorpCode, PlantName, TimeZoneId) VALUES (s.PlantCode, s.CorpCode, s.PlantName, s.TimeZoneId);
GO
