# 04. 서버 API 설계

태블릿·PDA 앱(MAUI)이 쓰는 REST API입니다. 서버는 `SEau.Spc.Web` 하나로, PC·TV 웹 화면과 API를 같이 호스팅합니다. 웹 화면(Blazor Server)은 HTTP를 거치지 않고 같은 서비스(`SEau.Spc.Infrastructure`)를 프로세스 안에서 직접 호출합니다.

## 1. 구성

| 프로젝트 | 역할 |
|---|---|
| `SEau.Spc.Contracts` | 요청·응답 DTO, 헤더·역할·오류 코드 상수. 앱과 서버가 같이 참조 |
| `SEau.Spc.Infrastructure` | 업무 서비스 + DB 접근 (Dapper, Microsoft.Data.SqlClient) |
| `SEau.Spc.Web/Api` | 엔드포인트, JWT·기기 인증, 오류 응답 |
| `tests/SEau.Spc.Api.Tests` | 통합 테스트. 실행할 때마다 테스트 DB를 새로 만들고 실제 HTTP로 호출 |

**Dapper를 쓴 이유**: 스키마의 원본이 SQL 스크립트이고 트리거·temporal·필터 인덱스가 많습니다. 쿼리를 직접 쓰면 SQL 그대로 검토할 수 있고, EF Core의 매핑 설정(트리거 테이블 OUTPUT 제약, 숨은 기간 컬럼 등)이 필요 없습니다.

## 2. 인증

### 2.1 두 가지 자격

| 자격 | 전달 | 발급 | 용도 |
|---|---|---|---|
| 사용자 토큰 | `Authorization: Bearer <JWT>` | PIN 또는 지문 로그인 | 사용자 행위 전부 |
| 기기 키 | `X-Device-Id`, `X-Device-Key` | 관리자가 기기 등록 시 1회 | 지문 템플릿 동기화, 지문 로그인, 인증 이벤트 업로드, 하트비트 |

- **JWT**: HS256, 유효 12시간(교대 1회). 클레임은 `sub`(사용자), `sid`(로그인 세션), `plant`, `did`(기기), `role`, `amr`(pin/fpt).
- **요청마다 세션을 확인합니다.** 로그아웃, 기기 차단, 사용자 비활성화가 토큰 만료를 기다리지 않고 바로 반영됩니다.
- **기기 키**: 32바이트 무작위 값입니다. DB에는 SHA-256 해시만 저장하고, 재등록하면 이전 키는 즉시 무효가 됩니다.

### 2.2 로그인 흐름

```mermaid
sequenceDiagram
  participant T as 태블릿 앱
  participant S as 서버
  participant D as DB
  Note over T: 기기 키로 로그인 전에 동기화
  T->>S: GET /api/biometrics/templates/sync (기기 키)
  S->>D: vSyncableFingerprintTemplate (동의 유효·미폐기)
  S-->>T: 템플릿(복호화) → 앱이 자체 키로 재암호화해 캐시
  Note over T: 검사원이 손가락 → 기기에서 1:N 매칭
  T->>S: POST /api/auth/fingerprint (기기 키, EventGuid, TemplateId, Score)
  S->>D: 이벤트 재사용·시각 오차·템플릿 유효성 확인
  S->>D: LoginSession + AuthEvent(Identified)
  S-->>T: JWT (12h)
  T->>S: 이후 API (Bearer JWT)
```

- **PIN 로그인**: 5회 틀리면 15분 잠깁니다. 성공·실패·잠금은 모두 `sec.AuthEvent`에 기록합니다.
- **PIN 규칙**: 숫자 4~8자리입니다. 같은 숫자 반복과 1234 같은 연속 숫자는 거부합니다. 관리자가 설정한 PIN은 다음 로그인 때 바꾸게 합니다(`MustChangePin`).
- **지문 로그인 검증**
  - 같은 `EventGuid`는 다시 쓸 수 없습니다(재전송 방지).
  - 요청 시각은 서버 시각과 ±2분 이내여야 합니다.
  - 그 템플릿이 지금도 동기화 대상이어야 합니다. 동의를 철회하면 즉시 로그인이 불가합니다.

### 2.3 권한

| 정책 | 역할 |
|---|---|
| any-user | 로그인한 사용자 전체 |
| inspector | INSPECTOR, QA_MANAGER, SYS_ADMIN |
| manager | QA_MANAGER, SYS_ADMIN |
| admin | SYS_ADMIN |

## 3. 엔드포인트

| 메서드 | 경로 | 인증 | 설명 |
|---|---|---|---|
| POST | `/api/auth/pin` | 없음 (기기 헤더 선택) | 사번 + PIN 로그인 |
| POST | `/api/auth/fingerprint` | 기기 | 기기 지문 식별 결과로 로그인 |
| POST | `/api/auth/logout` | any-user | 세션 종료 |
| GET | `/api/auth/me` | any-user | 내 정보·역할 |
| POST | `/api/auth/pin/change` | any-user | 내 PIN 변경 |
| PUT | `/api/users/{id}/pin` | manager | PIN 설정·초기화 |
| POST | `/api/devices/register` | manager | 기기 등록 → DeviceKey 1회 발급 |
| POST | `/api/devices/me/heartbeat` | 기기 | 생존 신호, 앱 버전 |
| POST | `/api/devices/{id}/block` | admin | 분실 기기 차단 + 그 기기 세션 종료 |
| POST | `/api/devices/{id}/unblock` | admin | 차단 해제 (키 폐기 → 재등록 필요) |
| POST | `/api/biometrics/consents` | manager | 생체 동의·거부·철회 기록 |
| POST | `/api/biometrics/templates` | manager | 지문 등록 (같은 손가락 기존 템플릿 폐기) |
| POST | `/api/biometrics/templates/{id}/revoke` | manager | 템플릿 폐기 |
| GET | `/api/biometrics/templates/sync` | 기기 | 1:N 매칭용 템플릿 전체 |
| POST | `/api/biometrics/auth-events` | 기기 | 기기 인증 이벤트 일괄 업로드 (최대 500, 중복 무시) |
| GET | `/api/master/scan/{qr}` | any-user | QR → 설비·생산 품번·CTQ·현재 교대 |
| GET | `/api/master/snapshot` | any-user | 오프라인 캐시용 기준정보 묶음 |
| GET | `/api/master/parts?q=` | any-user | 품번 검색 (자동 식별 실패 시) |
| GET | `/api/master/parts/{id}/ctqs` | any-user | 품번 CTQ |
| GET | `/api/master/defect-codes` | any-user | 부적합 코드 (버튼 순서) |
| POST | `/api/inspections` | inspector | 검사 저장 (ClientGuid 멱등) |
| GET | `/api/inspections?machineId=&mine=&date=&take=` | any-user | 최근 입력 목록 (`date` = 생산일자 yyyy-MM-dd) |
| GET | `/api/inspections/{id}` | any-user | 검사 상세 |
| POST | `/api/inspections/{id}/void` | inspector | 무효 처리 (관리자, 또는 본인이 30분 이내) |
| PUT | `/api/inspections/{id}/measurements/{mid}` | manager | 측정값 정정 (사유 필수, 원값 이력 보존) |
| GET | `/api/spc/control-limits?ctqId=` | any-user | CTQ의 관리한계 이력 (초안·승인·폐기) |
| POST | `/api/spc/control-limits/calculate` | manager | 최근 양산 부분군으로 관리한계 초안 산출 |
| POST | `/api/spc/control-limits/manual` | manager | 수기 관리한계 초안 (근거 메모 필수) |
| POST | `/api/spc/control-limits/{id}/approve` | manager | 초안 승인. 같은 스트림의 기존 승인값은 폐기 |
| GET | `/api/spc/chart?ctqId=&machineId=&cavityNo=&from=&to=` | any-user | 관리도 점·판정·4M 이벤트 (기본 최근 7일, 최대 500점) |
| GET | `/api/spc/capability?ctqId=&machineId=&from=&to=` | any-user | Cp/Cpk/Pp/Ppk·신호등·히스토그램 (기본 최근 30일) |
| GET | `/api/alarms?status=&machineId=&take=` | any-user | 알람 목록 (최신순) |
| GET | `/api/alarms/{id}` | any-user | 알람 상세: 메모, 발송 결과 (메일 주소는 일부 가림) |
| POST | `/api/alarms/{id}/ack` | inspector | 확인 + 담당자 지정·메모 |
| POST | `/api/alarms/{id}/close` | manager | 종결 (조치 내용 필수) |
| POST | `/api/alarms/{id}/notes` | inspector | 메모 추가 (수정·삭제 불가) |
| GET | `/api/dashboard/lines` | any-user | 라인 목록 (화면 필터용) |
| GET | `/api/dashboard/streams?lineId=&machineId=&days=` | any-user | 최근 N일(기본 30) 측정이 있는 CTQ×설비 스트림, 승인 한계 유무 |
| GET | `/api/dashboard/daily?date=&lineId=` | any-user | 일일 5-panel 묶음: KPI, 불량 파레토, 설비 TOP5, 스트림별 Cpk(30일), 알람 15건, TV 회전 주기 |
| GET | `/api/dashboard/monthly?year=&month=&lineId=` | any-user | 월간(W-02): KPI, 일자별 불량률 + 월 누적, 스트림×일자 Cpk(하루 부분군 5개 미만은 UNKNOWN), 불량·설비 파레토 TOP10, 최근 12개월 규칙별 알람 |
| GET | `/api/dashboard/pareto?dimension=&from=&to=&lineId=&machineId=&partId=&shift=&defectCode=&inspectorUserId=&massOnly=` | any-user | 다차원 파레토(W-05). 차원 DEFECT·MACHINE·PART·LINE·SHIFT·INSPECTOR·DATE, 나머지 값은 드릴다운 필터. AA 상세 사유 묶음 포함. 기간 최대 400일 |
| GET | `/api/dashboard/defect-rate?from=&to=&granularity=&breakdown=&lineId=&machineId=&partId=&shift=` | any-user | 불량률 보고(W-06): 양산 불량 ÷ 생산실적. 추이(DAY/MONTH, 빈 날 포함), 구분(LINE·SHIFT·MACHINE·PART·DATE)별 표 + 코드별 수량, 목표, 특이사항 |
| PUT | `/api/dashboard/report-notes` | manager | 특이사항 메모 저장 (생산일자 × 라인, 라인 없음 = 공장 전체). 빈 문자열이면 삭제 → 204 |
| GET / POST | `/api/admin/machines` | manager | 설비 목록(생산 중 품번·오늘 검사·마지막 검사) / 저장. 새 설비 QR = `SEAU:M:{코드}`, 코드가 바뀌어도 QR 유지 |
| GET | `/api/admin/machines/{id}/runs` | manager | 생산 런 이력 (최근 50) |
| POST | `/api/admin/runs` · `/api/admin/runs/{id}/end` | manager | 수동 품번 교체(금형·캐비티, 기존 런 종료 선택) / 런 종료. MES 작업지시가 오면 대체 |
| GET / POST | `/api/admin/parts` | manager | 품번 목록(CTQ 수·생산 설비) / 저장 |
| GET / POST | `/api/admin/ctqs?partId=` | manager | CTQ 관리계획. DB 제약과 같은 검증(n·관리도 종류·LSL<USL·목표 범위), 승인 한계가 있으면 n·관리도 변경 409 |
| GET | `/api/admin/threshold-codes` · `/api/admin/thresholds` | manager | 임계값 종류 / 공장 기본값 + 라인·설비·품번 재정의 |
| POST / DELETE | `/api/admin/thresholds` · `/api/admin/thresholds/{id}` | manager | 재정의 저장(단위별 허용 범위) / 재정의 삭제 (공장 기본값은 삭제 불가 409) |
| GET / POST | `/api/admin/defect-codes` | manager | 불량코드(30일 사용량) / 저장. 새 코드는 개정판(Rev) 함께 생성, AA 승격 사유 기록 |
| GET | `/api/admin/defect-codes/revisions` · `/other-reasons` | manager | 코드표 개정 이력 / 최근 90일 AA 상세 사유 묶음(승격 후보) |
| GET | `/api/admin/roles` · `/api/admin/users` | manager | 역할 / 사용자(PIN 상태·지문 수·마지막 로그인·마지막 검사) |
| POST | `/api/admin/users` | admin | 사용자 저장. 새 사용자는 첫 PIN(첫 로그인 시 변경). 역할 변경·비활성화 시 그 사람 세션 종료. 자기 관리자 권한 제거·비활성화 불가 |
| POST | `/api/admin/users/{id}/unlock` | manager | PIN 잠금 해제 |
| GET / POST | `/api/admin/recipient-groups` | manager | 알람 수신 그룹(구성원·외부 메일·라우팅·7일 발송 수) / 저장 |
| GET | `/api/admin/devices` | manager | 기기 목록(마지막 신호·마지막 사용자·지문 캐시 동기화) |

## 4. 검사 저장 규칙

`POST /api/inspections`

1. **오프라인 재전송**: `ClientGuid`가 이미 있으면 저장하지 않고 기존 결과를 `200 OK, WasDuplicate=true`로 돌려줍니다. 처음 저장하면 `201 Created`입니다.
2. **시각**
   - 서버 기준 5분보다 미래인 입력은 거부합니다.
   - 7일보다 오래된 입력도 거부합니다(오프라인 한도).
   - 교대와 생산일자는 서버가 공장 시간대로 계산합니다.
3. **기준정보**: 설비·품번이 활성이어야 하고, CTQ는 그 품번 소속이어야 합니다. 샘플 번호는 CTQ의 부분군 크기 n 이내여야 합니다.
4. **규격 이탈**: `OutOfSpecConfirmed=false`인 이탈 값이 있으면 `422 out_of_spec_not_confirmed`를 돌려줍니다. 앱은 재확인 팝업을 띄운 뒤 다시 보냅니다(FR-TB-03).
5. **AA 사유**: 사유 필수 코드에 3자 미만 사유를 넣으면 `422 validation`입니다.
6. **함께 기록하는 정보**: 입력자, 로그인 세션, 기기를 토큰에서 가져와 함께 저장합니다. 앱이 보낸 값은 쓰지 않습니다.

## 5. 오류 응답

모든 오류는 RFC 7807 ProblemDetails입니다. 앱은 `code`로 다국어 메시지를 고릅니다.

```json
{
  "status": 422,
  "title": "Some values are out of specification. Confirm them to save.",
  "code": "out_of_spec_not_confirmed",
  "errors": { "Measurements[3]": ["DIM-A value 421.000000 is out of specification. Confirm the value to save."] },
  "traceId": "0HN..."
}
```

| code | 상태 | 의미 |
|---|---|---|
| validation | 400 / 422 | 입력 오류 (`errors`에 필드별 메시지) |
| invalid_credentials | 401 | 사번·PIN 불일치, 지문 무효 |
| account_locked | 423 | PIN 연속 실패 잠금 |
| device_unknown / device_blocked | 401 / 403 | 기기 키 없음·불일치 / 차단된 기기 |
| replay | 409 | 이미 사용한 지문 이벤트 |
| out_of_spec_not_confirmed | 422 | 규격 이탈 재확인 필요 |
| reason_required | 400 | 정정·무효 사유 누락 |
| audit_rule | 409 | DB 감사 트리거 위반 |
| not_found / forbidden / conflict | 404 / 403 / 409 | 일반 |

## 6. 설정과 비밀값

| 키 | 설명 | 운영 |
|---|---|---|
| `ConnectionStrings:SpcDb` | SQL Server 연결 | 서비스 계정 Windows 인증 권장 |
| `Auth:SigningKey` | JWT 서명 키 (Base64 32바이트 이상) | 환경 변수 `Auth__SigningKey` 등 비밀 저장소. 없으면 서버가 기동하지 않음 |
| `Biometrics:TemplateProtection:Keys:{n}` | 서버 보관 지문 템플릿 암호화 키 | 비밀 저장소. 키 교체 시 새 버전 추가 후 `CurrentKeyVersion` 변경 |
| `Spc:PlantCode` | 기본 공장 | `SEAU` |
| `DevSeed:Pins` | 데모 사용자 PIN | **개발 전용** (`appsettings.Development.json`) |
| `Alarms:Smtp:Host` / `Port` / `EnableSsl` / `UserName` / `Password` / `From` | 알람 메일 발송 | Host·From 이 없으면 메일 채널 비활성 (대기열은 PENDING 유지). 비밀번호는 비밀 저장소 |
| `Alarms:Teams:Webhooks:{키}` | 수신 그룹 `TeamsWebhookRef` 키 → Teams Workflows 웹훅 URL | URL 자체가 비밀값. 비밀 저장소 |
| `Alarms:PublicBaseUrl` | 메일·Teams 본문의 알람 링크 기준 주소 | 운영 웹 주소 |
| `Alarms:WorkersEnabled` | 발송·일일 평가 백그라운드 작업 | 기본 `true`. 통합 테스트는 `false` |

`appsettings.Development.json`의 키는 개발용 무작위 값입니다. 운영에서는 쓰지 않습니다.

## 7. 검증

```powershell
dotnet test tests\SEau.Spc.Api.Tests    # 통합 테스트 38건 (로컬 SQL Server 필요, SEauSpc_ApiTest DB 를 새로 만든다)
```

테스트 항목:
- PIN 로그인·잠금·약한 PIN 거부
- 권한(토큰 없음 401, 검사원의 관리자 기능 403)
- 로그아웃 즉시 반영
- 기기 키 검증, 차단 시 그 기기 세션 종료
- 지문: 동의 → 등록(암호문 저장) → 동기화(복호화 일치) → 로그인 → 재사용 거부 → 동의 철회 후 거부
- 인증 이벤트 중복 업로드
- QR 스캔·스냅샷
- 검사 저장 멱등, 규격 이탈 재확인, 입력 검증
- 관리자 정정(원값 이력)·무효, 본인 무효 처리
- SPC·알람 5건: [05-spc-engine-alarms.md](05-spc-engine-alarms.md) 참고
- 대시보드 3건: 로그인 필요, 라인·스트림·일일 묶음 응답, 검사 목록 날짜 필터
- 분석 4건: 월간(일 수·12개월·규칙 합계·잘못된 월 400), 파레토(모든 차원, 누적 100%, 모르는 차원 400), 불량률(빈 날 채움·구분 합계 = 전체·코드 합계), 특이사항(검사원 403, 저장·조회·삭제)
- 기준정보 7건: 검사원 403, 금형 교체 → 태블릿 스캔에 반영·중복 409·런 종료, CTQ 검증, 임계값 재정의 우선·범위·삭제, 불량코드 승격(개정판·태블릿 반영·은퇴), 사용자(관리자만·첫 PIN·역할 변경 시 세션 종료·자기 권한 보호), 수신 그룹
- QR 라벨 5건: 별도 디코더로 형식 정보(BCH)·Reed–Solomon·내용 확인 (버전 1~7, 다중 블록)

## 8. 다음 단계

- SPC 엔진·알람은 완료 → [05-spc-engine-alarms.md](05-spc-engine-alarms.md)
- 웹 화면은 완료 → [06-web-screens.md](06-web-screens.md). 웹은 서버 내 이벤트(`LiveUpdates`)로 실시간 갱신, MAUI용 SignalR 허브는 남음
- MES 중량·SIS 실적 적재기 (원천 테이블 정의서 확보 후)
- MAUI 앱에 API 클라이언트·오프라인 큐(SQLite) 연결