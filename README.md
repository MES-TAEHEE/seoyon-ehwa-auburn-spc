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
| `src/SEau.Spc.Demo` | 브라우저만으로 도는 데모 사이트 (GitHub Pages, 아래 참고) |
| `database` | SQL Server 스키마 스크립트(번호 순서대로 실행), `dev/` 는 개발용 샘플 |
| `tests` | Engine · Biometrics 단위 테스트, API 통합 테스트(실제 SQL Server 사용) |

## 개발 환경 구조

개발자는 모두 **공용 개발 DB 하나**(`SEauSpc_Dev`)를 같이 씁니다.

| 무엇 | 어디에 | 누가 관리 |
|---|---|---|
| 로그인 계정·PIN | 공용 DB (`sec.AppUser`, `sec.UserCredential`, PIN 은 해시만 저장) | 관리자가 **Users & devices** 화면에서 만들고, 초기 PIN 은 본인에게 따로 전달 |
| DB 접속 정보 | 각자 `appsettings.Development.json` (깃에 안 올림) | 본인 |
| 로그인 토큰 서명 키 | 각자 `appsettings.Development.json` (PC 마다 무작위) | 설정 스크립트가 자동 생성 |
| 지문 템플릿 키 | 각자 `appsettings.Development.json` | 관리자가 **모두에게 같은 값**을 따로 전달 (DB·깃에 두지 않음) |

계정·PIN 은 설정 파일에 넣지 않습니다. 첫 로그인 때 받은 초기 PIN 을 새 PIN 으로 바꾸게 됩니다.

## 처음 받아서 실행하기 (Windows, 개발자)

### 1. 필요한 것

- .NET 9 SDK
- 공용 개발 DB 접속 권한 (Windows 인증 또는 SQL 계정) — 관리자에게 요청
- 관리자에게 받을 것: **DB 서버 이름**, **지문 템플릿 키**, **내 사번과 초기 PIN**
- 태블릿 앱을 빌드할 때만: Visual Studio 2022 + .NET MAUI 워크로드, Android SDK

### 2. 개발 설정 파일 만들기

```powershell
.\tools\New-DevSettings.ps1 -Server <DB서버이름>
```

- DB 연결을 확인하고, 지문 템플릿 키를 입력창에서 받아 `src/SEau.Spc.Web/appsettings.Development.json` 을 만듭니다.
- SQL 계정으로 접속하면 `-SqlUser <계정>` 을 붙입니다 (비밀번호는 입력창에서).
- 이 파일은 **깃에 올리지 않습니다** (`.gitignore`). 각자 PC 에만 둡니다.

### 3. 웹 실행

```powershell
dotnet run --project src\SEau.Spc.Web --launch-profile http
```

브라우저에서 http://localhost:5175 를 열고 받은 사번·초기 PIN 으로 로그인한 뒤 새 PIN 을 정합니다.

### 4. 테스트

```powershell
dotnet test src\SEau.Spc.sln
```

API 통합 테스트는 실행할 때마다 `SEauSpc_ApiTest_<PC이름>` DB 를 새로 만들고 지웁니다 (공용 DB 는 건드리지 않음). 로컬 SQL Server 가 아니면 환경 변수 `SPC_TEST_SQL` 에 서버 이름을 넣습니다 (DB 생성 권한 필요).

## 공용 개발 DB 준비 (관리자, 처음 한 번)

1. **DB 만들기** — 스키마 + 개발 샘플(공장·호기·품목·데모 사용자)

   ```powershell
   .\database\deploy.ps1 -Server <DB서버이름> -IncludeDevSeed
   ```

   SQL 계정이면 `-SqlUser <계정>` 을 붙입니다. 이후 스키마 변경도 같은 명령으로 반영합니다.

2. **지문 템플릿 키 정하기** — 아래 명령으로 만든 값을 안전하게 보관하고 개발자에게만 전달합니다. 바꾸면 이미 등록된 지문을 읽을 수 없습니다.

   ```powershell
   [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
   ```

3. **내 설정 파일 만들기** — 위 2단계와 같고, 데모 공장을 돌릴 PC 라면 `-Demo` 를 붙입니다.

4. **첫 관리자 PIN 넣기** — 빈 DB 에는 로그인할 관리자가 없으므로 한 번만 명령줄로 넣습니다. PIN 은 화면에서 입력받아 해시로만 저장되고, 파일·명령 기록에 남지 않습니다.

   ```powershell
   dotnet run --project src\SEau.Spc.Web -- set-pin 9001
   ```

   PIN 을 잊었거나 잠겼을 때도 같은 명령으로 다시 정합니다.

5. **직원 계정 만들기** — 웹에 로그인해 **Users & devices** 화면에서 사번·이름·역할을 넣고 초기 PIN 을 정한 뒤, 본인에게 따로 전달합니다.

### 데모 공장

`Demo:Enabled = true` 인 PC 에서 웹을 실행하면 데모 공장이 60일치 데이터를 채우고 15초마다 새 검사를 넣습니다 (처음 실행 때 몇 분 걸릴 수 있음).
여러 PC 에서 켜 두어도 DB 잠금으로 **한 곳에서만** 돌고, 나머지는 대기하다가 그 PC 가 꺼지면 이어받습니다.

## 브라우저 데모 사이트 (GitHub Pages)

설치·DB 없이 주소만으로 화면을 둘러볼 수 있는 데모입니다 (`src/SEau.Spc.Demo`, Blazor WebAssembly).

**주소: https://mes-taehee.github.io/seoyon-ehwa-auburn-spc/** — `main` 에 push 하면 `.github/workflows/demo-pages.yml` 이 자동으로 다시 올립니다 (Actions 탭에서 수동 실행도 가능).

- 모든 데이터는 **보는 사람의 브라우저 안**에서 만들어집니다. 서버·DB 에 접속하지 않고, 새로고침하면 처음 상태로 돌아갑니다.
- 데모 계정: `9001` 품질 관리자, `1001` 검사원 · PIN `2468` (화면 왼쪽 아래 안내 상자에도 표시). 실제 계정과 무관한 가짜 직원입니다.
- 동작: 공용 개발 DB 에서 뽑은 60일치 스냅샷(`wwwroot/data/snapshot.json`)을 7일 단위로 옮겨 "오늘"에 맞추고, 남는 며칠은 서버 데모 공장과 같은 공정 모델(`DemoPlantModel.cs`)로 이어서 만든 뒤 15초마다 새 검사를 넣습니다. 알람 평가·확인·종결도 서버와 같은 규칙입니다.
- 업무 로직은 `Infrastructure` 의 SQL 을 메모리 LINQ 로 옮긴 것(`src/SEau.Spc.Demo/Services`)이라, 서버 로직을 바꾸면 여기도 같이 맞춰야 합니다.

| 할 일 | 명령 |
|---|---|
| 로컬 실행 | `dotnet run --project src\SEau.Spc.Demo -c Release` |
| 스냅샷 새로 뽑기 (데모 공장이 도는 개발 DB 필요) | `.\tools\Export-DemoSnapshot.ps1` |
| Pages 용 정적 파일 만들기 | `.\tools\Publish-Demo.ps1 -BasePath /저장소이름/` → `artifacts\demo-site` |

스냅샷이 오래되어도 화면은 항상 "지금"까지 이어지지만, 7일 단위 이동 뒤 남는 구간을 처음 열 때 만들므로 몇 주에 한 번 새로 뽑아 두면 첫 화면이 빨라집니다.
시험용으로 주소에 `?fastforward=6.9` 를 붙이면 스냅샷이 6.9일 지난 상황(이어 채우기 최대)을 재현합니다.

## 작업 규칙

- `main` 에 직접 올리지 말고 브랜치를 만들어 Pull Request 로 합칩니다.
- PR 전에 `dotnet build` 와 `dotnet test` 가 통과해야 합니다.
- DB 변경은 `database/` 에 다음 번호의 스크립트로 추가하고, 다시 실행해도 안전하게(idempotent) 작성합니다.
- 비밀 값(운영 연결 문자열, 서명 키, SMTP 비밀번호, Teams 웹훅 주소)은 코드나 설정 파일에 넣지 않습니다. 운영은 환경 변수나 비밀 저장소를 씁니다 ([docs/design/04-api.md](docs/design/04-api.md) 설정 키 참고).
- 데이터는 지우지 않습니다. 무효·비활성 처리와 temporal 이력으로 남깁니다.
