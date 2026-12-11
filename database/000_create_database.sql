/*
  000. 데이터베이스 생성 (master 에서 실행)
  - $(DatabaseName) 은 deploy.ps1 이 치환한다.
  - 정렬(collation)은 서버 기본값을 따른다. 문자열은 모두 NVARCHAR 이므로 한글·영문 저장에는 영향이 없다.
    운영 서버 정렬이 확정되면 여기서 명시한다.
*/
IF DB_ID(N'$(DatabaseName)') IS NULL
BEGIN
    CREATE DATABASE [$(DatabaseName)];
END
GO

ALTER DATABASE [$(DatabaseName)] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;  -- 대시보드 조회가 입력을 막지 않도록
GO
ALTER DATABASE [$(DatabaseName)] SET ALLOW_SNAPSHOT_ISOLATION ON;
GO
