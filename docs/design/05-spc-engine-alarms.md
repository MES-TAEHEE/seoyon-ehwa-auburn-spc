# 05. SPC 엔진·알람 설계

관련 요구사항: FR-SPC-01~05, FR-AL-01~06. API 목록은 [04-api.md](04-api.md), 테이블은 [03-database.md](03-database.md)에 있습니다.

## 1. 구성

| 위치 | 역할 |
|---|---|
| `src/SEau.Spc.Engine` | 순수 계산 라이브러리 (DB·네트워크 없음). 관리도 상수, 관리한계, 판정 룰, 공정능력 |
| `Infrastructure/SpcData.cs` | 관리도 스트림 읽기 (양산·유효 검사만), 현재 관리한계, 임계값 |
| `Infrastructure/SpcService.cs` | 관리한계 초안·승인, 관리도 데이터, 공정능력 |
| `Infrastructure/AlarmService.cs` | 알람 평가·생성(발송 대기열 포함)·조회·확인·종결 |
| `Infrastructure/NotificationDispatcher.cs` | 발송 대기열 처리, SMTP 메일, Teams 웹훅 |
| `Web/Services/AlarmWorkers.cs` | 백그라운드: 발송(15초), 일 단위 평가(10분) |

## 2. 관리도 스트림

- 스트림 = **CTQ × 설비 × (캐비티)**. CTQ가 품번에 속하므로 품번은 따로 두지 않습니다.
- 부분군 = 검사 1건의 같은 CTQ·캐비티 측정값 묶음입니다.
- 포함 대상: 생산 구분이 양산(`IsMass`)이고 무효 처리되지 않은 검사만 씁니다. 초품·종품·금형교체·시험 사출은 관리도와 관리한계 산출에서 빠집니다.

## 3. 엔진

### 3.1 관리도와 상수

| 관리도 | 조건 | 산포 | 상수 |
|---|---|---|---|
| Xbar-R | n = 2~25 | 범위 R | A2 = 3/(d2·√n), D3·D4 = 1 ∓ 3·d3/d2 |
| Xbar-S | n = 2~25 | 표준편차 S | A3 = 3/(c4·√n), B3·B4 = 1 ∓ 3·√(1−c4²)/c4 |
| I-MR | n = 1 | 이동범위 MR(2) | 2.66 = 3/d2(2), D4(2) = 3.267 |

- d2·d3는 소수 4자리 표를 쓰고, c4는 감마 함수로 직접 계산합니다.
- 산포 관리하한이 음수이면 0으로 둡니다.
- 군내 표준편차 σ = R̄/d2 (Xbar-R), S̄/c4 (Xbar-S), MR̄/1.128 (I-MR)입니다.

### 3.2 판정 룰

| 룰 | 기본 | 내용 |
|---|---|---|
| BeyondLimits | 항상 | X̄(또는 I)가 UCL/LCL 밖 |
| DispersionBeyondLimits | 항상 | R·S·MR이 산포 UCL 밖 |
| RunSameSide | 선택 | 8점 연속 중심선 한쪽 |
| Trend | 선택 | 6점 연속 상승 또는 하강 |
| TwoOfThreeBeyond2Sigma | 선택 | 3점 중 2점이 같은 쪽 2σ 밖 |
| FourOfFiveBeyond1Sigma | 선택 | 5점 중 4점이 같은 쪽 1σ 밖 |

선택 룰은 알람 룰 `RUN_RULE`이 켜져 있을 때만 판정합니다. 초기값은 꺼짐입니다(FR-SPC-02 선택 적용).

### 3.3 공정능력

- Cp, Cpk는 군내 σ로 계산합니다. 승인된 관리한계가 있으면 그 σ를 쓰고(`CONTROL_LIMIT`), 없으면 기간 데이터로 추정합니다(`ESTIMATED`).
- Pp, Ppk는 전체 표준편차로 계산합니다.
- 한쪽 규격만 있으면 Cp·Pp는 비우고, Cpk·Ppk는 있는 쪽으로만 계산합니다.
- 신호등 기준:
  - GOOD: Cpk ≥ `CPK_WARN`
  - WARNING: `CPK_TARGET` ≤ Cpk < `CPK_WARN`
  - CRITICAL: Cpk < `CPK_TARGET`
  - UNKNOWN: 데이터 부족
- 히스토그램 구간 수는 √n을 5~20으로 제한해 정합니다.

## 4. 관리한계 수명주기

```
최근 양산 부분군 25개(MIN_SUBGROUPS_LIMIT) ── calculate ──▶ DRAFT ── approve(QA) ──▶ APPROVED ──(새 승인 시)──▶ RETIRED
수기 입력(고객 PPAP 등, 근거 필수) ──────── manual ────▶ DRAFT
```

- 자동 산출에는 크기가 다 찬 부분군만 씁니다. 개수가 모자라면 409를 돌려줍니다.
- 승인하면 같은 스트림(CTQ·설비·캐비티)의 기존 승인값은 `RETIRED`로 바뀌고 `EffectiveTo`가 기록됩니다. 스트림당 현재 승인값은 1개이며, DB 필터 유니크 인덱스로 보장합니다.
- 적용 우선순위: 설비·캐비티 전용 > 설비 전용 > CTQ 공통 (`spc.fnCurrentControlLimit`).
- 관리한계가 없는 스트림도 관리도 데이터는 보여 줍니다. 판정과 관리한계 이탈 알람만 하지 않습니다.

## 5. 알람

### 5.1 평가 시점과 룰

| 룰 | 심각도 | 평가 시점 | 대상 | 중복 방지 키 |
|---|---|---|---|---|
| OUT_OF_SPEC | CRITICAL | 검사 저장 직후 | 모든 생산 구분 (초품 포함) | `OOS:{검사}:{CTQ}` |
| OUT_OF_CONTROL | CRITICAL | 검사 저장 직후 | 양산 + 승인된 관리한계 | `OOC:{검사}:{CTQ}:{캐비티}` |
| RUN_RULE | WARNING (기본 꺼짐) | 검사 저장 직후 | 직전 15개 부분군 창 | `RUN:{검사}:{CTQ}:{캐비티}` |
| DEFECT_SURGE | CRITICAL | 검사 저장 직후 | 같은 설비·유형이 `SURGE_WINDOW_MIN` 안에 `SURGE_COUNT` 이상 | `SURGE:{설비}:{유형}:{창 번호}` |
| CPK_BELOW | WARNING | 10분 주기 (오늘·어제 생산일자) | 그날 부분군 10개 이상 스트림 | `CPK:{일자}:{CTQ}:{설비}` |
| DEFECT_RATE | WARNING | 10분 주기 | 일 불량률 > `DEFECT_RATE_TARGET` | `RATE:{일자}:{설비}:{품번}` |

- **중복 방지**: `(PlantCode, DedupeKey)` 유니크 제약을 둡니다. 같은 검사를 재전송하거나(ClientGuid 멱등) 주기 평가를 반복해도 알람은 1건입니다.
- **임계값 없으면 평가 안 함**: 불량 급증과 불량률은 해당 임계값이 설정되지 않으면 평가하지 않습니다. 초기 데이터에는 이 값들이 없으므로 품질팀 값을 받아 `mst.Threshold`에 넣어야 합니다.
- **알람 평가와 검사 저장은 분리**: 알람 평가가 실패해도 검사 저장은 되돌리지 않습니다. 저장은 이미 커밋되었으므로 오류 로그만 남기고, 응답의 `RaisedAlarms`가 비어 있게 됩니다.

### 5.2 생성 트랜잭션

알람 1건은 한 트랜잭션에서 다음 3가지를 같이 기록합니다.

1. `alm.Alarm` (상태 OPEN, 측정값·한계값·영문 메시지)
2. `alm.Notification`: 라우팅 조건(룰, 최소 심각도, 라인)에 맞는 그룹 × 채널마다 1건
   - **EMAIL**: 그룹 구성원 메일 주소를 `;`로 이어 1건으로 만듭니다(받는 사람은 BCC). 주소가 없으면 만들지 않습니다.
   - **TEAMS**: 그룹의 `TeamsWebhookRef` 키로 1건을 만듭니다.
3. `ifc.OutboundEvent` `alarm.created`: 향후 Case Management 연계용입니다. 확인·종결 때도 `alarm.acknowledged`·`alarm.closed`를 기록합니다.

### 5.3 처리 흐름

```
OPEN ──ack(검사원 이상, 담당자·메모)──▶ ACK ──close(관리자, 조치 내용 필수)──▶ CLOSED
  └────────────────close(관리자)──────────────────────────────────────────────▶ CLOSED (종결자가 확인자로도 기록)
```

- 상태 변경 이력은 temporal 이력 테이블에 남습니다.
- 메모는 추가만 가능합니다(DB 트리거로 수정·삭제 차단).
- 상세 화면에서는 메일 주소를 일부만 보여 줍니다(`q*****@…`).

## 6. 발송

| 항목 | 내용 |
|---|---|
| 꺼내기 | 기한이 된 PENDING·FAILED 건을 `UPDLOCK, READPAST`로 가져와 SENDING으로 바꿉니다. 이때 5분 임대를 겁니다. 서버를 여러 대 두어도 같은 건을 두 번 보내지 않고, 워커가 죽으면 임대가 끝난 뒤 다시 꺼냅니다 |
| 재시도 | 실패하면 FAILED로 두고 1·5·15·60·60분 뒤 다시 보냅니다. 6번째 실패에서 DEAD |
| 미설정 채널 | 그 채널의 대기열은 PENDING으로 남습니다. 나중에 설정하면 밀린 건부터 발송합니다 |
| 메일 | SMTP (사내 릴레이 또는 Exchange Online). 제목 `[SPC CRITICAL] Outside control limits – S2-IM-02 / 품번`, 본문은 메시지·항목·링크 |
| Teams | Teams Workflows 웹훅에 Adaptive Card를 보냅니다. 심각도 색상, 항목 표, "Open alarm" 버튼 |

설정 키는 [04-api.md §6](04-api.md)에 있습니다. 웹훅 URL과 SMTP 비밀번호는 비밀 저장소에 둡니다.

## 7. 검증

```powershell
dotnet test tests\SEau.Spc.Engine.Tests   # 28건: 상수표, 관리한계, 룰, Cp/Cpk, 한쪽 규격, 히스토그램
dotnet test tests\SEau.Spc.Api.Tests      # 19건 중 알람 5건
```

알람 통합 테스트 5건:

1. 부분군이 부족하면 관리한계 산출이 409로 거부됩니다. 관리한계 없이도 관리도 데이터는 나옵니다.
2. 관리한계 이탈 흐름:
   - 25개 부분군으로 초안 → 승인(검사원은 403)
   - 관리한계 이탈 점 → OUT_OF_CONTROL 1건. 재전송해도 추가되지 않음
   - 메일·Teams 대기열과 외부 이벤트 생성
   - 관리도 마지막 점 판정, 공정능력 σ 출처 확인
   - Cpk 목표를 올린 뒤 일 평가를 2번 돌려도 CPK_BELOW는 1건
3. 규격 이탈(초품 포함)과 불량 급증. 급증은 창 안에서 1건만 생성됩니다.
4. 확인·종결·메모 권한과 규칙, temporal 이력, 외부 이벤트 3건
5. 발송: 메일 성공 → SENT, Teams 실패 → FAILED와 재시도 시각 → 기한 전 재시도 없음 → 마지막 실패 → DEAD

## 8. 품질팀 확인 필요

- 런·트렌드 룰 사용 여부와 범위: 기본 꺼짐. 켜면 4개 룰이 모두 적용됩니다.
- `SURGE_COUNT` / `SURGE_WINDOW_MIN` / `DEFECT_RATE_TARGET` 값: 설비·품번별로 다르게 둘 수 있습니다.
- 일 Cpk 판정에 필요한 최소 부분군 수: 가정값 10 (`Alarms:MinSubgroupsForDailyCpk`).
- 알람 수신 그룹 구성원과 Teams 채널, 라인별 라우팅
- 메일 발송 방식(사내 SMTP 릴레이 주소 또는 Exchange Online 발신 계정)
