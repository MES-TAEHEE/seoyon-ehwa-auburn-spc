using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Dapper;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>발송 채널 1개 (EMAIL / TEAMS). 설정이 없으면 IsConfigured=false → 해당 채널 대기열은 PENDING 으로 남는다</summary>
public interface INotificationSender
{
    string Channel { get; }
    bool IsConfigured { get; }

    /// <summary>성공 시 공급자 메시지 ID(없으면 null). 실패는 예외</summary>
    Task<string?> SendAsync(string target, AlarmSummaryDto alarm, CancellationToken ct);
}

public sealed record DispatchResult(int Claimed, int Sent, int Failed, int Dead);

/// <summary>
/// alm.Notification 아웃박스 처리.
/// 꺼내기: PENDING/FAILED 중 기한 도래 + 설정된 채널 → SENDING (임대 5분, 워커가 죽으면 기한 후 다시 꺼냄)
/// 결과: SENT / FAILED(1·5·15·60·60분 뒤 재시도) / 6회 실패 시 DEAD
/// </summary>
public sealed class NotificationDispatcher(SqlConnectionFactory db, IEnumerable<INotificationSender> senders, TimeProvider clock)
{
    public const int MaxAttempts = 6;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(60)];

    private readonly Dictionary<string, INotificationSender> _senders = senders.Where(s => s.IsConfigured).ToDictionary(s => s.Channel);

    public IReadOnlyCollection<string> ActiveChannels => _senders.Keys;

    public async Task<DispatchResult> DispatchDueAsync(int batchSize, CancellationToken ct)
    {
        if (_senders.Count == 0)
            return new(0, 0, 0, 0);

        await using var conn = await db.OpenAsync(ct);
        var now = Db.Utc(clock.GetUtcNow());
        var claimed = (await conn.QueryAsync<Claimed>(new CommandDefinition("""
            WITH due AS
            (
                SELECT TOP (@batchSize) *
                FROM alm.Notification WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Channel IN @channels AND NextAttemptAt <= @now AND Status IN ('PENDING', 'FAILED', 'SENDING')
                ORDER BY NextAttemptAt, NotificationId
            )
            UPDATE due SET Status = 'SENDING', Attempts = Attempts + 1, NextAttemptAt = @leaseUntil
            OUTPUT inserted.NotificationId, inserted.AlarmId, inserted.Channel, inserted.Target, inserted.Attempts
            """, new { batchSize, channels = _senders.Keys.ToArray(), now, leaseUntil = now + Lease }, cancellationToken: ct))).ToList();

        int sent = 0, failed = 0, dead = 0;
        foreach (var n in claimed)
        {
            ct.ThrowIfCancellationRequested();
            string? providerId = null;
            string? error = null;
            try
            {
                var alarm = await AlarmService.LoadSummaryAsync(conn, n.AlarmId, ct) ?? throw new InvalidOperationException($"Alarm {n.AlarmId} not found.");
                providerId = await _senders[n.Channel].SendAsync(n.Target, alarm, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                error = ex.GetBaseException().Message;
            }

            var done = Db.Utc(clock.GetUtcNow());
            if (error is null)
            {
                sent++;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE alm.Notification SET Status = 'SENT', SentAt = @done, ProviderMessageId = LEFT(@providerId, 200), LastError = NULL
                    WHERE NotificationId = @id
                    """, new { id = n.NotificationId, done, providerId }, cancellationToken: ct));
            }
            else
            {
                var isDead = n.Attempts >= MaxAttempts;
                if (isDead) dead++; else failed++;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE alm.Notification SET Status = @status, NextAttemptAt = @next, LastError = LEFT(@error, 1000)
                    WHERE NotificationId = @id
                    """, new
                {
                    id = n.NotificationId,
                    status = isDead ? "DEAD" : "FAILED",
                    next = done + Backoff[Math.Clamp(n.Attempts - 1, 0, Backoff.Length - 1)],
                    error,
                }, cancellationToken: ct));
            }
        }
        return new(claimed.Count, sent, failed, dead);
    }

    private sealed class Claimed
    {
        public long NotificationId { get; set; }
        public long AlarmId { get; set; }
        public string Channel { get; set; } = "";
        public string Target { get; set; } = "";
        public int Attempts { get; set; }
    }
}

internal static class AlarmText
{
    public static string Subject(AlarmSummaryDto a)
        => $"[SPC {a.Severity}] {a.RuleName} – {a.MachineCode ?? a.LineCode ?? "plant"}{(a.PartNo is null ? "" : " / " + a.PartNo)}";

    public static string? Link(AlarmOptions o, AlarmSummaryDto a)
        => string.IsNullOrWhiteSpace(o.PublicBaseUrl) ? null : $"{o.PublicBaseUrl.TrimEnd('/')}/alarms/{a.AlarmId}";

    public static IEnumerable<(string Name, string Value)> Facts(AlarmSummaryDto a)
    {
        yield return ("Severity", a.Severity);
        yield return ("Rule", a.RuleName);
        yield return ("Occurred (UTC)", a.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        if (a.LineCode is not null) yield return ("Line", a.LineCode);
        if (a.MachineCode is not null) yield return ("Machine", a.MachineCode);
        if (a.PartNo is not null) yield return ("Part", a.PartNo);
        if (a.CtqCode is not null) yield return ("CTQ", a.CtqCode);
        if (a.DefectCode is not null) yield return ("Defect", a.DefectCode);
        if (a.ObservedValue is not null) yield return ("Observed", a.ObservedValue.Value.ToString("0.####", CultureInfo.InvariantCulture));
        if (a.LimitValue is not null) yield return ("Limit", a.LimitValue.Value.ToString("0.####", CultureInfo.InvariantCulture));
    }
}

/// <summary>SMTP 메일 (사내 릴레이 또는 Exchange Online). 대상 = ';' 로 이은 주소 목록, 받는 사람은 BCC 로 넣는다</summary>
public sealed class SmtpEmailSender(AlarmOptions options) : INotificationSender
{
    public string Channel => "EMAIL";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Smtp.Host) && !string.IsNullOrWhiteSpace(options.Smtp.From);

    public async Task<string?> SendAsync(string target, AlarmSummaryDto alarm, CancellationToken ct)
    {
        var s = options.Smtp;
        using var msg = new MailMessage { From = new MailAddress(s.From!), Subject = AlarmText.Subject(alarm), BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
        foreach (var address in target.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            msg.Bcc.Add(address);
        if (msg.Bcc.Count == 0)
            throw new InvalidOperationException("No recipients.");
        msg.To.Add(msg.From);

        var body = new StringBuilder().AppendLine(alarm.Message).AppendLine();
        foreach (var (name, value) in AlarmText.Facts(alarm))
            body.Append(name).Append(": ").AppendLine(value);
        if (AlarmText.Link(options, alarm) is { } link)
            body.AppendLine().Append("Open: ").AppendLine(link);
        body.AppendLine().Append("Alarm ID: ").Append(alarm.AlarmGuid);
        msg.Body = body.ToString();
        msg.Headers.Add("X-SEau-Alarm", alarm.AlarmGuid.ToString());

        using var client = new SmtpClient(s.Host, s.Port) { EnableSsl = s.EnableSsl };
        if (!string.IsNullOrEmpty(s.UserName))
            client.Credentials = new NetworkCredential(s.UserName, s.Password);
        await client.SendMailAsync(msg, ct);
        return null;
    }
}

/// <summary>Teams Workflows 웹훅으로 Adaptive Card 게시. 대상 = 웹훅 키 이름 → 실제 URL 은 Alarms:Teams:Webhooks</summary>
public sealed class TeamsWebhookSender(HttpClient http, AlarmOptions options) : INotificationSender
{
    public string Channel => "TEAMS";

    public bool IsConfigured => options.Teams.Webhooks.Count > 0;

    public async Task<string?> SendAsync(string target, AlarmSummaryDto alarm, CancellationToken ct)
    {
        if (!options.Teams.Webhooks.TryGetValue(target, out var url) || string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException($"Teams webhook '{target}' is not configured.");

        var body = new List<object>
        {
            new { type = "TextBlock", text = AlarmText.Subject(alarm), weight = "Bolder", size = "Medium", wrap = true,
                  color = alarm.Severity == "CRITICAL" ? "Attention" : "Warning" },
            new { type = "TextBlock", text = alarm.Message, wrap = true },
            new { type = "FactSet", facts = AlarmText.Facts(alarm).Select(f => new { title = f.Name, value = f.Value }).ToArray() },
        };
        var actions = AlarmText.Link(options, alarm) is { } link
            ? new object[] { new { type = "Action.OpenUrl", title = "Open alarm", url = link } }
            : [];
        var payload = new
        {
            type = "message",
            attachments = new[]
            {
                new
                {
                    contentType = "application/vnd.microsoft.card.adaptive",
                    content = new Dictionary<string, object>
                    {
                        ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                        ["type"] = "AdaptiveCard",
                        ["version"] = "1.4",
                        ["body"] = body,
                        ["actions"] = actions,
                    },
                },
            },
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(url, content, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Teams webhook returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        return response.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() : null;
    }
}
