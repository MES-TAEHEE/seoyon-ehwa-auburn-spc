namespace SEau.Spc.Demo.Data;

/// <summary>
/// wwwroot/data/snapshot.json (tools/Export-DemoSnapshot.ps1) → DemoDb.
/// 시각은 "exportedAt + 값(초)" 에 7일 단위 이동(Shift)을 더해 "지금"에 맞춘다.
/// 7일 단위라 요일·교대·시각 패턴이 그대로 유지되고, 남는 구간(7일 미만)은 데모 공장이 이어서 만든다.
/// </summary>
public static class SnapshotLoader
{
    /// <summary>데모 계정 공통 PIN (공개 데모 전용. 로그인 화면에 안내)</summary>
    public const string DemoPin = "2468";

    /// <summary>스냅샷 검사에는 ClientGuid 가 없으므로 Id 로 고정값을 만든다 (Guid.NewGuid 는 WASM 에서 느리다)</summary>
    private static Guid StableGuid(long id) => new((int)id, (short)(id >> 32), 0x4D45, 0x8E, 0x0A, 0x5E, 0xA0, 0x00, 0x00, 0x00, 0x01);

    public sealed record Result(DateTimeOffset DataUntil, TimeSpan Shift, int Inspections);

    /// <summary>먼저 SnapshotJs.Load 로 JSON 을 JS 쪽에 읽어 둔 뒤 부른다</summary>
    public static Result Load(DemoDb db, double exportedAtSeconds, DateTimeOffset now)
    {
        var exportedAt = DateTimeOffset.FromUnixTimeSeconds((long)exportedAtSeconds);

        // 마지막 검사 시각 → 7일 단위 이동량
        var insp = new Table("Inspection");
        var inspectedAt = insp.Numbers("InspectedAt");
        var lastSec = inspectedAt.Length == 0 ? 0 : (long)inspectedAt.Max();
        var dataEnd = exportedAt.AddSeconds(lastSec);
        var weeks = Math.Max(0, (int)Math.Floor((now - dataEnd).TotalDays / 7));
        var shift = TimeSpan.FromDays(7 * weeks);
        DateTimeOffset T(long sec) => exportedAt.AddSeconds(sec) + shift;
        DateTimeOffset? Tn(long? sec) => sec is null ? null : T(sec.Value);
        // DATE: 그날 자정(UTC) 기준 초 → 날짜만
        DateOnly D(long sec) => DateOnly.FromDateTime(exportedAt.AddSeconds(sec).UtcDateTime).AddDays(7 * weeks);

        // ------------------------------------------------------------ mst
        var t = new Table("Plant");
        foreach (var r in t.Rows)
            db.Plant = new PlantRow { CorpCode = t.Str(r, "CorpCode") ?? "", PlantName = t.Str(r, "PlantName") ?? "", TimeZoneId = t.Str(r, "TimeZoneId") ?? "America/Chicago" };

        t = new Table("Line");
        foreach (var r in t.Rows)
            db.Lines.Add(new LineRow
            {
                LineId = t.Int(r, "LineId"), LineCode = t.Str(r, "LineCode")!, LineName = t.Str(r, "LineName")!, ProcessType = t.Str(r, "ProcessType")!,
                ExternalCode = t.Str(r, "ExternalCode"), DisplayOrder = t.Int(r, "DisplayOrder"), IsActive = t.Bool(r, "IsActive"),
            });

        t = new Table("Machine");
        foreach (var r in t.Rows)
            db.Machines.Add(new MachineRow
            {
                MachineId = t.Int(r, "MachineId"), LineId = t.Int(r, "LineId"), MachineCode = t.Str(r, "MachineCode")!, MachineName = t.Str(r, "MachineName")!,
                QrCode = t.Str(r, "QrCode")!, Tonnage = t.IntN(r, "Tonnage"), ExternalCode = t.Str(r, "ExternalCode"), DisplayOrder = t.Int(r, "DisplayOrder"),
                IsSpcTarget = t.Bool(r, "IsSpcTarget"), IsActive = t.Bool(r, "IsActive"), UpdatedBy = t.IntN(r, "UpdatedBy"),
            });

        t = new Table("Shift");
        foreach (var r in t.Rows)
            db.Shifts.Add(new ShiftRow
            {
                ShiftCode = t.Str(r, "ShiftCode")!, ShiftName = t.Str(r, "ShiftName")!, StartLocal = TimeSpan.FromMinutes(t.Int(r, "StartMin")),
                EndLocal = TimeSpan.FromMinutes(t.Int(r, "EndMin")), EndsNextDay = t.Bool(r, "EndsNextDay"), DisplayOrder = t.Int(r, "DisplayOrder"), IsActive = t.Bool(r, "IsActive"),
            });

        t = new Table("Part");
        foreach (var r in t.Rows)
            db.Parts.Add(new PartRow
            {
                PartId = t.Int(r, "PartId"), PartNo = t.Str(r, "PartNo")!, PartName = t.Str(r, "PartName")!, CustomerCode = t.Str(r, "CustomerCode"),
                CarModel = t.Str(r, "CarModel"), ExternalCode = t.Str(r, "ExternalCode"), IsSpcTarget = t.Bool(r, "IsSpcTarget"), IsActive = t.Bool(r, "IsActive"),
                UpdatedBy = t.IntN(r, "UpdatedBy"),
            });

        t = new Table("MachinePartRun");
        foreach (var r in t.Rows)
            db.Runs.Add(new MachinePartRunRow
            {
                RunId = t.Long(r, "RunId"), MachineId = t.Int(r, "MachineId"), PartId = t.Int(r, "PartId"), MoldCode = t.Str(r, "MoldCode"),
                CavityCount = (byte?)t.IntN(r, "CavityCount"), StartedAt = T(t.Long(r, "StartedAt")), EndedAt = Tn(t.LongN(r, "EndedAt")),
                Source = t.Str(r, "Source")!, SourceKey = t.Str(r, "SourceKey"), CreatedBy = t.IntN(r, "CreatedBy"), CreatedAt = T(t.Long(r, "CreatedAt")),
            });

        t = new Table("Ctq");
        foreach (var r in t.Rows)
            db.Ctqs.Add(new CtqRow
            {
                CtqId = t.Int(r, "CtqId"), PartId = t.Int(r, "PartId"), CtqCode = t.Str(r, "CtqCode")!, CtqName = t.Str(r, "CtqName")!,
                CtqNameLocal = t.Str(r, "CtqNameLocal"), CtqType = t.Str(r, "CtqType")!, Unit = t.Str(r, "Unit")!, DecimalPlaces = (byte)t.Int(r, "DecimalPlaces"),
                TargetValue = t.DecN(r, "TargetValue"), Lsl = t.DecN(r, "Lsl"), Usl = t.DecN(r, "Usl"), SubgroupSize = (byte)t.Int(r, "SubgroupSize"),
                ChartType = t.Str(r, "ChartType")!, SampleIntervalMin = t.IntN(r, "SampleIntervalMin"), DataSource = t.Str(r, "DataSource")!,
                PerCavity = t.Bool(r, "PerCavity"), Gauge = t.Str(r, "Gauge"), DisplayOrder = t.Int(r, "DisplayOrder"), IsActive = t.Bool(r, "IsActive"),
                UpdatedBy = t.IntN(r, "UpdatedBy"),
            });

        t = new Table("DefectCodeRevision");
        foreach (var r in t.Rows)
            db.DefectCodeRevisions.Add(new DefectCodeRevisionRow
            {
                RevisionNo = t.Str(r, "RevisionNo")!, EffectiveDate = D(t.Long(r, "EffectiveDate")), Summary = t.Str(r, "Summary"),
                ApprovedBy = t.IntN(r, "ApprovedBy"), CreatedAt = T(t.Long(r, "CreatedAt")),
            });

        t = new Table("DefectCode");
        foreach (var r in t.Rows)
            db.DefectCodes.Add(new DefectCodeRow
            {
                DefectCode = t.Str(r, "DefectCode")!, NameEn = t.Str(r, "NameEn")!, NameKo = t.Str(r, "NameKo"), DisplayOrder = t.Int(r, "DisplayOrder"),
                ColorHex = t.Str(r, "ColorHex"), RequiresReason = t.Bool(r, "RequiresReason"), IntroducedRevision = t.Str(r, "IntroducedRevision")!,
                PromotedFromReason = t.Str(r, "PromotedFromReason"), IsActive = t.Bool(r, "IsActive"), UpdatedBy = t.IntN(r, "UpdatedBy"),
            });

        t = new Table("ThresholdCode");
        foreach (var r in t.Rows)
            db.ThresholdCodes.Add(new ThresholdCodeRow { ThresholdCode = t.Str(r, "ThresholdCode")!, Unit = t.Str(r, "Unit")!, Description = t.Str(r, "Description")! });

        t = new Table("Threshold");
        foreach (var r in t.Rows)
            db.Thresholds.Add(new ThresholdRow
            {
                ThresholdId = t.Int(r, "ThresholdId"), ThresholdCode = t.Str(r, "ThresholdCode")!, LineId = t.IntN(r, "LineId"), MachineId = t.IntN(r, "MachineId"),
                PartId = t.IntN(r, "PartId"), Value = t.Dec(r, "Value"), Note = t.Str(r, "Note"), UpdatedBy = t.IntN(r, "UpdatedBy"), ValidFrom = T(t.Long(r, "ValidFrom")),
            });

        t = new Table("ProductionTypeCode");
        foreach (var r in t.Rows)
            db.ProductionTypes.Add(new ProductionTypeCodeRow
            {
                ProductionType = t.Str(r, "ProductionType")!, NameEn = t.Str(r, "NameEn")!, NameKo = t.Str(r, "NameKo")!, IsMass = t.Bool(r, "IsMass"), DisplayOrder = t.Int(r, "DisplayOrder"),
            });

        // ------------------------------------------------------------ sec
        t = new Table("Role");
        foreach (var r in t.Rows)
            db.Roles.Add(new RoleRow { RoleCode = t.Str(r, "RoleCode")!, RoleName = t.Str(r, "RoleName")!, Description = t.Str(r, "Description") });

        t = new Table("AppUser");
        foreach (var r in t.Rows)
            db.Users.Add(new AppUserRow
            {
                UserId = t.Int(r, "UserId"), EmployeeNo = t.Str(r, "EmployeeNo")!, DisplayName = t.Str(r, "DisplayName")!, DisplayNameLocal = t.Str(r, "DisplayNameLocal"),
                Email = t.Str(r, "Email"), PreferredLanguage = t.Str(r, "PreferredLanguage")!, IsActive = t.Bool(r, "IsActive"), CreatedAt = T(t.Long(r, "CreatedAt")),
                CreatedBy = t.IntN(r, "CreatedBy"), UpdatedAt = Tn(t.LongN(r, "UpdatedAt")), UpdatedBy = t.IntN(r, "UpdatedBy"),
            });

        t = new Table("UserRole");
        foreach (var r in t.Rows)
            db.UserRoles.Add(new UserRoleRow { UserId = t.Int(r, "UserId"), RoleCode = t.Str(r, "RoleCode")!, GrantedAt = T(t.Long(r, "GrantedAt")), GrantedBy = t.IntN(r, "GrantedBy") });

        t = new Table("UserCredential");
        foreach (var r in t.Rows)
            db.Credentials.Add(new UserCredentialRow
            {
                UserId = t.Int(r, "UserId"), CredentialType = t.Str(r, "CredentialType")!, Pin = DemoPin, UpdatedAt = T(t.Long(r, "UpdatedAt")),
                MustChange = t.Bool(r, "MustChange"), FailedCount = t.Int(r, "FailedCount"), LockedUntil = Tn(t.LongN(r, "LockedUntil")),
            });

        t = new Table("Device");
        foreach (var r in t.Rows)
            db.Devices.Add(new DeviceRow
            {
                DeviceId = t.Guid(r, "DeviceId")!.Value, DeviceType = t.Str(r, "DeviceType")!, DeviceName = t.Str(r, "DeviceName")!, Model = t.Str(r, "Model"),
                SerialNo = t.Str(r, "SerialNo"), AppVersion = t.Str(r, "AppVersion"), IsBlocked = t.Bool(r, "IsBlocked"), BlockedAt = Tn(t.LongN(r, "BlockedAt")),
                BlockedReason = t.Str(r, "BlockedReason"), RegisteredAt = T(t.Long(r, "RegisteredAt")), RegisteredBy = t.IntN(r, "RegisteredBy"),
                LastSeenAt = Tn(t.LongN(r, "LastSeenAt")), LastTemplateSyncAt = Tn(t.LongN(r, "LastTemplateSyncAt")),
            });

        t = new Table("LoginSession");
        foreach (var r in t.Rows)
            db.Sessions.Add(new LoginSessionRow
            {
                SessionId = t.Guid(r, "SessionId")!.Value, UserId = t.Int(r, "UserId"), DeviceId = t.Guid(r, "DeviceId"), Method = (byte)t.Int(r, "Method"),
                StartedAt = T(t.Long(r, "StartedAt")), LastActivityAt = Tn(t.LongN(r, "LastActivityAt")), EndedAt = Tn(t.LongN(r, "EndedAt")),
                EndReason = t.Str(r, "EndReason"), IsOfflineStart = t.Bool(r, "IsOfflineStart"),
            });
        // ------------------------------------------------------------ spc
        var machines = db.Machines.ToDictionary(m => m.MachineId);
        var runs = db.Runs.ToDictionary(x => x.RunId);
        var ctqs = db.Ctqs.ToDictionary(c => c.CtqId);
        {
            var id = insp.Numbers("InspectionId");
            var machineCol = insp.Numbers("MachineId");
            var partCol = insp.Numbers("PartId");
            var runCol = insp.Numbers("RunId");
            var prodDate = insp.Numbers("ProductionDate");
            var inspector = insp.Numbers("InspectorUserId");
            var offline = insp.Numbers("IsOfflineCaptured");
            var voided = insp.Numbers("IsVoided");
            var updatedAt = insp.Numbers("UpdatedAt");
            var updatedBy = insp.Numbers("UpdatedBy");
            var (shiftCodes, shiftDict) = insp.Strings("ShiftCode");
            var (sourceCodes, sourceDict) = insp.Strings("Source");
            var (typeCodes, typeDict) = insp.Strings("ProductionType");
            var (noteCodes, noteDict) = insp.Strings("Note");
            var (voidCodes, voidDict) = insp.Strings("VoidReason");
            var (reasonCodes, reasonDict) = insp.Strings("ChangeReason");
            var session = insp.Guids("SessionId");
            var device = insp.Guids("DeviceId");
            string? S(int[] codes, string[] dict, int i) => codes[i] < 0 ? null : dict[codes[i]];
            int? N(double v) => double.IsNaN(v) ? null : (int)v;
            var dates = new Dictionary<long, DateOnly>();
            db.Inspections.Capacity = insp.Count + 20_000;
            for (var i = 0; i < insp.Count; i++)
            {
                var at = T((long)inspectedAt[i]);
                var machineId = (int)machineCol[i];
                long? runId = double.IsNaN(runCol[i]) ? null : (long)runCol[i];
                var source = S(sourceCodes, sourceDict, i)!;
                var inspectionId = (long)id[i];
                var pd = (long)prodDate[i];
                if (!dates.TryGetValue(pd, out var date))
                    dates[pd] = date = D(pd);
                var row = new InspectionRow
                {
                    InspectionId = inspectionId, ClientGuid = StableGuid(inspectionId), LineId = machines[machineId].LineId, MachineId = machineId,
                    PartId = (int)partCol[i], RunId = runId, MoldCode = runId is { } rid && runs.TryGetValue(rid, out var run) ? run.MoldCode : null,
                    ShiftCode = S(shiftCodes, shiftDict, i)!, ProductionDate = date, InspectedAt = at,
                    ReceivedAt = at.AddSeconds(source == "MES" ? 40 : 3), Source = source,
                    ProductionType = S(typeCodes, typeDict, i) ?? "MASS", InspectorUserId = N(inspector[i]),
                    SessionId = session[i], DeviceId = device[i], IsOfflineCaptured = offline[i] == 1,
                    Note = S(noteCodes, noteDict, i), IsVoided = voided[i] == 1, VoidReason = S(voidCodes, voidDict, i),
                    UpdatedAt = double.IsNaN(updatedAt[i]) ? null : T((long)updatedAt[i]), UpdatedBy = N(updatedBy[i]), ChangeReason = S(reasonCodes, reasonDict, i),
                };
                db.Inspections.Add(row);
                db.InspectionById[row.InspectionId] = row;
            }
        }

        long nextMeasurement = 0, nextDefect = 0;
        {
            t = new Table("Measurement");
            var parent = t.Numbers("InspectionId");
            var ctqCol = t.Numbers("CtqId");
            var sample = t.Numbers("SampleNo");
            var cavity = t.Numbers("CavityNo");
            var value = t.Numbers("Value");
            var confirmed = t.Numbers("OutOfSpecConfirmed");
            InspectionRow? i = null;
            for (var r = 0; r < t.Count; r++)
            {
                // 내보내는 동안 개발 DB 데모가 계속 쌓으므로 부모가 없는 행은 건너뛴다
                var pid = (long)parent[r];
                if ((i is null || i.InspectionId != pid) && !db.InspectionById.TryGetValue(pid, out i))
                    continue;
                var ctq = ctqs[(int)ctqCol[r]];
                i.Measurements.Add(new MeasurementRow
                {
                    MeasurementId = ++nextMeasurement, InspectionId = pid, CtqId = ctq.CtqId, SampleNo = (byte)sample[r],
                    CavityNo = double.IsNaN(cavity[r]) ? null : (byte)cavity[r], Value = Table.ToDec(value[r]), LslSnapshot = ctq.Lsl, UslSnapshot = ctq.Usl,
                    OutOfSpecConfirmed = confirmed[r] == 1,
                });
            }
        }

        {
            t = new Table("DefectEntry");
            var parent = t.Numbers("InspectionId");
            var qty = t.Numbers("Qty");
            var cavity = t.Numbers("CavityNo");
            var (codeCodes, codeDict) = t.Strings("DefectCode");
            var (reasonCodes, reasonDict) = t.Strings("Reason");
            for (var r = 0; r < t.Count; r++)
            {
                if (!db.InspectionById.TryGetValue((long)parent[r], out var i))
                    continue;
                i.Defects.Add(new DefectEntryRow
                {
                    DefectEntryId = ++nextDefect, InspectionId = i.InspectionId, DefectCode = codeDict[codeCodes[r]], Qty = (int)qty[r],
                    CavityNo = double.IsNaN(cavity[r]) ? null : (byte)cavity[r], Reason = reasonCodes[r] < 0 ? null : reasonDict[reasonCodes[r]],
                });
            }
        }        // 시각순 정렬 (내보내기가 이미 시각순이면 건너뛴다)
        static int ByTime(InspectionRow a, InspectionRow b) => a.InspectedAt != b.InspectedAt ? a.InspectedAt.CompareTo(b.InspectedAt) : a.InspectionId.CompareTo(b.InspectionId);
        var sorted = true;
        for (var k = 1; k < db.Inspections.Count && sorted; k++)
            sorted = ByTime(db.Inspections[k - 1], db.Inspections[k]) <= 0;
        if (!sorted)
            db.Inspections.Sort(ByTime);
        t = new Table("ControlLimit");
        foreach (var r in t.Rows)
            db.ControlLimits.Add(new ControlLimitRow
            {
                ControlLimitId = t.Int(r, "ControlLimitId"), PartId = t.Int(r, "PartId"), CtqId = t.Int(r, "CtqId"), MachineId = t.IntN(r, "MachineId"),
                CavityNo = (byte?)t.IntN(r, "CavityNo"), ChartType = t.Str(r, "ChartType")!, SubgroupSize = (byte)t.Int(r, "SubgroupSize"),
                CenterX = t.Dec(r, "CenterX"), UclX = t.Dec(r, "UclX"), LclX = t.Dec(r, "LclX"), CenterDispersion = t.Dec(r, "CenterDispersion"),
                UclDispersion = t.Dec(r, "UclDispersion"), LclDispersion = t.Dec(r, "LclDispersion"), SigmaWithin = t.DecN(r, "SigmaWithin"),
                Method = t.Str(r, "Method")!, BasisFrom = Tn(t.LongN(r, "BasisFrom")), BasisTo = Tn(t.LongN(r, "BasisTo")), BasisSubgroups = t.IntN(r, "BasisSubgroups"),
                EffectiveFrom = T(t.Long(r, "EffectiveFrom")), EffectiveTo = Tn(t.LongN(r, "EffectiveTo")), Status = t.Str(r, "Status")!,
                ApprovedBy = t.IntN(r, "ApprovedBy"), ApprovedAt = Tn(t.LongN(r, "ApprovedAt")), Note = t.Str(r, "Note"), CreatedBy = t.IntN(r, "CreatedBy"),
                CreatedAt = T(t.Long(r, "CreatedAt")),
            });

        t = new Table("ProductionOutput");
        foreach (var r in t.Rows)
            db.Outputs.Add(new ProductionOutputRow
            {
                OutputId = t.Long(r, "OutputId"), ProductionDate = D(t.Long(r, "ProductionDate")), ShiftCode = t.Str(r, "ShiftCode")!, LineId = t.Int(r, "LineId"),
                MachineId = t.Int(r, "MachineId"), PartId = t.Int(r, "PartId"), ProducedQty = t.Int(r, "ProducedQty"), Source = t.Str(r, "Source")!,
                SourceKey = t.Str(r, "SourceKey"), LoadedAt = T(t.Long(r, "LoadedAt")),
            });

        t = new Table("Event4M");
        foreach (var r in t.Rows)
            db.Events4M.Add(new Event4MRow
            {
                EventId = t.Long(r, "EventId"), ClientGuid = Guid.NewGuid(), MachineId = t.Int(r, "MachineId"), PartId = t.IntN(r, "PartId"),
                Category = t.Str(r, "Category")!, EventType = t.Str(r, "EventType")!, OccurredAt = T(t.Long(r, "OccurredAt")), Description = t.Str(r, "Description"),
                Source = t.Str(r, "Source")!, CreatedBy = t.IntN(r, "CreatedBy"), CreatedAt = T(t.Long(r, "CreatedAt")),
            });

        t = new Table("ReportNote");
        foreach (var r in t.Rows)
            db.ReportNotes.Add(new ReportNoteRow
            {
                ReportNoteId = t.Int(r, "ReportNoteId"), ProductionDate = D(t.Long(r, "ProductionDate")), LineId = t.IntN(r, "LineId"), Note = t.Str(r, "Note")!,
                UpdatedBy = t.Int(r, "UpdatedBy"), UpdatedAt = T(t.Long(r, "UpdatedAt")),
            });

        // ------------------------------------------------------------ alm
        t = new Table("AlarmRule");
        foreach (var r in t.Rows)
            db.AlarmRules.Add(new AlarmRuleRow
            {
                RuleCode = t.Str(r, "RuleCode")!, NameEn = t.Str(r, "NameEn")!, NameKo = t.Str(r, "NameKo")!, Category = t.Str(r, "Category")!,
                DefaultSeverity = t.Str(r, "DefaultSeverity")!, IsEnabled = t.Bool(r, "IsEnabled"), Description = t.Str(r, "Description"),
            });

        t = new Table("Alarm");
        foreach (var r in t.Rows)
            db.AddAlarm(new AlarmRow
            {
                AlarmId = t.Long(r, "AlarmId"), AlarmGuid = Guid.NewGuid(), DedupeKey = t.Str(r, "DedupeKey")!, RuleCode = t.Str(r, "RuleCode")!,
                Severity = t.Str(r, "Severity")!, LineId = t.IntN(r, "LineId"), MachineId = t.IntN(r, "MachineId"), PartId = t.IntN(r, "PartId"),
                CtqId = t.IntN(r, "CtqId"), CavityNo = (byte?)t.IntN(r, "CavityNo"), DefectCode = t.Str(r, "DefectCode"), InspectionId = t.LongN(r, "InspectionId"),
                ControlLimitId = t.IntN(r, "ControlLimitId"), ProductionDate = t.LongN(r, "ProductionDate") is { } pd ? D(pd) : null,
                ObservedValue = t.DecN(r, "ObservedValue"), LimitValue = t.DecN(r, "LimitValue"), Message = t.Str(r, "Message")!,
                OccurredAt = T(t.Long(r, "OccurredAt")), Status = t.Str(r, "Status")!, AssigneeUserId = t.IntN(r, "AssigneeUserId"), AckBy = t.IntN(r, "AckBy"),
                AckAt = Tn(t.LongN(r, "AckAt")), ClosedBy = t.IntN(r, "ClosedBy"), ClosedAt = Tn(t.LongN(r, "ClosedAt")),
            });

        t = new Table("AlarmNote");
        foreach (var r in t.Rows)
            db.AlarmNotes.Add(new AlarmNoteRow
            {
                AlarmNoteId = t.Long(r, "AlarmNoteId"), AlarmId = t.Long(r, "AlarmId"), NoteText = t.Str(r, "NoteText")!, CreatedBy = t.Int(r, "CreatedBy"),
                CreatedAt = T(t.Long(r, "CreatedAt")),
            });

        t = new Table("RecipientGroup");
        foreach (var r in t.Rows)
            db.RecipientGroups.Add(new RecipientGroupRow
            {
                GroupId = t.Int(r, "GroupId"), GroupCode = t.Str(r, "GroupCode")!, GroupName = t.Str(r, "GroupName")!, TeamsWebhookRef = t.Str(r, "TeamsWebhookRef"),
                IsActive = t.Bool(r, "IsActive"), UpdatedBy = t.IntN(r, "UpdatedBy"),
            });

        t = new Table("RecipientGroupMember");
        foreach (var r in t.Rows)
            db.RecipientGroupMembers.Add(new RecipientGroupMemberRow
            {
                MemberId = t.Int(r, "MemberId"), GroupId = t.Int(r, "GroupId"), UserId = t.IntN(r, "UserId"), ExternalEmail = t.Str(r, "ExternalEmail"),
                AddedBy = t.IntN(r, "AddedBy"), AddedAt = T(t.Long(r, "AddedAt")),
            });

        t = new Table("AlarmRouting");
        foreach (var r in t.Rows)
            db.AlarmRoutings.Add(new AlarmRoutingRow
            {
                RoutingId = t.Int(r, "RoutingId"), RuleCode = t.Str(r, "RuleCode")!, MinSeverity = t.Str(r, "MinSeverity")!, LineId = t.IntN(r, "LineId"),
                GroupId = t.Int(r, "GroupId"), Channel = t.Str(r, "Channel")!, IsActive = t.Bool(r, "IsActive"),
            });

        t = new Table("Notification");
        foreach (var r in t.Rows)
            db.Notifications.Add(new NotificationRow
            {
                NotificationId = t.Long(r, "NotificationId"), AlarmId = t.Long(r, "AlarmId"), RoutingId = t.IntN(r, "RoutingId"), Channel = t.Str(r, "Channel")!,
                Target = t.Str(r, "Target")!, Status = t.Str(r, "Status")!, Attempts = t.Int(r, "Attempts"), NextAttemptAt = T(t.Long(r, "NextAttemptAt")),
                LastError = t.Str(r, "LastError"), CreatedAt = T(t.Long(r, "CreatedAt")), SentAt = Tn(t.LongN(r, "SentAt")),
            });
        db.SyncIdentities();
        SnapshotJs.Release();
        return new Result(dataEnd + shift, shift, db.Inspections.Count);
    }

    /// <summary>
    /// 한 표의 열을 JS(snapshot.js)에서 배열째 받아 온다. 행은 0부터의 번호.
    /// 숫자·불리언은 double (null = NaN), 문자열은 사전 + 코드 (null = -1).
    /// </summary>
    private sealed class Table(string name)
    {
        private readonly Dictionary<string, double[]> _nums = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int[] Codes, string[] Dict)> _strs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid?[]> _guids = new(StringComparer.Ordinal);

        public int Count { get; } = SnapshotJs.RowCount(name);

        public IEnumerable<int> Rows => Enumerable.Range(0, Count);

        public double[] Numbers(string col)
        {
            if (!_nums.TryGetValue(col, out var a))
                _nums[col] = a = SnapshotJs.Numbers(name, col);
            return a;
        }

        public (int[] Codes, string[] Dict) Strings(string col)
        {
            if (!_strs.TryGetValue(col, out var s))
            {
                var codes = SnapshotJs.StringCodes(name, col);
                _strs[col] = s = (codes, SnapshotJs.StringDict(name, col));
            }
            return s;
        }

        /// <summary>Guid 열: 서로 다른 값만 한 번씩 해석</summary>
        public Guid?[] Guids(string col)
        {
            if (_guids.TryGetValue(col, out var g))
                return g;
            var (codes, dict) = Strings(col);
            var parsed = dict.Select(x => (Guid?)System.Guid.Parse(x)).ToArray();
            g = new Guid?[codes.Length];
            for (var i = 0; i < codes.Length; i++)
                g[i] = codes[i] < 0 ? null : parsed[codes[i]];
            return _guids[col] = g;
        }

        public string? Str(int row, string col) { var (c, d) = Strings(col); return c[row] < 0 ? null : d[c[row]]; }
        public int Int(int row, string col) => (int)Numbers(col)[row];
        public int? IntN(int row, string col) { var v = Numbers(col)[row]; return double.IsNaN(v) ? null : (int)v; }
        public long Long(int row, string col) => (long)Numbers(col)[row];
        public long? LongN(int row, string col) { var v = Numbers(col)[row]; return double.IsNaN(v) ? null : (long)v; }
        public decimal Dec(int row, string col) => ToDec(Numbers(col)[row]);
        public decimal? DecN(int row, string col) { var v = Numbers(col)[row]; return double.IsNaN(v) ? null : ToDec(v); }
        public bool Bool(int row, string col) => Numbers(col)[row] != 0;
        public bool? BoolN(int row, string col) { var v = Numbers(col)[row]; return double.IsNaN(v) ? null : v != 0; }
        public Guid? Guid(int row, string col) => Guids(col)[row];

        /// <summary>DECIMAL(18,6) 값: double 로 왔으므로 6자리로 되돌린다</summary>
        public static decimal ToDec(double v) => Math.Round((decimal)v, 6);
    }
}

/// <summary>wwwroot/js/snapshot.js</summary>
internal static partial class SnapshotJs
{
    public const string Module = "spc-snapshot";

    [System.Runtime.InteropServices.JavaScript.JSImport("load", Module)]
    public static partial Task<double> Load(string url);

    [System.Runtime.InteropServices.JavaScript.JSImport("release", Module)]
    public static partial void Release();

    [System.Runtime.InteropServices.JavaScript.JSImport("rowCount", Module)]
    public static partial int RowCount(string table);

    [System.Runtime.InteropServices.JavaScript.JSImport("numbers", Module)]
    [return: System.Runtime.InteropServices.JavaScript.JSMarshalAs<System.Runtime.InteropServices.JavaScript.JSType.Array<System.Runtime.InteropServices.JavaScript.JSType.Number>>]
    public static partial double[] Numbers(string table, string column);

    [System.Runtime.InteropServices.JavaScript.JSImport("stringCodes", Module)]
    [return: System.Runtime.InteropServices.JavaScript.JSMarshalAs<System.Runtime.InteropServices.JavaScript.JSType.Array<System.Runtime.InteropServices.JavaScript.JSType.Number>>]
    public static partial int[] StringCodes(string table, string column);

    [System.Runtime.InteropServices.JavaScript.JSImport("stringDict", Module)]
    [return: System.Runtime.InteropServices.JavaScript.JSMarshalAs<System.Runtime.InteropServices.JavaScript.JSType.Array<System.Runtime.InteropServices.JavaScript.JSType.String>>]
    public static partial string[] StringDict(string table, string column);
}