using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    /// <summary>
    /// Đọc hình khối thật của cấu kiện Fender Downstand (PF1/PF2, FB01, ...) để làm preview B0:
    /// hệ trục cục bộ, lưới 3D, cạnh, và các mặt cắt tại mọi chỗ tiết diện thay đổi.
    /// Không phụ thuộc loại family: mọi thứ lấy từ solid của instance.
    /// </summary>
    public sealed class FenderGeometryService
    {
        private const double FtToMm = 304.8;
        /// <summary>Đoạn ngắn hơn giá trị này (vd. vát mép) không sinh mặt cắt riêng.</summary>
        private const double MinSliceMm = 40.0;
        private const double BreakTolMm = 1.0;
        /// <summary>Mặt xiên hẹp hơn giá trị này coi là mặt vát: không cho pick cover.</summary>
        public const double ChamferMaxMm = 100.0;

        private readonly Element _host;
        private readonly Solid _solid;
        /// <summary>Các mặt của solid chính; chỉ số trong list = FenderFace.Index.</summary>
        private readonly List<Face> _faces;
        private readonly List<Solid> _embedded;
        private readonly XYZ _dirL;   // chiều dài, hướng sang phải khi nhìn từ mặt trước
        private readonly XYZ _dirF;   // hướng ra ngoài mặt trước (fender)
        private readonly XYZ _dirH;   // hướng lên
        private readonly double _minL, _maxF, _minH; // ft (hình chiếu lên từng trục)
        private readonly bool _frontFlipped;

        public double LengthMm { get; }
        public double DepthMm { get; }
        public double HeightMm { get; }

        private FenderGeometryService(Element host, Solid solid, List<Solid> embedded,
            XYZ dirL, XYZ dirF, XYZ dirH, bool frontFlipped)
        {
            _host = host;
            _solid = solid;
            _faces = solid.Faces.Cast<Face>().ToList();
            _embedded = embedded;
            _dirL = dirL;
            _dirF = dirF;
            _dirH = dirH;
            _frontFlipped = frontFlipped;

            var pts = SamplePoints(solid);
            Extent(pts, dirL, out _minL, out double maxL);
            Extent(pts, dirF, out double minF, out _maxF);
            Extent(pts, dirH, out _minH, out double maxH);

            LengthMm = (maxL - _minL) * FtToMm;
            DepthMm = (_maxF - minF) * FtToMm;
            HeightMm = (maxH - _minH) * FtToMm;
        }

        // ------------------------------------------------------------------
        // Khởi tạo: solid + hệ trục cục bộ
        // ------------------------------------------------------------------

        public static FenderGeometryService Create(Element host, bool flipFront)
        {
            var solids = CollectSolids(host);
            if (solids.Count == 0)
                throw new InvalidOperationException($"Không lấy được solid nào từ cấu kiện Id {host.Id.Value}.");

            var main = solids.OrderByDescending(s => s.Volume).First();
            var embedded = solids.Where(s => !ReferenceEquals(s, main)).ToList();

            XYZ dirH = XYZ.BasisZ;
            XYZ a = DominantHorizontalDirection(main, dirH);
            XYZ b = dirH.CrossProduct(a).Normalize();

            var pts = SamplePoints(main);
            Extent(pts, a, out double minA, out double maxA);
            Extent(pts, b, out double minB, out double maxB);
            XYZ depthAxis = (maxA - minA) >= (maxB - minB) ? b : a;

            // Mặt trước = phía có mặt phẳng ngoài cùng lớn nhất (mặt fender phẳng, liền).
            double areaPos = ExtremeFaceArea(main, pts, depthAxis);
            double areaNeg = ExtremeFaceArea(main, pts, depthAxis.Negate());
            XYZ front = areaPos >= areaNeg ? depthAxis : depthAxis.Negate();
            string reason = string.Format(CultureInfo.InvariantCulture,
                "Tự nhận: mặt ngoài cùng lớn nhất ({0:0.00} m² so với {1:0.00} m²)",
                Math.Max(areaPos, areaNeg) * 0.09290304, Math.Min(areaPos, areaNeg) * 0.09290304);

            if (flipFront)
            {
                front = front.Negate();
                reason = "Đã đảo tay so với tự nhận";
            }

            XYZ dirL = dirH.CrossProduct(front).Normalize();
            FenderLog.Info($"Host {host.Id.Value}: mặt trước {reason}, hướng ({front.X:0.###}, {front.Y:0.###}, {front.Z:0.###})");
            return new FenderGeometryService(host, main, embedded, dirL, front, dirH, flipFront);
        }

        private static List<Solid> CollectSolids(Element host)
        {
            var result = new List<Solid>();
            var opt = new Options
            {
                DetailLevel = ViewDetailLevel.Fine,
                ComputeReferences = false,
                IncludeNonVisibleObjects = false
            };
            var geom = host.get_Geometry(opt);
            if (geom != null) CollectSolids(geom, result);
            return result;
        }

        private static void CollectSolids(GeometryElement geom, List<Solid> result)
        {
            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid s)
                {
                    if (s.Faces.Size > 0 && s.Volume > 1e-9) result.Add(s);
                }
                else if (obj is GeometryInstance gi)
                {
                    var inst = gi.GetInstanceGeometry();
                    if (inst != null) CollectSolids(inst, result);
                }
            }
        }

        private static List<XYZ> SamplePoints(Solid solid)
        {
            var pts = new List<XYZ>();
            foreach (Edge e in solid.Edges)
            {
                pts.AddRange(e.Tessellate());
            }
            return pts;
        }

        private static void Extent(List<XYZ> pts, XYZ axis, out double min, out double max)
        {
            min = double.MaxValue;
            max = double.MinValue;
            foreach (var p in pts)
            {
                double d = p.DotProduct(axis);
                if (d < min) min = d;
                if (d > max) max = d;
            }
            if (min > max) { min = 0; max = 0; }
        }

        private static XYZ DominantHorizontalDirection(Solid solid, XYZ up)
        {
            var scores = new Dictionary<int, (XYZ Dir, double Len)>();
            foreach (Edge e in solid.Edges)
            {
                XYZ d = e.Evaluate(1) - e.Evaluate(0);
                XYZ t = d - up.Multiply(d.DotProduct(up));
                double len = t.GetLength();
                if (len < 1e-3) continue;
                XYZ u = t.Normalize();
                if (u.X < -1e-6 || (Math.Abs(u.X) <= 1e-6 && u.Y < 0)) u = u.Negate();
                int key = (int)Math.Round(Math.Atan2(u.Y, u.X) * 180.0 / Math.PI);
                key = ((key % 180) + 180) % 180;
                scores[key] = scores.TryGetValue(key, out var cur) ? (cur.Dir, cur.Len + len) : (u, len);
            }
            return scores.Count == 0 ? XYZ.BasisX : scores.OrderByDescending(kv => kv.Value.Len).First().Value.Dir;
        }

        private static double ExtremeFaceArea(Solid solid, List<XYZ> pts, XYZ dir)
        {
            Extent(pts, dir, out _, out double max);
            double tol = 5.0 / FtToMm;
            double area = 0;
            foreach (Face f in solid.Faces)
            {
                if (f is PlanarFace pf && pf.FaceNormal.DotProduct(dir) > 0.999
                    && Math.Abs(pf.Origin.DotProduct(dir) - max) < tol)
                {
                    area += pf.Area;
                }
            }
            return area;
        }

        // ------------------------------------------------------------------
        // Đổi sang hệ trục cục bộ (mm)
        // ------------------------------------------------------------------

        private FPoint3 ToLocal(XYZ p) => new(
            (p.DotProduct(_dirL) - _minL) * FtToMm,
            (_maxF - p.DotProduct(_dirF)) * FtToMm,
            (p.DotProduct(_dirH) - _minH) * FtToMm);

        private double AxisCoord(FenderCutAxis axis, XYZ p)
        {
            var q = ToLocal(p);
            return axis switch
            {
                FenderCutAxis.Length => q.X,
                FenderCutAxis.Depth => q.Y,
                _ => q.Z
            };
        }

        private double AxisLengthMm(FenderCutAxis axis) => axis switch
        {
            FenderCutAxis.Length => LengthMm,
            FenderCutAxis.Depth => DepthMm,
            _ => HeightMm
        };

        private XYZ AxisVector(FenderCutAxis axis) => axis switch
        {
            FenderCutAxis.Length => _dirL,
            FenderCutAxis.Depth => _dirF,
            _ => _dirH
        };

        /// <summary>Toạ độ 2D trên hình vẽ mặt cắt (mm).</summary>
        private FPoint2 To2D(FenderCutAxis axis, FPoint3 q) => axis switch
        {
            // Cắt ngang: nhìn từ đầu trái, mặt trước nằm bên PHẢI.
            FenderCutAxis.Length => new FPoint2(DepthMm - q.Y, q.Z),
            // Cắt dọc: nhìn từ mặt trước.
            FenderCutAxis.Depth => new FPoint2(q.X, q.Z),
            // Mặt bằng: nhìn từ trên, mặt trước ở DƯỚI.
            _ => new FPoint2(q.X, q.Y)
        };

        // ------------------------------------------------------------------
        // Dựng model preview
        // ------------------------------------------------------------------

        public FenderGeometryModel Build()
        {
            var m = new FenderGeometryModel
            {
                LengthMm = LengthMm,
                DepthMm = DepthMm,
                HeightMm = HeightMm,
                FrontFlipped = _frontFlipped
            };

            BuildFaces(m);
            m.Edges.AddRange(EdgeSegments(_solid));
            foreach (var s in _embedded)
            {
                m.EmbeddedTriangles.AddRange(Triangulate(s, m.Warnings));
                m.EmbeddedEdges.AddRange(EdgeSegments(s));
            }

            foreach (FenderCutAxis axis in new[] { FenderCutAxis.Length, FenderCutAxis.Depth, FenderCutAxis.Height })
            {
                m.Sections.AddRange(AutoSections(axis, m.Warnings));
            }
            for (int i = 0; i < m.Sections.Count; i++)
            {
                string letter = SectionLetter(i);
                m.Sections[i].Name = $"{letter}-{letter}";
            }

            BuildInfo(m);
            return m;
        }

        private List<FPoint3[]> Triangulate(Solid solid, List<string> warnings)
        {
            var list = new List<FPoint3[]>();
            foreach (Face f in solid.Faces)
            {
                list.AddRange(TriangulateFace(f, warnings));
            }
            return list;
        }

        private List<FPoint3[]> TriangulateFace(Face f, List<string> warnings)
        {
            var list = new List<FPoint3[]>();
            Mesh? mesh;
            try
            {
                mesh = f.Triangulate();
            }
            catch (Exception ex)
            {
                FenderLog.Write("Face.Triangulate", ex);
                warnings.Add("Một mặt của khối không chia lưới được (xem log).");
                return list;
            }
            if (mesh == null) return list;
            for (int i = 0; i < mesh.NumTriangles; i++)
            {
                MeshTriangle t = mesh.get_Triangle(i);
                list.Add(new[] { ToLocal(t.get_Vertex(0)), ToLocal(t.get_Vertex(1)), ToLocal(t.get_Vertex(2)) });
            }
            return list;
        }

        // ------------------------------------------------------------------
        // Mặt của khối (để pick cover)
        // ------------------------------------------------------------------

        private void BuildFaces(FenderGeometryModel m)
        {
            var usedNames = new Dictionary<string, int>();
            for (int i = 0; i < _faces.Count; i++)
            {
                var f = _faces[i];
                var face = new FenderFace { Index = i };
                face.Triangles.AddRange(TriangulateFace(f, m.Warnings));
                face.Centroid = Centroid(face.Triangles);

                if (f is PlanarFace pf)
                {
                    XYZ n = pf.FaceNormal;
                    // Pháp tuyến trong hệ cục bộ: X = dài, Y = sâu (ngược hướng mặt trước), Z = cao.
                    var ln = new FPoint3(n.DotProduct(_dirL), -n.DotProduct(_dirF), n.DotProduct(_dirH));
                    face.Normal = ln;
                    bool axisAligned = Math.Abs(ln.X) > 0.999 || Math.Abs(ln.Y) > 0.999 || Math.Abs(ln.Z) > 0.999;
                    face.IsChamfer = !axisAligned && IsNarrow(pf);
                    face.Pickable = !face.IsChamfer;
                    face.Name = FaceName(ln, face.Centroid, face.IsChamfer);
                }
                else
                {
                    face.Pickable = false;
                    face.Name = "Mặt cong";
                }

                // Hai mặt cùng tên (cùng mặt phẳng nhưng tách rời) thì đánh số thêm.
                if (usedNames.TryGetValue(face.Name, out int count))
                {
                    usedNames[face.Name] = count + 1;
                    face.Name += $" #{count + 1}";
                }
                else
                {
                    usedNames[face.Name] = 1;
                }
                m.Faces.Add(face);
            }
        }

        private bool IsNarrow(PlanarFace pf)
        {
            XYZ n = pf.FaceNormal;
            XYZ u = n.CrossProduct(_dirH);
            if (u.GetLength() < 1e-6) u = n.CrossProduct(_dirL);
            u = u.Normalize();
            XYZ v = n.CrossProduct(u).Normalize();

            var pts = new List<XYZ>();
            foreach (CurveLoop loop in pf.GetEdgesAsCurveLoops())
            {
                foreach (Curve c in loop) pts.AddRange(c.Tessellate());
            }
            if (pts.Count == 0) return false;
            Extent(pts, u, out double minU, out double maxU);
            Extent(pts, v, out double minV, out double maxV);
            return Math.Min(maxU - minU, maxV - minV) * FtToMm < ChamferMaxMm;
        }

        private string FaceName(FPoint3 n, FPoint3 c, bool chamfer)
        {
            const double tol = 2.0;
            if (chamfer) return "Mặt vát";
            if (n.Y < -0.999) return c.Y < tol ? "Mặt trước" : $"Mặt hướng trước (sâu {c.Y:0})";
            if (n.Y > 0.999) return c.Y > DepthMm - tol ? "Mặt sau" : $"Mặt hướng sau (sâu {c.Y:0})";
            if (n.Z < -0.999) return c.Z < tol ? "Đáy" : $"Mặt dưới (cao {c.Z:0})";
            if (n.Z > 0.999) return c.Z > HeightMm - tol ? "Đỉnh" : $"Mặt trên (cao {c.Z:0})";
            if (n.X < -0.999) return c.X < tol ? "Đầu trái" : $"Mặt hướng trái (cách đầu trái {c.X:0})";
            if (n.X > 0.999) return c.X > LengthMm - tol ? "Đầu phải" : $"Mặt hướng phải (cách đầu trái {c.X:0})";
            return "Mặt xiên";
        }

        private static FPoint3 Centroid(List<FPoint3[]> tris)
        {
            double sx = 0, sy = 0, sz = 0, sa = 0;
            foreach (var t in tris)
            {
                double ux = t[1].X - t[0].X, uy = t[1].Y - t[0].Y, uz = t[1].Z - t[0].Z;
                double vx = t[2].X - t[0].X, vy = t[2].Y - t[0].Y, vz = t[2].Z - t[0].Z;
                double cx = uy * vz - uz * vy, cy = uz * vx - ux * vz, cz = ux * vy - uy * vx;
                double a = Math.Sqrt(cx * cx + cy * cy + cz * cz) / 2;
                sx += a * (t[0].X + t[1].X + t[2].X) / 3;
                sy += a * (t[0].Y + t[1].Y + t[2].Y) / 3;
                sz += a * (t[0].Z + t[1].Z + t[2].Z) / 3;
                sa += a;
            }
            return sa < 1e-9 ? new FPoint3(0, 0, 0) : new FPoint3(sx / sa, sy / sa, sz / sa);
        }

        /// <summary>Mặt của solid chính chứa điểm p (dùng gắn cạnh mặt cắt với mặt để lấy cover). -1 nếu không thấy.</summary>
        private int FindFace(XYZ p)
        {
            int best = -1;
            double bestD = 1.0 / FtToMm;
            for (int i = 0; i < _faces.Count; i++)
            {
                IntersectionResult? r;
                try
                {
                    r = _faces[i].Project(p);
                }
                catch (Exception ex)
                {
                    FenderLog.Write($"Face.Project (mặt {i})", ex);
                    continue;
                }
                if (r != null && r.Distance < bestD)
                {
                    bestD = r.Distance;
                    best = i;
                }
            }
            return best;
        }

        private List<FSegment3> EdgeSegments(Solid solid)
        {
            var list = new List<FSegment3>();
            foreach (Edge e in solid.Edges)
            {
                var pts = e.Tessellate();
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    list.Add(new FSegment3(ToLocal(pts[i]), ToLocal(pts[i + 1])));
                }
            }
            return list;
        }

        // ------------------------------------------------------------------
        // Mặt cắt
        // ------------------------------------------------------------------

        /// <summary>
        /// Điểm gãy theo một trục = vị trí các mặt phẳng vuông góc trục đó,
        /// cộng hai đầu của các mặt xiên. Mặt cong (lỗ bu lông) bỏ qua.
        /// </summary>
        private List<double> Breakpoints(FenderCutAxis axis)
        {
            XYZ a = AxisVector(axis);
            double len = AxisLengthMm(axis);
            var raw = new List<double> { 0.0, len };

            foreach (Face f in _solid.Faces)
            {
                if (f is not PlanarFace pf) continue;
                double d = Math.Abs(pf.FaceNormal.DotProduct(a));
                if (d > 0.999)
                {
                    raw.Add(AxisCoord(axis, pf.Origin));
                }
                else if (d > 0.01)
                {
                    foreach (CurveLoop loop in pf.GetEdgesAsCurveLoops())
                    {
                        foreach (Curve c in loop)
                        {
                            raw.Add(AxisCoord(axis, c.GetEndPoint(0)));
                            raw.Add(AxisCoord(axis, c.GetEndPoint(1)));
                        }
                    }
                }
            }

            var sorted = raw.Select(v => Math.Max(0.0, Math.Min(len, v))).OrderBy(v => v).ToList();
            var result = new List<double>();
            foreach (var v in sorted)
            {
                if (result.Count == 0 || v - result[^1] > BreakTolMm) result.Add(v);
            }
            return result;
        }

        private List<FenderSection> AutoSections(FenderCutAxis axis, List<string> warnings)
        {
            var result = new List<FenderSection>();
            var bySignature = new Dictionary<string, FenderSection>();
            var bp = Breakpoints(axis);

            for (int i = 0; i + 1 < bp.Count; i++)
            {
                double from = bp[i], to = bp[i + 1];
                if (to - from < MinSliceMm) continue;

                FenderSection s;
                try
                {
                    s = CreateSection(axis, (from + to) / 2.0);
                }
                catch (Exception ex)
                {
                    FenderLog.Write($"AutoSections {axis} tại {(from + to) / 2.0:0} mm", ex);
                    warnings.Add($"Không cắt được {axis} tại {(from + to) / 2.0:0} mm (xem log).");
                    continue;
                }
                if (s.Loops.Count == 0) continue;

                if (bySignature.TryGetValue(s.Signature, out var existing))
                {
                    existing.Ranges.Add(new FenderRange(from, to));
                    continue;
                }
                s.Ranges.Add(new FenderRange(from, to));
                bySignature[s.Signature] = s;
                result.Add(s);
            }
            return result;
        }

        /// <summary>Cắt khối tại vị trí posMm theo trục axis. Ném lỗi nếu Revit không cắt được.</summary>
        public FenderSection CreateSection(FenderCutAxis axis, double posMm)
        {
            var section = new FenderSection { Axis = axis, PositionMm = posMm };
            XYZ a = AxisVector(axis);
            double planeVal = axis switch
            {
                FenderCutAxis.Length => _minL + posMm / FtToMm,
                FenderCutAxis.Depth => _maxF - posMm / FtToMm,
                _ => _minH + posMm / FtToMm
            };

            var plane = Plane.CreateByNormalAndOrigin(a, a.Multiply(planeVal));
            Solid? cut = BooleanOperationsUtils.CutWithHalfSpace(_solid, plane);
            if (cut == null || cut.Faces.Size == 0) return section;

            double tol = 0.5 / FtToMm;
            foreach (Face f in cut.Faces)
            {
                if (f is not PlanarFace pf) continue;
                if (Math.Abs(pf.FaceNormal.DotProduct(a)) < 0.999) continue;
                if (Math.Abs(pf.Origin.DotProduct(a) - planeVal) > tol) continue;

                var faceLoops = new List<FenderLoop>();
                foreach (CurveLoop cl in pf.GetEdgesAsCurveLoops())
                {
                    var loop = new FenderLoop();
                    foreach (Curve c in cl)
                    {
                        int faceIdx = FindFace(c.Evaluate(0.5, true));
                        IList<XYZ> pts = c is Line
                            ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) }
                            : c.Tessellate();
                        for (int i = 0; i < pts.Count - 1; i++)
                        {
                            AddDistinct(loop, To2D(axis, ToLocal(pts[i])), faceIdx);
                        }
                    }
                    if (loop.Points.Count >= 3) faceLoops.Add(loop);
                }
                if (faceLoops.Count == 0) continue;

                var outer = faceLoops.OrderByDescending(l => Math.Abs(SignedArea(l.Points))).First();
                outer.IsOuter = true;
                section.Loops.AddRange(faceLoops);
            }

            section.Signature = ComputeSignature(section.Loops);
            return section;
        }

        private static void AddDistinct(FenderLoop loop, FPoint2 p, int faceIdx)
        {
            if (loop.Points.Count > 0)
            {
                var last = loop.Points[^1];
                if (Math.Abs(last.X - p.X) < 0.1 && Math.Abs(last.Y - p.Y) < 0.1) return;
            }
            loop.Points.Add(p);
            loop.EdgeFaces.Add(faceIdx);
        }

        public static double SignedArea(IReadOnlyList<FPoint2> pts)
        {
            double a = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                var q = pts[(i + 1) % pts.Count];
                a += p.X * q.Y - q.X * p.Y;
            }
            return a / 2.0;
        }

        private static string ComputeSignature(List<FenderLoop> loops)
        {
            var parts = loops
                .Select(l => string.Join(";", l.Points
                    .Select(p => $"{Math.Round(p.X / 2.0) * 2:0},{Math.Round(p.Y / 2.0) * 2:0}")
                    .OrderBy(s => s, StringComparer.Ordinal)))
                .OrderBy(s => s, StringComparer.Ordinal);
            return string.Join("|", parts);
        }

        private static string SectionLetter(int index)
        {
            const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ"; // bỏ I, O cho khỏi nhầm số
            string s = "";
            int n = index;
            do
            {
                s = letters[n % letters.Length] + s;
                n = n / letters.Length - 1;
            } while (n >= 0);
            return s;
        }

        // ------------------------------------------------------------------
        // Tiêu đề + lớp bảo vệ
        // ------------------------------------------------------------------

        private void BuildInfo(FenderGeometryModel m)
        {
            var doc = _host.Document;
            var type = doc.GetElement(_host.GetTypeId()) as ElementType;

            string typeMark = ParamString(type, BuiltInParameter.ALL_MODEL_TYPE_MARK);
            m.Title = $"{(typeMark == "-" ? type?.Name ?? _host.Name : typeMark)}  ·  Id {_host.Id.Value}";
        }

        private static string ParamString(Element? e, BuiltInParameter bip)
        {
            var p = e?.get_Parameter(bip);
            if (p == null || !p.HasValue) return "-";
            string? s = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
            return string.IsNullOrWhiteSpace(s) ? "-" : s!;
        }

    }
}
