# 03. 데이터베이스 설계

SQL Server 2022 기준 SPC 데이터베이스 설계입니다. 스크립트(`database/*.sql`)가 원본이고, 이 문서는 구조와 설계 이유를 설명합니다.

## 1. 설계 원칙

| 원칙 | 적용 |
|---|---|
| 표준 계층 (NFR-07) | 법인(`Plant.CorpCode`) > 공장(`PlantCode`) > 라인 > 설비 > 품번 > CTQ. 모든 업무 테이블에 `PlantCode`가 있어 다른 공장에도 스키마 변경 없이 적용 |
| 외부 원천 참조 (IF-01) | 설비·품번은 SIS/MES가 원천. SPC 테이블에는 `ExternalCode`로 매칭하고 SPC 전용 속성만 둠 |
| 시각 | 저장은 모두 UTC. 생산일자(`ProductionDate`)와 교대는 공장 현지 시각(America/Chicago) 기준으로 앱이 계산해 저장 |
| 감사 증적 (FR-AU-02·03) | 기준정보·측정·불량·알람은 temporal 테이블로 변경 전 값을 자동 보존. 측정·검사·불량·알람은 물리 삭제 금지(트리거) |
| 오프라인 (FR-TB-09) | 기기가 만든 `ClientGuid`에 UNIQUE 제약 → 재전송해도 중복 저장 없음 |
| 규격 스냅샷 | 측정값에 저장 시점 LSL/USL을 함께 저장 → 컨트롤플랜이 바뀌어도 과거 판정이 변하지 않음 |
| 미확정 사항 흡수 | 부분군 크기, 캐비티 관리, 품번 식별 원천 같은 8장 미확정 항목은 컬럼·코드값으로 받을 수 있게 해 결정이 늦어도 스키마를 다시 만들지 않음 |

## 2. 스키마와 스크립트

| 스크립트 | 스키마 | 내용 |
|---|---|---|
| 000 | — | DB 생성, RCSI·스냅샷 격리 |
| 001 | 전체 | 스키마 5개, `mst.Plant` |
| 010–013 | sec | 사용자·역할·자격증명·기기, 생체 동의·템플릿, 로그인 세션·인증 이벤트 ([02-fingerprint.md](02-fingerprint.md)), 기기 인증 키 해시 |
| 020 | mst | 라인, 설비(QR), 교대 |
| 021 | mst | 품번, 설비별 생산 품번(`MachinePartRun`), CTQ 컨트롤플랜 |
| 022 | mst | 부적합 코드표·개정, 임계값(범위별 우선순위) |
| 030 | spc | 검사·측정값·불량·사진, 감사 트리거 |
| 031 | spc | 관리한계(버전), 생산실적, 4M 이벤트 |
| 032 | spc | 분석 뷰(부분군·불량·불량률·AA 사유), 현재 관리한계 함수 |
| 040 | alm | 알람 룰·알람·메모·수신자 그룹·라우팅·발송 아웃박스 |
| 050 | ifc | 연동 상태, MES 중량·SIS 실적 원본, 코드 매핑, 알람 이벤트 아웃박스 |
| dev/900 | — | 개발용 샘플(설비 6, 품번 3, CTQ 4, 샘플 코드 5, 데모 사용자 3). 운영 배포 제외 |

## 3. 핵심 관계

```mermaid
erDiagram
    Plant ||--o{ Line : has
    Line ||--o{ Machine : has
    Plant ||--o{ Part : has
    Part ||--o{ Ctq : "control plan"
    Machine ||--o{ MachinePartRun : runs
    Part ||--o{ MachinePartRun : "produced in"

    Machine ||--o{ Inspection : "QR scan"
    Part ||--o{ Inspection : ""
    AppUser ||--o{ Inspection : inspector
    LoginSession ||--o{ Inspection : "signed in by"
    Inspection ||--o{ Measurement : "subgroup values"
    Ctq ||--o{ Measurement : ""
    Inspection ||--o{ DefectEntry : ""
    DefectCode ||--o{ DefectEntry : ""
    Inspection ||--o{ Attachment : photos

    Ctq ||--o{ ControlLimit : "versions per stream"
    Machine ||--o{ ProductionOutput : "SIS output"
    Machine ||--o{ Event4M : markers

    AlarmRule ||--o{ Alarm : ""
    Alarm ||--o{ AlarmNote : ""
    Alarm ||--o{ Notification : "email / Teams"
    RecipientGroup ||--o{ AlarmRouting : ""
    RecipientGroup ||--o{ RecipientGroupMember : ""
```

## 4. 주요 테이블 설명

### 4.1 기준정보 (mst)

| 테이블 | 핵심 | 요구사항 |
|---|---|---|
| `Line`, `Machine` | 설비 `QrCode` UNIQUE → 태블릿 QR 1회로 설비 식별. `IsSpcTarget`으로 1차 대상 설비 구분 | FR-MD-01, FR-TB-02 |
| `Shift` | 주간 07–19, 야간 19–07 가정값. `EndsNextDay`로 자정 넘김 처리 | FR-MD-07 |
| `Part` | `IsSpcTarget`으로 1차 CTQ 대상 품번 구분 | 8장 #5 |
| `MachinePartRun` | 설비별 생산 품번 이력. `EndedAt IS NULL`이 현재. 원천 `MES`/`MANUAL` 둘 다 수용. 패밀리 금형은 동시에 여러 품번 가능 | FR-MD-02, 8장 #6 |
| `Ctq` | 규격(LSL/USL/목표, 편측 허용), 부분군 크기 n, 관리도 종류, 검사주기, 데이터 원천(TABLET/MES/BOTH), 캐비티별 관리 여부 | FR-MD-03, 8장 #4·#7 |
| `DefectCode`, `DefectCodeRevision` | 버튼 순서·국영문 명칭. `RequiresReason`(AA) → 사유 필수. 승격 코드는 원 사유와 개정 번호 보존 | FR-MD-04·05 |
| `Threshold` | Cpk 목표·경계, 불량률 목표, 급증 기준, TV 순환 주기. 공장 < 라인 < 설비 < 품번 순으로 구체적인 값 우선(`mst.fnThreshold`) | FR-MD-06 |

CTQ 제약: `I_MR`은 n=1, `XBAR_R`/`XBAR_S`는 n≥2만 허용합니다. MES 자주검사가 1회 1개만 측정하면 중량 CTQ는 I-MR로 등록하면 됩니다.

### 4.2 측정·불량 (spc)

**관리도 스트림** = 품번 × CTQ × 설비 × (캐비티). 검사 1회에서 같은 CTQ로 측정한 값들이 부분군 1개가 됩니다.

| 테이블 | 핵심 |
|---|---|
| `Inspection` | 검사 1회. 원천(TABLET/MES/WEB), 생산 구분(양산·초품·종품·금형교체·테스트), 검사원·로그인 세션·기기. MES 행은 `SourceKey` UNIQUE로 중복 적재 차단 |
| `Measurement` | 측정값 + 규격 스냅샷. `IsOutOfSpec`은 계산 컬럼. 규격 이탈 재확인 여부(`OutOfSpecConfirmed`) 저장 |
| `DefectEntry` | 유형별 수량, 캐비티, AA 사유. 취소는 삭제 대신 수량 0 + 사유 |
| `Attachment` | 사진 파일은 사내 스토리지에 두고 경로·크기·SHA-256만 저장. 보존기간이 지나면 파일만 지우고 `PurgedAt` 기록 |
| `ControlLimit` | 스트림별 버전. AUTO(엔진 산출, 근거 구간·부분군 수 필수) / MANUAL. DRAFT → APPROVED(승인자 필수) → RETIRED. 설비·캐비티 전용 한계가 공통 한계보다 우선 |
| `ProductionOutput` | 불량률 분모. SIS 적재, 수동 보정은 사유 필수 |
| `Event4M` | 금형 교체 등 관리도 마커 |

**분석 뷰**

| 뷰 | 용도 | 비고 |
|---|---|---|
| `vSubgroup` | Xbar-R/S, I-MR, Cp/Cpk | 양산·유효 검사만. I-MR의 MR은 조회 시 `LAG`로 계산 |
| `vDefectDaily` | 파레토, 다차원 드릴다운 | 생산 구분·검사원 컬럼 포함 |
| `vDefectRateDaily` | 불량률, 실적 누락 표시 | 실적 없는 불량도 남겨 `IsOutputMissing` 으로 표시 |
| `vOtherReason` | AA 사유 집계 → 코드 승격 근거 | 대소문자·앞뒤 공백 무시하고 묶음 |

### 4.3 알람 (alm)

1. 저장 후 엔진이 룰을 평가해 `Alarm` 1건을 만듭니다. `DedupeKey`가 같으면 다시 만들지 않습니다.
2. 같은 트랜잭션에서 라우팅(룰·최소 심각도·라인 → 수신자 그룹 × 채널)에 따라 `Notification`을 PENDING으로 넣습니다.
3. 발송 워커가 메일(SMTP)·Teams(웹훅)로 보내고 SENT/FAILED(재시도)/DEAD를 기록합니다.
4. 관리자가 확인(ACK)·종결(CLOSED)하고 메모를 남깁니다. 상태 변화는 temporal 이력, 메모는 추가 전용입니다.

룰 7종: 관리한계 이탈, 규격 이탈, 런·트렌드(기본 꺼짐), 불량 급증, Cpk 미달, 불량률 초과, 연동 장애. Teams 웹훅 URL은 DB에 넣지 않고 서버 비밀 설정의 키 이름만 저장합니다.

### 4.4 연동 (ifc)

원천 테이블 구조가 아직 정해지지 않아, 원본 행을 그대로 받는 Raw 테이블과 워터마크(`SyncState`)로 설계했습니다. 적재기는 원천을 폴링해 Raw에 넣고, 설비·품번 `ExternalCode`로 매칭해 `spc`에 적재합니다. 매칭에 실패한 행은 REJECTED와 사유로 남겨 관리 화면에서 확인합니다. `OutboundEvent`는 향후 Case Management가 읽어 갈 알람 이벤트 아웃박스입니다(FR-AL-06).

## 5. 감사 규칙과 오류 번호

앱은 아래 오류 번호를 받아 사용자 메시지로 바꿉니다.

| 번호 | 대상 | 규칙 |
|---|---|---|
| 50001 | `sec.AuthEvent` | 추가 전용 |
| 50010 / 50013 / 50016 | 검사 / 측정 / 불량 | 삭제 금지 (검사는 무효 처리, 불량은 수량 0) |
| 50011 / 50014 / 50018 | 검사 / 측정 / 불량 | 수정 시 `UpdatedAt`·`UpdatedBy`·`ChangeReason` 필수 |
| 50012 | 검사 | 무효 처리한 검사는 되살릴 수 없음 |
| 50015 | 측정 | 검사·CTQ·규격 스냅샷 변경 불가 |
| 50017 | 불량 | AA 등 사유 필수 코드는 3자 이상 사유 필요 |
| 50020 / 50021 | 알람 / 알람 메모 | 삭제 금지 / 추가 전용 |

temporal 테이블에는 INSTEAD OF 트리거를 쓸 수 없어, AFTER 트리거에서 `THROW`로 롤백합니다.

## 6. 배포와 검증

```powershell
cd database
.\deploy.ps1 -IncludeDevSeed          # 개발 DB + 샘플
.\tests\constraint-tests.ps1          # 제약·트리거·뷰 검증 23건 (모두 롤백)
```

운영 배포는 `-IncludeDevSeed` 없이 실행합니다. 모든 스크립트는 다시 실행해도 안전합니다.

## 7. 미확정 사항이 정해지면 바꿀 곳

| 8장 # | 결정 | 바꿀 곳 |
|---|---|---|
| 1 | 대상 설비 목록 | `mst.Machine` 적재 (SIS 설비 코드 → `ExternalCode`) |
| 3 | 사진 1차 포함·보존기간 | `spc.Attachment` 사용 여부, 정리 작업 주기 |
| 4 | 부분군 크기 n | `mst.Ctq.SubgroupSize`·`ChartType` 값만 입력 |
| 5 | 1차 대상 품번·CTQ 규격 | `mst.Part.IsSpcTarget`, `mst.Ctq` 엑셀 적재 |
| 6 | 생산 품번 원천 | `mst.MachinePartRun.Source` = MES 적재기 추가 |
| 7 | 캐비티별 관리 | `mst.Ctq.PerCavity`, 측정 `CavityNo` |
| 11 | 보존 기간 | 아카이브 작업 (temporal `HISTORY_RETENTION_PERIOD` 검토) |
| — | 교대 시각 | `mst.Shift` (현재 07–19 / 19–07 가정값) |
| — | 부적합 코드 A~Z 명칭 | 코드표 Rev.02 적재 (현재 AA만 시드) |
