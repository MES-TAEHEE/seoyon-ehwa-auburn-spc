using System.Net;
using System.Net.Http.Json;
using SEau.Spc.Contracts;

namespace SEau.Spc.Api.Tests;

[Collection(ApiCollection.Name)]
public sealed class InspectionTests(ApiFixture fx)
{
    private async Task<(HttpClient Client, ScanResponse Scan, RunningPartDto Run)> InspectorOnTabletAsync(string deviceName)
    {
        var device = await fx.RegisterDeviceAsync(deviceName);
        var login = await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin, device);
        var client = fx.Client(login.AccessToken, device);
        var scan = (await client.GetFromJsonAsync<ScanResponse>($"/api/master/scan/{Uri.EscapeDataString(Demo.MachineQr)}"))!;
        return (client, scan, Assert.Single(scan.RunningParts));
    }

    private static InspectionSubmitRequest Request(ScanResponse scan, RunningPartDto run, decimal dimC = 420.10m, bool confirm = false, params DefectInput[] defects)
    {
        var weight = run.Ctqs.Single(c => c.CtqCode == "WEIGHT");
        var dim = run.Ctqs.Single(c => c.CtqCode == "DIM-A");
        return new InspectionSubmitRequest(
            Guid.NewGuid(), scan.Machine.MachineId, run.Part.PartId, ProductionTypes.Mass, DateTimeOffset.UtcNow.AddMinutes(-1),
            null, null, false,
            [
                new MeasurementInput(weight.CtqId, 1, null, 1251.0m, false),
                new MeasurementInput(dim.CtqId, 1, null, 420.00m, false),
                new MeasurementInput(dim.CtqId, 2, null, 420.20m, false),
                new MeasurementInput(dim.CtqId, 3, null, dimC, confirm),
            ],
            defects);
    }

    [Fact]
    public async Task Qr_scan_resolves_machine_running_part_ctqs_and_shift()
    {
        var (client, scan, run) = await InspectorOnTabletAsync("S1-TAB-SCAN");
        Assert.Equal("S1-IM-01", scan.Machine.MachineCode);
        Assert.Equal("S1", scan.Machine.LineCode);
        Assert.Equal("DEV-84710-AA000", run.Part.PartNo);
        Assert.Equal(["WEIGHT", "DIM-A"], run.Ctqs.Select(c => c.CtqCode));
        Assert.Contains(scan.Shift.ShiftCode, new[] { "DAY", "NIGHT" });

        var unknown = await client.GetAsync("/api/master/scan/NOPE");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var snapshot = await client.GetFromJsonAsync<MasterSnapshot>("/api/master/snapshot");
        Assert.Equal(6, snapshot!.Machines.Count);
        Assert.Contains(snapshot.DefectCodes, d => d.DefectCode == "AA" && d.RequiresReason);
    }

    [Fact]
    public async Task Submit_is_idempotent_by_client_guid()
    {
        var (client, scan, run) = await InspectorOnTabletAsync("S1-TAB-IDEM");
        var req = Request(scan, run, defects: [new DefectInput("D", 2, null, null)]);

        var first = await client.PostAsJsonAsync("/api/inspections", req);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var a = (await first.Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;

        var again = await client.PostAsJsonAsync("/api/inspections", req);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var b = (await again.Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        Assert.True(b.WasDuplicate);
        Assert.Equal(a.InspectionId, b.InspectionId);

        var detail = (await client.GetFromJsonAsync<InspectionDto>($"/api/inspections/{a.InspectionId}"))!;
        Assert.Equal(4, detail.Measurements.Count);
        Assert.Equal("TABLET", detail.Source);
        Assert.Equal("Kim Minsu", detail.InspectorName);
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM spc.Inspection WHERE ClientGuid = '{req.ClientGuid}' AND SessionId IS NOT NULL AND DeviceId IS NOT NULL"));
    }

    [Fact]
    public async Task Out_of_spec_value_needs_confirmation()
    {
        var (client, scan, run) = await InspectorOnTabletAsync("S1-TAB-OOS");

        var unconfirmed = await client.PostAsJsonAsync("/api/inspections", Request(scan, run, dimC: 421.00m));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unconfirmed.StatusCode);
        Assert.Equal(ApiErrorCodes.OutOfSpecNotConfirmed, await unconfirmed.ErrorCodeAsync());

        var confirmed = await client.PostAsJsonAsync("/api/inspections", Request(scan, run, dimC: 421.00m, confirm: true));
        Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
        Assert.Equal(1, (await confirmed.Content.ReadFromJsonAsync<InspectionSubmitResponse>())!.OutOfSpecCount);
    }

    [Fact]
    public async Task Invalid_inputs_are_rejected_with_field_errors()
    {
        var (client, scan, run) = await InspectorOnTabletAsync("S1-TAB-BAD");

        var noReason = await client.PostAsJsonAsync("/api/inspections", Request(scan, run, defects: [new DefectInput("AA", 1, null, " ")]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);
        Assert.Equal(ApiErrorCodes.Validation, await noReason.ErrorCodeAsync());

        var withReason = await client.PostAsJsonAsync("/api/inspections", Request(scan, run, defects: [new DefectInput("AA", 1, null, "Gate mark")]));
        Assert.Equal(HttpStatusCode.Created, withReason.StatusCode);

        var tooManySamples = Request(scan, run) with
        {
            Measurements = [new MeasurementInput(run.Ctqs.Single(c => c.CtqCode == "WEIGHT").CtqId, 2, null, 1250m, false)],
        };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/inspections", tooManySamples)).StatusCode);

        var future = Request(scan, run) with { InspectedAt = DateTimeOffset.UtcNow.AddHours(2) };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/inspections", future)).StatusCode);

        var empty = Request(scan, run) with { Measurements = [], Defects = [] };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/inspections", empty)).StatusCode);
    }

    [Fact]
    public async Task Manager_corrects_and_voids_with_audit_trail()
    {
        var (client, scan, run) = await InspectorOnTabletAsync("S1-TAB-AUDIT");
        var saved = (await (await client.PostAsJsonAsync("/api/inspections", Request(scan, run))).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        var detail = (await client.GetFromJsonAsync<InspectionDto>($"/api/inspections/{saved.InspectionId}"))!;
        var target = detail.Measurements.First(m => m.CtqCode == "DIM-A");

        // 검사원은 정정 불가
        var byInspector = await client.PutAsJsonAsync($"/api/inspections/{saved.InspectionId}/measurements/{target.MeasurementId}",
            new CorrectMeasurementRequest(420.05m, "Typo"));
        Assert.Equal(HttpStatusCode.Forbidden, byInspector.StatusCode);

        var manager = fx.Client((await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin)).AccessToken);
        var noReason = await manager.PutAsJsonAsync($"/api/inspections/{saved.InspectionId}/measurements/{target.MeasurementId}",
            new CorrectMeasurementRequest(420.05m, ""));
        Assert.Equal(ApiErrorCodes.ReasonRequired, await noReason.ErrorCodeAsync());

        var corrected = (await (await manager.PutAsJsonAsync($"/api/inspections/{saved.InspectionId}/measurements/{target.MeasurementId}",
            new CorrectMeasurementRequest(420.05m, "Typo on tablet"))).Content.ReadFromJsonAsync<MeasurementDto>())!;
        Assert.Equal(420.05m, corrected.Value);
        Assert.Equal("Typo on tablet", corrected.ChangeReason);
        Assert.Equal(target.Value, await fx.ScalarAsync<decimal>($"SELECT Value FROM spc.Measurement_History WHERE MeasurementId = {target.MeasurementId}"));

        Assert.Equal(HttpStatusCode.NoContent,
            (await manager.PostAsJsonAsync($"/api/inspections/{saved.InspectionId}/void", new VoidInspectionRequest("Wrong machine scanned"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await manager.PostAsJsonAsync($"/api/inspections/{saved.InspectionId}/void", new VoidInspectionRequest("Again"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await manager.PutAsJsonAsync($"/api/inspections/{saved.InspectionId}/measurements/{target.MeasurementId}",
                new CorrectMeasurementRequest(420.1m, "After void"))).StatusCode);
        Assert.Equal(0, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM spc.vSubgroup WHERE InspectionId = {saved.InspectionId}"));
    }

    [Fact]
    public async Task Inspector_can_void_own_recent_entry_but_not_others()
    {
        var (client, scan, run) = await InspectorOnTabletAsync("S1-TAB-SELF");
        var mine = (await (await client.PostAsJsonAsync("/api/inspections", Request(scan, run))).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;

        var other = fx.Client((await fx.LoginAsync(Demo.Inspector2No, Demo.Inspector2Pin)).AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await other.PostAsJsonAsync($"/api/inspections/{mine.InspectionId}/void", new VoidInspectionRequest("Not mine"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"/api/inspections/{mine.InspectionId}/void", new VoidInspectionRequest("Scanned wrong QR"))).StatusCode);

        var list = (await client.GetFromJsonAsync<List<InspectionSummaryDto>>("/api/inspections?mine=true&take=5"))!;
        Assert.Contains(list, i => i.InspectionId == mine.InspectionId && i.IsVoided);
    }
}
