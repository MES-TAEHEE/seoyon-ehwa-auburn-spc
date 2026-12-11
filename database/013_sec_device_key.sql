/*
  013. 기기 인증 키
  - 기기 등록 시 서버가 무작위 키(32바이트)를 한 번 발급하고, DB 에는 SHA-256 해시만 저장한다
  - 태블릿·PDA 는 모든 API 호출에 X-Device-Id / X-Device-Key 헤더를 보낸다 (지문 템플릿 동기화·지문 로그인은 기기 인증 필수)
  - 재등록하면 키가 바뀌고 이전 키는 즉시 무효
*/
IF COL_LENGTH(N'sec.Device', N'DeviceKeyHash') IS NULL
    ALTER TABLE sec.Device ADD DeviceKeyHash BINARY(32) NULL, DeviceKeyIssuedAt DATETIME2(3) NULL;
GO
