/*
  041. 발송 대상 길이 확장
  - 메일 수신자 그룹은 주소를 ';' 로 이어 한 행에 담는다. 그룹이 커져도 잘리지 않도록 4000자로 늘린다
*/
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'alm.Notification') AND name = N'Target' AND max_length < 8000)
    ALTER TABLE alm.Notification ALTER COLUMN Target NVARCHAR(4000) NOT NULL;
GO
