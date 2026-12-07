using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    public static class PlankGeometryService
    {
        private const double FeetToMm = 304.8;

        public static PlankGeometryModel ExtractPlankGeometry(Element element)
        {
            var model = new PlankGeometryModel
            {
                ElementId = element.Id,
                ElementName = $"{element.Category?.Name ?? "Element"}: {element.Name}",
                CategoryName = element.Category?.Name ?? "Unknown"
            };

            try
            {
                var opt = new Options
                {
                    DetailLevel = ViewDetailLevel.Fine,
                    ComputeReferences = false,
                    IncludeNonVisibleObjects = false
                };

                var geomElem = element.get_Geometry(opt);
                if (geomElem == null)
                {
                    GenerateFallbackRectangles(model, 6000, 2000, 353);
                    return model;
                }

                var solid = GetDominantSolid(geomElem);
                if (solid == null || solid.Volume < 1e-4)
                {
                    GenerateFallbackRectangles(model, 6000, 2000, 353);
                    return model;
                }

                // 1. Xác định hệ trục cục bộ phẳng hoàn toàn tự động (Độc lập với Category & Khử góc xoay dự án)
                DetermineLocalAxes(solid, out XYZ origin, out XYZ dirL, out XYZ dirW, out XYZ dirH);
                model.Origin = origin;
                model.LengthDirection = dirL;
                model.WidthDirection = dirW;
                model.HeightDirection = dirH;

                // 2. Tính toán kích thước bao (Bounding Dimensions) và điểm Tâm Đáy (BottomCenterPoint)
                ComputeBoundingDimensions(solid, origin, dirL, dirW, dirH, 
                    out double lenMm, out double widthMm, out double heightMm, out XYZ bottomCenterPoint);

                model.LengthMm = lenMm > 1 ? lenMm : 6000;
                model.WidthMm = widthMm > 1 ? widthMm : 2000;
                model.HeightMm = heightMm > 1 ? heightMm : 353;
                model.BottomCenterPoint = bottomCenterPoint;

                // 3. Trích xuất đa giác mặt cắt ngang THẬT (bao gồm vát sườn, rãnh ngàm từ Void) theo gốc BottomCenterPoint
                model.CrossSectionPolygon = ExtractCrossSectionPolygon(solid, bottomCenterPoint, dirL, dirW, dirH, model.WidthMm, model.HeightMm);

                // 4. Trích xuất đa giác mặt cắt dọc THẬT theo gốc BottomCenterPoint
                model.LongitudinalPolygon = ExtractLongitudinalPolygon(solid, bottomCenterPoint, dirL, dirW, dirH, model.LengthMm, model.HeightMm);

                // 5. Trích xuất đa giác mặt bằng thẳng thớm kèm các đường gân vát sườn
                ExtractPlanGeometry(solid, origin, dirL, dirW, dirH, model);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankGeometryService.ExtractPlankGeometry] Exception: {ex}");
                GenerateFallbackRectangles(model, 6000, 2000, 353);
            }

            return model;
        }

        private static Solid? GetDominantSolid(GeometryElement geomElem)
        {
            Solid? largestSolid = null;
            double maxVol = 0;

            foreach (var geomObj in geomElem)
            {
                if (geomObj is Solid s && s.Volume > maxVol && s.Faces.Size > 0)
                {
                    largestSolid = s;
                    maxVol = s.Volume;
                }
                else if (geomObj is GeometryInstance inst)
                {
                    // Lấy hình học Instance đã trừ sạch các lệnh Void cuts
                    var instGeom = inst.GetInstanceGeometry();
                    if (instGeom != null)
                    {
                        foreach (var subObj in instGeom)
                        {
                            if (subObj is Solid subSolid && subSolid.Volume > maxVol && subSolid.Faces.Size > 0)
                            {
                                largestSolid = subSolid;
                                maxVol = subSolid.Volume;
                            }
                        }
                    }
                }
            }

            return largestSolid;
        }

        private static void DetermineLocalAxes(Solid solid,
            out XYZ origin, out XYZ dirL, out XYZ dirW, out XYZ dirH)
        {
            origin = solid.ComputeCentroid();

            // 1. XÁC ĐỊNH PHƯƠNG Z CHUẨN: Lấy từ vector pháp tuyến của Mặt Đáy (Bottom Face)
            // Tuyệt đối không lấy mặt đỉnh vì mặt đỉnh có thể có độ dốc thoát nước hoặc vát cạnh.
            // Mặt đáy là mặt phẳng đúc (Casting Bed) có diện tích lớn nhất và vector pháp tuyến hướng xuống (Z < -0.3).
            PlanarFace? bottomFace = null;
            double maxBottomArea = 0;

            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace pf && pf.FaceNormal.Z < -0.3)
                {
                    if (pf.Area > maxBottomArea)
                    {
                        bottomFace = pf;
                        maxBottomArea = pf.Area;
                    }
                }
            }

            if (bottomFace != null)
            {
                // Vector pháp tuyến ngoài của đáy cắm xuống (-n), vậy phương Z của cấu kiện hướng từ đáy lên là -FaceNormal
                dirH = (-bottomFace.FaceNormal).Normalize();
            }
            else
            {
                dirH = XYZ.BasisZ;
            }

            // 2. Thu thập hướng các cạnh nằm trên mặt phẳng tiếp xúc đáy để tìm trục Dọc (dirL) và trục Ngang (dirW)
            var dirScores = new Dictionary<int, (XYZ Vector, double TotalLength)>();

            // Ưu tiên quét các cạnh trực tiếp của Mặt Đáy để tìm phương nhịp chính
            var candidateEdges = bottomFace != null
                ? bottomFace.GetEdgesAsCurveLoops().SelectMany(loop => loop).Select(c => (c.GetEndPoint(0), c.GetEndPoint(1)))
                : solid.Edges.Cast<Edge>().Select(e => (e.Evaluate(0), e.Evaluate(1)));

            foreach (var (p0, p1) in candidateEdges)
            {
                var diff = p1 - p0;
                double len = diff.GetLength();
                if (len < 1e-4) continue;

                // Chiếu cạnh lên mặt phẳng vuông góc với dirH (mặt phẳng tiếp xúc đáy)
                var tangent = diff - dirH * diff.DotProduct(dirH);
                if (tangent.GetLength() < 1e-4) continue;

                var unit = tangent.Normalize();
                // Chuẩn hóa vector cùng hướng góc phần tư [0, PI)
                if (unit.X < -1e-5 || (Math.Abs(unit.X) <= 1e-5 && unit.Y < 0))
                {
                    unit = -unit;
                }

                // Góc tính theo độ để gom nhóm (làm tròn 1 độ)
                int angleKey = (int)Math.Round(Math.Atan2(unit.Y, unit.X) * 180.0 / Math.PI);
                if (angleKey < 0) angleKey += 180;
                if (angleKey >= 180) angleKey -= 180;

                if (!dirScores.ContainsKey(angleKey))
                {
                    dirScores[angleKey] = (unit, len);
                }
                else
                {
                    var existing = dirScores[angleKey];
                    dirScores[angleKey] = (existing.Vector, existing.TotalLength + len);
                }
            }

            // Chọn hướng có tổng chiều dài cạnh lớn nhất làm trục cơ sở
            XYZ bestAxisX = XYZ.BasisX;
            if (dirScores.Count > 0)
            {
                bestAxisX = dirScores.OrderByDescending(kv => kv.Value.TotalLength).First().Value.Vector;
            }

            XYZ bestAxisY = dirH.CrossProduct(bestAxisX).Normalize();

            // Đo kích thước bao dọc theo 2 trục để đảm bảo dirL luôn là Chiều Dài (lớn hơn), dirW là Chiều Rộng
            GetExtentsAlongAxis(solid, origin, bestAxisX, out double minX, out double maxX);
            GetExtentsAlongAxis(solid, origin, bestAxisY, out double minY, out double maxY);

            double spanX = maxX - minX;
            double spanY = maxY - minY;

            if (spanX >= spanY)
            {
                dirL = bestAxisX;
            }
            else
            {
                dirL = bestAxisY;
            }

            // dirW luôn là vector sang PHẢI trên màn hình khi nhìn theo phương nhịp dirL (dirL x dirH)
            dirW = dirL.CrossProduct(dirH).Normalize();
        }

        private static void ComputeBoundingDimensions(Solid solid, XYZ origin, XYZ dirL, XYZ dirW, XYZ dirH,
            out double lenMm, out double widthMm, out double heightMm, out XYZ bottomCenterPoint)
        {
            GetExtentsAlongAxis(solid, origin, dirL, out double minL, out double maxL);
            GetExtentsAlongAxis(solid, origin, dirW, out double minW, out double maxW);
            GetExtentsAlongAxis(solid, origin, dirH, out double minH, out double maxH);

            // Tìm planar face ở đáy (pháp tuyến ngược dirH) để neo chính xác 100% cao độ đáy phẳng
            PlanarFace? bottomFace = null;
            double maxBottomArea = 0;
            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace pf && pf.FaceNormal.DotProduct(dirH) < -0.7)
                {
                    if (pf.Area > maxBottomArea)
                    {
                        bottomFace = pf;
                        maxBottomArea = pf.Area;
                    }
                }
            }

            if (bottomFace != null)
            {
                minH = (bottomFace.Origin - origin).DotProduct(dirH);
            }

            lenMm = (maxL - minL) * FeetToMm;
            widthMm = (maxW - minW) * FeetToMm;
            heightMm = (maxH - minH) * FeetToMm;

            bottomCenterPoint = origin + ((minL + maxL) / 2.0) * dirL + ((minW + maxW) / 2.0) * dirW + minH * dirH;
        }

        private static void GetExtentsAlongAxis(Solid solid, XYZ origin, XYZ axis, out double minProj, out double maxProj)
        {
            minProj = double.MaxValue;
            maxProj = double.MinValue;

            foreach (Edge edge in solid.Edges)
            {
                var p0 = edge.Evaluate(0) - origin;
                var p1 = edge.Evaluate(1) - origin;

                double dot0 = p0.DotProduct(axis);
                double dot1 = p1.DotProduct(axis);

                minProj = Math.Min(minProj, Math.Min(dot0, dot1));
                maxProj = Math.Max(maxProj, Math.Max(dot0, dot1));
            }

            if (minProj > maxProj)
            {
                minProj = -1;
                maxProj = 1;
            }
        }

        private static List<PlankPoint2D>? FindBestCutPolygon(
            Solid cutSolid, XYZ cutNormal, XYZ origin, XYZ axisX, XYZ axisY, double expectedSpanMm)
        {
            List<PlankPoint2D>? bestFullSpanPoly = null;
            double bestFullSpanDist = double.MaxValue;
            double bestFullSpanArea = -1.0;

            List<PlankPoint2D>? fallbackPoly = null;
            double fallbackWidth = -1.0;

            foreach (Face face in cutSolid.Faces)
            {
                if (face is PlanarFace pf && Math.Abs(Math.Abs(pf.FaceNormal.DotProduct(cutNormal)) - 1.0) < 0.05)
                {
                    var polygon = ExtractLoopFromFace(pf, origin, axisX, axisY);
                    if (polygon == null || polygon.Count < 3) continue;

                    double polySpan = polygon.Max(p => p.X) - polygon.Min(p => p.X);
                    double dist = Math.Abs((pf.Origin - origin).DotProduct(cutNormal));

                    if (polySpan >= expectedSpanMm - 10.0)
                    {
                        if (dist < bestFullSpanDist - 1e-3 ||
                            (Math.Abs(dist - bestFullSpanDist) <= 1e-3 && pf.Area > bestFullSpanArea))
                        {
                            bestFullSpanDist = dist;
                            bestFullSpanArea = pf.Area;
                            bestFullSpanPoly = polygon;
                        }
                    }
                    else if (polySpan > fallbackWidth)
                    {
                        fallbackWidth = polySpan;
                        fallbackPoly = polygon;
                    }
                }
            }

            return bestFullSpanPoly ?? fallbackPoly;
        }

        private static List<PlankPoint2D> ExtractCrossSectionPolygon(Solid solid, XYZ origin, XYZ dirL, XYZ dirW, XYZ dirH,
            double widthMm, double heightMm)
        {
            // Cách 1: Cắt lát hình học thực tế qua tâm bằng CutWithHalfSpace (bỏ qua mặt bị void chia cắt nếu không đủ bề rộng)
            try
            {
                var cutPlane = Plane.CreateByNormalAndOrigin(dirL, origin);
                var cutSolid = BooleanOperationsUtils.CutWithHalfSpace(solid, cutPlane);

                if (cutSolid != null && cutSolid.Faces.Size > 0)
                {
                    var polygon = FindBestCutPolygon(cutSolid, dirL, origin, dirW, dirH, widthMm);
                    if (polygon != null && polygon.Count >= 3)
                    {
                        return NormalizeCrossSectionPolygon(polygon);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankGeometryService.ExtractCrossSectionPolygon] CutWithHalfSpace failed: {ex.Message}");
            }

            // Cách 2: Nếu cắt nửa solid thất bại, tìm trực tiếp mặt đầu dầm (End Face) có diện tích lớn nhất
            try
            {
                PlanarFace? bestEndFace = null;
                double maxArea = -1.0;
                foreach (Face face in solid.Faces)
                {
                    if (face is PlanarFace pf && Math.Abs(Math.Abs(pf.FaceNormal.DotProduct(dirL)) - 1.0) < 0.05)
                    {
                        if (pf.Area > maxArea)
                        {
                            maxArea = pf.Area;
                            bestEndFace = pf;
                        }
                    }
                }
                if (bestEndFace != null)
                {
                    var polygon = ExtractLoopFromFace(bestEndFace, origin, dirW, dirH);
                    if (polygon != null && polygon.Count >= 3)
                    {
                        return NormalizeCrossSectionPolygon(polygon);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankGeometryService.ExtractCrossSectionPolygon] Direct EndFace inspection failed: {ex.Message}");
            }

            // Cách 3: Fallback hình thang vát sườn chuẩn mực
            return CreateStandardCrossSection(widthMm, heightMm);
        }

        private static List<PlankPoint2D> ExtractLongitudinalPolygon(Solid solid, XYZ origin, XYZ dirL, XYZ dirW, XYZ dirH,
            double lenMm, double heightMm)
        {
            // Trích xuất mặt cắt dọc (nhìn theo phương chiều rộng dirW)
            try
            {
                var cutPlane = Plane.CreateByNormalAndOrigin(dirW, origin);
                var cutSolid = BooleanOperationsUtils.CutWithHalfSpace(solid, cutPlane);

                if (cutSolid != null && cutSolid.Faces.Size > 0)
                {
                    var polygon = FindBestCutPolygon(cutSolid, dirW, origin, dirL, dirH, lenMm);
                    if (polygon != null && polygon.Count >= 3)
                    {
                        return NormalizeLongitudinalPolygon(polygon);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankGeometryService.ExtractLongitudinalPolygon] Fallback: {ex.Message}");
            }

            return CreateStandardLongitudinalSection(lenMm, heightMm);
        }

        private static void ExtractPlanGeometry(Solid solid, XYZ origin, XYZ dirL, XYZ dirW, XYZ dirH,
            PlankGeometryModel model)
        {
            double l = model.LengthMm;
            double w = model.WidthMm;
            double hl = l / 2.0;
            double hw = w / 2.0;
            XYZ basePt = model.BottomCenterPoint;

            // 1. Đường bao mặt bằng thực tế lấy từ Mặt Đáy (Bottom Face)
            PlanarFace? bottomFace = null;
            double maxBottomArea = 0;
            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace pf && pf.FaceNormal.DotProduct(dirH) < -0.7)
                {
                    if (pf.Area > maxBottomArea)
                    {
                        bottomFace = pf;
                        maxBottomArea = pf.Area;
                    }
                }
            }

            List<PlankPoint2D>? bottomLoop = bottomFace != null
                ? ExtractLoopFromFace(bottomFace, basePt, dirL, dirW)
                : null;

            if (bottomLoop != null && bottomLoop.Count >= 3)
            {
                model.PlanPolygon = SimplifyCollinear2D(bottomLoop);
            }
            else
            {
                model.PlanPolygon = new List<PlankPoint2D>
                {
                    new PlankPoint2D(-hl, -hw),
                    new PlankPoint2D(hl, -hw),
                    new PlankPoint2D(hl, hw),
                    new PlankPoint2D(-hl, hw)
                };
            }

            // Kiểm tra xem tấm có bị cắt xéo / vát cạnh trên mặt bằng hay không
            bool hasAngledEdge = false;
            for (int i = 0; i < model.PlanPolygon.Count; i++)
            {
                var p1 = model.PlanPolygon[i];
                var p2 = model.PlanPolygon[(i + 1) % model.PlanPolygon.Count];
                double dx = Math.Abs(p2.X - p1.X);
                double dy = Math.Abs(p2.Y - p1.Y);
                if (dx > 5.0 && dy > 5.0)
                {
                    hasAngledEdge = true;
                    break;
                }
            }
            double rectArea = Math.Max(1.0, l * w);
            double polyArea = Math.Abs(ComputePolygonArea2D(model.PlanPolygon));
            model.IsSkewedPlan = hasAngledEdge || Math.Abs(polyArea - rectArea) > rectArea * 0.01;

            // 2. Trích xuất vùng mặt trên cao nhất (TopHighPlanPolygon) & cao độ điểm thấp nhất của mặt đó (hỗ trợ dốc thoát nước 1-5% + giật cấp)
            var upwardFaces = new List<(PlanarFace Face, double Area, double MinH, double MaxH)>();
            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace pf && pf.FaceNormal.DotProduct(dirH) > 0.95 && pf.Area > 1e-4)
                {
                    var loops = pf.GetEdgesAsCurveLoops();
                    if (loops == null || loops.Count == 0) continue;
                    double fMinH = double.MaxValue;
                    double fMaxH = double.MinValue;
                    foreach (CurveLoop loop in loops)
                    {
                        foreach (Curve c in loop)
                        {
                            double h0 = (c.GetEndPoint(0) - basePt).DotProduct(dirH) * FeetToMm;
                            double h1 = (c.GetEndPoint(1) - basePt).DotProduct(dirH) * FeetToMm;
                            if (h0 < fMinH) fMinH = h0;
                            if (h1 < fMinH) fMinH = h1;
                            if (h0 > fMaxH) fMaxH = h0;
                            if (h1 > fMaxH) fMaxH = h1;
                        }
                    }
                    if (fMaxH > fMinH - 1.0)
                    {
                        upwardFaces.Add((pf, pf.Area, fMinH, fMaxH));
                    }
                }
            }

            model.TopHighMinZMm = model.HeightMm;
            model.HasSteppedTop = false;
            model.TopHighPlanPolygon = model.PlanPolygon.ToList();

            if (upwardFaces.Count > 0)
            {
                double maxUpArea = upwardFaces.Max(f => f.Area);
                var meaningfulUp = upwardFaces.Where(f => f.Area >= maxUpArea * 0.002).ToList();
                if (meaningfulUp.Count == 0) meaningfulUp = upwardFaces;

                double peakH = meaningfulUp.Max(f => f.MaxH);
                var highFaces = meaningfulUp.Where(f => f.MaxH >= peakH - 25.0).ToList();
                if (highFaces.Count > 0)
                {
                    double highMinZ = highFaces.Min(f => f.MinH);
                    model.TopHighMinZMm = highMinZ > 1.0 ? highMinZ : model.HeightMm;
                    model.HasSteppedTop = meaningfulUp.Any(f => f.MaxH < model.TopHighMinZMm - 15.0);

                    if (highFaces.Count == 1)
                    {
                        var topLoop = ExtractLoopFromFace(highFaces[0].Face, basePt, dirL, dirW);
                        if (topLoop != null && topLoop.Count >= 3)
                        {
                            model.TopHighPlanPolygon = SimplifyCollinear2D(topLoop);
                        }
                    }
                    else
                    {
                        var allTopPts = new List<PlankPoint2D>();
                        foreach (var hf in highFaces)
                        {
                            var pts = ExtractLoopFromFace(hf.Face, basePt, dirL, dirW);
                            if (pts != null) allTopPts.AddRange(pts);
                        }
                        if (allTopPts.Count >= 3)
                        {
                            model.TopHighPlanPolygon = ComputeConvexHull2D(allTopPts);
                        }
                    }
                }
            }

            // 3. Tìm các đường nét gân vát sườn chạy dọc trên mặt đỉnh
            model.PlanInternalLines.Clear();

            GetExtentsAlongAxis(solid, origin, dirH, out double minH, out double maxH);
            double topHThreshold = maxH - 0.2; // Gần đỉnh theo phương dirH chuẩn từ mặt đáy

            var foundLines = new List<PlankLine2D>();

            foreach (Edge edge in solid.Edges)
            {
                var p0 = edge.Evaluate(0);
                var p1 = edge.Evaluate(1);

                double h0 = (p0 - origin).DotProduct(dirH);
                double h1 = (p1 - origin).DotProduct(dirH);

                // Cạnh phải nằm ở phần trên của cấu kiện theo phương dirH
                if (h0 < topHThreshold && h1 < topHThreshold) continue;

                var diff = p1 - p0;
                double edgeLen = diff.GetLength() * FeetToMm;
                if (edgeLen < 500) continue; // Bỏ qua cạnh ngắn

                var edgeDir = diff.Normalize();
                // Cạnh chạy song song với chiều dài dirL
                if (Math.Abs(Math.Abs(edgeDir.DotProduct(dirL)) - 1.0) < 0.05)
                {
                    // Chiếu sang tọa độ mặt bằng (U, V)
                    double u0 = (p0 - origin).DotProduct(dirL) * FeetToMm;
                    double v0 = (p0 - origin).DotProduct(dirW) * FeetToMm;
                    double u1 = (p1 - origin).DotProduct(dirL) * FeetToMm;
                    double v1 = (p1 - origin).DotProduct(dirW) * FeetToMm;

                    // Chỉ lấy các cạnh nằm phía trong mép ngoài (cạnh ranh giới vát sườn)
                    double absV = (Math.Abs(v0) + Math.Abs(v1)) / 2.0;
                    if (absV > 50 && absV < (hw - 40))
                    {
                        foundLines.Add(new PlankLine2D(new PlankPoint2D(u0, v0), new PlankPoint2D(u1, v1)));
                    }
                }
            }

            model.PlanInternalLines = foundLines;
        }

        private static List<PlankPoint2D>? ExtractLoopFromFace(PlanarFace pf, XYZ origin, XYZ axisX, XYZ axisY)
        {
            var loops = pf.GetEdgesAsCurveLoops();
            if (loops == null || loops.Count == 0) return null;

            var outerLoop = loops.OrderByDescending(l => l.GetExactLength()).FirstOrDefault();
            if (outerLoop == null) return null;

            var points = new List<PlankPoint2D>();
            foreach (Curve curve in outerLoop)
            {
                // Chia nhỏ cung tròn nếu có bo góc
                int numPts = curve is Arc ? 6 : 1;
                for (int i = 0; i < numPts; i++)
                {
                    double param = (double)i / numPts;
                    var pt = curve.Evaluate(param, true) - origin;
                    double u = pt.DotProduct(axisX) * FeetToMm;
                    double v = pt.DotProduct(axisY) * FeetToMm;
                    points.Add(new PlankPoint2D(u, v));
                }
            }

            return points;
        }

        private static List<PlankPoint2D> NormalizeCrossSectionPolygon(List<PlankPoint2D> rawPts)
        {
            if (rawPts.Count == 0) return rawPts;

            // Đưa đáy về Y = 0, tâm X đối xứng quanh 0
            double minX = rawPts.Min(p => p.X);
            double maxX = rawPts.Max(p => p.X);
            double minY = rawPts.Min(p => p.Y);

            double offsetX = (minX + maxX) / 2.0;
            double offsetY = minY;

            return rawPts.Select(p => new PlankPoint2D(p.X - offsetX, p.Y - offsetY)).ToList();
        }

        private static List<PlankPoint2D> NormalizeLongitudinalPolygon(List<PlankPoint2D> rawPts)
        {
            if (rawPts.Count == 0) return rawPts;

            double minY = rawPts.Min(p => p.Y);
            // Giữ nguyên tọa độ X theo hệ quy chiếu origin-dirL để Section 2 khớp 1:1 với PlanPolygon và 3D
            return rawPts.Select(p => new PlankPoint2D(p.X, p.Y - minY)).ToList();
        }

        private static List<PlankPoint2D> CreateStandardCrossSection(double widthMm, double heightMm)
        {
            // Fallback hình thang vát 2 sườn (đáy rộng W, đỉnh hẹp hơn 2*250mm, cao H)
            double w = widthMm;
            double h = heightMm;
            double hw = w / 2.0;
            double topInset = Math.Min(250.0, hw * 0.3);

            return new List<PlankPoint2D>
            {
                new PlankPoint2D(-hw, 0),
                new PlankPoint2D(hw, 0),
                new PlankPoint2D(hw, 40),
                new PlankPoint2D(hw - topInset, h),
                new PlankPoint2D(-hw + topInset, h),
                new PlankPoint2D(-hw, 40)
            };
        }

        private static List<PlankPoint2D> CreateStandardLongitudinalSection(double lenMm, double heightMm)
        {
            double l = lenMm;
            double h = heightMm;
            double hl = l / 2.0;

            return new List<PlankPoint2D>
            {
                new PlankPoint2D(-hl, 0),
                new PlankPoint2D(hl, 0),
                new PlankPoint2D(hl, h),
                new PlankPoint2D(-hl, h)
            };
        }

        private static void GenerateFallbackRectangles(PlankGeometryModel model, double l, double w, double h)
        {
            model.LengthMm = l;
            model.WidthMm = w;
            model.HeightMm = h;
            model.CrossSectionPolygon = CreateStandardCrossSection(w, h);
            model.LongitudinalPolygon = CreateStandardLongitudinalSection(l, h);
            model.PlanPolygon = new List<PlankPoint2D>
            {
                new PlankPoint2D(-l/2, -w/2),
                new PlankPoint2D(l/2, -w/2),
                new PlankPoint2D(l/2, w/2),
                new PlankPoint2D(-l/2, w/2)
            };
            model.TopHighPlanPolygon = model.PlanPolygon.ToList();
            model.TopHighMinZMm = h;
            model.IsSkewedPlan = false;
            model.HasSteppedTop = false;
        }

        private static double ComputePolygonArea2D(List<PlankPoint2D> pts)
        {
            if (pts == null || pts.Count < 3) return 0;
            double sum = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p1 = pts[i];
                var p2 = pts[(i + 1) % pts.Count];
                sum += p1.X * p2.Y - p2.X * p1.Y;
            }
            return sum * 0.5;
        }

        private static List<PlankPoint2D> SimplifyCollinear2D(List<PlankPoint2D> pts)
        {
            if (pts == null || pts.Count < 3) return pts ?? new List<PlankPoint2D>();
            var cleaned = new List<PlankPoint2D>();
            foreach (var p in pts)
            {
                if (cleaned.Count == 0 || Math.Sqrt(Math.Pow(p.X - cleaned[cleaned.Count - 1].X, 2) + Math.Pow(p.Y - cleaned[cleaned.Count - 1].Y, 2)) > 0.5)
                {
                    cleaned.Add(p);
                }
            }
            if (cleaned.Count >= 2 && Math.Sqrt(Math.Pow(cleaned[0].X - cleaned[cleaned.Count - 1].X, 2) + Math.Pow(cleaned[0].Y - cleaned[cleaned.Count - 1].Y, 2)) <= 0.5)
            {
                cleaned.RemoveAt(cleaned.Count - 1);
            }
            if (cleaned.Count < 3) return cleaned;

            var result = new List<PlankPoint2D>();
            int n = cleaned.Count;
            for (int i = 0; i < n; i++)
            {
                var prev = cleaned[(i - 1 + n) % n];
                var curr = cleaned[i];
                var next = cleaned[(i + 1) % n];
                double dx1 = curr.X - prev.X, dy1 = curr.Y - prev.Y;
                double dx2 = next.X - curr.X, dy2 = next.Y - curr.Y;
                double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                if (len1 < 1e-6 || len2 < 1e-6) continue;
                double cross = Math.Abs((dx1 * dy2 - dy1 * dx2) / (len1 * len2));
                if (cross > 1e-3) result.Add(curr);
            }
            return result.Count >= 3 ? result : cleaned;
        }

        private static List<PlankPoint2D> ComputeConvexHull2D(List<PlankPoint2D> pts)
        {
            var sorted = pts.DistinctBy(p => $"{Math.Round(p.X, 1)}_{Math.Round(p.Y, 1)}")
                .OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
            if (sorted.Count <= 3) return sorted;

            double Cross(PlankPoint2D o, PlankPoint2D a, PlankPoint2D b) =>
                (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

            var lower = new List<PlankPoint2D>();
            foreach (var p in sorted)
            {
                while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], p) <= 0)
                    lower.RemoveAt(lower.Count - 1);
                lower.Add(p);
            }
            var upper = new List<PlankPoint2D>();
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                var p = sorted[i];
                while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], p) <= 0)
                    upper.RemoveAt(upper.Count - 1);
                upper.Add(p);
            }
            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower;
        }
    }
}
