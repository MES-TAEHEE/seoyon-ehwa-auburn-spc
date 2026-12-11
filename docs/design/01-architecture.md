# 01. 시스템 아키텍처 (초안)

- 근거: 「SEau 사출라인 실시간 SPC 시스템 요구사항 정의서 (초안)」 2026-12-04
- 결정 사항: DB = **MS SQL Server**, 클라이언트 = **.NET MAUI Blazor Hybrid** (XAML 대신 Blazor로 UI 작성), PC·TV = **Blazor Web**
- 요구사항 정의서 8장 #2(DB 종류)는 이 결정으로 MS SQL Server로 정리됩니다.

## 1. 접근 채널

| 채널 | 기기 | 실행 형태 | 주 사용자 | 지문 인증 |
| --- | --- | --- | --- | --- |
| 현장 입력 | Android 태블릿 | MAUI Blazor Hybrid 앱 | 검사원 | O (USB/BT 스캐너) |
| 현장 입력 | Android 산업용 PDA | MAUI Blazor Hybrid 앱 (같은 APK, 화면 폭에 따라 레이아웃 전환) | 검사원 | O |
| 사무실 조회 | PC 브라우저 | Blazor Web (Interactive Server) | 관리자·조회 37명 | X (ID/PW) |
| 상시 표출 | 사무실 TV + 거치 PC | Blazor Web 키오스크 모드 | - | X (기기 계정) |

웹 브라우저는 USB 지문 스캐너에 직접 접근할 수 없습니다(벤더 로컬 에이전트 설치가 필요). 그래서 지문 인증은 MAUI 앱에서만 지원하고, 웹은 ID/PW(추후 사내 계정 연동)로 로그인합니다.

## 2. 구성도

```mermaid
flowchart LR
  subgraph Floor[현장 S1·S2]
    TAB[Android 태블릿<br/>MAUI Blazor Hybrid]
    PDA[Android PDA<br/>MAUI Blazor Hybrid]
    FP1[USB 지문 스캐너] --- TAB
    FP2[BT 지문 스캐너] -. BLE .- PDA
  end
  subgraph Server[사내 서버]
    WEB[SEau.Spc.Web<br/>Blazor Web + REST API + SignalR]
    WRK[백그라운드 작업<br/>MES 폴링 · SIS 폴링 · 알람]
    DB[(SQL Server<br/>SEauSpc)]
  end
  subgraph Office[사무실]
    PC[PC 브라우저]
    TV[TV 키오스크]
  end
  MES[(MES DB)] --> WRK
  SIS[(SIS DB)] --> WRK
  TAB -- HTTPS / 오프라인 큐 --> WEB
  PDA -- HTTPS / 오프라인 큐 --> WEB
  WEB <--> DB
  WRK <--> DB
  WEB -- SignalR --> PC
  WEB -- SignalR --> TV
  WRK -- SMTP --> M365[M365 메일]
  WRK -- Webhook --> TEAMS[Teams Workflows]
```

## 3. 솔루션 구조

```
SEau.Spc.sln
├─ src/
│  ├─ SEau.Spc                 MAUI Blazor Hybrid 앱 (Android, Windows)
│  │   └─ Platforms/Android/   USB·BT 지문, 카메라 QR, PDA 스캐너 등 기기 연동 구현
│  ├─ SEau.Spc.Shared          Razor 클래스 라이브러리 — 화면(페이지·컴포넌트)·레이아웃·테마 공용
│  ├─ SEau.Spc.Web             Blazor Web 호스트 — PC/TV 화면, REST API, SignalR, 백그라운드 작업
│  ├─ SEau.Spc.Biometrics      지문 리더·매처 추상화, 인증 흐름, 템플릿 캐시 (플랫폼 무관)
│  ├─ SEau.Spc.Contracts       API DTO·오류 코드 — 앱·웹 공용
│  ├─ SEau.Spc.Engine          (예정) SPC 계산 엔진 — Xbar-R, I-MR, Cp/Cpk, 판정 룰
│  └─ SEau.Spc.Infrastructure  업무 서비스 + DB 접근 (Dapper), 이후 MES·SIS 연동
├─ tests/                      xUnit 테스트
├─ database/                   DDL 스크립트 (DB 설계의 원본)
└─ docs/design/                설계 문서
```

원칙:
- **화면은 한 번만 만든다.** 페이지는 모두 `SEau.Spc.Shared`에 두고, 앱과 웹이 같이 씁니다. 기기 기능(지문, QR, 오프라인)은 인터페이스로 받고 호스트별로 구현을 등록합니다.
- **MAUI 앱은 DB에 직접 붙지 않는다.** 모든 데이터는 서버 REST API를 거칩니다. 오프라인 시 앱 내부 큐(SQLite)에 쌓았다가 재전송합니다.
- **DB 스키마는 SQL 스크립트가 원본.** 데이터 접근은 Dapper로 SQL을 직접 씁니다(트리거·temporal·필터 인덱스가 많아 ORM 매핑보다 단순하고, DBA가 쿼리를 그대로 검토 가능). API 설계는 [04-api.md](04-api.md), SPC 엔진·알람은 [05-spc-engine-alarms.md](05-spc-engine-alarms.md), 웹 화면은 [06-web-screens.md](06-web-screens.md).

## 4. UI 방침

- 컴포넌트 라이브러리: **MudBlazor** (Material 디자인, MIT 라이선스). 앱·웹 공통 테마 1벌.
- 태블릿·PDA: 터치 우선 — 버튼 최소 높이 56px, 드롭다운 대신 큰 버튼, 한 화면 한 작업.
- TV: 다크 테마 + 큰 글씨, 신호등 색은 아이콘·텍스트 병기(색약 대비).
- 관리도·파레토: SPC 전용 표기(UCL/LCL/USL/LSL, 룰 위반 마커)가 필요하므로 SVG 기반 자체 컴포넌트로 작성.
- 언어: 영어 기본, 한국어 전환 (.resx 리소스).

## 5. 데이터베이스 스키마 구분

| 스키마 | 용도 | 예 |
| --- | --- | --- |
| `mst` | 기준정보 (품질팀 관리, 시스템 버전 관리 테이블로 변경 이력 보존) | 공장, 라인, 설비, 품번 매핑, CTQ, 부적합코드 |
| `sec` | 사용자·권한·기기·생체정보·인증 이력 | 사용자, 역할, 기기, 지문 템플릿, 인증 이벤트 |
| `spc` | 측정·불량 트랜잭션, 관리한계, 계산 결과 | 측정 부분군, 측정값, 불량 기록 |
| `alm` | 알람 룰·발생·발송 이력 | 알람, 발송 로그 |
| `ifc` | 외부 연동 적재·폴링 상태 | MES 중량 원본, SIS 생산실적, 폴링 워터마크 |

모든 시각은 UTC(`datetime2(3)` / `datetimeoffset(3)`)로 저장하고, 교대·일자 계산은 `mst.Plant.TimeZoneId`(오번: Central Time)로 변환합니다. 타 공장·법인 확산을 위해 모든 업무 테이블은 `PlantCode`를 가집니다. 테이블 단위 설계는 [03-database.md](03-database.md)에 있습니다.

## 6. 개발 환경 (현재 PC 확인 결과)

| 항목 | 상태 |
| --- | --- |
| .NET SDK | 9.0.305 |
| MAUI 워크로드 | android, maui-windows 설치됨 |
| Android SDK | 설치됨 (Visual Studio 경로) |
| SQL Server | 2022 Developer Edition (16.0), 서버 정렬 Korean_Wansung_CI_AS |

**주의:** SQL Server Developer Edition은 개발·테스트 전용 라이선스입니다. 운영 서버는 Standard 이상(또는 기존 사내 SQL Server 라이선스)으로 준비해야 합니다.
