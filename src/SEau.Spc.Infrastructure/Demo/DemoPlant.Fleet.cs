using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;
using static SEau.Spc.Infrastructure.Demo.DemoPlantModel;

namespace SEau.Spc.Infrastructure.Demo;

/// <summary>
/// 데모 공장의 사람·기기·알람 수신 그룹 (W-11 화면이 실제 운영 중처럼 보이도록).
/// - 사람: 생산 반장(조회), 공장장, 사무실 TV 계정, 퇴사자 1명(비활성), PIN 잠긴 검사원 1명
/// - 기기: 라인별 태블릿 (교대 시작에 검사원이 로그인), 예비 태블릿, 분실 차단 태블릿, PDA, TV 2대
/// - 수신 그룹: 품질팀 + 라인별 생산 반장 + 공장 경영진, 룰·라인별 라우팅
/// 처음 한 번만 넣고(이미 있으면 건드리지 않음) 화면에서 고친 값은 그대로 둔다.
/// </summary>
public sealed partial class DemoPlant
{
    private const string MailDomain = "seau.example.com";

    private sealed record Person(string No, string Name, string? NameKo, string[] Roles, string? Email, bool Active = true, string Lang = "en");

    private static readonly Person[] FleetPeople =
    [
        new("1001", "Kim Minsu", "김민수", [Roles.Inspector], null, Lang: "ko"),
        new("1002", "Jordan Smith", null, [Roles.Inspector], null),
        new("1003", "Brian Miller", null, [Roles.Inspector], null, Active: false),
        new("1004", "Maria Lopez", null, [Roles.Inspector], null, Lang: "es"),
        new("1005", "Tyler Brooks", null, [Roles.Inspector], null),
        new("1006", "Ana Gomez", null, [Roles.Inspector], null, Lang: "es"),
        new("2001", "Daniel Park", "박대니얼", [Roles.QaManager], "daniel.park"),
        new("2002", "Ashley Johnson", null, [Roles.QaManager], "ashley.johnson"),
        new("3001", "Carlos Rivera", null, [Roles.Viewer], "carlos.rivera"),
        new("3002", "Jessica Moore", null, [Roles.Viewer], "jessica.moore"),
        new("3101", "Steven Kang", "강성훈", [Roles.Viewer], "steven.kang", Lang: "ko"),
        new("9001", "Hyunwoo Lee", "이현우", [Roles.QaManager, Roles.SysAdmin], "hyunwoo.lee", Lang: "ko"),
        new("9901", "Quality office TV", null, [Roles.Kiosk], null),
    ];

    private sealed record DeviceDef(string Name, string Type, string Model, string Serial, string App, string? Live, double? SeenDaysAgo = null, string? Blocked = null);

    /// <summary>Live = 이 라인 교대 검사원이 쓰는 기기(LINE:S1) / 상시 켜짐(ALWAYS) / null = 고정 시각</summary>
    private static readonly DeviceDef[] FleetDevices =
    [
        new("S1-TAB-01", DeviceTypes.Tablet, "Samsung Galaxy Tab Active5", "R52X40AB1CK", "1.0.4", "LINE:S1"),
        new("S1-TAB-02", DeviceTypes.Tablet, "Samsung Galaxy Tab Active5", "R52X40AB2FM", "1.0.4", "ALWAYS"),
        new("S2-TAB-01", DeviceTypes.Tablet, "Samsung Galaxy Tab Active5", "R52X40AC0QD", "1.0.4", "LINE:S2"),
        new("S2-TAB-02", DeviceTypes.Tablet, "Samsung Galaxy Tab Active3", "R52R11ZZ7HN", "1.0.2", null, SeenDaysAgo: 2.3),
        new("S1-TAB-03", DeviceTypes.Tablet, "Samsung Galaxy Tab Active5", "R52X40AB9TL", "1.0.3", null, SeenDaysAgo: 13.6,
            Blocked: "Missing after night shift 11/27 — reported by J. Smith. Sessions ended."),
        new("QA-PDA-01", DeviceTypes.Pda, "Zebra TC58", "22301523501234", "1.0.4", "ALWAYS"),
        new("QA-TV-01", DeviceTypes.Tv, "LG 65UR640S (QA office)", "312KCYX4A881", "web", "ALWAYS"),
        new("S2-TV-01", DeviceTypes.Tv, "LG 75UR640S (S2 floor)", "312KCYX4B207", "web", "ALWAYS"),
    ];

    private sealed record GroupDef(string Code, string Name, string? Teams, string[] Members, string[] External, (string Rule, string Severity, string? Line, string Channel)[] Routes);

    private static readonly GroupDef[] FleetGroups =
    [
        new("QA_TEAM", "Quality team", "Teams:QualityChannel", ["2001", "2002", "9001"], [], []),
        new("S1_PROD", "S1 production supervisors", "Teams:S1Floor", ["3001"], ["s1-leaders@" + MailDomain],
            [("OUT_OF_SPEC", "WARNING", "S1", "TEAMS"), ("DEFECT_SURGE", "WARNING", "S1", "TEAMS"), ("OUT_OF_CONTROL", "CRITICAL", "S1", "TEAMS")]),
        new("S2_PROD", "S2 production supervisors", "Teams:S2Floor", ["3002"], ["s2-leaders@" + MailDomain],
            [("OUT_OF_SPEC", "WARNING", "S2", "TEAMS"), ("DEFECT_SURGE", "WARNING", "S2", "TEAMS"), ("OUT_OF_CONTROL", "CRITICAL", "S2", "TEAMS")]),
        new("PLANT_MGMT", "Plant management", null, ["3101", "9001"], ["quality-report@" + MailDomain],
            [("CPK_BELOW", "CRITICAL", null, "EMAIL"), ("DEFECT_RATE", "CRITICAL", null, "EMAIL")]),
    ];

    private static Guid DemoGuid(string key) => new(MD5.HashData(Encoding.UTF8.GetBytes("seau-demo|" + key)));

    private static string? Mail(string? local) => local is null ? null : $"{local}@{MailDomain}";

    private static async Task EnsureFleetAsync(SqlConnection conn, string plant, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var p in FleetPeople)
        {
            var id = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM sec.AppUser WHERE PlantCode = @plant AND EmployeeNo = @No)
                    INSERT sec.AppUser (PlantCode, EmployeeNo, DisplayName, DisplayNameLocal, Email, PreferredLanguage, IsActive, CreatedAt)
                    VALUES (@plant, @No, @Name, @NameKo, @email, @Lang, @Active, @created);
                ELSE
                    UPDATE sec.AppUser SET Email = COALESCE(Email, @email), PreferredLanguage = CASE WHEN PreferredLanguage = 'en' THEN @Lang ELSE PreferredLanguage END
                    WHERE PlantCode = @plant AND EmployeeNo = @No AND UpdatedBy IS NULL;
                SELECT UserId FROM sec.AppUser WHERE PlantCode = @plant AND EmployeeNo = @No;
                """, new { plant, p.No, p.Name, p.NameKo, email = Mail(p.Email), p.Lang, p.Active, created = Db.Utc(now.AddDays(-Stable("u" + p.No) % 300 - 90)) },
                cancellationToken: ct));
            // 역할은 처음 한 번만 (화면에서 바꾼 역할을 되돌리지 않는다)
            await conn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM sec.UserRole WHERE UserId = @id)
                   OR (@no = '9001' AND NOT EXISTS (SELECT 1 FROM sec.UserRole WHERE UserId = @id AND RoleCode = 'SYS_ADMIN')
                       AND NOT EXISTS (SELECT 1 FROM sec.AppUser WHERE UserId = @id AND UpdatedBy IS NOT NULL))
                    INSERT sec.UserRole (UserId, RoleCode)
                    SELECT @id, value FROM STRING_SPLIT(@roles, ',') AS v
                    WHERE NOT EXISTS (SELECT 1 FROM sec.UserRole AS x WHERE x.UserId = @id AND x.RoleCode = v.value);
                """, new { id, no = p.No, roles = string.Join(',', p.Roles) }, cancellationToken: ct));
            // PIN 이 없는 데모 사용자는 아무도 모르는 PIN 을 준다 (화면에 "PIN 미설정"이 줄줄이 보이지 않도록)
            var hasPin = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM sec.UserCredential WHERE UserId = @id AND CredentialType = 'PIN'", new { id }, cancellationToken: ct));
            if (hasPin > 0)
                continue;
            await AuthService.UpsertPinAsync(conn, id, RandomNumberGenerator.GetInt32(100000, 999999).ToString(), mustChange: false, ct);
            // 1006: PIN 을 5번 틀려 잠김 → 관리자가 풀어 줘야 하는 상황 (처음 한 번만)
            if (p.No == "1006")
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE sec.UserCredential SET FailedCount = 5, LockedUntil = DATEADD(DAY, 3650, @now) WHERE UserId = @id AND CredentialType = 'PIN'",
                    new { id, now = Db.Utc(now) }, cancellationToken: ct));
        }

        var manager = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT UserId FROM sec.AppUser WHERE PlantCode = @plant AND EmployeeNo = '9001'", new { plant }, cancellationToken: ct));
        foreach (var d in FleetDevices)
        {
            var registered = now.AddDays(-(Stable("d" + d.Name) % 40) - 60);
            await conn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM sec.Device WHERE DeviceId = @id)
                    INSERT sec.Device (DeviceId, PlantCode, DeviceType, DeviceName, Model, SerialNo, AppVersion, IsBlocked, BlockedAt, BlockedReason,
                                       RegisteredAt, RegisteredBy, LastSeenAt, LastTemplateSyncAt, DeviceKeyHash, DeviceKeyIssuedAt)
                    VALUES (@id, @plant, @Type, @Name, @Model, @Serial, @App, @isBlocked, @blockedAt, @reason, @registered, @manager, @seen, @sync,
                            CASE WHEN @isBlocked = 1 THEN NULL ELSE @hash END, @registered);
                """, new
            {
                id = DemoGuid(d.Name), plant, d.Type, d.Name, d.Model, d.Serial, d.App, isBlocked = d.Blocked is not null, reason = d.Blocked,
                blockedAt = d.Blocked is null ? (DateTime?)null : Db.Utc(now.AddDays(-12.9)),
                registered = Db.Utc(registered), manager,
                seen = d.SeenDaysAgo is { } ago ? Db.Utc(now.AddDays(-ago)) : Db.Utc(now),
                sync = d.Type is DeviceTypes.Tablet or DeviceTypes.Pda ? Db.Utc(now.AddDays(-(d.SeenDaysAgo ?? 0)).AddMinutes(-7)) : (DateTime?)null,
                hash = SHA256.HashData(Encoding.UTF8.GetBytes("key|" + d.Name)),
            }, cancellationToken: ct));
        }

        foreach (var g in FleetGroups)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM alm.RecipientGroup WHERE PlantCode = @plant AND GroupCode = @Code)
                BEGIN
                    INSERT alm.RecipientGroup (PlantCode, GroupCode, GroupName, TeamsWebhookRef) VALUES (@plant, @Code, @Name, @Teams);
                    DECLARE @gid INT = SCOPE_IDENTITY();
                    INSERT alm.RecipientGroupMember (GroupId, UserId)
                    SELECT @gid, u.UserId FROM sec.AppUser AS u WHERE u.PlantCode = @plant AND u.EmployeeNo IN (SELECT value FROM STRING_SPLIT(@members, ','));
                    INSERT alm.RecipientGroupMember (GroupId, ExternalEmail)
                    SELECT @gid, value FROM STRING_SPLIT(@external, ',') WHERE value <> '';
                END
                """, new { plant, g.Code, g.Name, g.Teams, members = string.Join(',', g.Members), external = string.Join(',', g.External) }, cancellationToken: ct));
            foreach (var (rule, severity, line, channel) in g.Routes)
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT alm.AlarmRouting (PlantCode, RuleCode, MinSeverity, LineId, GroupId, Channel)
                    SELECT @plant, @rule, @severity, l.LineId, g.GroupId, @channel
                    FROM alm.RecipientGroup AS g
                    LEFT JOIN mst.Line AS l ON l.PlantCode = g.PlantCode AND l.LineCode = @line
                    WHERE g.PlantCode = @plant AND g.GroupCode = @code
                      AND EXISTS (SELECT 1 FROM alm.AlarmRule WHERE RuleCode = @rule)
                      AND NOT EXISTS (SELECT 1 FROM alm.AlarmRouting AS x WHERE x.PlantCode = @plant AND x.RuleCode = @rule AND x.GroupId = g.GroupId
                                      AND x.Channel = @channel AND ((x.LineId IS NULL AND l.LineId IS NULL) OR x.LineId = l.LineId));
                    """, new { plant, rule, severity, line, channel, code = g.Code }, cancellationToken: ct));
        }
    }

    /// <summary>
    /// 교대가 바뀔 때마다 라인 태블릿에 그 교대 검사원이 로그인 (06:52~06:58, 18:52~18:58 쯤),
    /// 품질 엔지니어는 평일 아침 웹 로그인. 켜져 있는 기기는 LastSeenAt 이 계속 갱신된다.
    /// </summary>
    private async Task FleetTickAsync(Context ctx, DateTimeOffset now, int days, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var today = DateOnly.FromDateTime(ToLocal(now));
        var rows = new List<object>();
        for (var day = today.AddDays(-days); day <= today; day = day.AddDays(1))
        {
            foreach (var line in new[] { "S1", "S2" })
            {
                foreach (var (shift, startHour) in new[] { ("DAY", 7.0), ("NIGHT", 19.0) })
                {
                    var no = InspectorFor(shift, line);
                    var key = $"{no}|{day:yyyyMMdd}|{shift}";
                    var start = Local(day, startHour - (3 + Stable("s|" + key) % 6) / 60.0);
                    var end = Local(day, startHour + 12 + (2 + Stable("e|" + key) % 5) / 60.0);
                    rows.Add(SessionRow(ctx, key, no, DemoGuid(line + "-TAB-01"), 2, start, end, "SHIFT", now));
                }
            }
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            foreach (var no in new[] { "2001", "2002", "9001", "3001", "3002" })
            {
                var key = $"{no}|{day:yyyyMMdd}|WEB";
                var start = Local(day, 7.4 + Stable("s|" + key) % 50 / 60.0);
                var end = Local(day, 16.8 + Stable("e|" + key) % 70 / 60.0);
                rows.Add(SessionRow(ctx, key, no, no == "2001" && day.DayNumber % 3 == 0 ? DemoGuid("QA-PDA-01") : null, 2, start, end, "LOGOUT", now));
            }
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            IF @start <= @now AND @userId IS NOT NULL
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM sec.LoginSession WHERE SessionId = @id)
                    INSERT sec.LoginSession (SessionId, PlantCode, UserId, DeviceId, Method, StartedAt, LastActivityAt, EndedAt, EndReason)
                    VALUES (@id, @plant, @userId, @deviceId, @method, @start, @activity,
                            CASE WHEN @end <= @now THEN @end END, CASE WHEN @end <= @now THEN @reason END);
                ELSE IF @end <= @now
                    UPDATE sec.LoginSession SET EndedAt = @end, EndReason = @reason, LastActivityAt = @activity WHERE SessionId = @id AND EndedAt IS NULL;
                ELSE
                    UPDATE sec.LoginSession SET LastActivityAt = @activity WHERE SessionId = @id AND EndedAt IS NULL;
            END
            """, rows, cancellationToken: ct));

        // 켜져 있는 기기: 1분마다 heartbeat, 태블릿은 10분마다 지문 템플릿 동기화
        var sync = Db.Utc(now.AddMinutes(-(now.Minute % 10)).AddSeconds(-now.Second));
        foreach (var d in FleetDevices.Where(d => d.Live is not null))
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sec.Device SET LastSeenAt = @now,
                       LastTemplateSyncAt = CASE WHEN DeviceType IN ('TABLET', 'PDA') THEN @sync ELSE LastTemplateSyncAt END
                WHERE DeviceId = @id AND IsBlocked = 0
                """, new { id = DemoGuid(d.Name), now = Db.Utc(now), sync }, cancellationToken: ct));
    }

    private static object SessionRow(Context ctx, string key, string no, Guid? deviceId, int method, DateTimeOffset start, DateTimeOffset end, string reason, DateTimeOffset now)
        => new
        {
            id = DemoGuid("sess|" + key),
            plant = ctx.Plant,
            userId = ctx.Users.TryGetValue(no, out var u) ? u : (int?)null,
            deviceId,
            method,
            start = Db.Utc(start),
            end = Db.Utc(end),
            activity = Db.Utc(end <= now ? end.AddMinutes(-3) : now),
            reason,
            now = Db.Utc(now),
        };
}
