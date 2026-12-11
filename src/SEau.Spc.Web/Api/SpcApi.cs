using System.Security.Claims;
using SEau.Spc.Contracts;
using SEau.Spc.Infrastructure;
using SEau.Spc.Shared.Services;
using SEau.Spc.Web.Services;

namespace SEau.Spc.Web.Api;

/// <summary>
/// REST API (태블릿·PDA 앱용). 웹 화면(Blazor Server)은 같은 서비스를 프로세스 안에서 직접 호출한다.
/// 인증: 사용자 = Bearer JWT, 기기 = X-Device-Id/X-Device-Key. 설계: docs/design/04-api.md
/// </summary>
public static class SpcApi
{
    public static IEndpointRouteBuilder MapSpcApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        MapAuth(api.MapGroup("/auth").WithTags("Auth"));
        MapUsers(api.MapGroup("/users").WithTags("Users"));
        MapDevices(api.MapGroup("/devices").WithTags("Devices"));
        MapBiometrics(api.MapGroup("/biometrics").WithTags("Biometrics"));
        MapMaster(api.MapGroup("/master").WithTags("Master data").RequireAuthorization(Policies.AnyUser));
        MapInspections(api.MapGroup("/inspections").WithTags("Inspections"));
        MapSpc(api.MapGroup("/spc").WithTags("SPC").RequireAuthorization(Policies.AnyUser));
        MapAlarms(api.MapGroup("/alarms").WithTags("Alarms").RequireAuthorization(Policies.AnyUser));
        MapDashboard(api.MapGroup("/dashboard").WithTags("Dashboard").RequireAuthorization(Policies.AnyUser));
        MapAdmin(api.MapGroup("/admin").WithTags("Master data admin").RequireAuthorization(Policies.Manager));
        return app;
    }

    /// <summary>기준정보 관리 (W-08 ~ W-11). 그룹 전체가 관리자, 사용자 저장은 시스템 관리자</summary>
    private static void MapAdmin(RouteGroupBuilder g)
    {
        g.MapGet("/machines", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListMachinesAsync(user.ToActor(), ct));
        g.MapPost("/machines", async (MachineSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            Results.Ok(new { machineId = await admin.SaveMachineAsync(user.ToActor(), req, ct) }));
        g.MapGet("/machines/{machineId:int}/runs", async (int machineId, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            await admin.ListRunsAsync(user.ToActor(), machineId, ct));

        g.MapGet("/parts", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListPartsAsync(user.ToActor(), ct));
        g.MapPost("/parts", async (PartSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            Results.Ok(new { partId = await admin.SavePartAsync(user.ToActor(), req, ct) }));

        g.MapPost("/runs", async (StartRunRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            Results.Ok(new { runId = await admin.StartRunAsync(user.ToActor(), req, ct) }));
        g.MapPost("/runs/{runId:long}/end", async (long runId, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
        {
            await admin.EndRunAsync(user.ToActor(), runId, ct);
            return Results.NoContent();
        });

        g.MapGet("/ctqs", async (int? partId, ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListCtqsAsync(user.ToActor(), partId, ct));
        g.MapPost("/ctqs", async (CtqSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            Results.Ok(new { ctqId = await admin.SaveCtqAsync(user.ToActor(), req, ct) }));

        g.MapGet("/threshold-codes", async (AdminService admin, CancellationToken ct) => await admin.ListThresholdCodesAsync(ct));
        g.MapGet("/thresholds", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListThresholdsAsync(user.ToActor(), ct));
        g.MapPost("/thresholds", async (ThresholdSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            Results.Ok(new { thresholdId = await admin.SaveThresholdAsync(user.ToActor(), req, ct) }));
        g.MapDelete("/thresholds/{thresholdId:int}", async (int thresholdId, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
        {
            await admin.DeleteThresholdAsync(user.ToActor(), thresholdId, ct);
            return Results.NoContent();
        });

        g.MapGet("/defect-codes", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListDefectCodesAsync(user.ToActor(), ct));
        g.MapGet("/defect-codes/revisions", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListDefectRevisionsAsync(user.ToActor(), ct));
        g.MapGet("/defect-codes/other-reasons", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListOtherReasonsAsync(user.ToActor(), ct));
        g.MapPost("/defect-codes", async (DefectCodeSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
        {
            await admin.SaveDefectCodeAsync(user.ToActor(), req, ct);
            return Results.NoContent();
        });

        g.MapGet("/roles", async (AdminService admin, CancellationToken ct) => await admin.ListRolesAsync(ct));
        g.MapGet("/users", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListUsersAsync(user.ToActor(), ct));
        g.MapPost("/users", async (UserSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
                Results.Ok(new { userId = await admin.SaveUserAsync(user.ToActor(), req, ct) }))
            .RequireAuthorization(Policies.Admin);
        g.MapPost("/users/{userId:int}/unlock", async (int userId, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
        {
            await admin.UnlockPinAsync(user.ToActor(), userId, ct);
            return Results.NoContent();
        });

        g.MapGet("/recipient-groups", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListGroupsAsync(user.ToActor(), ct));
        g.MapPost("/recipient-groups", async (RecipientGroupSaveRequest req, ClaimsPrincipal user, AdminService admin, CancellationToken ct) =>
            Results.Ok(new { groupId = await admin.SaveGroupAsync(user.ToActor(), req, ct) }));

        g.MapGet("/devices", async (ClaimsPrincipal user, AdminService admin, CancellationToken ct) => await admin.ListDevicesAsync(user.ToActor(), ct));
    }

    private static void MapDashboard(RouteGroupBuilder g)
    {
        g.MapGet("/lines", async (ClaimsPrincipal user, DashboardService dash, CancellationToken ct) =>
            await dash.GetLinesAsync(user.ToActor().PlantCode, ct));

        g.MapGet("/streams", async (int? lineId, int? machineId, int? days, ClaimsPrincipal user, DashboardService dash, CancellationToken ct) =>
            await dash.GetStreamsAsync(user.ToActor().PlantCode, lineId, machineId, days ?? 30, ct));

        g.MapGet("/daily", async (DateOnly? date, int? lineId, ClaimsPrincipal user, DashboardService dash, CancellationToken ct) =>
            await dash.GetDailyAsync(user.ToActor().PlantCode, date, lineId, ct));

        g.MapGet("/monthly", async (int? year, int? month, int? lineId, ClaimsPrincipal user, AnalyticsService analytics, CancellationToken ct) =>
            await analytics.GetMonthlyAsync(user.ToActor().PlantCode, year, month, lineId, ct));

        // 다차원 파레토 (W-05): dimension = DEFECT·MACHINE·PART·LINE·SHIFT·INSPECTOR·DATE, 나머지는 드릴다운 필터
        g.MapGet("/pareto", async (string? dimension, DateOnly from, DateOnly to, int? lineId, int? machineId, int? partId, string? shift,
                string? defectCode, int? inspectorUserId, bool? massOnly, ClaimsPrincipal user, AnalyticsService analytics, CancellationToken ct) =>
            await analytics.GetParetoAsync(user.ToActor().PlantCode, dimension ?? ParetoDimensions.Defect,
                new DefectFilter(from, to, lineId, machineId, partId, shift, defectCode, inspectorUserId, massOnly ?? false), ct));

        // 불량률 실적 (W-06): granularity = DAY·MONTH, breakdown = LINE·SHIFT·MACHINE·PART·DATE
        g.MapGet("/defect-rate", async (DateOnly from, DateOnly to, string? granularity, string? breakdown, int? lineId, int? machineId, int? partId,
                string? shift, ClaimsPrincipal user, AnalyticsService analytics, CancellationToken ct) =>
            await analytics.GetDefectRateAsync(user.ToActor().PlantCode, new DefectFilter(from, to, lineId, machineId, partId, shift),
                granularity ?? "DAY", breakdown ?? DefectRateBreakdowns.Line, ct));

        g.MapPut("/report-notes", async (ReportNoteRequest req, ClaimsPrincipal user, AnalyticsService analytics, CancellationToken ct) =>
                await analytics.SaveNoteAsync(user.ToActor(), req, ct) is { } note ? Results.Ok(note) : Results.NoContent())
            .RequireAuthorization(Policies.Manager);
    }

    private static void MapSpc(RouteGroupBuilder g)
    {
        g.MapGet("/control-limits", async (int ctqId, ClaimsPrincipal user, SpcService spc, CancellationToken ct) =>
            await spc.ListLimitsAsync(user.ToActor(), ctqId, ct));

        g.MapPost("/control-limits/calculate", async (CalculateLimitRequest req, ClaimsPrincipal user, SpcService spc, CancellationToken ct) =>
            {
                var draft = await spc.CalculateDraftAsync(user.ToActor(), req, ct);
                return Results.Created($"/api/spc/control-limits/{draft.ControlLimitId}", draft);
            })
            .RequireAuthorization(Policies.Manager);

        g.MapPost("/control-limits/manual", async (ManualLimitRequest req, ClaimsPrincipal user, SpcService spc, CancellationToken ct) =>
            {
                var draft = await spc.CreateManualDraftAsync(user.ToActor(), req, ct);
                return Results.Created($"/api/spc/control-limits/{draft.ControlLimitId}", draft);
            })
            .RequireAuthorization(Policies.Manager);

        g.MapPost("/control-limits/{controlLimitId:int}/approve", async (int controlLimitId, ClaimsPrincipal user, SpcService spc, CancellationToken ct) =>
                await spc.ApproveAsync(user.ToActor(), controlLimitId, ct))
            .RequireAuthorization(Policies.Manager);

        g.MapGet("/chart", async (int ctqId, int? machineId, int? cavityNo, DateTimeOffset? from, DateTimeOffset? to,
                ClaimsPrincipal user, SpcService spc, CancellationToken ct) =>
            await spc.GetChartAsync(user.ToActor(), ctqId, machineId, cavityNo, from, to, ct));

        g.MapGet("/capability", async (int ctqId, int? machineId, DateTimeOffset? from, DateTimeOffset? to,
                ClaimsPrincipal user, SpcService spc, CancellationToken ct) =>
            await spc.GetCapabilityAsync(user.ToActor(), ctqId, machineId, from, to, ct));
    }

    private static void MapAlarms(RouteGroupBuilder g)
    {
        g.MapGet("/", async (string? status, int? machineId, int? take, ClaimsPrincipal user, AlarmService alarms, CancellationToken ct) =>
            await alarms.ListAsync(user.ToActor(), status, machineId, take ?? 100, ct));

        g.MapGet("/{alarmId:long}", async (long alarmId, ClaimsPrincipal user, AlarmService alarms, CancellationToken ct) =>
            await alarms.GetAsync(user.ToActor(), alarmId, ct));

        g.MapPost("/{alarmId:long}/ack", async (long alarmId, AlarmAckRequest req, ClaimsPrincipal user, AlarmService alarms, CancellationToken ct) =>
                await alarms.AcknowledgeAsync(user.ToActor(), alarmId, req, ct))
            .RequireAuthorization(Policies.Inspector);

        g.MapPost("/{alarmId:long}/close", async (long alarmId, AlarmCloseRequest req, ClaimsPrincipal user, AlarmService alarms, CancellationToken ct) =>
                await alarms.CloseAsync(user.ToActor(), alarmId, req, ct))
            .RequireAuthorization(Policies.Manager);

        g.MapPost("/{alarmId:long}/notes", async (long alarmId, AlarmNoteRequest req, ClaimsPrincipal user, AlarmService alarms, CancellationToken ct) =>
                await alarms.AddNoteAsync(user.ToActor(), alarmId, req, ct))
            .RequireAuthorization(Policies.Inspector);
    }

    private static void MapAuth(RouteGroupBuilder g)
    {
        g.MapPost("/pin", async (PinLoginRequest req, HttpContext http, AuthService auth, TokenService tokens, CancellationToken ct) =>
                tokens.Issue(await auth.LoginWithPinAsync(req, DeviceAuthFilter.Get(http), ct)))
            .AddEndpointFilter(new DeviceAuthFilter(required: false))
            .AllowAnonymous();

        g.MapPost("/fingerprint", async (FingerprintLoginRequest req, HttpContext http, AuthService auth, TokenService tokens, CancellationToken ct) =>
                tokens.Issue(await auth.LoginWithFingerprintAsync(req, DeviceAuthFilter.Require(http), ct)))
            .AddEndpointFilter(new DeviceAuthFilter(required: true))
            .AllowAnonymous();

        g.MapPost("/logout", async (ClaimsPrincipal user, AuthService auth, CancellationToken ct) =>
            {
                await auth.EndSessionAsync(user.ToActor().SessionId!.Value, "LOGOUT", ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.AnyUser);

        g.MapGet("/me", async (ClaimsPrincipal user, AuthService auth, CancellationToken ct) =>
                await auth.GetUserAsync(user.ToActor().UserId, ct))
            .RequireAuthorization(Policies.AnyUser);

        g.MapPost("/pin/change", async (ChangePinRequest req, ClaimsPrincipal user, AuthService auth, CancellationToken ct) =>
            {
                await auth.ChangePinAsync(user.ToActor(), req, ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.AnyUser);
    }

    private static void MapUsers(RouteGroupBuilder g)
    {
        g.MapPut("/{userId:int}/pin", async (int userId, SetPinRequest req, ClaimsPrincipal user, AuthService auth, CancellationToken ct) =>
            {
                await auth.SetPinAsync(user.ToActor(), userId, req, ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.Manager);
    }

    private static void MapDevices(RouteGroupBuilder g)
    {
        // 관리자가 해당 태블릿에서 PIN 으로 로그인한 뒤 호출 → 응답의 DeviceKey 를 기기에 저장
        g.MapPost("/register", async (DeviceRegisterRequest req, ClaimsPrincipal user, DeviceService devices, CancellationToken ct) =>
                await devices.RegisterAsync(user.ToActor(), req, ct))
            .RequireAuthorization(Policies.Manager);

        g.MapPost("/me/heartbeat", async (DeviceHeartbeatRequest req, HttpContext http, DeviceService devices, CancellationToken ct) =>
                await devices.HeartbeatAsync(DeviceAuthFilter.Require(http), req, ct))
            .AddEndpointFilter(new DeviceAuthFilter(required: true));

        g.MapPost("/{deviceId:guid}/block", async (Guid deviceId, DeviceBlockRequest req, ClaimsPrincipal user, DeviceService devices, CancellationToken ct) =>
            {
                await devices.BlockAsync(user.ToActor(), deviceId, req.Reason, ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.Admin);

        g.MapPost("/{deviceId:guid}/unblock", async (Guid deviceId, ClaimsPrincipal user, DeviceService devices, CancellationToken ct) =>
            {
                await devices.UnblockAsync(user.ToActor(), deviceId, ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.Admin);
    }

    private static void MapBiometrics(RouteGroupBuilder g)
    {
        g.MapPost("/consents", async (ConsentRequest req, ClaimsPrincipal user, BiometricService bio, CancellationToken ct) =>
                await bio.RecordConsentAsync(user.ToActor(), req, ct))
            .RequireAuthorization(Policies.Manager);

        g.MapPost("/templates", async (EnrollRequest req, ClaimsPrincipal user, BiometricService bio, CancellationToken ct) =>
                await bio.EnrollAsync(user.ToActor(), req, ct))
            .RequireAuthorization(Policies.Manager);

        g.MapPost("/templates/{templateId:guid}/revoke", async (Guid templateId, RevokeTemplateRequest req, ClaimsPrincipal user, BiometricService bio, CancellationToken ct) =>
            {
                await bio.RevokeAsync(user.ToActor(), templateId, req.Reason, ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.Manager);

        // 아래 두 개는 로그인 전에도 기기가 호출한다 (지문 1:N 캐시, 오프라인 인증 이벤트)
        g.MapGet("/templates/sync", async (HttpContext http, BiometricService bio, CancellationToken ct) =>
                await bio.GetSyncTemplatesAsync(DeviceAuthFilter.Require(http), ct))
            .AddEndpointFilter(new DeviceAuthFilter(required: true));

        g.MapPost("/auth-events", async (AuthEventUploadRequest req, HttpContext http, BiometricService bio, CancellationToken ct) =>
                await bio.UploadAuthEventsAsync(DeviceAuthFilter.Require(http), req, ct))
            .AddEndpointFilter(new DeviceAuthFilter(required: true));
    }

    private static void MapMaster(RouteGroupBuilder g)
    {
        g.MapGet("/scan/{qrCode}", async (string qrCode, ClaimsPrincipal user, MasterDataService master, CancellationToken ct) =>
            await master.ScanAsync(user.ToActor().PlantCode, qrCode, ct));

        g.MapGet("/snapshot", async (ClaimsPrincipal user, MasterDataService master, CancellationToken ct) =>
            await master.GetSnapshotAsync(user.ToActor().PlantCode, ct));

        g.MapGet("/parts", async (string? q, int? take, ClaimsPrincipal user, MasterDataService master, CancellationToken ct) =>
            await master.SearchPartsAsync(user.ToActor().PlantCode, q, take ?? 20, ct));

        g.MapGet("/parts/{partId:int}/ctqs", async (int partId, ClaimsPrincipal user, MasterDataService master, CancellationToken ct) =>
            await master.GetCtqsAsync(user.ToActor().PlantCode, partId, ct));

        g.MapGet("/defect-codes", async (ClaimsPrincipal user, MasterDataService master, CancellationToken ct) =>
            await master.GetDefectCodesAsync(user.ToActor().PlantCode, ct));
    }

    private static void MapInspections(RouteGroupBuilder g)
    {
        g.MapPost("/", async (InspectionSubmitRequest req, ClaimsPrincipal user, InspectionService inspections, AlarmService alarms,
                LiveUpdates live, ILoggerFactory logs, CancellationToken ct) =>
            {
                var result = await inspections.SubmitAsync(user.ToActor(), req, ct);
                if (!result.WasDuplicate)
                {
                    live.Publish(LiveUpdateKind.Inspection);
                    // 알람 평가 실패가 검사 저장을 되돌리지 않는다 (저장은 이미 커밋됨). 실패는 로그로 남긴다
                    try
                    {
                        result = result with { RaisedAlarms = await alarms.EvaluateInspectionAsync(result.InspectionId, ct) };
                        if (result.RaisedAlarms.Count > 0)
                            live.Publish(LiveUpdateKind.Alarm);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logs.CreateLogger("SEau.Spc.Alarms").LogError(ex, "Alarm evaluation failed for inspection {InspectionId}", result.InspectionId);
                    }
                }
                return result.WasDuplicate
                    ? Results.Ok(result)
                    : Results.Created($"/api/inspections/{result.InspectionId}", result);
            })
            .RequireAuthorization(Policies.Inspector);

        g.MapGet("/", async (int? machineId, bool? mine, int? take, DateOnly? date, ClaimsPrincipal user, InspectionService inspections, CancellationToken ct) =>
                await inspections.ListRecentAsync(user.ToActor(), machineId, mine ?? false, take ?? 50, ct, date))
            .RequireAuthorization(Policies.AnyUser);

        g.MapGet("/{inspectionId:long}", async (long inspectionId, ClaimsPrincipal user, InspectionService inspections, CancellationToken ct) =>
                await inspections.GetAsync(user.ToActor(), inspectionId, ct))
            .RequireAuthorization(Policies.AnyUser);

        g.MapPost("/{inspectionId:long}/void", async (long inspectionId, VoidInspectionRequest req, ClaimsPrincipal user, InspectionService inspections, CancellationToken ct) =>
            {
                await inspections.VoidAsync(user.ToActor(), inspectionId, req, ct);
                return Results.NoContent();
            })
            .RequireAuthorization(Policies.Inspector);

        g.MapPut("/{inspectionId:long}/measurements/{measurementId:long}",
                async (long inspectionId, long measurementId, CorrectMeasurementRequest req, ClaimsPrincipal user, InspectionService inspections, CancellationToken ct) =>
                    await inspections.CorrectMeasurementAsync(user.ToActor(), inspectionId, measurementId, req, ct))
            .RequireAuthorization(Policies.Manager);
    }
}
