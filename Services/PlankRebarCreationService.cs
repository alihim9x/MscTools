using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    public class RebarCreationResult
    {
        public bool Success { get; set; }
        public int CreatedCount { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<string> CreatedLayerSummaries { get; set; } = new();
        public List<string> Notes { get; set; } = new(); // cảnh báo / thông tin hiển thị trong log kết quả
    }

    public static class PlankRebarCreationService
    {
        private const double MmToFeet = 1.0 / 304.8;

        private static Rebar? CreateRebarInstance(
            Document doc,
            RebarStyle style,
            RebarBarType barType,
            Element hostElement,
            XYZ norm,
            IList<Curve> curves)
        {
#if REVIT2027
            var termData = new BarTerminationsData(doc);
            return Rebar.CreateFromCurves(doc, style, barType, hostElement, norm, curves, termData, true, true);
#else
            return Rebar.CreateFromCurves(doc, style, barType, null, null, hostElement, norm, curves,
                RebarHookOrientation.Right, RebarHookOrientation.Right, true, true);
#endif
        }

        private static bool IsAssignedEdgeSkewed(List<PlankPoint2D>? poly, int edgeIdx, bool isTransverseBar)
        {
            if (poly == null || poly.Count < 3 || edgeIdx < 0 || edgeIdx >= poly.Count) return false;
            var a = poly[edgeIdx];
            var b = poly[(edgeIdx + 1) % poly.Count];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return false;
            return isTransverseBar ? (Math.Abs(dy / len) > 0.03) : (Math.Abs(dx / len) > 0.03);
        }

        private static bool ShouldEnableVaryingForItem(PlankGeometryModel model, PlankRebarConfigItem item)
        {
            bool isTopLayer = item.Layer.StartsWith("T");
            var targetPoly = (isTopLayer && model.HasSteppedTop && model.TopHighPlanPolygon != null && model.TopHighPlanPolygon.Count >= 3)
                ? model.TopHighPlanPolygon
                : model.PlanPolygon;
            bool isTrans = item.Direction == "Transverse";
            if (item.AssignedEdgeLeftIndex >= 0 || item.AssignedEdgeRightIndex >= 0)
            {
                return IsAssignedEdgeSkewed(targetPoly, item.AssignedEdgeLeftIndex, isTrans)
                    || IsAssignedEdgeSkewed(targetPoly, item.AssignedEdgeRightIndex, isTrans);
            }
            return model.IsSkewedPlan;
        }

        private static bool TryComputePerpOffsetEdgeBarEnd3D(
            List<PlankPoint2D>? poly,
            int edgeIdx,
            double offsetMm,
            bool isTransverseBar,
            double barFixedCoord,
            out double barEndCoord)
        {
            barEndCoord = 0;
            if (poly == null || poly.Count < 3 || edgeIdx < 0 || edgeIdx >= poly.Count) return false;

            int n = poly.Count;
            double area = 0;
            for (int i = 0; i < n; i++)
            {
                var p1 = poly[i];
                var p2 = poly[(i + 1) % n];
                area += p1.X * p2.Y - p2.X * p1.Y;
            }
            var a = poly[edgeIdx];
            var b = poly[(edgeIdx + 1) % n];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return false;

            double sign = area >= 0 ? 1.0 : -1.0;
            double nOutX = sign * dy / len;
            double nOutY = -sign * dx / len;
            double ax = a.X + offsetMm * nOutX;
            double ay = a.Y + offsetMm * nOutY;
            double bx = b.X + offsetMm * nOutX;
            double by = b.Y + offsetMm * nOutY;

            if (isTransverseBar)
            {
                if (Math.Abs(bx - ax) < 1e-4) return false;
                double t = (barFixedCoord - ax) / (bx - ax);
                barEndCoord = ay + t * (by - ay);
            }
            else
            {
                if (Math.Abs(by - ay) < 1e-4) return false;
                double t = (barFixedCoord - ay) / (by - ay);
                barEndCoord = ax + t * (bx - ax);
            }
            return true;
        }

        private static int FindClosestPolygonEdgeAtScanline(
            List<PlankPoint2D>? poly,
            bool isTransverseBar,
            double barFixedCoord,
            bool findMinSide)
        {
            if (poly == null || poly.Count < 3) return -1;
            int n = poly.Count;
            int bestIdx = -1;
            double bestVal = findMinSide ? double.MaxValue : double.MinValue;
            for (int i = 0; i < n; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % n];
                double ax = isTransverseBar ? a.X : a.Y;
                double ay = isTransverseBar ? a.Y : a.X;
                double bx = isTransverseBar ? b.X : b.Y;
                double by = isTransverseBar ? b.Y : b.X;
                if (Math.Abs(ax - bx) < 1e-4) continue;
                double minX = Math.Min(ax, bx) - 0.5;
                double maxX = Math.Max(ax, bx) + 0.5;
                if (barFixedCoord >= minX && barFixedCoord <= maxX)
                {
                    double t = Math.Max(0.0, Math.Min(1.0, (barFixedCoord - ax) / (bx - ax)));
                    double hit = ay + t * (by - ay);
                    if (findMinSide ? (hit < bestVal) : (hit > bestVal))
                    {
                        bestVal = hit;
                        bestIdx = i;
                    }
                }
            }
            return bestIdx;
        }

        private static XYZ? GetEdgeOutwardNormal3D(List<PlankPoint2D>? poly, int edgeIdx, XYZ dirL, XYZ dirW)
        {
            if (poly == null || poly.Count < 3 || edgeIdx < 0 || edgeIdx >= poly.Count) return null;
            int n = poly.Count;
            double area = 0;
            for (int i = 0; i < n; i++)
            {
                var p1 = poly[i];
                var p2 = poly[(i + 1) % n];
                area += p1.X * p2.Y - p2.X * p1.Y;
            }
            var a = poly[edgeIdx];
            var b = poly[(edgeIdx + 1) % n];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return null;
            double sign = area >= 0 ? 1.0 : -1.0;
            double nu = sign * dy / len;
            double nv = -sign * dx / len;
            return (nu * dirL + nv * dirW).Normalize();
        }

        private static void ClampSkewedRangeToMinSpan(
            List<PlankPoint2D> poly,
            bool fixX_scanY,
            double minSpanMm,
            ref double rangeStart,
            ref double rangeEnd)
        {
            if (poly == null || poly.Count < 3 || rangeEnd <= rangeStart) return;
            double step = 10.0;
            while (rangeEnd - rangeStart > minSpanMm)
            {
                if (IntersectScanlineWithPolygon(poly, fixX_scanY, rangeStart, out double a, out double b) && (b - a) >= minSpanMm)
                    break;
                rangeStart += step;
            }
            while (rangeEnd - rangeStart > minSpanMm)
            {
                if (IntersectScanlineWithPolygon(poly, fixX_scanY, rangeEnd, out double a, out double b) && (b - a) >= minSpanMm)
                    break;
                rangeEnd -= step;
            }
        }

        private static void EnableVaryingShapeDrivenRebar(
            Document doc,
            Rebar rebar,
            Element hostElement,
            PlankGeometryModel model,
            PlankRebarConfigItem item,
            XYZ dirL,
            XYZ dirW,
            XYZ dirH,
            double sampleCoordMm,
            bool skipLeftEndConstraint = false,
            bool skipRightEndConstraint = false)
        {
            if (rebar == null || hostElement == null) return;
            try
            {
                // 1. Bật chế độ Varying Rebar Set TRƯỚC khi gán constraint
                var accessor = rebar.GetShapeDrivenAccessor();
                if (accessor != null)
                {
                    accessor.UseRebarConstraintsToProduceVaryingBars = true;
                }

                var cm = rebar.GetRebarConstraintsManager();
                if (cm != null)
                {
                    var handles = cm.GetAllHandles();
                    if (handles != null)
                    {
                        bool isTopLayer = item.Layer.StartsWith("T");
                        var targetPoly = (isTopLayer && model.HasSteppedTop && model.TopHighPlanPolygon != null && model.TopHighPlanPolygon.Count >= 3)
                            ? model.TopHighPlanPolygon
                            : model.PlanPolygon;

                        bool hasHookLeft = !string.IsNullOrEmpty(item.HookTypeLeft) && item.HookTypeLeft != "None";
                        bool hasHookRight = !string.IsNullOrEmpty(item.HookTypeRight) && item.HookTypeRight != "None";
                        XYZ targetPlaneNormal = isTopLayer ? dirH : -dirH;

                        XYZ refBasePt = model.BottomCenterPoint != null && !model.BottomCenterPoint.IsAlmostEqualTo(XYZ.Zero)
                            ? model.BottomCenterPoint
                            : model.Origin;

                        foreach (var handle in handles)
                        {
                            var hType = handle.GetHandleType();
                            if (hType != RebarHandleType.StartOfBar &&
                                hType != RebarHandleType.EndOfBar &&
                                hType != RebarHandleType.Edge)
                                continue;

                            // Đầu mút móc (StartOfBar/EndOfBar khi có móc) hoặc đầu đã bẻ vát mép cố định không gắn lại constraint
                            if (hType == RebarHandleType.StartOfBar && (hasHookLeft || skipLeftEndConstraint)) continue;
                            if (hType == RebarHandleType.EndOfBar && (hasHookRight || skipRightEndConstraint)) continue;

                            var candidates = cm.GetConstraintCandidatesForHandle(handle, hostElement.Id);
                            if (candidates == null || candidates.Count == 0) continue;

                            // Ưu tiên khóa thanh ngang đáy/đỉnh (Edge) xuống Mặt Đáy (hoặc Mặt Đỉnh) để thép không bay lên trời theo mặt vát 45°
                            if (hType == RebarHandleType.Edge)
                            {
                                RebarConstraint? planeBest = null;
                                double bestPlaneDist = double.MaxValue;
                                foreach (var cand in candidates)
                                {
                                    if (!cand.IsToCover() && cand.GetConstraintType() != RebarConstraintType.FixedDistanceToHostFace)
                                        continue;
                                    try
                                    {
                                        Transform faceTransform = Transform.Identity;
                                        var face = cand.GetTargetHostFaceAndTransform(0, faceTransform);
                                        if (face is PlanarFace pf)
                                        {
                                            XYZ worldNormal = (faceTransform != null ? faceTransform.OfVector(pf.FaceNormal) : pf.FaceNormal).Normalize();
                                            if (worldNormal.DotProduct(targetPlaneNormal) > 0.9)
                                            {
                                                double d = cand.IsToCover()
                                                    ? Math.Abs(cand.GetDistanceToTargetCover())
                                                    : Math.Abs(cand.GetDistanceToTargetHostFace());
                                                if (d < bestPlaneDist)
                                                {
                                                    bestPlaneDist = d;
                                                    planeBest = cand;
                                                }
                                            }
                                        }
                                    }
                                    catch (Exception exPlane)
                                    {
                                        Debug.WriteLine($"[EnableVaryingShapeDrivenRebar.Plane] {exPlane.Message}");
                                    }
                                }
                                if (planeBest != null && bestPlaneDist < 1.0) // < ~300mm từ mặt đáy/đỉnh
                                {
                                    cm.SetPreferredConstraint(planeBest);
                                    continue;
                                }
                                if (!hasHookLeft && !hasHookRight) continue;
                            }

                            bool isTrans = item.Direction == "Transverse";
                            int effLeftEdgeIdx = item.AssignedEdgeLeftIndex >= 0
                                ? item.AssignedEdgeLeftIndex
                                : FindClosestPolygonEdgeAtScanline(targetPoly, isTrans, sampleCoordMm, true);
                            int effRightEdgeIdx = item.AssignedEdgeRightIndex >= 0
                                ? item.AssignedEdgeRightIndex
                                : FindClosestPolygonEdgeAtScanline(targetPoly, isTrans, sampleCoordMm, false);

                            var targetsToCheck = new List<(int edgeIdx, double rawOffsetMm)>();
                            if (hType == RebarHandleType.StartOfBar)
                                targetsToCheck.Add((effLeftEdgeIdx, item.EndOffsetLeftMm));
                            else if (hType == RebarHandleType.EndOfBar)
                                targetsToCheck.Add((effRightEdgeIdx, item.EndOffsetRightMm));
                            else
                            {
                                if (hasHookLeft && effLeftEdgeIdx >= 0)
                                    targetsToCheck.Add((effLeftEdgeIdx, item.EndOffsetLeftMm));
                                if (hasHookRight && effRightEdgeIdx >= 0)
                                    targetsToCheck.Add((effRightEdgeIdx, item.EndOffsetRightMm));
                            }

                            if (targetsToCheck.Count == 0) continue;

                            RebarConstraint? matchedBest = null;
                            double matchedRawOffsetMm = 0;
                            XYZ? matchedNormal3D = null;
                            double bestOverallErr = double.MaxValue;

                            foreach (var (edgeIdx, rawOffsetMm) in targetsToCheck)
                            {
                                XYZ? targetNormal3D = GetEdgeOutwardNormal3D(targetPoly, edgeIdx, dirL, dirW);
                                if (targetNormal3D == null) continue;

                                var eA = targetPoly[edgeIdx];
                                var eB = targetPoly[(edgeIdx + 1) % targetPoly.Count];
                                double midU = (eA.X + eB.X) * 0.5;
                                double midV = (eA.Y + eB.Y) * 0.5;
                                XYZ expectedEdgePt = refBasePt + (midU * MmToFeet) * dirL + (midV * MmToFeet) * dirW;
                                double expectedProj = (expectedEdgePt - refBasePt).DotProduct(targetNormal3D);

                                double expectedAbsDistFt = Math.Abs(rawOffsetMm) * MmToFeet;
                                RebarConstraint? best = null;
                                double bestDot = -1.0;
                                double bestPlanePosErr = double.MaxValue;

                                foreach (var cand in candidates)
                                {
                                    bool isHostFaceOrCover = cand.IsToCover() || cand.GetConstraintType() == RebarConstraintType.FixedDistanceToHostFace;
                                    if (!isHostFaceOrCover) continue;

                                    double curAbsDist = cand.IsToCover()
                                        ? Math.Abs(cand.GetDistanceToTargetCover())
                                        : Math.Abs(cand.GetDistanceToTargetHostFace());

                                    // Với Edge (nhánh đứng móc) khi thanh có 2 đầu móc, lọc mặt có khoảng cách gần đúng nhánh móc đó để không gán nhầm 2 nhánh vào cùng 1 mặt
                                    if (hType == RebarHandleType.Edge && targetsToCheck.Count > 1 && Math.Abs(curAbsDist - expectedAbsDistFt) > 1.0)
                                        continue;

                                    try
                                    {
                                        Transform faceTransform = Transform.Identity;
                                        var face = cand.GetTargetHostFaceAndTransform(0, faceTransform);
                                        if (face is PlanarFace pf)
                                        {
                                            XYZ worldNormal = (faceTransform != null ? faceTransform.OfVector(pf.FaceNormal) : pf.FaceNormal).Normalize();
                                            double dot = worldNormal.DotProduct(targetNormal3D);
                                            if (dot > 0.96)
                                            {
                                                XYZ worldOrigin = faceTransform != null ? faceTransform.OfPoint(pf.Origin) : pf.Origin;
                                                double faceProj = (worldOrigin - refBasePt).DotProduct(targetNormal3D);
                                                double planePosErr = Math.Abs(faceProj - expectedProj);
                                                bool betterAngle = dot > bestDot + 0.01;
                                                bool sameAngleBetterPos = Math.Abs(dot - bestDot) <= 0.01 &&
                                                    (planePosErr < bestPlanePosErr - 0.02 ||
                                                    (Math.Abs(planePosErr - bestPlanePosErr) <= 0.02 && cand.GetConstraintType() == RebarConstraintType.FixedDistanceToHostFace));
                                                if (betterAngle || sameAngleBetterPos)
                                                {
                                                    bestDot = dot;
                                                    bestPlanePosErr = planePosErr;
                                                    best = cand;
                                                }
                                            }
                                        }
                                    }
                                    catch (Exception exRef)
                                    {
                                        Debug.WriteLine($"[EnableVaryingShapeDrivenRebar.FaceTransform] {exRef.Message}");
                                    }
                                }

                                if (best != null)
                                {
                                    double candAbsDist = best.IsToCover()
                                        ? Math.Abs(best.GetDistanceToTargetCover())
                                        : Math.Abs(best.GetDistanceToTargetHostFace());
                                    double err = Math.Abs(candAbsDist - expectedAbsDistFt);
                                    if (err < bestOverallErr)
                                    {
                                        bestOverallErr = err;
                                        matchedBest = best;
                                        matchedRawOffsetMm = rawOffsetMm;
                                        matchedNormal3D = targetNormal3D;
                                    }
                                }
                            }

                            if (matchedBest != null)
                            {
                                if (matchedNormal3D != null && matchedBest.GetConstraintType() == RebarConstraintType.FixedDistanceToHostFace)
                                {
                                    try
                                    {
                                        matchedBest.SetDistanceToTargetHostFace(matchedRawOffsetMm * MmToFeet);
                                    }
                                    catch (Exception exDist)
                                    {
                                        Debug.WriteLine($"[EnableVaryingShapeDrivenRebar.SetDist] {exDist.Message}");
                                    }
                                }
                                cm.SetPreferredConstraint(matchedBest);
                            }
                        }
                    }
                }

                doc.Regenerate();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[EnableVaryingShapeDrivenRebar] Error: {ex}");
            }
        }

        private static bool IntersectScanlineWithPolygon(
            List<PlankPoint2D>? poly,
            bool fixX_scanY,
            double fixedCoord,
            out double minVal,
            out double maxVal)
        {
            minVal = double.MaxValue;
            maxVal = double.MinValue;
            if (poly == null || poly.Count < 3) return false;

            var hits = new List<double>();
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % n];
                double ax = fixX_scanY ? a.X : a.Y;
                double ay = fixX_scanY ? a.Y : a.X;
                double bx = fixX_scanY ? b.X : b.Y;
                double by = fixX_scanY ? b.Y : b.X;

                if (Math.Abs(ax - bx) < 1e-6)
                {
                    if (Math.Abs(ax - fixedCoord) < 0.5)
                    {
                        hits.Add(ay);
                        hits.Add(by);
                    }
                    continue;
                }

                double minX = Math.Min(ax, bx) - 1e-6;
                double maxX = Math.Max(ax, bx) + 1e-6;
                if (fixedCoord >= minX && fixedCoord <= maxX)
                {
                    double t = (fixedCoord - ax) / (bx - ax);
                    t = Math.Max(0.0, Math.Min(1.0, t));
                    hits.Add(ay + t * (by - ay));
                }
            }

            if (hits.Count < 2) return false;
            minVal = hits.Min();
            maxVal = hits.Max();
            return (maxVal - minVal) > 5.0;
        }

        private static List<double> ComputeDistributionPositions(PlankRebarConfigItem item, double rangeStart, double rangeEnd)
        {
            var positions = new List<double>();
            double rangeLen = rangeEnd - rangeStart;
            if (rangeLen < 1.0)
            {
                positions.Add((rangeStart + rangeEnd) / 2.0);
                return positions;
            }

            if (item.LayoutRule == "Single")
            {
                positions.Add((rangeStart + rangeEnd) / 2.0);
            }
            else if (item.LayoutRule == "Fixed Number")
            {
                int count = Math.Max(2, item.Quantity);
                double step = rangeLen / (count - 1);
                for (int i = 0; i < count; i++) positions.Add(rangeStart + i * step);
            }
            else if (item.LayoutRule == "Number with Spacing")
            {
                int count = Math.Max(1, item.Quantity);
                if (count == 1)
                {
                    positions.Add((rangeStart + rangeEnd) / 2.0);
                }
                else
                {
                    double step = Math.Max(20.0, item.SpacingMm);
                    for (int i = 0; i < count; i++) positions.Add(rangeStart + i * step);
                }
            }
            else
            {
                double spacing = Math.Max(50.0, item.SpacingMm);
                int count = Math.Max(2, (int)Math.Ceiling(rangeLen / spacing) + 1);
                double step = rangeLen / (count - 1);
                for (int i = 0; i < count; i++) positions.Add(rangeStart + i * step);
            }
            return positions;
        }

        private static List<PlankPoint2D> BuildTransverseBarPoints(
            PlankRebarConfigItem item,
            List<PlankPoint2D> barBody,
            double effHookLenLeft, double hookLenLeft, double hookHeightLeft,
            double effHookLenRight, double hookLenRight, double hookHeightRight,
            bool isTopLayer)
        {
            double xL = barBody.First().X;
            double yL = barBody.First().Y;
            double xR = barBody.Last().X;
            double yR = barBody.Last().Y;

            var polyPoints = new List<PlankPoint2D>();
            double vSign = isTopLayer ? -1.0 : 1.0;

            switch (item.HookTypeLeft)
            {
                case "Hook 90° Up":
                    polyPoints.Add(new PlankPoint2D(xL, yL + effHookLenLeft));
                    polyPoints.Add(new PlankPoint2D(xL, yL));
                    break;
                case "Hook 90° Down":
                    polyPoints.Add(new PlankPoint2D(xL, yL - effHookLenLeft));
                    polyPoints.Add(new PlankPoint2D(xL, yL));
                    break;
                case "U-Hook":
                    polyPoints.Add(new PlankPoint2D(xL + hookLenLeft, yL + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(xL, yL + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(xL, yL));
                    break;
                case "Z-Crank":
                    polyPoints.Add(new PlankPoint2D(xL - hookLenLeft, yL + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(xL, yL + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(xL, yL));
                    break;
                default:
                    polyPoints.Add(new PlankPoint2D(xL, yL));
                    break;
            }

            for (int i = 1; i < barBody.Count - 1; i++)
            {
                polyPoints.Add(new PlankPoint2D(barBody[i].X, barBody[i].Y));
            }
            polyPoints.Add(new PlankPoint2D(xR, yR));

            switch (item.HookTypeRight)
            {
                case "Hook 90° Up":
                    polyPoints.Add(new PlankPoint2D(xR, yR + effHookLenRight));
                    break;
                case "Hook 90° Down":
                    polyPoints.Add(new PlankPoint2D(xR, yR - effHookLenRight));
                    break;
                case "U-Hook":
                    polyPoints.Add(new PlankPoint2D(xR, yR + vSign * hookHeightRight));
                    polyPoints.Add(new PlankPoint2D(xR - hookLenRight, yR + vSign * hookHeightRight));
                    break;
                case "Z-Crank":
                    polyPoints.Add(new PlankPoint2D(xR, yR + vSign * hookHeightRight));
                    polyPoints.Add(new PlankPoint2D(xR + hookLenRight, yR + vSign * hookHeightRight));
                    break;
            }
            return polyPoints;
        }

        private static List<PlankPoint2D> BuildLongitudinalBarPoints(
            PlankRebarConfigItem item,
            double zStart,
            double zEnd,
            double elevZ,
            double effHookLenLeft,
            double effHookLenRight,
            double hookLenLeft,
            double hookHeightLeft,
            double hookLenRight,
            double hookHeightRight,
            bool isTopLayer)
        {
            var polyPoints = new List<PlankPoint2D>();
            double vSign = isTopLayer ? -1.0 : 1.0;

            switch (item.HookTypeLeft)
            {
                case "Hook 90° Up":
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ + effHookLenLeft));
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ));
                    break;
                case "Hook 90° Down":
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ - effHookLenLeft));
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ));
                    break;
                case "U-Hook":
                    polyPoints.Add(new PlankPoint2D(zStart + hookLenLeft, elevZ + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ));
                    break;
                case "Z-Crank":
                    polyPoints.Add(new PlankPoint2D(zStart - hookLenLeft, elevZ + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ + vSign * hookHeightLeft));
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ));
                    break;
                default:
                    polyPoints.Add(new PlankPoint2D(zStart, elevZ));
                    break;
            }

            polyPoints.Add(new PlankPoint2D(zEnd, elevZ));

            switch (item.HookTypeRight)
            {
                case "Hook 90° Up":
                    polyPoints.Add(new PlankPoint2D(zEnd, elevZ + effHookLenRight));
                    break;
                case "Hook 90° Down":
                    polyPoints.Add(new PlankPoint2D(zEnd, elevZ - effHookLenRight));
                    break;
                case "U-Hook":
                    polyPoints.Add(new PlankPoint2D(zEnd, elevZ + vSign * hookHeightRight));
                    polyPoints.Add(new PlankPoint2D(zEnd - hookLenRight, elevZ + vSign * hookHeightRight));
                    break;
                case "Z-Crank":
                    polyPoints.Add(new PlankPoint2D(zEnd, elevZ + vSign * hookHeightRight));
                    polyPoints.Add(new PlankPoint2D(zEnd + hookLenRight, elevZ + vSign * hookHeightRight));
                    break;
            }
            return polyPoints;
        }

        /// <summary>
        /// Khóa 2 handle đầu/cuối dải rải (RebarPlane & OutOfPlaneExtent) vào bề mặt bê tông Host
        /// để ngăn Revit tự động hút (snap) vào chân thanh đai Links hoặc thanh thép lân cận khi Commit.
        /// </summary>
        private static void LockRebarDistributionHandlesToHost(Rebar rebar, Element hostElement)
        {
            if (rebar == null || hostElement == null) return;
            try
            {
                var cm = rebar.GetRebarConstraintsManager();
                if (cm == null) return;

                var handles = cm.GetAllHandles();
                if (handles == null || handles.Count == 0) return;

                foreach (var handle in handles)
                {
                    var hType = handle.GetHandleType();
                    if (hType != RebarHandleType.RebarPlane && hType != RebarHandleType.OutOfPlaneExtent)
                        continue;

                    var candidates = cm.GetConstraintCandidatesForHandle(handle, hostElement.Id);
                    if (candidates == null || candidates.Count == 0) continue;

                    RebarConstraint? bestCandidate = null;
                    double bestDist = double.MaxValue;

                    foreach (var cand in candidates)
                    {
                        if (cand.IsToCover())
                        {
                            double dist = Math.Abs(cand.GetDistanceToTargetCover());
                            if (dist < bestDist)
                            {
                                bestDist = dist;
                                bestCandidate = cand;
                            }
                        }
                        else if (cand.GetConstraintType() == RebarConstraintType.FixedDistanceToHostFace)
                        {
                            double dist = Math.Abs(cand.GetDistanceToTargetHostFace());
                            if (dist < bestDist)
                            {
                                bestDist = dist;
                                bestCandidate = cand;
                            }
                        }
                    }

                    if (bestCandidate != null)
                    {
                        cm.SetPreferredConstraint(bestCandidate);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LockRebarDistributionHandlesToHost] Lỗi khóa constraint: {ex}");
            }
        }

        public static void EnsureHostCoverZero(Document doc, Element hostElement)
        {
            if (doc == null || hostElement == null) return;
            try
            {
                if (!RebarHostData.IsValidHost(hostElement)) return;
                var hostData = RebarHostData.GetRebarHostData(hostElement);
                if (hostData == null) return;

                var currentCover = hostData.GetCommonCoverType();
                if (currentCover != null && currentCover.CoverDistance < 1e-4)
                {
                    // Cấu kiện đã có lớp cover bằng 0
                    return;
                }

                // Thu thập tất cả các loại RebarCoverType hiện có trong dự án
                var allCoverTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(RebarCoverType))
                    .Cast<RebarCoverType>()
                    .ToList();

                // Kiểm tra xem đã có setting cover nào có giá trị CoverDistance = 0 (tính bằng ft/mm) chưa
                var zeroCoverType = allCoverTypes.FirstOrDefault(c => c.CoverDistance < 1e-4);

                void ApplyCover(Transaction? tx)
                {
                    if (zeroCoverType == null)
                    {
                        // Chưa có cover setting nào có giá trị = 0: Tạo mới
                        // Xử lý chống trùng tên: nếu tên "0" đã có nhưng mang giá trị khác 0 thì thêm hậu tố _1, _2...
                        string baseName = "0";
                        string targetName = baseName;
                        int suffix = 1;
                        var existingNames = new HashSet<string>(allCoverTypes.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

                        while (existingNames.Contains(targetName))
                        {
                            targetName = $"0_{suffix}";
                            suffix++;
                        }

                        zeroCoverType = RebarCoverType.Create(doc, targetName, 0.0);
                    }

                    // Gán CoverType = 0 cho toàn bộ các mặt của cấu kiện qua RebarHostData
                    hostData.SetCommonCoverType(zeroCoverType);

                    // Đồng thời gán cho các BuiltInParameter cover của element nếu có
                    BuiltInParameter[] coverParams = new[]
                    {
                        BuiltInParameter.CLEAR_COVER_TOP,
                        BuiltInParameter.CLEAR_COVER_BOTTOM,
                        BuiltInParameter.CLEAR_COVER_OTHER
                    };
                    foreach (var bip in coverParams)
                    {
                        var p = hostElement.get_Parameter(bip);
                        if (p != null && !p.IsReadOnly)
                        {
                            p.Set(zeroCoverType.Id);
                        }
                    }
                }

                if (doc.IsModifiable)
                {
                    ApplyCover(null);
                }
                else
                {
                    using (var tx = new Transaction(doc, "MscTools - Ensure Cover Zero"))
                    {
                        tx.Start();
                        ApplyCover(tx);
                        tx.Commit();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[EnsureHostCoverZero] Lỗi thiết lập cover = 0: {ex}");
            }
        }

        public static RebarCreationResult CreateRebars(
            Document doc,
            Element hostElement,
            PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems,
            double coverBottom,
            double coverTop,
            double coverSide,
            PlankDrawingSettings? infoSettings = null)
        {
            var result = new RebarCreationResult();
            var rebarItemOf = new Dictionary<ElementId, PlankRebarConfigItem>(); // thép -> dòng cấu hình (để ghi Layer / Shape)
            if (doc == null || hostElement == null || model == null || rebarItems == null || rebarItems.Count == 0)
            {
                result.Success = false;
                result.Message = "Dữ liệu đầu vào hoặc phần tử Host không hợp lệ.";
                return result;
            }

            // 1. Thu thập tất cả các loại RebarBarType có trong Document
            var allBarTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(RebarBarType))
                .Cast<RebarBarType>()
                .ToList();

            if (allBarTypes.Count == 0)
            {
                result.Success = false;
                result.Message = "Dự án Revit chưa tải bất kỳ loại cốt thép (RebarBarType) nào. Vui lòng tải RebarBarType vào dự án.";
                return result;
            }

            RebarBarType GetBarType(string typeName, double diamMm)
            {
                var matched = allBarTypes.FirstOrDefault(t =>
                    string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase));
                if (matched != null) return matched;

                double targetDiamFt = diamMm * MmToFeet;
                return allBarTypes.OrderBy(t => Math.Abs(t.BarModelDiameter - targetDiamFt)).FirstOrDefault() 
                       ?? allBarTypes.First();
            }

            // 2. Xác định hệ trục và điểm gốc Tâm Đáy 3D
            XYZ basePoint = model.BottomCenterPoint;
            if (basePoint == null || basePoint.IsAlmostEqualTo(XYZ.Zero))
            {
                basePoint = model.Origin - (model.HeightMm / 2.0 * MmToFeet) * model.HeightDirection;
            }

            XYZ dirL = model.LengthDirection.Normalize();
            XYZ dirW = model.WidthDirection.Normalize();
            XYZ dirH = model.HeightDirection.Normalize();

            XYZ To3D(double zMm, double xMm, double yMm)
            {
                return basePoint 
                    + (zMm * MmToFeet) * dirL 
                    + (xMm * MmToFeet) * dirW 
                    + (yMm * MmToFeet) * dirH;
            }

            // 3. Tính toán cao độ động cho tất cả các lớp thép theo Dynamic Stacking Engine
            var layerElevations = PlankRebarElevationHelper.ComputeLayerElevations(rebarItems, model.HeightMm, coverBottom, coverTop);

            double GetElevationZ(string layer, double diam)
            {
                if (layerElevations.TryGetValue(layer, out var info))
                {
                    if (layer.StartsWith("B", StringComparison.OrdinalIgnoreCase))
                    {
                        return info.BottomZ + diam / 2.0;
                    }
                    if (layer == "T1")
                    {
                        return info.TopZ - diam / 2.0;
                    }
                    return info.CenterZ;
                }
                return coverBottom + diam / 2.0;
            }

            double GetTopCoverOffset(string layer, double diam)
            {
                if (layerElevations.TryGetValue(layer, out var info))
                {
                    if (layer == "T1")
                    {
                        return (model.HeightMm - info.TopZ) + diam / 2.0;
                    }
                    return info.CoverOffset;
                }
                return coverTop + diam / 2.0;
            }

            int createdRebarCount = 0;
            var summaryList = new List<string>();
            var allCreatedRebars = new List<Rebar>();

            // Tự động kiểm tra và đảm bảo lớp cover của cấu kiện bằng 0 trước khi dựng cốt thép
            EnsureHostCoverZero(doc, hostElement);

            using (var trans = new Transaction(doc, "Bố trí cốt thép 3D cho tấm bản Precast"))
            {
                trans.Start();

                try
                {
                    foreach (var item in rebarItems)
                    {
                        double diam = Math.Max(8.0, item.DiameterMm);
                        var barType = GetBarType(item.RebarTypeName, diam);
                        if (barType == null) continue;

                        double elevZ = GetElevationZ(item.Layer, diam);

                        // ==============================================================
                        // NHÓM 1: THÉP ĐAI (LINKS)
                        // ==============================================================
                        if (item.Layer == "Links")
                        {
                            item.CreatedRebarIds.Clear();
                            bool isLongLink = item.Direction == "Longitudinal";
                            double spanForDefault = isLongLink ? model.LengthMm : model.WidthMm;
                            double rangeTotalMm = isLongLink ? model.WidthMm : model.LengthMm;

                            var rawPositions = item.StirrupPositionsMm;
                            var indexedCenters = (rawPositions != null && rawPositions.Count > 0)
                                ? rawPositions.Select((pos, origIdx) => (pos, origIdx)).OrderBy(t => t.pos).ToList()
                                : new List<(double pos, int origIdx)> { (-spanForDefault * 0.25, 0), (spanForDefault * 0.25, 1) };

                            double linkW = Math.Max(100.0, item.LinkWidthMm);
                            double linkH = Math.Max(60.0, item.LinkHeightMm);
                            double linkHook = Math.Max(30.0, item.LinkHookLengthMm <= 0 ? 60.0 : item.LinkHookLengthMm);

                            // elevZ = coverBottom + diam / 2.0; do đó mép dưới cùng của khung đai cách đáy bê tông đúng coverBottom (50mm)
                            double bottomY = elevZ;
                            double topY = bottomY + linkH;

                            // Tính toán khoảng lùi an toàn tự động
                            var (safeStart, safeEnd) = PlankRebarConfigItem.GetEffectiveOffsets(item, rebarItems, rangeTotalMm);
                            double defaultStart = -rangeTotalMm / 2.0 + safeStart;
                            double defaultEnd = rangeTotalMm / 2.0 - safeEnd;

                            var preparedFrames = new List<(List<PlankPoint2D> polyPoints, double frameStart, double frameEnd)>();
                            for (int i = 0; i < indexedCenters.Count; i++)
                            {
                                double cx = indexedCenters[i].pos;
                                string effLinkType = item.GetEffectiveLinkType(indexedCenters[i].origIdx);
                                double x1 = cx - linkW / 2.0;
                                double x2 = cx + linkW / 2.0;

                                var polyPoints = new List<PlankPoint2D>();
                                switch (effLinkType)
                                {
                                    case "Open U-Top":
                                        polyPoints.Add(new PlankPoint2D(x1 + linkHook, topY));
                                        polyPoints.Add(new PlankPoint2D(x1, topY));
                                        polyPoints.Add(new PlankPoint2D(x1, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x2, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x2, topY));
                                        polyPoints.Add(new PlankPoint2D(x2 - linkHook, topY));
                                        break;

                                    case "Square U-Right":
                                    case "Curved C-Right":
                                    case "C-Link Right":
                                    case "C-Link":
                                        polyPoints.Add(new PlankPoint2D(x2, topY));
                                        polyPoints.Add(new PlankPoint2D(x1, topY));
                                        polyPoints.Add(new PlankPoint2D(x1, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x2, bottomY));
                                        break;

                                    case "Square U-Left":
                                    case "Curved C-Left":
                                    case "C-Link Left":
                                        polyPoints.Add(new PlankPoint2D(x1, topY));
                                        polyPoints.Add(new PlankPoint2D(x2, topY));
                                        polyPoints.Add(new PlankPoint2D(x2, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x1, bottomY));
                                        break;

                                    case "Hooked U-Left":
                                        {
                                            double botW = Math.Max(40.0, item.LinkBottomWidthMm > 0 ? item.LinkBottomWidthMm : 120.0);
                                            double subH = Math.Max(40.0, item.LinkSubHeightMm > 0 ? item.LinkSubHeightMm : Math.Min(150.0, linkH * 0.65));
                                            double xBotLeft = x2 - botW;
                                            polyPoints.Add(new PlankPoint2D(x1, topY));
                                            polyPoints.Add(new PlankPoint2D(x2, topY));
                                            polyPoints.Add(new PlankPoint2D(x2, bottomY));
                                            polyPoints.Add(new PlankPoint2D(xBotLeft, bottomY));
                                            polyPoints.Add(new PlankPoint2D(xBotLeft, bottomY + subH));
                                            polyPoints.Add(new PlankPoint2D(xBotLeft + linkHook, bottomY + subH));
                                        }
                                        break;

                                    case "Hooked U-Right":
                                        {
                                            double botW = Math.Max(40.0, item.LinkBottomWidthMm > 0 ? item.LinkBottomWidthMm : 120.0);
                                            double subH = Math.Max(40.0, item.LinkSubHeightMm > 0 ? item.LinkSubHeightMm : Math.Min(150.0, linkH * 0.65));
                                            double xBotRight = x1 + botW;
                                            polyPoints.Add(new PlankPoint2D(x2, topY));
                                            polyPoints.Add(new PlankPoint2D(x1, topY));
                                            polyPoints.Add(new PlankPoint2D(x1, bottomY));
                                            polyPoints.Add(new PlankPoint2D(xBotRight, bottomY));
                                            polyPoints.Add(new PlankPoint2D(xBotRight, bottomY + subH));
                                            polyPoints.Add(new PlankPoint2D(xBotRight - linkHook, bottomY + subH));
                                        }
                                        break;

                                    case "Closed Stirrup":
                                    default:
                                        polyPoints.Add(new PlankPoint2D(x1, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x1, topY));
                                        polyPoints.Add(new PlankPoint2D(x2, topY));
                                        polyPoints.Add(new PlankPoint2D(x2, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x1, bottomY));
                                        polyPoints.Add(new PlankPoint2D(x1 + linkHook, bottomY + linkHook));
                                        break;
                                }

                                double frameMin = polyPoints.Min(p => p.X);
                                double frameMax = polyPoints.Max(p => p.X);
                                double frameStart = defaultStart;
                                double frameEnd = defaultEnd;

                                if ((model.IsSkewedPlan || model.HasSteppedTop) && model.PlanPolygon != null && model.PlanPolygon.Count >= 3)
                                {
                                    bool okA = IntersectScanlineWithPolygon(model.PlanPolygon, isLongLink, frameMin, out double rMinA, out double rMaxA);
                                    bool okB = IntersectScanlineWithPolygon(model.PlanPolygon, isLongLink, frameMax, out double rMinB, out double rMaxB);
                                    if (!okA || !okB) continue;

                                    double overlapStart = Math.Max(rMinA, rMinB) + safeStart;
                                    double overlapEnd = Math.Min(rMaxA, rMaxB) - safeEnd;
                                    if (overlapEnd - overlapStart < 50.0) continue;

                                    frameStart = overlapStart;
                                    frameEnd = overlapEnd;
                                }

                                preparedFrames.Add((polyPoints, frameStart, frameEnd));
                            }

                            int stirrupSetCount = 0;
                            if (preparedFrames.Count > 0)
                            {
                                double globalGridStart = preparedFrames.Min(f => f.frameStart);
                                double spMm = Math.Max(50.0, item.SpacingMm);
                                XYZ normVec = isLongLink ? dirW : dirL;

                                foreach (var (polyPoints, frameStart, frameEnd) in preparedFrames)
                                {
                                    int kFirst = (int)Math.Ceiling((frameStart - globalGridStart - 1e-3) / spMm);
                                    double alignedStart = globalGridStart + Math.Max(0, kFirst) * spMm;
                                    if (alignedStart > frameEnd + 1e-3) alignedStart = frameStart;
                                    int barCount = (alignedStart <= frameEnd + 1e-3)
                                        ? Math.Max(1, (int)Math.Floor((frameEnd - alignedStart + 1e-3) / spMm) + 1)
                                        : 1;

                                    var curves = new List<Curve>();
                                    for (int j = 0; j < polyPoints.Count - 1; j++)
                                    {
                                        var p1 = isLongLink
                                            ? To3D(polyPoints[j].X, alignedStart, polyPoints[j].Y)
                                            : To3D(alignedStart, polyPoints[j].X, polyPoints[j].Y);
                                        var p2 = isLongLink
                                            ? To3D(polyPoints[j + 1].X, alignedStart, polyPoints[j + 1].Y)
                                            : To3D(alignedStart, polyPoints[j + 1].X, polyPoints[j + 1].Y);
                                        if (p1.DistanceTo(p2) > 1e-4)
                                        {
                                            curves.Add(Line.CreateBound(p1, p2));
                                        }
                                    }

                                    if (curves.Count >= 2)
                                    {
                                        var rebar = CreateRebarInstance(doc, RebarStyle.StirrupTie, barType, hostElement, normVec, curves);
                                        if (rebar != null)
                                        {
                                            allCreatedRebars.Add(rebar); rebarItemOf[rebar.Id] = item;
                                            item.SourceRebarId = rebar.Id;
                                            item.CreatedRebarIds.Add(rebar.Id);
                                            var accessor = rebar.GetShapeDrivenAccessor();
                                            if (accessor != null)
                                            {
                                                if (barCount <= 1)
                                                {
                                                    accessor.SetLayoutAsSingle();
                                                }
                                                else
                                                {
                                                    accessor.SetLayoutAsNumberWithSpacing(barCount, spMm * MmToFeet, true, true, true);
                                                }
                                            }
                                            stirrupSetCount++;
                                            createdRebarCount++;
                                        }
                                    }
                                }
                            }
                            summaryList.Add($"• Đai Links ({(isLongLink ? "Dọc" : "Ngang")}): Đã tạo {stirrupSetCount} khung đai rải thẳng hàng (bước {item.SpacingMm:F0}mm)");
                        }
                        // ==============================================================
                        // NHÓM 2: THANH CHẠY NGANG (TRANSVERSE) - B1, T1, T2 U-Bars
                        // ==============================================================
                        else if (item.Direction == "Transverse")
                        {
                            double concLeftX = -model.WidthMm / 2.0;
                            double concRightX = model.WidthMm / 2.0;

                            bool hasHookLeft = item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "Hook 90° Down" || item.HookTypeLeft == "U-Hook";
                            bool hasHookRight = item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "Hook 90° Down" || item.HookTypeRight == "U-Hook";

                            // Bù bán kính thân thép cho móc đứng để khoảng cách từ mép bê tông đến mép ngoài của móc đạt chuẩn xác đúng cover (hoặc độ thò phủ bì)
                            double effEndOffsetLeft = hasHookLeft ? item.EndOffsetLeftMm - diam / 2.0 : item.EndOffsetLeftMm;
                            double effEndOffsetRight = hasHookRight ? item.EndOffsetRightMm - diam / 2.0 : item.EndOffsetRightMm;

                            double barLeftX = concLeftX - effEndOffsetLeft;
                            double barRightX = concRightX + effEndOffsetRight;

                            double hookLenLeft = item.HookLengthLeftMm > 0 ? item.HookLengthLeftMm : 180.0;
                            double effHookLenLeft = (item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "Hook 90° Down") ? Math.Max(20.0, hookLenLeft - diam / 2.0) : hookLenLeft;
                            double hookHeightLeft = item.HookHeightLeftMm > 0 ? item.HookHeightLeftMm : 120.0;
                            double hookLenRight = item.HookLengthRightMm > 0 ? item.HookLengthRightMm : 180.0;
                            double effHookLenRight = (item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "Hook 90° Down") ? Math.Max(20.0, hookLenRight - diam / 2.0) : hookLenRight;
                            double hookHeightRight = item.HookHeightRightMm > 0 ? item.HookHeightRightMm : 120.0;

                            bool isTopLayer = item.Layer.StartsWith("T");
                            bool useSteppedOrSkewed = (model.IsSkewedPlan || model.HasSteppedTop)
                                && model.PlanPolygon != null && model.PlanPolygon.Count >= 3;

                            List<PlankPoint2D> barBodyStd;
                            double startZStd;
                            double rangeLengthStd;

                            bool hasLeftChamfer = false;
                            bool hasRightChamfer = false;
                            if (useSteppedOrSkewed)
                            {
                                bool useTopSteppedPoly = isTopLayer && model.HasSteppedTop && model.TopHighPlanPolygon != null && model.TopHighPlanPolygon.Count >= 3;
                                var targetPoly = useTopSteppedPoly
                                    ? model.TopHighPlanPolygon!
                                    : model.PlanPolygon!;
                                double uMin = useTopSteppedPoly ? targetPoly.Min(p => p.X) : Math.Min(targetPoly.Min(p => p.X), -model.LengthMm / 2.0);
                                double uMax = useTopSteppedPoly ? targetPoly.Max(p => p.X) : Math.Max(targetPoly.Max(p => p.X), model.LengthMm / 2.0);
                                var (safeStartL, safeEndL) = PlankRebarConfigItem.GetEffectiveOffsets(item, rebarItems, Math.Max(50.0, uMax - uMin));
                                startZStd = uMin + safeStartL;
                                double endZ = uMax - safeEndL;
                                double minSpanMm = (hasHookLeft || hasHookRight)
                                    ? Math.Max(350.0, diam * 15.0 + Math.Max(0.0, -item.EndOffsetLeftMm) + Math.Max(0.0, -item.EndOffsetRightMm))
                                    : 80.0;
                                ClampSkewedRangeToMinSpan(targetPoly, true, minSpanMm, ref startZStd, ref endZ);
                                rangeLengthStd = Math.Max(50.0, endZ - startZStd);

                                double sampleZ = startZStd;
                                if (!IntersectScanlineWithPolygon(targetPoly, true, sampleZ, out double vMin, out double vMax))
                                {
                                    vMin = targetPoly.Min(p => p.Y);
                                    vMax = targetPoly.Max(p => p.Y);
                                }
                                double bLeftX = vMin - effEndOffsetLeft;
                                double bRightX = vMax + effEndOffsetRight;
                                if (TryComputePerpOffsetEdgeBarEnd3D(targetPoly, item.AssignedEdgeLeftIndex, effEndOffsetLeft, true, sampleZ, out double perpLeftX))
                                    bLeftX = perpLeftX;
                                if (TryComputePerpOffsetEdgeBarEnd3D(targetPoly, item.AssignedEdgeRightIndex, effEndOffsetRight, true, sampleZ, out double perpRightX))
                                    bRightX = perpRightX;
                                if (isTopLayer)
                                {
                                    double coverOffset = GetTopCoverOffset(item.Layer, diam);
                                    double topFlatY = (model.TopHighMinZMm > 1.0 ? model.TopHighMinZMm : model.HeightMm) - coverOffset;
                                    (barBodyStd, hasLeftChamfer, hasRightChamfer) = BuildSelectiveTopBarBody(
                                        model.CrossSectionPolygon, bLeftX, bRightX, topFlatY, coverOffset, model,
                                        effEndOffsetLeft, effEndOffsetRight);
                                }
                                else
                                {
                                    barBodyStd = new List<PlankPoint2D>
                                    {
                                        new PlankPoint2D(bLeftX, elevZ),
                                        new PlankPoint2D(bRightX, elevZ)
                                    };
                                }
                            }
                            else
                            {
                                if (isTopLayer)
                                {
                                    double coverOffset = GetTopCoverOffset(item.Layer, diam);
                                    barBodyStd = ComputeTopRebarPath(model.CrossSectionPolygon, barLeftX, barRightX, coverOffset, model);
                                }
                                else
                                {
                                    barBodyStd = new List<PlankPoint2D>
                                    {
                                        new PlankPoint2D(barLeftX, elevZ),
                                        new PlankPoint2D(barRightX, elevZ)
                                    };
                                }

                                // Lớp T rải theo chiều dài: mốc đo là góc giao mặt trên - mặt vát mũi ở 2 đầu
                                // (plank vát 2 cạnh ngắn); đầu không vát thì mặt đứng. Lớp khác: mặt đầu như cũ.
                                double refStartL = -model.LengthMm / 2.0;
                                double refEndL = model.LengthMm / 2.0;
                                if (isTopLayer)
                                {
                                    (refStartL, refEndL) = GetTopLayerReferenceEdgesAlongLength(model);
                                }
                                var (safeStartLStd, safeEndLStd) = PlankRebarConfigItem.GetEffectiveOffsets(item, rebarItems, Math.Max(50.0, refEndL - refStartL));
                                startZStd = refStartL + safeStartLStd;
                                double endZStd = refEndL - safeEndLStd;
                                rangeLengthStd = Math.Max(50.0, endZStd - startZStd);
                            }

                            var stdPolyPoints = BuildTransverseBarPoints(item, barBodyStd,
                                effHookLenLeft, hookLenLeft, hookHeightLeft,
                                effHookLenRight, hookLenRight, hookHeightRight, isTopLayer);

                            var curvesStd = new List<Curve>();
                            for (int j = 0; j < stdPolyPoints.Count - 1; j++)
                            {
                                var p1 = To3D(startZStd, stdPolyPoints[j].X, stdPolyPoints[j].Y);
                                var p2 = To3D(startZStd, stdPolyPoints[j + 1].X, stdPolyPoints[j + 1].Y);
                                if (p1.DistanceTo(p2) > 1e-4)
                                {
                                    curvesStd.Add(Line.CreateBound(p1, p2));
                                }
                            }

                            if (curvesStd.Count >= 1)
                            {
                                var rebar = CreateRebarInstance(doc, RebarStyle.Standard, barType, hostElement, dirL, curvesStd);

                                if (rebar != null)
                                {
                                    allCreatedRebars.Add(rebar); rebarItemOf[rebar.Id] = item;
                                    item.SourceRebarId = rebar.Id;
                                    var accessor = rebar.GetShapeDrivenAccessor();
                                    if (accessor != null && rangeLengthStd > 50.0)
                                    {
                                        if (item.LayoutRule == "Fixed Number")
                                        {
                                            accessor.SetLayoutAsFixedNumber(Math.Max(2, item.Quantity), rangeLengthStd * MmToFeet, true, true, true);
                                        }
                                        else if (item.LayoutRule == "Number with Spacing")
                                        {
                                            if (item.Quantity <= 1)
                                            {
                                                accessor.SetLayoutAsSingle();
                                            }
                                            else
                                            {
                                                accessor.SetLayoutAsNumberWithSpacing(item.Quantity, Math.Max(20.0, item.SpacingMm) * MmToFeet, true, true, true);
                                            }
                                        }
                                        else if (item.LayoutRule == "Single")
                                        {
                                            accessor.SetLayoutAsSingle();
                                        }
                                        else
                                        {
                                            double spacingFt = Math.Max(50.0, item.SpacingMm) * MmToFeet;
                                            accessor.SetLayoutAsMaximumSpacing(spacingFt, rangeLengthStd * MmToFeet, true, true, true);
                                        }
                                    }
                                    if (item.LayoutRule != "Number with Spacing")
                                    {
                                        LockRebarDistributionHandlesToHost(rebar, hostElement);
                                    }
                                    if (ShouldEnableVaryingForItem(model, item))
                                    {
                                        double sampleCoord = useSteppedOrSkewed ? startZStd : 0.0;
                                        EnableVaryingShapeDrivenRebar(doc, rebar, hostElement, model, item, dirL, dirW, dirH, sampleCoord, hasLeftChamfer, hasRightChamfer);
                                    }
                                    createdRebarCount++;
                                    summaryList.Add($"• Lớp {item.Layer} (Ngang{(ShouldEnableVaryingForItem(model, item) ? " - Varying" : "")}): Đã tạo Rebar Set");
                                }
                            }
                        }
                        // ==============================================================
                        // NHÓM 3: THANH CHẠY DỌC (LONGITUDINAL) - B1, B2, T1, T2 Tạo thành 1 REBAR SET rải theo bề rộng W
                        // ==============================================================
                        else
                        {
                            // Mốc đo lùi đầu/cuối rải: lớp T đo từ góc giao mặt trên - mặt vát (không vát thì mặt đứng),
                            // các lớp khác đo từ mép ngoài bê tông. Không còn tự chặn cứng tại góc vát:
                            // người dùng tự chỉnh, preview cảnh báo nếu thanh quá gần góc vát.
                            double refLeftW = -model.WidthMm / 2.0;
                            double refRightW = model.WidthMm / 2.0;
                            if (item.Layer.StartsWith("T"))
                            {
                                (refLeftW, refRightW) = GetTopLayerReferenceEdges(model);
                            }
                            var (safeStartW, safeEndW) = PlankRebarConfigItem.GetEffectiveOffsets(item, rebarItems, Math.Max(50.0, refRightW - refLeftW));
                            double minBarX = refLeftW + safeStartW;
                            double maxBarX = refRightW - safeEndW;

                            double rangeWidth = Math.Max(0.0, maxBarX - minBarX);
                            double startX = minBarX;
                            double endX = maxBarX;

                            bool hasHookLeft = item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "Hook 90° Down" || item.HookTypeLeft == "U-Hook";
                            bool hasHookRight = item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "Hook 90° Down" || item.HookTypeRight == "U-Hook";

                            double effEndOffsetLeft = hasHookLeft ? item.EndOffsetLeftMm - diam / 2.0 : item.EndOffsetLeftMm;
                            double effEndOffsetRight = hasHookRight ? item.EndOffsetRightMm - diam / 2.0 : item.EndOffsetRightMm;

                            double zStart = -model.LengthMm / 2.0 - effEndOffsetLeft;
                            double zEnd = model.LengthMm / 2.0 + effEndOffsetRight;

                            double hookLenLeft = item.HookLengthLeftMm > 0 ? item.HookLengthLeftMm : 180.0;
                            double effHookLenLeft = (item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "Hook 90° Down") ? Math.Max(20.0, hookLenLeft - diam / 2.0) : hookLenLeft;
                            double hookHeightLeft = item.HookHeightLeftMm > 0 ? item.HookHeightLeftMm : 120.0;
                            double hookLenRight = item.HookLengthRightMm > 0 ? item.HookLengthRightMm : 180.0;
                            double effHookLenRight = (item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "Hook 90° Down") ? Math.Max(20.0, hookLenRight - diam / 2.0) : hookLenRight;
                            double hookHeightRight = item.HookHeightRightMm > 0 ? item.HookHeightRightMm : 120.0;

                            double currentElevZ = elevZ;
                            if (item.Layer.StartsWith("T"))
                            {
                                double coverOffset = GetTopCoverOffset(item.Layer, diam);
                                currentElevZ = GetEffectiveTopElevationAt(model.CrossSectionPolygon, startX, model) - coverOffset;
                            }

                            bool isTopLong = item.Layer.StartsWith("T");
                            bool useSteppedOrSkewedLong = (model.IsSkewedPlan || model.HasSteppedTop)
                                && model.PlanPolygon != null && model.PlanPolygon.Count >= 3;

                            if (useSteppedOrSkewedLong)
                            {
                                bool useTopSteppedLongPoly = isTopLong && model.HasSteppedTop && model.TopHighPlanPolygon != null && model.TopHighPlanPolygon.Count >= 3;
                                var targetPoly = useTopSteppedLongPoly
                                    ? model.TopHighPlanPolygon!
                                    : model.PlanPolygon!;
                                double vMinPoly = useTopSteppedLongPoly ? targetPoly.Min(p => p.Y) : Math.Min(targetPoly.Min(p => p.Y), -model.WidthMm / 2.0);
                                double vMaxPoly = useTopSteppedLongPoly ? targetPoly.Max(p => p.Y) : Math.Max(targetPoly.Max(p => p.Y), model.WidthMm / 2.0);
                                var (safeStartWPoly, safeEndWPoly) = PlankRebarConfigItem.GetEffectiveOffsets(item, rebarItems, Math.Max(50.0, vMaxPoly - vMinPoly));
                                startX = vMinPoly + safeStartWPoly;
                                endX = vMaxPoly - safeEndWPoly;
                                double minSpanLongMm = (hasHookLeft || hasHookRight)
                                    ? Math.Max(350.0, diam * 15.0 + Math.Max(0.0, -item.EndOffsetLeftMm) + Math.Max(0.0, -item.EndOffsetRightMm))
                                    : 80.0;
                                ClampSkewedRangeToMinSpan(targetPoly, false, minSpanLongMm, ref startX, ref endX);
                                rangeWidth = Math.Max(0.0, endX - startX);

                                double sampleX = startX;
                                if (!IntersectScanlineWithPolygon(targetPoly, false, sampleX, out double uMin, out double uMax))
                                {
                                    uMin = targetPoly.Min(p => p.X);
                                    uMax = targetPoly.Max(p => p.X);
                                }
                                zStart = uMin - effEndOffsetLeft;
                                zEnd = uMax + effEndOffsetRight;
                                if (TryComputePerpOffsetEdgeBarEnd3D(targetPoly, item.AssignedEdgeLeftIndex, effEndOffsetLeft, false, sampleX, out double perpStartZ))
                                    zStart = perpStartZ;
                                if (TryComputePerpOffsetEdgeBarEnd3D(targetPoly, item.AssignedEdgeRightIndex, effEndOffsetRight, false, sampleX, out double perpEndZ))
                                    zEnd = perpEndZ;
                                if (isTopLong)
                                {
                                    double topFlatElevZ = (model.TopHighMinZMm > 1.0 ? model.TopHighMinZMm : model.HeightMm)
                                        - GetTopCoverOffset(item.Layer, diam);
                                    currentElevZ = topFlatElevZ;
                                }
                            }

                            List<PlankPoint2D> polyPoints;
                            bool hasLeftChamferLong = false;
                            bool hasRightChamferLong = false;
                            if (isTopLong)
                            {
                                double topCoverOffset = GetTopCoverOffset(item.Layer, diam);
                                (var topBody, hasLeftChamferLong, hasRightChamferLong) = BuildSelectiveTopBarBody(
                                    model.LongitudinalPolygon, zStart, zEnd, currentElevZ, topCoverOffset, model,
                                    effEndOffsetLeft, effEndOffsetRight);
                                polyPoints = BuildTransverseBarPoints(item, topBody,
                                    effHookLenLeft, hookLenLeft, hookHeightLeft,
                                    effHookLenRight, hookLenRight, hookHeightRight, true);
                            }
                            else
                            {
                                polyPoints = BuildLongitudinalBarPoints(item, zStart, zEnd, currentElevZ, effHookLenLeft, effHookLenRight, hookLenLeft, hookHeightLeft, hookLenRight, hookHeightRight, isTopLong);
                            }

                            var curves = new List<Curve>();
                            for (int j = 0; j < polyPoints.Count - 1; j++)
                            {
                                var p1 = To3D(polyPoints[j].X, startX, polyPoints[j].Y);
                                var p2 = To3D(polyPoints[j + 1].X, startX, polyPoints[j + 1].Y);
                                if (p1.DistanceTo(p2) > 1e-4)
                                {
                                    curves.Add(Line.CreateBound(p1, p2));
                                }
                            }

                            if (curves.Count >= 1)
                            {
                                var rebar = CreateRebarInstance(doc, RebarStyle.Standard, barType, hostElement, dirW, curves);

                                if (rebar != null)
                                {
                                    allCreatedRebars.Add(rebar); rebarItemOf[rebar.Id] = item;
                                    item.SourceRebarId = rebar.Id;
                                    var accessor = rebar.GetShapeDrivenAccessor();
                                    if (accessor != null && rangeWidth > 20.0)
                                    {
                                        if (item.LayoutRule == "Fixed Number")
                                        {
                                            accessor.SetLayoutAsFixedNumber(Math.Max(2, item.Quantity), rangeWidth * MmToFeet, true, true, true);
                                        }
                                        else if (item.LayoutRule == "Number with Spacing")
                                        {
                                            if (item.Quantity <= 1)
                                            {
                                                accessor.SetLayoutAsSingle();
                                            }
                                            else
                                            {
                                                accessor.SetLayoutAsNumberWithSpacing(item.Quantity, Math.Max(20.0, item.SpacingMm) * MmToFeet, true, true, true);
                                            }
                                        }
                                        else if (item.LayoutRule == "Single")
                                        {
                                            accessor.SetLayoutAsSingle();
                                        }
                                        else
                                        {
                                            double spacingFt = Math.Max(50.0, item.SpacingMm) * MmToFeet;
                                            accessor.SetLayoutAsMaximumSpacing(spacingFt, rangeWidth * MmToFeet, true, true, true);
                                        }
                                    }
                                    else
                                    {
                                        accessor?.SetLayoutAsSingle();
                                    }

                                    if (item.LayoutRule != "Number with Spacing")
                                    {
                                        LockRebarDistributionHandlesToHost(rebar, hostElement);
                                    }
                                    if (ShouldEnableVaryingForItem(model, item))
                                    {
                                        double sampleCoord = useSteppedOrSkewedLong ? startX : 0.0;
                                        EnableVaryingShapeDrivenRebar(doc, rebar, hostElement, model, item, dirL, dirW, dirH, sampleCoord, hasLeftChamferLong, hasRightChamferLong);
                                    }
                                    createdRebarCount++;
                                    summaryList.Add($"• Lớp {item.Layer} (Dọc): Đã tạo 1 Rebar Set rải theo bề rộng W ({item.LayoutRule}, W={rangeWidth:F0}mm)");
                                }
                            }
                        }
                    }

                    // Thiết lập hiển thị dạng hình khối 3D đặc (Solid) và nhìn xuyên thấu qua bê tông (Unobscured) trong các khung nhìn 3D
                    try
                    {
                        var views3D = new FilteredElementCollector(doc)
                            .OfClass(typeof(View3D))
                            .Cast<View3D>()
                            .Where(v => !v.IsTemplate)
                            .ToList();

                        if (views3D.Count > 0 && allCreatedRebars.Count > 0)
                        {
                            foreach (var r in allCreatedRebars)
                            {
                                foreach (var v3d in views3D)
                                {
                                    try
                                    {
                                        r.SetUnobscuredInView(v3d, true);
                                    }
                                    catch (Exception exV)
                                    {
                                        Debug.WriteLine($"[PlankRebarCreationService] SetUnobscuredInView view {v3d.Name} error: {exV.Message}");
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception exViews)
                    {
                        Debug.WriteLine($"[PlankRebarCreationService] Lỗi thiết lập SolidInView: {exViews.Message}");
                    }

                    AssignPartitionFromTypeMark(doc, hostElement, allCreatedRebars, result.Notes);
                    WriteRebarInfo(allCreatedRebars, rebarItemOf, infoSettings, result.Notes);

                    trans.Commit();
                    result.Success = true;
                    result.CreatedCount = createdRebarCount;
                    result.CreatedLayerSummaries = summaryList;
                    result.Message = $"Bố trí thành công {createdRebarCount} đối tượng Rebar 3D vào cấu kiện.";
                }
                catch (Exception ex)
                {
                    trans.RollBack();
                    result.Success = false;
                    result.Message = $"Lỗi khi tạo Rebar 3D: {ex.Message}";
                    Debug.WriteLine($"[PlankRebarCreationService.CreateRebars] Exception: {ex}");
                }
            }

            return result;
        }

        public const string CommentsParamName = "Comments";

        /// <summary>Tên các parameter instance kiểu Text của Structural Rebar (Comments + Project/Shared Parameter đã bind).</summary>
        public static List<string> GetRebarTextParameterNames(Document doc)
        {
            var names = new List<string> { CommentsParamName };
            try
            {
                var rebarCat = Category.GetCategory(doc, BuiltInCategory.OST_Rebar);
                var it = doc.ParameterBindings.ForwardIterator();
                it.Reset();
                while (it.MoveNext())
                {
                    if (it.Key is not Definition def || it.Current is not InstanceBinding ib) continue;
                    if (rebarCat == null || !ib.Categories.Contains(rebarCat)) continue;
                    if (def.GetDataType() != SpecTypeId.String.Text) continue;
                    if (!names.Contains(def.Name)) names.Add(def.Name);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GetRebarTextParameterNames] {ex}");
            }
            return names.Take(1).Concat(names.Skip(1).OrderBy(n => n)).ToList();
        }

        /// <summary>Layer / Shape của 1 dòng cấu hình theo quy tắc đã chốt.</summary>
        public static (string Layer, string Shape) GetLayerAndShape(PlankRebarConfigItem item)
        {
            if (string.Equals(item.Layer, "Links", StringComparison.OrdinalIgnoreCase)) return (string.Empty, "LINKS");

            string l = item.HookTypeLeft ?? "None";
            string r = item.HookTypeRight ?? "None";
            bool IsZ(string h) => h.IndexOf("Z-Crank", StringComparison.OrdinalIgnoreCase) >= 0;
            bool IsHook(string h) => h.IndexOf("Hook", StringComparison.OrdinalIgnoreCase) >= 0; // "Hook 90° Up/Down", "U-Hook"

            string shape;
            if (IsZ(l) || IsZ(r)) shape = "Z-BARS";
            else
            {
                int hooks = (IsHook(l) ? 1 : 0) + (IsHook(r) ? 1 : 0);
                shape = hooks == 2 ? "U-BARS" : hooks == 1 ? "L-BARS" : string.Empty;
            }
            return (item.Layer ?? string.Empty, shape);
        }

        private static Parameter? FindRebarTextParam(Rebar r, string name)
        {
            if (string.Equals(name, CommentsParamName, StringComparison.Ordinal))
                return r.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            return r.LookupParameter(name);
        }

        /// <summary>Ghi Layer / Shape vào parameter của thép theo cài đặt (Separate hoặc Combined).</summary>
        private static void WriteRebarInfo(List<Rebar> rebars, Dictionary<ElementId, PlankRebarConfigItem> itemOf,
            PlankDrawingSettings? s, List<string> notes)
        {
            if (s == null || rebars.Count == 0) return;
            bool combined = string.Equals(s.RebarInfoMode, "Combined", StringComparison.Ordinal);
            var targets = new List<(string Param, Func<string, string, string> Value)>();
            if (combined)
            {
                if (!string.IsNullOrEmpty(s.CombinedParamName))
                    targets.Add((s.CombinedParamName!, (layer, shape) => $"{layer} {shape}".Trim()));
            }
            else
            {
                if (!string.IsNullOrEmpty(s.LayerParamName)) targets.Add((s.LayerParamName!, (layer, shape) => layer));
                if (!string.IsNullOrEmpty(s.ShapeParamName)) targets.Add((s.ShapeParamName!, (layer, shape) => shape));
            }
            if (targets.Count == 0) return;

            var missing = new HashSet<string>();
            int ok = 0;
            foreach (var r in rebars)
            {
                if (!itemOf.TryGetValue(r.Id, out var item)) continue;
                var (layer, shape) = GetLayerAndShape(item);
                foreach (var (paramName, valueOf) in targets)
                {
                    try
                    {
                        var p = FindRebarTextParam(r, paramName);
                        if (p == null || p.IsReadOnly || p.StorageType != StorageType.String)
                        {
                            missing.Add(paramName);
                            continue;
                        }
                        p.Set(valueOf(layer, shape));
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[WriteRebarInfo] Rebar {r.Id} / {paramName}: {ex}");
                        notes.Add($"   └─ [Lỗi] Rebar {r.Id}: không ghi được \"{paramName}\": {ex.Message}");
                    }
                }
            }
            foreach (var m in missing)
                notes.Add($"   └─ [Cảnh báo] Parameter \"{m}\" không có trên thép hoặc chỉ đọc / không phải Text -> bỏ qua.");
            string mode = combined ? $"Combined → {s.CombinedParamName}" : $"Layer → {s.LayerParamName ?? "<None>"}, Shape → {s.ShapeParamName ?? "<None>"}";
            notes.Add($"   └─ Ghi thông tin Layer/Shape ({mode}): {ok} giá trị.");
        }

        /// <summary>Gán Partition (NUMBER_PARTITION_PARAM) của thép = Type Mark (ALL_MODEL_TYPE_MARK) của cấu kiện host.</summary>
        private static void AssignPartitionFromTypeMark(Document doc, Element hostElement, List<Rebar> rebars, List<string> notes)
        {
            if (rebars.Count == 0) return;

            string typeMark = string.Empty;
            try
            {
                var typeId = hostElement.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    typeMark = doc.GetElement(typeId)?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? string.Empty;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AssignPartitionFromTypeMark.TypeMark] {ex}");
                notes.Add($"   └─ [Lỗi] Không đọc được Type Mark của cấu kiện: {ex.Message}");
                return;
            }

            if (string.IsNullOrWhiteSpace(typeMark))
            {
                notes.Add("   └─ [Cảnh báo] Type Mark của cấu kiện đang trống -> không gán Partition cho thép.");
                return;
            }

            int ok = 0;
            foreach (var r in rebars)
            {
                try
                {
                    var p = r.get_Parameter(BuiltInParameter.NUMBER_PARTITION_PARAM);
                    if (p == null || p.IsReadOnly)
                    {
                        notes.Add($"   └─ [Lỗi] Rebar {r.Id}: tham số Partition không tồn tại hoặc chỉ đọc.");
                        continue;
                    }
                    p.Set(typeMark);
                    ok++;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AssignPartitionFromTypeMark] Rebar {r.Id}: {ex}");
                    notes.Add($"   └─ [Lỗi] Rebar {r.Id}: không gán được Partition: {ex.Message}");
                }
            }
            notes.Add($"   └─ Gán Partition = \"{typeMark}\" (Type Mark) cho {ok}/{rebars.Count} thép.");
        }

        private static double GetTopElevationAt(List<PlankPoint2D> polygon, double xMm, PlankGeometryModel model)
        {
            if (polygon == null || polygon.Count < 3) return model.HeightMm;

            double minPolyX = polygon.Min(p => p.X);
            double maxPolyX = polygon.Max(p => p.X);
            double clampedX = Math.Max(minPolyX, Math.Min(maxPolyX, xMm));

            double maxY = double.MinValue;
            int n = polygon.Count;
            for (int i = 0; i < n; i++)
            {
                var p1 = polygon[i];
                var p2 = polygon[(i + 1) % n];

                double segMinX = Math.Min(p1.X, p2.X);
                double segMaxX = Math.Max(p1.X, p2.X);

                if (clampedX >= segMinX - 0.5 && clampedX <= segMaxX + 0.5)
                {
                    if (Math.Abs(p2.X - p1.X) > 0.01)
                    {
                        double t = (clampedX - p1.X) / (p2.X - p1.X);
                        t = Math.Max(0.0, Math.Min(1.0, t));
                        double y = p1.Y + t * (p2.Y - p1.Y);
                        if (y > maxY) maxY = y;
                    }
                    else
                    {
                        double y = Math.Max(p1.Y, p2.Y);
                        if (y > maxY) maxY = y;
                    }
                }
            }

            return maxY > double.MinValue ? maxY : model.HeightMm;
        }

        /// <summary>
        /// Mốc đo lùi đầu / lùi cuối rải cho lớp thép trên (T) theo bề rộng (toạ độ X mặt cắt ngang):
        /// góc giao mặt trên - mặt vát (hoặc bậc đứng); không có vát thì mặt đứng (±W/2).
        /// Phải giữ khớp với PlankRebarWindow.GetTopLayerReferenceEdges (preview).
        /// </summary>
        private static (double LeftRef, double RightRef) GetTopLayerReferenceEdges(PlankGeometryModel model)
            => GetTopReferenceEdgesOfPolygon(model.CrossSectionPolygon, model.WidthMm / 2.0, model);

        /// <summary>
        /// Như trên nhưng theo CHIỀU DÀI (plank vát mũi ở 2 cạnh ngắn): dùng đường bao mặt cắt dọc.
        /// Toạ độ trả về lấy tâm chiều dài làm gốc (khớp -L/2..L/2 của code tạo thép).
        /// </summary>
        private static (double LeftRef, double RightRef) GetTopLayerReferenceEdgesAlongLength(PlankGeometryModel model)
            => GetTopReferenceEdgesOfPolygon(model.LongitudinalPolygon, model.LengthMm / 2.0, model);

        private static (double LeftRef, double RightRef) GetTopReferenceEdgesOfPolygon(List<PlankPoint2D>? polygon, double halfSpan, PlankGeometryModel model)
        {
            bool hasPoly = polygon != null && polygon.Count >= 3;
            if (!hasPoly) return (-halfSpan, halfSpan);
            double center = (polygon!.Min(p => p.X) + polygon!.Max(p => p.X)) / 2.0;
            var (l, r) = GetTopReferenceEdgesRaw(polygon!, model);
            return (l - center, r - center);
        }

        private static (double LeftRef, double RightRef) GetTopReferenceEdgesRaw(List<PlankPoint2D> polygon, PlankGeometryModel model)
        {
            bool hasPoly = true;
            double left = polygon.Min(p => p.X);
            double right = polygon.Max(p => p.X);
            if (!hasPoly) return (left, right);

            var contour = GetTopContourVertices(polygon!, model);
            for (int ci = 0; ci < contour.Count - 1; ci++)
            {
                double segDx = contour[ci + 1].X - contour[ci].X;
                double segDy = contour[ci + 1].Y - contour[ci].Y;
                if ((segDx > 10.0 && (segDy / segDx) < -0.05) || (segDx >= -1.0 && segDy < -15.0))
                {
                    if (contour[ci].X < right - 1.0) right = contour[ci].X;
                    break;
                }
            }
            for (int ci = 0; ci < contour.Count - 1; ci++)
            {
                double segDx = contour[ci + 1].X - contour[ci].X;
                double segDy = contour[ci + 1].Y - contour[ci].Y;
                if ((segDx > 10.0 && (segDy / segDx) > 0.05) || (segDx >= -1.0 && segDy > 15.0))
                {
                    if (contour[ci + 1].X > left + 1.0) left = contour[ci + 1].X;
                }
            }
            if (right - left < 50.0)
            {
                left = polygon!.Min(p => p.X);
                right = polygon!.Max(p => p.X);
            }
            return (left, right);
        }

        private static List<PlankPoint2D> GetTopContourVertices(List<PlankPoint2D> polygon, PlankGeometryModel model)
        {
            var result = new List<PlankPoint2D>();
            if (polygon == null || polygon.Count < 3)
            {
                result.Add(new PlankPoint2D(-model.WidthMm / 2.0, model.HeightMm));
                result.Add(new PlankPoint2D(model.WidthMm / 2.0, model.HeightMm));
                return result;
            }

            double minX = polygon.Min(p => p.X);
            double maxX = polygon.Max(p => p.X);
            double h = model.HeightMm;

            var topSegments = new List<(PlankPoint2D P1, PlankPoint2D P2)>();
            int n = polygon.Count;

            for (int i = 0; i < n; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % n];

                var pLeft = a.X <= b.X ? a : b;
                var pRight = a.X <= b.X ? b : a;

                double dx = pRight.X - pLeft.X;
                double dy = pRight.Y - pLeft.Y;

                if (dx < 5.0) continue;
                if (Math.Max(pLeft.Y, pRight.Y) < 0.25 * h) continue;
                if (Math.Abs(dy / dx) > 1.25) continue;

                double midX = (pLeft.X + pRight.X) / 2.0;
                double midY = (pLeft.Y + pRight.Y) / 2.0;
                double topElev = GetTopElevationAt(polygon, midX, model);

                if (Math.Abs(midY - topElev) <= 3.0)
                {
                    topSegments.Add((pLeft, pRight));
                }
            }

            if (topSegments.Count == 0)
            {
                result.Add(new PlankPoint2D(minX, GetTopElevationAt(polygon, minX, model)));
                result.Add(new PlankPoint2D(maxX, GetTopElevationAt(polygon, maxX, model)));
                return result;
            }

            topSegments = topSegments.OrderBy(s => s.P1.X).ToList();
            result.Add(topSegments[0].P1);
            for (int i = 0; i < topSegments.Count; i++)
            {
                var curr = topSegments[i];
                if (result.Count > 0 && Math.Abs(curr.P1.X - result.Last().X) > 2.0)
                {
                    result.Add(curr.P1);
                }
                result.Add(curr.P2);
            }

            var merged = new List<PlankPoint2D>();
            foreach (var p in result)
            {
                if (merged.Count == 0 || Math.Abs(p.X - merged.Last().X) > 2.0)
                {
                    merged.Add(p);
                }
                else if (p.Y > merged.Last().Y)
                {
                    merged[merged.Count - 1] = p;
                }
            }

            for (int i = 1; i < merged.Count - 1; i++)
            {
                var prev = merged[i - 1];
                var curr = merged[i];
                var next = merged[i + 1];

                double dx1 = curr.X - prev.X;
                double dy1 = curr.Y - prev.Y;
                double dx2 = next.X - curr.X;
                double dy2 = next.Y - curr.Y;

                double cross = dx1 * dy2 - dy1 * dx2;
                double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);

                if (len1 > 1e-3 && len2 > 1e-3 && Math.Abs(cross) / (len1 * len2) < 0.02)
                {
                    merged.RemoveAt(i);
                    i--;
                }
            }

            if (merged.Count < 2)
            {
                merged.Clear();
                merged.Add(new PlankPoint2D(minX, GetTopElevationAt(polygon, minX, model)));
                merged.Add(new PlankPoint2D(maxX, GetTopElevationAt(polygon, maxX, model)));
            }

            return merged;
        }

        private static List<PlankPoint2D> FlattenTopContour(List<PlankPoint2D> contour, out double minFlatY, out double flatMinX, out double flatMaxX, out bool hasFlat)
        {
            minFlatY = double.MaxValue;
            flatMinX = double.MaxValue;
            flatMaxX = double.MinValue;
            hasFlat = false;

            if (contour == null || contour.Count < 2)
                return contour ?? new List<PlankPoint2D>();

            double maxFlatY = double.MinValue;
            for (int i = 0; i < contour.Count - 1; i++)
            {
                double dx = contour[i + 1].X - contour[i].X;
                double dy = contour[i + 1].Y - contour[i].Y;
                if (dx > 1e-4 && Math.Abs(dy / dx) < 0.12)
                {
                    maxFlatY = Math.Max(maxFlatY, Math.Max(contour[i].Y, contour[i + 1].Y));
                }
            }

            if (maxFlatY <= double.MinValue + 1.0)
                return contour;

            var isFlatSeg = new bool[contour.Count - 1];
            for (int i = 0; i < contour.Count - 1; i++)
            {
                double dx = contour[i + 1].X - contour[i].X;
                double dy = contour[i + 1].Y - contour[i].Y;
                if (dx > 1e-4 && Math.Abs(dy / dx) < 0.12 &&
                    Math.Max(contour[i].Y, contour[i + 1].Y) >= maxFlatY - 25.0)
                {
                    isFlatSeg[i] = true;
                    hasFlat = true;
                    minFlatY = Math.Min(minFlatY, Math.Min(contour[i].Y, contour[i + 1].Y));
                    flatMinX = Math.Min(flatMinX, contour[i].X);
                    flatMaxX = Math.Max(flatMaxX, contour[i + 1].X);
                }
            }

            if (!hasFlat)
                return contour;

            var flattened = new List<PlankPoint2D>(contour.Count);
            for (int i = 0; i < contour.Count; i++)
            {
                bool touchesFlat = (i > 0 && isFlatSeg[i - 1]) || (i < contour.Count - 1 && isFlatSeg[i]);
                flattened.Add(touchesFlat
                    ? new PlankPoint2D(contour[i].X, minFlatY)
                    : contour[i]);
            }
            return flattened;
        }

        private static double GetEffectiveTopElevationAt(List<PlankPoint2D> polygon, double xMm, PlankGeometryModel model)
        {
            var contour = GetTopContourVertices(polygon, model);
            FlattenTopContour(contour, out double minFlatY, out double flatMinX, out double flatMaxX, out bool hasFlat);
            if (hasFlat && xMm >= flatMinX - 1e-3 && xMm <= flatMaxX + 1e-3)
            {
                return minFlatY;
            }
            return GetTopElevationAt(polygon, xMm, model);
        }

        /// <summary>
        /// Chỉ bẻ vát đầu thanh thép lớp Top khi tại đầu đó có cạnh vát mép nối trực tiếp từ mặt đỉnh cao (TopHighMinZMm),
        /// tuyệt đối không bẻ nhầm theo đoạn bậc hạ thấp.
        /// </summary>
        private static (List<PlankPoint2D> Body, bool HasLeftChamfer, bool HasRightChamfer) BuildSelectiveTopBarBody(
            List<PlankPoint2D>? sectionPoly,
            double startX,
            double endX,
            double flatTopY,
            double coverOffset,
            PlankGeometryModel model,
            double effEndOffsetLeft = -50.0,
            double effEndOffsetRight = -50.0)
        {
            var body = new List<PlankPoint2D>();
            if (sectionPoly == null || sectionPoly.Count < 3 || endX <= startX + 10.0)
            {
                body.Add(new PlankPoint2D(startX, flatTopY));
                body.Add(new PlankPoint2D(endX, flatTopY));
                return (body, false, false);
            }

            double polyMinX = sectionPoly.Min(p => p.X);
            double polyMaxX = sectionPoly.Max(p => p.X);
            double topRefY = (model.TopHighMinZMm > 1.0 && model.HasSteppedTop) ? model.TopHighMinZMm : sectionPoly.Max(p => p.Y);
            double minElevY = Math.Max(30.0, coverOffset);

            (PlankPoint2D highPt, PlankPoint2D lowPt)? leftChamfer = null;
            (PlankPoint2D highPt, PlankPoint2D lowPt)? rightChamfer = null;

            int n = sectionPoly.Count;
            for (int i = 0; i < n; i++)
            {
                var a = sectionPoly[i];
                var b = sectionPoly[(i + 1) % n];
                var pHigh = a.Y >= b.Y ? a : b;
                var pLow = a.Y >= b.Y ? b : a;

                if (pHigh.Y < topRefY - 25.0) continue;
                double dy = pHigh.Y - pLow.Y;
                double dx = Math.Abs(pHigh.X - pLow.X);
                if (dy < 20.0 || dx < 10.0) continue;

                double slope = dy / dx;
                if (slope < 0.42 || slope > 2.2) continue; // Dải góc vát ~23° -> ~65° (bao trọn 30° -> 60°)

                if (pLow.X < pHigh.X && pLow.X <= polyMinX + 80.0 && startX <= pHigh.X + 120.0)
                {
                    leftChamfer = (pHigh, pLow);
                }
                else if (pLow.X > pHigh.X && pLow.X >= polyMaxX - 80.0 && endX >= pHigh.X - 120.0)
                {
                    rightChamfer = (pHigh, pLow);
                }
            }

            double effStartX = leftChamfer.HasValue ? Math.Min(startX, leftChamfer.Value.lowPt.X - effEndOffsetLeft) : startX;
            double effEndX = rightChamfer.HasValue ? Math.Max(endX, rightChamfer.Value.lowPt.X + effEndOffsetRight) : endX;
            bool hasLeft = leftChamfer.HasValue && effStartX < leftChamfer.Value.highPt.X - 5.0;
            bool hasRight = rightChamfer.HasValue && effEndX > rightChamfer.Value.highPt.X + 5.0;

            if (hasLeft && leftChamfer.HasValue)
            {
                var (pH, pL) = leftChamfer.Value;
                double vx = pH.X - pL.X;
                double vy = pH.Y - pL.Y;
                double len = Math.Sqrt(vx * vx + vy * vy);
                double nx = vy / len;
                double ny = -vx / len;
                double ox = pL.X + coverOffset * nx;
                double oy = pL.Y + coverOffset * ny;
                double bendX = Math.Abs(vy) > 1e-3 ? ox + (flatTopY - oy) * (vx / vy) : pH.X;
                double chamferX = effStartX;
                double endChamferY = Math.Abs(vx) > 1e-3 ? oy + (chamferX - ox) * (vy / vx) : oy;
                if (endChamferY < minElevY && Math.Abs(vy) > 1e-3)
                {
                    endChamferY = minElevY;
                    chamferX = ox + (minElevY - oy) * (vx / vy);
                }
                else if (endChamferY > flatTopY && Math.Abs(vy) > 1e-3)
                {
                    endChamferY = flatTopY;
                    chamferX = ox + (flatTopY - oy) * (vx / vy);
                }

                body.Add(new PlankPoint2D(chamferX, endChamferY));
                if (bendX > chamferX + 5.0 && bendX < effEndX - 5.0)
                {
                    body.Add(new PlankPoint2D(bendX, flatTopY));
                }
            }
            else
            {
                body.Add(new PlankPoint2D(effStartX, flatTopY));
            }

            if (hasRight && rightChamfer.HasValue)
            {
                var (pH, pL) = rightChamfer.Value;
                double vx = pL.X - pH.X;
                double vy = pL.Y - pH.Y;
                double len = Math.Sqrt(vx * vx + vy * vy);
                double nx = vy / len;
                double ny = -vx / len;
                double ox = pH.X + coverOffset * nx;
                double oy = pH.Y + coverOffset * ny;
                double bendX = Math.Abs(vy) > 1e-3 ? ox + (flatTopY - oy) * (vx / vy) : pH.X;
                double chamferX = effEndX;
                double endChamferY = Math.Abs(vx) > 1e-3 ? oy + (chamferX - ox) * (vy / vx) : oy;
                if (endChamferY < minElevY && Math.Abs(vy) > 1e-3)
                {
                    endChamferY = minElevY;
                    chamferX = ox + (minElevY - oy) * (vx / vy);
                }
                else if (endChamferY > flatTopY && Math.Abs(vy) > 1e-3)
                {
                    endChamferY = flatTopY;
                    chamferX = ox + (flatTopY - oy) * (vx / vy);
                }

                if (bendX > body.Last().X + 5.0 && bendX < chamferX - 5.0)
                {
                    body.Add(new PlankPoint2D(bendX, flatTopY));
                }
                body.Add(new PlankPoint2D(chamferX, endChamferY));
            }
            else
            {
                body.Add(new PlankPoint2D(effEndX, flatTopY));
            }

            return (body, hasLeft, hasRight);
        }

        private static List<PlankPoint2D> ComputeTopRebarPath(
            List<PlankPoint2D> polygon, double barLeftX, double barRightX, double coverOffset, PlankGeometryModel model)
        {
            var contour = FlattenTopContour(GetTopContourVertices(polygon, model), out _, out _, out _, out _);
            var path = new List<PlankPoint2D>();

            if (contour.Count < 2)
            {
                path.Add(new PlankPoint2D(barLeftX, model.HeightMm - coverOffset));
                path.Add(new PlankPoint2D(barRightX, model.HeightMm - coverOffset));
                return path;
            }

            int segCount = contour.Count - 1;
            var linePoints = new List<PlankPoint2D>();
            var lineDirs = new List<PlankPoint2D>();

            for (int i = 0; i < segCount; i++)
            {
                var A = contour[i];
                var B = contour[i + 1];

                double dx = B.X - A.X;
                double dy = B.Y - A.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-4) len = 1.0;

                double ux = dx / len;
                double uy = dy / len;

                double nx = dy / len;
                double ny = -dx / len;

                lineDirs.Add(new PlankPoint2D(ux, uy));
                linePoints.Add(new PlankPoint2D(A.X + coverOffset * nx, A.Y + coverOffset * ny));
            }

            var corners = new List<PlankPoint2D>();
            for (int i = 0; i < segCount - 1; i++)
            {
                var P1 = linePoints[i];
                var u1 = lineDirs[i];
                var P2 = linePoints[i + 1];
                var u2 = lineDirs[i + 1];

                double det = u1.X * u2.Y - u1.Y * u2.X;
                if (Math.Abs(det) > 1e-4)
                {
                    double s = ((P2.X - P1.X) * u2.Y - (P2.Y - P1.Y) * u2.X) / det;
                    corners.Add(new PlankPoint2D(P1.X + s * u1.X, P1.Y + s * u1.Y));
                }
                else
                {
                    corners.Add(new PlankPoint2D(contour[i + 1].X, contour[i + 1].Y - coverOffset));
                }
            }

            double GetOffsetY(double x)
            {
                int segIdx = 0;
                for (int i = 0; i < corners.Count; i++)
                {
                    if (x > corners[i].X)
                    {
                        segIdx = i + 1;
                    }
                }
                if (segIdx >= segCount) segIdx = segCount - 1;

                var P = linePoints[segIdx];
                var u = lineDirs[segIdx];
                if (Math.Abs(u.X) > 1e-4)
                {
                    double t = (x - P.X) / u.X;
                    return P.Y + t * u.Y;
                }
                return P.Y;
            }

            path.Add(new PlankPoint2D(barLeftX, GetOffsetY(barLeftX)));

            foreach (var corner in corners)
            {
                if (corner.X > barLeftX + 2.0 && corner.X < barRightX - 2.0)
                {
                    path.Add(corner);
                }
            }

            path.Add(new PlankPoint2D(barRightX, GetOffsetY(barRightX)));

            return path;
        }
    }
}
