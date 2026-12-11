# Seoyon E-hwa Auburn — 사출 SPC 시스템

S1 · S2 사출 라인의 검사 입력, 관리도·공정능력 판정, 알람(Teams·메일), 일·월 보고를 하나로 묶은 SPC(Statistical Process Control) 시스템입니다.

- 전체 설명: [docs/SPC-시스템-설명자료.pptx](docs/SPC-시스템-설명자료.pptx) (발표자 노트에 상세 설명)
- 설계 문서: [docs/design](docs/design)

## 구성

| 폴더 | 내용 |
|---|---|
| `src/SEau.Spc.Web` | Blazor Web(Interactive Server) + REST API + 백그라운드 작업(알람 발송, 데모 공장) |
| `src/SEau.Spc.Shared` | 웹과 태블릿 앱이 함께 쓰는 화면(Razor), 테마, 컴포넌트 |
| `src/SEau.Spc` | 태블릿·PDA용 .NET MAUI Blazor Hybrid 앱 |
| `src/SEau.Spc.Engine` | SPC 계산 엔진 (관리도 상수, 관리한계, 판정 룰, Cp/Cpk) |
| `src/SEau.Spc.Infrastructure` | Dapper + SQL Server 데이터 접근, 인증, 알람, 데모 공장 |
| `src/SEau.Spc.Contracts` | API DTO |
| `src/SEau.Spc.Biometrics` | 지문 스캐너 연동 |
| `database` | SQL Server 스키마 스크립트(번호 순서대로 실행), `dev/` 는 개발용 샘플 |
| `tests` | Engine · Biometrics 단위 테스트, API 통합 테스트(실제 SQL Server 사용) |

## 처음 받아서 실행하기 (Windows)

### 1. 필요한 것

- .NET 9 SDK
- SQL Server (Developer / Express / LocalDB 중 하나, Windows 인증)
- 태블릿 앱을 빌드할 때만: Visual Studio 2022 + .NET MAUI 워크로드, Android SDK

### 2. 개발 DB 만들기

```powershell
.\database\deploy.ps1 -IncludeDevSeed
```

기본값은 `localhost` 의 `SEauSpc_Dev` 입니다. 다른 서버면 `-Server "localhost\SQLEXPRESS"` 처럼 지정합니다.

### 3. 개발 설정 파일 만들기

```powershell
.\tools\New-DevSettings.ps1
```

`src/SEau.Spc.Web/appsettings.Development.json` 을 만들고, 서명 키·지문 템플릿 키를 무작위로 넣고, 데모 사용자 PIN 을 정해 화면에 보여 줍니다.

- 이 파일은 **깃에 올리지 않습니다** (`.gitignore`). 각자 PC 에만 둡니다.
- 데모 사용자: `1001`·`1002` 검사원, `9001` QA 관리자
- 2단계에서 SQL 서버를 바꿨다면 `-Server` 도 같이 줍니다.

### 4. 웹 실행

```powershell
dotnet run --project src\SEau.Spc.Web --launch-profile http
```

브라우저에서 http://localhost:5175 를 열고 위 PIN 으로 로그인합니다.
`Demo:Enabled = true` 이면 데모 공장이 60일치 데이터를 채우고 15초마다 새 검사를 넣습니다 (처음 실행 때 몇 분 걸릴 수 있음).

### 5. 테스트

```powershell
dotnet test src\SEau.Spc.sln
```

API 통합 테스트는 실행할 때마다 `SEauSpc_ApiTest` DB 를 새로 만듭니다. 로컬 SQL Server 가 아니면 환경 변수 `SPC_TEST_SQL` 에 서버 이름을 넣습니다.

## 작업 규칙

- `main` 에 직접 올리지 말고 브랜치를 만들어 Pull Request 로 합칩니다.
- PR 전에 `dotnet build` 와 `dotnet test` 가 통과해야 합니다.
- DB 변경은 `database/` 에 다음 번호의 스크립트로 추가하고, 다시 실행해도 안전하게(idempotent) 작성합니다.
- 비밀 값(운영 연결 문자열, 서명 키, SMTP 비밀번호, Teams 웹훅 주소)은 코드나 설정 파일에 넣지 않습니다. 운영은 환경 변수나 비밀 저장소를 씁니다 ([docs/design/04-api.md](docs/design/04-api.md) 설정 키 참고).
- 데이터는 지우지 않습니다. 무효·비활성 처리와 temporal 이력으로 남깁니다.
