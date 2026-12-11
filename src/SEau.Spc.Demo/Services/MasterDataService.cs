using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;

namespace SEau.Spc.Demo.Services;

/// <summary>태블릿 입력에 필요한 기준정보 조회 (QR 스캔, 오프라인 스냅샷, 품번 검색). Infrastructure/MasterDataService.cs 의 메모리판</summary>
public sealed class MasterDataService(DemoDb db, PlantCalendar calendar, DemoClock clock)
{
    /// <summary>QR 스캔 → 설비 + 현재 생산 품번(들) + CTQ + 현재 교대 (FR-TB-02)</summary>
    public Task<ScanResponse> ScanAsync(string plantCode, string qrCode, CancellationToken ct)
    {
        var qr = qrCode.Trim();
        var machine = (InPlant(plantCode) ? Machines() : [])
            .Where(x => x.Row.IsActive && string.Equals(x.Row.QrCode, qr, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Dto)
            .FirstOrDefault() ?? throw ApiException.NotFound("Machine for this QR code");

        var runs = LoadRuns(plantCode, machine.MachineId);
        var shift = calendar.Resolve(clock.UtcNow);
        return Task.FromResult(new ScanResponse(machine, runs.GetValueOrDefault(machine.MachineId, []), shift));
    }

    /// <summary>오프라인 캐시용 전체 묶음. 태블릿은 로그인·주기적으로 받아 둔다</summary>
    public Task<MasterSnapshot> GetSnapshotAsync(string plantCode, CancellationToken ct)
    {
        var machines = (InPlant(plantCode) ? Machines() : [])
            .Where(x => x.Row.IsActive && x.Row.IsSpcTarget)
            .OrderBy(x => x.Line.DisplayOrder).ThenBy(x => x.Row.DisplayOrder)
            .Select(x => x.Dto)
            .ToList();
        var runs = LoadRuns(plantCode, null);
        return Task.FromResult(new MasterSnapshot(
            clock.UtcNow,
            machines,
            runs.Select(kv => new MachineRunsDto(kv.Key, kv.Value)).ToList(),
            DefectCodes(plantCode),
            db.ProductionTypes.OrderBy(t => t.DisplayOrder)
                .Select(t => new ProductionTypeDto(t.ProductionType, t.NameEn, t.NameKo, t.IsMass, t.DisplayOrder)).ToList()));
    }

    /// <summary>생산 품번이 자동으로 안 잡힐 때 검사원이 검색 (FR-MD-02 대안)</summary>
    public Task<IReadOnlyList<PartDto>> SearchPartsAsync(string plantCode, string? query, int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 50);
        var q = (query ?? "").Trim();
        // LIKE '%q%' (대소문자 무시 정렬 규칙)
        IReadOnlyList<PartDto> parts = (InPlant(plantCode) ? db.Parts : [])
            .Where(p => p.IsActive
                        && (q == "" || p.PartNo.Contains(q, StringComparison.OrdinalIgnoreCase) || p.PartName.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(p => p.IsSpcTarget).ThenBy(p => p.PartNo, StringComparer.OrdinalIgnoreCase)
            .Take(take)
            .Select(ToDto)
            .ToList();
        return Task.FromResult(parts);
    }

    public Task<IReadOnlyList<CtqDto>> GetCtqsAsync(string plantCode, int partId, CancellationToken ct)
    {
        var ctqs = LoadCtqs(plantCode, [partId]);
        return Task.FromResult(ctqs.GetValueOrDefault(partId, []));
    }

    public Task<IReadOnlyList<DefectCodeDto>> GetDefectCodesAsync(string plantCode, CancellationToken ct)
        => Task.FromResult(DefectCodes(plantCode));

    // ---------------------------------------------------------------- 내부

    private bool InPlant(string plantCode) => string.Equals(plantCode, db.Plant.PlantCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>mst.Machine JOIN mst.Line</summary>
    private IEnumerable<(MachineRow Row, LineRow Line, MachineDto Dto)> Machines()
        => from m in db.Machines
           join l in db.Lines on m.LineId equals l.LineId
           select (m, l, new MachineDto(m.MachineId, m.MachineCode, m.MachineName, m.QrCode, m.LineId, l.LineCode));

    private IReadOnlyList<DefectCodeDto> DefectCodes(string plantCode)
        => (InPlant(plantCode) ? db.DefectCodes : [])
            .Where(c => c.IsActive)
            .OrderBy(c => c.DisplayOrder).ThenBy(c => c.DefectCode, StringComparer.OrdinalIgnoreCase)
            .Select(c => new DefectCodeDto(c.DefectCode, c.NameEn, c.NameKo, c.DisplayOrder, c.ColorHex, c.RequiresReason))
            .ToList();

    private Dictionary<int, IReadOnlyList<RunningPartDto>> LoadRuns(string plantCode, int? machineId)
    {
        var runs = (InPlant(plantCode) ? db.Runs : [])
            .Where(r => r.EndedAt is null && (machineId is null || r.MachineId == machineId))
            .Select(r => (Run: r, Part: db.Part(r.PartId)))
            .Where(x => x.Part is { IsActive: true })
            .OrderBy(x => x.Run.MachineId).ThenBy(x => x.Run.StartedAt)
            .ToList();

        var ctqs = LoadCtqs(plantCode, runs.Select(x => x.Run.PartId).Distinct().ToArray());
        return runs
            .GroupBy(x => x.Run.MachineId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<RunningPartDto>)g.Select(x => new RunningPartDto(
                x.Run.RunId,
                ToDto(x.Part!),
                x.Run.MoldCode,
                x.Run.CavityCount,
                ctqs.GetValueOrDefault(x.Run.PartId, []))).ToList());
    }

    private Dictionary<int, IReadOnlyList<CtqDto>> LoadCtqs(string plantCode, int[] partIds)
    {
        if (partIds.Length == 0 || !InPlant(plantCode))
            return [];
        var ids = partIds.ToHashSet();
        return db.Ctqs
            .Where(c => c.IsActive && ids.Contains(c.PartId))
            .OrderBy(c => c.PartId).ThenBy(c => c.DisplayOrder).ThenBy(c => c.CtqCode, StringComparer.OrdinalIgnoreCase)
            .GroupBy(c => c.PartId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CtqDto>)g.Select(c => new CtqDto(
                c.CtqId, c.CtqCode, c.CtqName, c.CtqNameLocal, c.CtqType, c.Unit, c.DecimalPlaces, c.TargetValue, c.Lsl, c.Usl,
                c.SubgroupSize, c.ChartType, c.DataSource, c.PerCavity, c.DisplayOrder, c.SampleIntervalMin)).ToList());
    }

    private static PartDto ToDto(PartRow p) => new(p.PartId, p.PartNo, p.PartName, p.CustomerCode, p.IsSpcTarget);
}
