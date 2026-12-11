/*
  032. 분석용 뷰  (FR-SPC-01·04·05, FR-DB-01·04)
  - 무효(IsVoided) 검사는 모든 뷰에서 제외
  - 관리도·공정능력은 양산(IsMass = 1)만 사용 (FR-TB-07)
  - 불량 집계는 생산 구분을 컬럼으로 남겨 화면에서 거를 수 있게 한다
*/

/* 부분군: 검사 1회 × CTQ × 캐비티. n=1 이면 Range/StdDev 는 의미 없음 → I-MR 은 화면에서 LAG 로 MR 계산 */
CREATE OR ALTER VIEW spc.vSubgroup
AS
SELECT  i.InspectionId,
        i.PlantCode, i.LineId, i.MachineId, i.PartId, m.CtqId, m.CavityNo,
        i.InspectedAt, i.ProductionDate, i.ShiftCode, i.Source, i.InspectorUserId, i.MoldCode,
        COUNT_BIG(*)                          AS SampleCount,
        AVG(m.Value)                          AS MeanValue,
        MAX(m.Value) - MIN(m.Value)           AS RangeValue,
        STDEV(m.Value)                        AS StdDevValue,
        MIN(m.Value)                          AS MinValue,
        MAX(m.Value)                          AS MaxValue,
        SUM(CAST(m.IsOutOfSpec AS INT))       AS OutOfSpecCount
FROM spc.Inspection AS i
JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType AND p.IsMass = 1
JOIN spc.Measurement AS m ON m.InspectionId = i.InspectionId
WHERE i.IsVoided = 0
GROUP BY i.InspectionId, i.PlantCode, i.LineId, i.MachineId, i.PartId, m.CtqId, m.CavityNo,
         i.InspectedAt, i.ProductionDate, i.ShiftCode, i.Source, i.InspectorUserId, i.MoldCode;
GO

/* 불량 수량: 일자·교대·설비·품번·유형·검사원 단위 (파레토·드릴다운) */
CREATE OR ALTER VIEW spc.vDefectDaily
AS
SELECT  i.PlantCode, i.ProductionDate, i.ShiftCode, i.LineId, i.MachineId, i.PartId,
        i.ProductionType, i.InspectorUserId, d.DefectCode,
        SUM(d.Qty)          AS DefectQty,
        COUNT_BIG(*)        AS EntryCount
FROM spc.Inspection AS i
JOIN spc.DefectEntry AS d ON d.InspectionId = i.InspectionId
WHERE i.IsVoided = 0 AND d.Qty > 0
GROUP BY i.PlantCode, i.ProductionDate, i.ShiftCode, i.LineId, i.MachineId, i.PartId,
         i.ProductionType, i.InspectorUserId, d.DefectCode;
GO

/* 불량률 = 불량수량 ÷ 생산실적 (FR-SPC-04). 실적 없는 불량, 불량 없는 실적 모두 남긴다 */
CREATE OR ALTER VIEW spc.vDefectRateDaily
AS
WITH def AS
(
    SELECT PlantCode, ProductionDate, ShiftCode, LineId, MachineId, PartId, SUM(DefectQty) AS DefectQty
    FROM spc.vDefectDaily
    GROUP BY PlantCode, ProductionDate, ShiftCode, LineId, MachineId, PartId
)
SELECT  COALESCE(o.PlantCode, d.PlantCode)           AS PlantCode,
        COALESCE(o.ProductionDate, d.ProductionDate) AS ProductionDate,
        COALESCE(o.ShiftCode, d.ShiftCode)           AS ShiftCode,
        COALESCE(o.LineId, d.LineId)                 AS LineId,
        COALESCE(o.MachineId, d.MachineId)           AS MachineId,
        COALESCE(o.PartId, d.PartId)                 AS PartId,
        o.ProducedQty,
        ISNULL(d.DefectQty, 0)                       AS DefectQty,
        CAST(CASE WHEN o.ProducedQty > 0 THEN 100.0 * ISNULL(d.DefectQty, 0) / o.ProducedQty END AS DECIMAL(9, 4)) AS DefectRatePct,
        CAST(CASE WHEN o.OutputId IS NULL THEN 1 ELSE 0 END AS BIT) AS IsOutputMissing
FROM spc.ProductionOutput AS o
FULL OUTER JOIN def AS d
  ON  d.PlantCode = o.PlantCode AND d.ProductionDate = o.ProductionDate AND d.ShiftCode = o.ShiftCode
  AND d.MachineId = o.MachineId AND d.PartId = o.PartId;
GO

/* AA(상세 사유 필수 코드) 사유 집계 → 반복 사유를 신규 코드로 승격할 근거 (FR-MD-05) */
CREATE OR ALTER VIEW spc.vOtherReason
AS
SELECT  i.PlantCode, d.DefectCode,
        LOWER(LTRIM(RTRIM(d.Reason))) AS ReasonKey,
        MIN(d.Reason)                 AS SampleReason,
        COUNT_BIG(*)                  AS EntryCount,
        SUM(d.Qty)                    AS DefectQty,
        MIN(i.ProductionDate)         AS FirstDate,
        MAX(i.ProductionDate)         AS LastDate
FROM spc.DefectEntry AS d
JOIN spc.Inspection AS i ON i.InspectionId = d.InspectionId
JOIN mst.DefectCode AS c ON c.PlantCode = d.PlantCode AND c.DefectCode = d.DefectCode
WHERE i.IsVoided = 0 AND d.Qty > 0 AND c.RequiresReason = 1
GROUP BY i.PlantCode, d.DefectCode, LOWER(LTRIM(RTRIM(d.Reason)));
GO

/* 현재 관리한계: 설비·캐비티 전용 한계가 있으면 그것을, 없으면 공통 한계 */
CREATE OR ALTER FUNCTION spc.fnCurrentControlLimit (@CtqId INT, @MachineId INT, @CavityNo TINYINT)
RETURNS TABLE
AS
RETURN
    SELECT TOP (1) cl.*
    FROM spc.ControlLimit AS cl
    WHERE cl.CtqId = @CtqId
      AND cl.Status = 'APPROVED' AND cl.EffectiveTo IS NULL
      AND (cl.MachineId IS NULL OR cl.MachineId = @MachineId)
      AND (cl.CavityNo IS NULL OR cl.CavityNo = @CavityNo)
    ORDER BY CASE WHEN cl.MachineId IS NOT NULL THEN 2 ELSE 0 END
           + CASE WHEN cl.CavityNo IS NOT NULL THEN 1 ELSE 0 END DESC;
GO
