using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    /// <summary>
    /// Mặt bằng thép plank: mỗi bộ thép chỉ hiện 1 cây, chọn vị trí sao cho các cây hiện không chồng lấn nhau.
    /// - Bộ ABR (cùng Rebar Number, cùng lớp, rải so le chồng phạm vi) hiện 2 cây kề nhau.
    /// - Link: các khung của cùng 1 dòng cấu hình hiện cùng 1 vị trí (thẳng hàng).
    /// </summary>
    internal static class PlankPlanViewService
    {
        private const double MmToFeet = 1.0 / 304.8;
        private const double FeetToMm = 304.8;
        private const double ShownBarGapPaperMm = 3.0;
        private const double LayerGroupGapPaperMm = 6.0; // khoảng hở tối thiểu giữa nhóm lớp trên (T) và lớp dưới (B)

        private sealed class BarSet
        {
            public PlankRebarConfigItem Item = null!;
            public Rebar Rebar = null!;
            public XYZ Axis = XYZ.BasisX;            // phương rải (dirL hoặc dirW)
            public List<(int Index, double U)> Bars = new();
            public string Number = string.Empty;
        }

        private sealed class Cluster
        {
            public string Label = string.Empty;
            public List<BarSet> Sets = new();
            public bool IsLink;
            public bool IsTop;          // lớp trên (T) hay lớp dưới (B)
            public double SideSign;     // nhân với U => + là phía trên / bên phải trên giấy
            public double Target;
            public double Pivot;
            public List<(List<(BarSet Set, int Index)> Picks, double Lo, double Hi)> Candidates = new();
        }

        private static readonly string[] LayerOrder = { "T2", "T1", "B1", "B2" };

        private static int LayerRank(string layer)
        {
            int i = Array.FindIndex(LayerOrder, l => string.Equals(l, layer, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? LayerOrder.Length : i;
        }

        /// <summary>Ẩn tất cả các cây trừ 1 cây đại diện của mỗi bộ trong view mặt bằng.</summary>
        internal sealed class ShownBar
        {
            public PlankRebarConfigItem Item = null!;
            public Rebar Rebar = null!;
            public int Index;
            public XYZ Axis = XYZ.BasisX; // phương rải
            public bool IsLink;
            public int ClusterId;          // ABR: 2 cây cùng cụm => chung 1 Multi-Rebar Annotation
        }

        internal static List<ShownBar> ApplyShownBars(Document doc, View view, PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems, IList<Rebar> hostRebars, List<string> details)
        {
            var shown = new List<ShownBar>();
            XYZ origin = model.Origin;
            XYZ dirL = model.LengthDirection.Normalize();
            XYZ dirW = model.WidthDirection.Normalize();
            double halfL = model.LengthMm * MmToFeet / 2.0;
            double halfW = model.WidthMm * MmToFeet / 2.0;
            double gap = ShownBarGapPaperMm * Math.Max(1, view.Scale) * MmToFeet;
            double rightSignL = view.RightDirection.DotProduct(dirL) >= 0 ? 1.0 : -1.0;
            double upSignW = view.UpDirection.DotProduct(dirW) >= 0 ? 1.0 : -1.0;

            // 1. Thu thập vị trí từng cây của mỗi bộ
            var mapped = new HashSet<ElementId>();
            var setsByItem = new List<(PlankRebarConfigItem Item, List<BarSet> Sets)>();
            foreach (var item in rebarItems)
            {
                var rebars = PlankRebarTagService.ResolveItemRebars(item, hostRebars);
                var sets = new List<BarSet>();
                foreach (var r in rebars)
                {
                    mapped.Add(r.Id);
                    var set = BuildBarSet(item, r, origin, dirL, dirW, details);
                    if (set != null) sets.Add(set);
                }
                if (sets.Count > 0) setsByItem.Add((item, sets));
            }
            int unmapped = hostRebars.Count(r => !mapped.Contains(r.Id));
            if (unmapped > 0)
                details.Add($"   └─ [Cảnh báo] Mặt bằng: {unmapped} Rebar không thuộc dòng cấu hình nào -> giữ nguyên hiển thị.");

            // 2. Gom cụm: link (khung giống nhau = cùng Rebar Number + cùng khoảng rải -> thẳng hàng), ABR (2 bộ so le), bộ đơn
            var clusters = new List<Cluster>();
            var linkSets = setsByItem.Where(x => PlankRebarTagService.IsLink(x.Item)).SelectMany(x => x.Sets).ToList();
            foreach (var grp in linkSets.GroupBy(LinkGroupKey))
            {
                var first = grp.First();
                var c = new Cluster
                {
                    Label = $"{first.Item.Layer} ({first.Item.RebarTypeName}) Rebar Number {(string.IsNullOrEmpty(first.Number) ? "-" : first.Number)}, rải {SetSpacingMm(first):F0}mm, {grp.Count()} khung",
                    IsLink = true,
                    Sets = grp.ToList()
                };
                clusters.Add(c);
            }

            var barSets = setsByItem.Where(x => !PlankRebarTagService.IsLink(x.Item)).SelectMany(x => x.Sets).ToList();
            var used = new HashSet<BarSet>();
            foreach (var a in barSets)
            {
                if (used.Contains(a)) continue;
                used.Add(a);
                var c = new Cluster { Label = $"{a.Item.Layer} Rebar {a.Rebar.Id}", Sets = { a } };
                var b = barSets.FirstOrDefault(x => !used.Contains(x) && IsAbrPair(a, x));
                if (b != null)
                {
                    used.Add(b);
                    c.Sets.Add(b);
                    c.Label = $"{a.Item.Layer} ABR Rebar {a.Rebar.Id}+{b.Rebar.Id} (Rebar Number {a.Number})";
                }
                clusters.Add(c);
            }

            // 3. Vị trí mục tiêu & ứng viên
            //    Thép dọc (rải theo W): T phía trên tâm, B phía dưới tâm.
            //    Thép ngang (rải theo L): T bên phải, B bên trái của mốc (lệch phải nhẹ so với tâm). Link: bên trái ngoài cùng.
            double groupGap = LayerGroupGapPaperMm * Math.Max(1, view.Scale) * MmToFeet;
            foreach (var c in clusters)
            {
                bool alongL = c.Sets[0].Axis.IsAlmostEqualTo(dirL);
                double half = alongL ? halfL : halfW;
                c.SideSign = alongL ? rightSignL : upSignW; // + = bên phải / phía trên giấy
                c.IsTop = c.Sets[0].Item.Layer.StartsWith("T", StringComparison.OrdinalIgnoreCase);
                double pivot = alongL ? half * 0.05 : 0.0;   // mốc chia nhóm, theo trục "giấy" (đã nhân SideSign)
                double paperTarget = c.IsLink
                    ? -half * 0.3
                    : (c.IsTop ? pivot + groupGap / 2.0 : pivot - groupGap / 2.0);
                c.Target = c.SideSign * paperTarget;
                c.Pivot = c.SideSign * pivot;
                BuildCandidates(c, gap, details);
            }

            // 4. Chọn lần lượt, mỗi phương rải có 1 danh sách vùng đã chiếm
            var occupied = new Dictionary<int, List<(double Lo, double Hi)>> { [0] = new(), [1] = new() };
            var ordered = clusters
                .OrderBy(c => c.IsLink ? 1 : 0)
                .ThenBy(c => LayerRank(c.Sets[0].Item.Layer))
                .ToList();

            int hiddenTotal = 0;
            foreach (var c in ordered)
            {
                int lane = c.Sets[0].Axis.IsAlmostEqualTo(dirL) ? 0 : 1;
                var occ = occupied[lane];
                if (c.Candidates.Count == 0)
                {
                    details.Add($"   └─ [Cảnh báo] Mặt bằng: {c.Label} không đọc được vị trí thanh -> giữ nguyên hiển thị.");
                    continue;
                }

                double Clearance((List<(BarSet, int)> P, double Lo, double Hi) cand) =>
                    occ.Count == 0 ? double.MaxValue : occ.Min(o => Math.Max(0, Math.Max(cand.Lo - o.Hi, o.Lo - cand.Hi)));

                // Đúng phía nhóm T/B (trục giấy): T >= mốc + groupGap/2, B <= mốc - groupGap/2
                double pivotPaper = c.Pivot * c.SideSign;
                bool OnOwnSide((List<(BarSet, int)> P, double Lo, double Hi) cand)
                {
                    if (c.IsLink) return true;
                    double a = cand.Lo * c.SideSign, b = cand.Hi * c.SideSign;
                    double pLo = Math.Min(a, b), pHi = Math.Max(a, b);
                    return c.IsTop ? pLo >= pivotPaper + groupGap / 2.0 - 1e-6 : pHi <= pivotPaper - groupGap / 2.0 + 1e-6;
                }

                double DistToTarget((List<(BarSet, int)> P, double Lo, double Hi) x) => Math.Abs((x.Lo + x.Hi) / 2.0 - c.Target);
                var clear = c.Candidates.Where(x => Clearance(x) >= gap - 1e-6).ToList();
                var best = clear.Where(OnOwnSide).ToList();
                string warn = string.Empty;
                (List<(BarSet Set, int Index)> Picks, double Lo, double Hi) chosen;
                if (best.Count > 0)
                {
                    chosen = best.OrderBy(DistToTarget).First();
                }
                else if (clear.Count > 0)
                {
                    chosen = clear.OrderBy(DistToTarget).First();
                    warn = $" [Cảnh báo: không đặt được về phía nhóm {(c.IsTop ? "lớp trên" : "lớp dưới")} với khoảng hở {LayerGroupGapPaperMm:F0}mm giấy]";
                }
                else
                {
                    chosen = c.Candidates.OrderByDescending(x => Clearance(x)).ThenBy(DistToTarget).First();
                    warn = $" [Cảnh báo: không đủ khoảng hở {ShownBarGapPaperMm:F0}mm giấy, chọn vị trí thoáng nhất]";
                }
                occ.Add((chosen.Lo, chosen.Hi));

                foreach (var (set, index) in chosen.Picks)
                {
                    hiddenTotal += ShowSingleBar(view, set, index, details);
                    shown.Add(new ShownBar { Item = set.Item, Rebar = set.Rebar, Index = index, Axis = set.Axis, IsLink = c.IsLink, ClusterId = clusters.IndexOf(c) });
                }

                string where = string.Join(", ", chosen.Picks.Select(p => $"Rebar {p.Set.Rebar.Id} thanh số {p.Index}"));
                details.Add($"   └─ [Mặt bằng] {c.Label}: hiện {where} (cách tâm {((chosen.Lo + chosen.Hi) / 2.0) * FeetToMm:F0}mm){warn}");
            }
            details.Add($"• Mặt bằng: đã ẩn {hiddenTotal} cây, mỗi bộ thép chỉ hiện 1 cây.");
            return shown;
        }

        private static BarSet? BuildBarSet(PlankRebarConfigItem item, Rebar r, XYZ origin, XYZ dirL, XYZ dirW, List<string> details)
        {
            var centroids = new List<(int Index, XYZ C)>();
            int n = Math.Max(1, r.NumberOfBarPositions);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    if (!r.DoesBarExistAtPosition(i)) continue;
                    var curves = r.GetTransformedCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, i);
                    if (curves == null || curves.Count == 0) continue;
                    XYZ sum = XYZ.Zero;
                    int cnt = 0;
                    foreach (var cv in curves)
                    {
                        sum += cv.GetEndPoint(0) + cv.GetEndPoint(1);
                        cnt += 2;
                    }
                    centroids.Add((i, sum / cnt));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.BuildBarSet] Rebar {r.Id} bar {i}: {ex}");
                    details.Add($"   └─ [Lỗi] Mặt bằng: không đọc được thanh số {i} của Rebar {r.Id}: {ex.Message}");
                }
            }
            if (centroids.Count == 0) return null;

            // Phương rải = phương có độ trải rộng lớn nhất giữa các cây; bộ 1 cây thì suy từ Direction của dòng cấu hình
            XYZ axis;
            if (centroids.Count >= 2)
            {
                double spreadL = centroids.Max(c => (c.C - origin).DotProduct(dirL)) - centroids.Min(c => (c.C - origin).DotProduct(dirL));
                double spreadW = centroids.Max(c => (c.C - origin).DotProduct(dirW)) - centroids.Min(c => (c.C - origin).DotProduct(dirW));
                axis = spreadL >= spreadW ? dirL : dirW;
            }
            else
            {
                axis = string.Equals(item.Direction, "Longitudinal", StringComparison.OrdinalIgnoreCase) ? dirW : dirL;
            }

            string number = string.Empty;
            try { number = r.get_Parameter(BuiltInParameter.REBAR_NUMBER)?.AsString() ?? string.Empty; }
            catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.REBAR_NUMBER] Rebar {r.Id}: {ex}"); }

            return new BarSet
            {
                Item = item,
                Rebar = r,
                Axis = axis,
                Number = number,
                Bars = centroids.Select(c => (c.Index, (c.C - origin).DotProduct(axis))).OrderBy(b => b.Item2).ToList()
            };
        }

        /// <summary>Khoảng rải trung bình của bộ (mm), 0 nếu chỉ 1 cây.</summary>
        private static double SetSpacingMm(BarSet s)
            => s.Bars.Count < 2 ? 0.0 : (s.Bars.Last().U - s.Bars.First().U) / (s.Bars.Count - 1) * FeetToMm;

        /// <summary>Khóa nhóm khung link giống nhau: cùng phương rải + Rebar Number + khoảng rải (làm tròn 1mm). Không có Number -> riêng từng bộ.</summary>
        private static string LinkGroupKey(BarSet s)
        {
            string axis = $"{Math.Round(s.Axis.X, 3)},{Math.Round(s.Axis.Y, 3)},{Math.Round(s.Axis.Z, 3)}";
            if (string.IsNullOrEmpty(s.Number)) return $"id:{s.Rebar.Id}";
            return $"{axis}|{s.Number}|{Math.Round(SetSpacingMm(s)):F0}";
        }

        /// <summary>ABR: cùng lớp, cùng phương rải, cùng Rebar Number (khác rỗng), phạm vi rải chồng nhau và cây xen kẽ.</summary>
        private static bool IsAbrPair(BarSet a, BarSet b)
        {
            if (a.Rebar.Id == b.Rebar.Id) return false;
            if (!string.Equals(a.Item.Layer, b.Item.Layer, StringComparison.OrdinalIgnoreCase)) return false;
            if (!a.Axis.IsAlmostEqualTo(b.Axis)) return false;
            if (string.IsNullOrEmpty(a.Number) || !string.Equals(a.Number, b.Number, StringComparison.Ordinal)) return false;
            if (a.Bars.Count == 0 || b.Bars.Count == 0) return false;

            double aLo = a.Bars.First().U, aHi = a.Bars.Last().U, bLo = b.Bars.First().U, bHi = b.Bars.Last().U;
            if (Math.Min(aHi, bHi) <= Math.Max(aLo, bLo)) return false; // không chồng phạm vi

            // Xen kẽ: giữa 2 cây liên tiếp của A có cây của B
            int interleaved = 0;
            for (int i = 0; i + 1 < a.Bars.Count; i++)
            {
                double lo = a.Bars[i].U, hi = a.Bars[i + 1].U;
                if (b.Bars.Any(x => x.U > lo + 1e-6 && x.U < hi - 1e-6)) interleaved++;
            }
            return interleaved >= Math.Max(1, (a.Bars.Count - 1) / 2);
        }

        /// <summary>Bộ có nhiều hơn 2 cây: không được hiện cây đầu / cây cuối (theo thứ tự vị trí rải).</summary>
        private static List<(int Index, double U)> AllowedBars(BarSet s)
            => s.Bars.Count > 2 ? s.Bars.Skip(1).Take(s.Bars.Count - 2).ToList() : s.Bars;

        private static void BuildCandidates(Cluster c, double gap, List<string> details)
        {
            var first = c.Sets[0];
            // Link: các khung phải thẳng hàng => cây của khung khác lệch quá 1/2 khoảng hở thì loại vị trí đó
            double alignTol = gap / 2.0;
            int rejected = 0;
            foreach (var (idx, u) in AllowedBars(first))
            {
                var picks = new List<(BarSet Set, int Index)> { (first, idx) };
                double lo = u, hi = u;
                bool ok = true;
                foreach (var other in c.Sets.Skip(1))
                {
                    // ABR: cây kề nhất của bộ còn lại; Link: khung khác cùng vị trí (thẳng hàng)
                    var allowed = AllowedBars(other);
                    if (allowed.Count == 0) { ok = false; break; }
                    var near = allowed.OrderBy(b => Math.Abs(b.U - u)).First();
                    if (c.IsLink && Math.Abs(near.U - u) > alignTol) { ok = false; break; }
                    picks.Add((other, near.Index));
                    lo = Math.Min(lo, near.U);
                    hi = Math.Max(hi, near.U);
                }
                if (ok) c.Candidates.Add((picks, lo, hi));
                else rejected++;
            }
            if (c.Candidates.Count == 0 && rejected > 0)
                details.Add($"   └─ [Cảnh báo] Mặt bằng: {c.Label} không tìm được vị trí mà các khung thẳng hàng (bỏ cây đầu/cuối).");
        }

        // =====================================================================
        // MULTI-REBAR ANNOTATION (đường phân bố + tag), đặt ngoài plank
        // =====================================================================
        private const double MraFirstOffsetPaperMm = 10.0;  // đường đầu tiên cách vật ngoài cùng
        private const double MraStepPaperMm = 10.0;         // khoảng cách giữa các đường MRA (user: gấp đôi 5mm)
        private const double MraTextRowPaperMm = 5.0;       // khoảng cách giữa các dòng chữ nhóm đứng
        private const double MraTextGapPaperMm = 5.0;       // nhóm đứng: chữ cách đường ngoài cùng / trên đầu đường
        private const double MraTextGapBPaperMm = 3.0;      // nhóm ngang: chữ cách đầu phải đường

        internal static List<string> GetRebarMraTypeNames(Document doc)
        {
            try
            {
                var rebarCat = Category.GetCategory(doc, BuiltInCategory.OST_Rebar);
                return new FilteredElementCollector(doc)
                    .OfClass(typeof(MultiReferenceAnnotationType))
                    .Cast<MultiReferenceAnnotationType>()
                    .Where(t => rebarCat != null && t.ReferenceCategoryId == rebarCat.Id)
                    .Select(t => t.Name)
                    .Distinct()
                    .OrderBy(n => n)
                    .ToList();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.GetRebarMraTypeNames] {ex}");
                return new List<string>();
            }
        }

        private sealed class MraJob
        {
            public string Label = string.Empty;
            public List<ShownBar> Bars = new();
            public XYZ LineDir = XYZ.BasisX;
            public double ShownR, ShownU;     // vị trí cây hiện (tọa độ giấy: phải / lên)
            public double RangeMaxR;          // đầu phải của phạm vi rải (nhóm đường ngang)
            public double RangeTopU;          // đầu trên của phạm vi rải (nhóm đường đứng)
            public bool UseElbow;
            public int ClusterId;             // cặp ABR cùng ClusterId -> 2 đường liền nhau
            public double LinePos;            // tọa độ của đường (R cho đường đứng, U cho đường ngang)
            public double TextR, TextU;       // tâm-trái chữ mong muốn
            public MultiReferenceAnnotation? Mra;
        }

        /// <summary>
        /// Thép lớp trên / dưới (không link): mỗi bộ (hoặc cặp ABR) 1 Multi-Rebar Annotation.
        /// Thép rải theo phương đứng trên giấy -> đường đứng bên phải plank, chữ xếp chồng phía trên bên phải
        /// (đường trong cùng = chữ cao nhất). Thép rải theo phương ngang -> đường ngang phía dưới plank, chữ ở đầu phải.
        /// </summary>
        internal static int CreateDistributionAnnotations(Document doc, ViewSection view, PlankGeometryModel model,
            List<ShownBar> shown, IList<Rebar> hostRebars, PlankDrawingSettings? settings, List<string> details)
        {
            string? typeName = settings?.MraTypeName;
            if (string.IsNullOrEmpty(typeName))
            {
                details.Add("   └─ [Cảnh báo] Mặt bằng: chưa chọn Multi-Rebar Annotation type -> bỏ qua đường phân bố.");
                return 0;
            }
            var rebarCat = Category.GetCategory(doc, BuiltInCategory.OST_Rebar);
            var mraType = new FilteredElementCollector(doc)
                .OfClass(typeof(MultiReferenceAnnotationType))
                .Cast<MultiReferenceAnnotationType>()
                .FirstOrDefault(t => t.Name == typeName && rebarCat != null && t.ReferenceCategoryId == rebarCat.Id);
            if (mraType == null)
            {
                details.Add($"   └─ [Cảnh báo] Mặt bằng: không tìm thấy Multi-Rebar Annotation type \"{typeName}\" cho Rebar -> bỏ qua.");
                return 0;
            }

            DimensionStyleType styleType = DimensionStyleType.Linear;
            try
            {
                if (doc.GetElement(mraType.DimensionStyleId) is DimensionType dt && dt.StyleType == DimensionStyleType.LinearFixed)
                    styleType = DimensionStyleType.LinearFixed;
            }
            catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.MraStyle] {ex}"); }

            XYZ origin = model.Origin;
            XYZ right = view.RightDirection.Normalize();
            XYZ up = view.UpDirection.Normalize();
            XYZ viewDir = view.ViewDirection.Normalize();
            double mm = Math.Max(1, view.Scale) * MmToFeet; // 1mm giấy -> feet
            double R(XYZ p) => (p - origin).DotProduct(right);
            double U(XYZ p) => (p - origin).DotProduct(up);
            XYZ ToView(double r, double u)
            {
                XYZ p = origin + right * r + up * u;
                return p - viewDir * (p - view.Origin).DotProduct(viewDir);
            }

            // Phạm vi chiếm chỗ: bê tông + toàn bộ thép (kể cả phần lòi ra)
            double halfL = model.LengthMm * MmToFeet / 2.0, halfW = model.WidthMm * MmToFeet / 2.0;
            XYZ dirL = model.LengthDirection.Normalize(), dirW = model.WidthDirection.Normalize();
            double plankR = Math.Abs(right.DotProduct(dirL)) * halfL + Math.Abs(right.DotProduct(dirW)) * halfW;
            double plankU = Math.Abs(up.DotProduct(dirL)) * halfL + Math.Abs(up.DotProduct(dirW)) * halfW;
            double maxR = plankR, minU = -plankU, maxU = plankU;
            var rangeR = new Dictionary<ElementId, double>();
            var rangeTopU = new Dictionary<ElementId, double>();
            foreach (var r in hostRebars)
            {
                foreach (var p in AllBarPoints(r))
                {
                    maxR = Math.Max(maxR, R(p));
                    minU = Math.Min(minU, U(p));
                    maxU = Math.Max(maxU, U(p));
                    rangeR[r.Id] = rangeR.TryGetValue(r.Id, out double v) ? Math.Max(v, R(p)) : R(p);
                    rangeTopU[r.Id] = rangeTopU.TryGetValue(r.Id, out double w) ? Math.Max(w, U(p)) : U(p);
                }
            }

            // Gom việc: mỗi cụm (bộ đơn / cặp ABR) 1 MRA. Bộ chỉ 1 cây -> IndependentTag (Bar Tag).
            // Revit tự lấy phạm vi rải của bộ thép; tool chỉ chọn phương đường (vuông góc thanh) và vị trí đặt đường.
            var jobs = new List<MraJob>();
            var singles = new List<ShownBar>();
            // Mỗi rebar set 1 MRA riêng (không gom ABR); cặp ABR được xếp 2 đường liền nhau nhờ ClusterKey.
            foreach (var sbar in shown.Where(s => !s.IsLink))
            {
                var bars = new List<ShownBar> { sbar };
                if (sbar.Rebar.NumberOfBarPositions <= 1)
                {
                    singles.Add(sbar);
                    continue;
                }
                var job = new MraJob
                {
                    Bars = bars,
                    ClusterId = sbar.ClusterId,
                    Label = $"{sbar.Item.Layer} Rebar {sbar.Rebar.Id}"
                };
                var pts = bars.SelectMany(b => BarPoints(b.Rebar, b.Index)).ToList();
                XYZ? barDir = MainBarDirection(bars[0].Rebar, bars[0].Index);
                if (pts.Count == 0 || barDir == null)
                {
                    details.Add($"   └─ [Cảnh báo] MRA mặt bằng: {job.Label} không đọc được vị trí cây hiện -> bỏ qua.");
                    continue;
                }
                // Đường phân bố vuông góc với thanh
                job.LineDir = Math.Abs(barDir.DotProduct(right)) >= Math.Abs(barDir.DotProduct(up)) ? up : right;
                job.ShownR = bars.Max(b => BarPoints(b.Rebar, b.Index).DefaultIfEmpty(origin).Average(p => R(p)));
                job.ShownU = bars.Max(b => BarPoints(b.Rebar, b.Index).DefaultIfEmpty(origin).Average(p => U(p)));
                job.RangeMaxR = bars.Max(b => rangeR.TryGetValue(b.Rebar.Id, out double v) ? v : job.ShownR);
                job.RangeTopU = bars.Max(b => rangeTopU.TryGetValue(b.Rebar.Id, out double v) ? v : job.ShownU);
                jobs.Add(job);
            }

            // Nhóm A: đường đứng bên phải. Cây hiện càng cao -> đường càng trong, chữ càng cao.
            // Chữ xếp thành cột ngay phía trên đầu đường cao nhất của nhóm.
            // Sắp theo vị trí cụm (cặp ABR dùng vị trí cao nhất của cụm) rồi theo từng set -> 2 set ABR luôn liền nhau
            double ClusterU(MraJob j) => jobs.Where(x => x.ClusterId == j.ClusterId).Max(x => x.ShownU);
            double ClusterR(MraJob j) => jobs.Where(x => x.ClusterId == j.ClusterId).Max(x => x.ShownR);
            var groupA = jobs.Where(j => j.LineDir.IsAlmostEqualTo(up))
                .OrderByDescending(ClusterU).ThenBy(j => j.ClusterId).ThenByDescending(j => j.ShownU).ToList();
            double topA = groupA.Count > 0 ? groupA.Max(j => j.RangeTopU) : 0;
            for (int k = 0; k < groupA.Count; k++)
            {
                var j = groupA[k];
                j.LinePos = maxR + (MraFirstOffsetPaperMm + k * MraStepPaperMm) * mm;
                j.TextR = maxR + (MraFirstOffsetPaperMm + (groupA.Count - 1) * MraStepPaperMm + MraTextGapPaperMm) * mm;
                j.TextU = topA + (MraTextGapPaperMm + (groupA.Count - 1 - k) * MraTextRowPaperMm) * mm;
                j.UseElbow = true;
            }
            // Nhóm B: đường ngang phía dưới. Cây hiện càng bên phải -> đường càng trong; chữ cột thẳng ngay sau đầu phải,
            // cùng cao độ với đường để leader nằm ngang.
            var groupB = jobs.Where(j => j.LineDir.IsAlmostEqualTo(right))
                .OrderByDescending(ClusterR).ThenBy(j => j.ClusterId).ThenByDescending(j => j.ShownR).ToList();
            double textColB = groupB.Count > 0 ? groupB.Max(j => j.RangeMaxR) + MraTextGapBPaperMm * mm : 0;
            for (int k = 0; k < groupB.Count; k++)
            {
                var j = groupB[k];
                j.LinePos = minU - (MraFirstOffsetPaperMm + k * MraStepPaperMm) * mm;
                j.TextR = textColB;
                j.TextU = j.LinePos;
            }

            int created = 0;
            foreach (var j in groupA.Concat(groupB))
            {
                XYZ lineOrigin = j.LineDir.IsAlmostEqualTo(up) ? ToView(j.LinePos, j.ShownU) : ToView(j.ShownR, j.LinePos);
                using (var st = new SubTransaction(doc))
                {
                    try
                    {
                        st.Start();
                        var opt = new MultiReferenceAnnotationOptions(mraType)
                        {
                            DimensionStyleType = styleType,
                            DimensionLineOrigin = lineOrigin,
                            DimensionLineDirection = j.LineDir,
                            DimensionPlaneNormal = viewDir,
                            TagHasLeader = true,
                            TagHeadPosition = ToView(j.TextR, j.TextU)
                        };
                        opt.SetElementsToDimension(j.Bars.Select(b => b.Rebar.Id).Distinct().ToList());
                        j.Mra = MultiReferenceAnnotation.Create(doc, view.Id, opt);
                        st.Commit();
                        created++;
                    }
                    catch (Exception ex)
                    {
                        if (st.HasStarted()) st.RollBack();
                        Debug.WriteLine($"[PlankPlanViewService.CreateMra] {j.Label}: {ex}");
                        details.Add($"   └─ [Lỗi] MRA mặt bằng {j.Label}: {ex.Message}");
                    }
                }
            }

            // Đặt tag: gốc family tag (giao 2 ref plane) = (TextR, TextU), leader start Attached (nối vào gốc family);
            // nhóm đứng: điểm gãy leader tại (đường phân bố, cao độ chữ) -> đi ngang rồi chạy dọc đường xuống chấm.
            // Quy ước family: label căn giữa theo ref plane ngang.
            doc.Regenerate();

            // Đo khung chữ từng tag MRA (tắt leader). Nhóm đường ngang: leader nằm ngang bên trái nên khung sạch.
            // Nhóm đường đứng: khung còn dính leader về phía dưới-trái, chỉ mép phải tin được.
            // Cùng 1 loại tag -> tâm đứng và tỉ lệ căn chữ (trái/phải) lấy từ nhóm đường ngang dùng chung cho nhóm đứng.
            var shiftByJob = new Dictionary<MraJob, double>();
            var midByJob = new Dictionary<MraJob, double>();
            var leftByJob = new Dictionary<MraJob, double>();
            var raw = new Dictionary<MraJob, (double Left, double Right, double Mid, bool Own)>();
            foreach (var j in groupA.Concat(groupB).Where(x => x.Mra != null))
            {
                if (doc.GetElement(j.Mra!.TagId) is not IndependentTag t) continue;
                try { t.TagHeadPosition = ToView(j.TextR, j.TextU); }   // đưa gốc về cột chữ trước khi đo
                catch (Exception exMove) { Debug.WriteLine($"[MraMeasure.Move] {j.Label}: {exMove}"); }
                var m = MeasureMraTagBox(doc, view, t, $"MRA {j.Label}", details);
                if (m != null) raw[j] = m.Value;
            }

            // Tham chiếu từ nhóm đường ngang (đo khi tắt leader được)
            var refs = groupB.Where(j => raw.TryGetValue(j, out var r) && r.Own).Select(j => raw[j]).ToList();
            double? refMid = null, refAlign = null;   // refAlign = -trái/phải (1 = căn giữa, 0 = căn trái)
            if (refs.Count > 0)
            {
                refMid = refs.Select(r => r.Mid).OrderBy(v => v).ElementAt(refs.Count / 2);
                var aligns = refs.Where(r => r.Right > 0.5 * mm).Select(r => -r.Left / r.Right).OrderBy(v => v).ToList();
                if (aligns.Count > 0) refAlign = aligns[aligns.Count / 2];
                details.Add($"   └─ [Căn chữ] Tham chiếu family tag MRA (nhóm đường ngang): tâm đứng {refMid.Value / mm:F1}mm giấy, tỉ lệ căn chữ {(refAlign ?? double.NaN):F2} (1 = căn giữa, 0 = căn trái).");
            }

            // Cả 2 nhóm: chỉ tin mép phải (leader luôn ở bên trái chữ), mép trái & tâm đứng theo tham chiếu (trung vị nhóm ngang)
            foreach (var j in groupA.Concat(groupB).Where(raw.ContainsKey))
            {
                var r = raw[j];
                leftByJob[j] = refAlign is double f ? Math.Min(0.0, -f * r.Right) : r.Left;
                if (refMid is double rm) midByJob[j] = rm;
                else if (r.Own && Math.Abs(r.Mid) <= 3.0 * mm) midByJob[j] = r.Mid;
                else
                {
                    midByJob[j] = 0.0;
                    details.Add($"   └─ [Cảnh báo] MRA {j.Label}: không có tham chiếu tâm chữ (không có nhóm đường ngang) -> coi tâm chữ trùng gốc family.");
                }
                details.Add($"   └─ [Đo chữ] MRA {j.Label}: mép phải {r.Right / mm:F1} -> mép trái {leftByJob[j] / mm:F1}, tâm đứng {midByJob[j] / mm:F1}mm giấy (theo tham chiếu).");
            }

            // Căn lề trái từng chữ: gốc mỗi tag dời riêng = -mép trái của chính nó -> mép trái mọi chữ trùng cột TextR
            foreach (var grp in new[] { groupA, groupB })
            {
                if (grp.Count == 0) continue;
                string grpName = grp == groupA ? "nhóm đường đứng" : "nhóm đường ngang";
                foreach (var j in grp) shiftByJob[j] = leftByJob.TryGetValue(j, out double l) ? Math.Max(0.0, -l) : 0.0;
                int missing = grp.Count(j => j.Mra != null && !leftByJob.ContainsKey(j));
                details.Add(missing == 0
                    ? $"   └─ [Căn chữ] MRA {grpName}: căn lề trái từng chữ theo cột chữ."
                    : $"   └─ [Cảnh báo] MRA {grpName}: {missing} tag không đo được bề rộng chữ -> không dời gốc tag đó.");
            }

            foreach (var j in groupA.Concat(groupB).Where(x => x.Mra != null))
            {
                if (doc.GetElement(j.Mra!.TagId) is not IndependentTag tag)
                {
                    details.Add($"   └─ [Cảnh báo] MRA mặt bằng {j.Label}: type không có tag (TagTypeId trống).");
                    continue;
                }
                XYZ? elbow = j.UseElbow ? ToView(j.LinePos, j.TextU) : null;
                double shiftR = shiftByJob.TryGetValue(j, out double sv) ? sv : 0.0;
                double midOff = midByJob.TryGetValue(j, out double mv) ? mv : 0.0;
                // Revit 2027: leader start Free tại (mép trái chữ - 0.5mm, cao độ đường) -> đoạn leader ngang tuyệt đối
                XYZ? freeStart = leftByJob.TryGetValue(j, out double lv) && midByJob.ContainsKey(j)
                    ? ToView(j.TextR + shiftR + lv - 0.5 * mm, j.TextU) : null;
                PlaceMraTag(doc, tag, ToView(j.TextR + shiftR, j.TextU - midOff), elbow, freeStart, $"MRA {j.Label}", details);
                string where = j.LineDir.IsAlmostEqualTo(up) ? "đường đứng bên phải" : "đường ngang phía dưới";
                details.Add($"   └─ [MRA mặt bằng] {j.Label}: {where}, cách vật ngoài cùng {(j.LineDir.IsAlmostEqualTo(up) ? j.LinePos - maxR : minU - j.LinePos) / mm:F0}mm giấy.");
            }

            // Đường gióng (detail line) từ đầu cây hiện tới đường phân bố MRA - chỉ khi người dùng chọn line style
            DrawMraExtensionLines(doc, view, groupA.Concat(groupB).Where(x => x.Mra != null).ToList(), settings,
                pts => pts.Max(R), pts => pts.Min(U), ToView, mm, details);

            // Bộ chỉ 1 cây: IndependentTag (Bar Tag), chữ ngay ngoài đầu thanh, leader thẳng tới đầu thanh
            int singleTags = TagSingleBars(doc, view, singles, settings, origin, right, up, mm, plankR, plankU, ToView, details);

            // Link: 1 khung -> MRA có tag; >= 2 khung giống nhau -> MRA không tag + 1 IndependentTag nhiều reference + đường align
            int linkCount = CreateLinkAnnotations(doc, view, shown, settings, mraType, styleType, refAlign, refMid, plankR, plankU, origin, right, up, mm, details);

            details.Add($"• Mặt bằng: đã tạo {created} Multi-Rebar Annotation (type \"{typeName}\") và {singleTags} tag thanh đơn; link: {linkCount} chú thích.");
            return created + singleTags + linkCount;
        }

        // =====================================================================
        // TAG LINK TRÊN MẶT BẰNG
        //  - Nhóm 1 khung: MRA có tag (type MRA chung).
        //  - Nhóm >= 2 khung giống nhau (cùng Rebar Number + khoảng rải): MRA không tag (chỉ dim) trên 1 khung
        //    + 1 IndependentTag nhiều reference (family tự đếm host count) + đường align nối các khung.
        //  - Khung đặt MRA, cao độ đường và phía đặt chữ (trái/phải hoặc trên/dưới) chọn tự động để né dim/tag đã có.
        // =====================================================================
        private const double LinkTextGapPaperMm = 3.0;      // cột chữ cách mép bê tông
        private const double LinkTextWidthPaperMm = 40.0;   // bề rộng chữ ước lượng khi chọn vị trí
        private const double LinkTextHeightPaperMm = 3.5;
        private const double LinkClearPaperMm = 2.0;        // dải hở quanh đường / chữ khi xét va chạm

        private static int CreateLinkAnnotations(Document doc, ViewSection view, List<ShownBar> shown, PlankDrawingSettings? settings,
            MultiReferenceAnnotationType mraType, DimensionStyleType styleType, double? refAlign, double? refMid,
            double plankR, double plankU, XYZ origin, XYZ right, XYZ up, double mm, List<string> details)
        {
            var links = shown.Where(s => s.IsLink).ToList();
            if (links.Count == 0) return 0;

            XYZ viewDir = view.ViewDirection.Normalize();
            double R(XYZ p) => (p - origin).DotProduct(right);
            double U(XYZ p) => (p - origin).DotProduct(up);
            XYZ ToView(double r, double u)
            {
                XYZ p = origin + right * r + up * u;
                return p - viewDir * (p - view.Origin).DotProduct(viewDir);
            }
            double Rv(XYZ p) => (p - view.Origin).DotProduct(right);
            double Uv(XYZ p) => (p - view.Origin).DotProduct(up);

            // Loại cho nhóm >= 2 khung
            var rebarCat = Category.GetCategory(doc, BuiltInCategory.OST_Rebar);
            MultiReferenceAnnotationType? linkMraType = null;
            if (!string.IsNullOrEmpty(settings?.PlanLinkMraTypeName))
                linkMraType = new FilteredElementCollector(doc).OfClass(typeof(MultiReferenceAnnotationType)).Cast<MultiReferenceAnnotationType>()
                    .FirstOrDefault(t => t.Name == settings!.PlanLinkMraTypeName && rebarCat != null && t.ReferenceCategoryId == rebarCat.Id);
            DimensionStyleType linkStyle = DimensionStyleType.Linear;
            try
            {
                if (linkMraType != null && doc.GetElement(linkMraType.DimensionStyleId) is DimensionType ldt && ldt.StyleType == DimensionStyleType.LinearFixed)
                    linkStyle = DimensionStyleType.LinearFixed;
            }
            catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.LinkMraStyle] {ex}"); }
            FamilySymbol? linkTagSym = string.IsNullOrEmpty(settings?.PlanLinkTagTypeName) ? null
                : PlankRebarTagService.ResolveTagSymbol(doc, settings!.PlanLinkTagTypeName);
            GraphicsStyle? alignStyle = GetLineStyle(doc, settings?.PlanExtLineStyleName);

            int count = 0;
            foreach (var grp in links.GroupBy(s => s.ClusterId))
            {
                var frames = grp.ToList();
                bool multi = frames.Count >= 2;
                string label = $"{frames[0].Item.Layer} link {(multi ? $"{frames.Count} khung" : "1 khung")} (Rebar {string.Join("+", frames.Select(f => f.Rebar.Id))})";
                try
                {
                    if (multi && (linkMraType == null || linkTagSym == null))
                    {
                        details.Add($"   └─ [Cảnh báo] Mặt bằng: {label} - chưa chọn {(linkMraType == null ? "Plan Link MRA (no tag)" : "Plan Link Tag")} -> không tag.");
                        continue;
                    }

                    // Trục A = phương rải (dọc đường MRA), trục Lt = vuông góc trên giấy
                    bool horiz = Math.Abs(frames[0].Axis.DotProduct(right)) >= Math.Abs(frames[0].Axis.DotProduct(up));
                    double A(XYZ p) => horiz ? R(p) : U(p);
                    double Lt(XYZ p) => horiz ? U(p) : R(p);
                    XYZ AL(double a, double l) => horiz ? ToView(a, l) : ToView(l, a);
                    double plankA = horiz ? plankR : plankU;
                    XYZ lineDir = horiz ? right : up;

                    // Vật cản hiện có (dim, tag, detail line, chữ, thanh thép không phải link) theo trục A / Lt
                    doc.Regenerate();
                    var obs = CollectViewObstacles(doc, view, origin, right, up, shown, mm)
                        .Select(o => horiz ? (A1: o.R1, A2: o.R2, L1: o.U1, L2: o.U2) : (A1: o.U1, A2: o.U2, L1: o.R1, L2: o.R2)).ToList();

                    double c = LinkClearPaperMm * mm, w = LinkTextWidthPaperMm * mm, h = LinkTextHeightPaperMm * mm;
                    bool Hit((double A1, double A2, double L1, double L2) o, double a1, double a2, double l1, double l2)
                        => o.A1 < a2 && o.A2 > a1 && o.L1 < l2 && o.L2 > l1;

                    // Ứng viên: mỗi khung x 9 cao độ dọc cây hiện x 2 phía chữ
                    var best = (Frame: (ShownBar?)null, T: 0.0, Side: -1, Pen: double.MaxValue, Clear: -1.0, A1: 0.0, A2: 0.0, ShownA: 0.0);
                    foreach (var f in frames)
                    {
                        var sp = BarPoints(f.Rebar, f.Index);
                        var setPts = AllBarPoints(f.Rebar).ToList();
                        if (sp.Count == 0 || setPts.Count == 0) continue;
                        double l1 = sp.Min(Lt), l2 = sp.Max(Lt), shownA = sp.Average(A);
                        double a1 = setPts.Min(A), a2 = setPts.Max(A);
                        for (int k = 1; k <= 9; k++)
                        {
                            double t = l1 + (l2 - l1) * k / 10.0;
                            foreach (int side in new[] { -1, 1 })
                            {
                                double col = side < 0 ? -plankA - LinkTextGapPaperMm * mm : plankA + LinkTextGapPaperMm * mm;
                                double tA1 = side < 0 ? col - w : col, tA2 = side < 0 ? col : col + w;
                                double lA1 = side < 0 ? col : a2, lA2 = side < 0 ? a1 : col;
                                double pen = 0;
                                foreach (var o in obs)
                                {
                                    bool parallel = (o.A2 - o.A1) >= (o.L2 - o.L1);
                                    if (Hit(o, a1, a2, t - c, t + c)) pen += parallel ? 10 : 1;
                                    if (Hit(o, tA1, tA2, t - h / 2 - c, t + h / 2 + c)) pen += 10;
                                    if (lA2 > lA1 && Hit(o, lA1, lA2, t - c, t + c)) pen += parallel ? 5 : 1;
                                }
                                double spanA1 = Math.Min(tA1, a1), spanA2 = Math.Max(tA2, a2);
                                double clear = obs.Where(o => o.A1 < spanA2 && o.A2 > spanA1)
                                    .Select(o => t < o.L1 ? o.L1 - t : (t > o.L2 ? t - o.L2 : 0.0))
                                    .DefaultIfEmpty(1e9).Min();
                                bool better = pen < best.Pen - 1e-9
                                    || (Math.Abs(pen - best.Pen) < 1e-9 && clear > best.Clear + 1e-9)
                                    || (Math.Abs(pen - best.Pen) < 1e-9 && Math.Abs(clear - best.Clear) < 1e-9 && side < best.Side);
                                if (better) best = (f, t, side, pen, clear, a1, a2, shownA);
                            }
                        }
                    }
                    if (best.Frame == null)
                    {
                        details.Add($"   └─ [Cảnh báo] Mặt bằng: {label} không đọc được hình học khung -> không tag.");
                        continue;
                    }
                    var fr = best.Frame;
                    double tt = best.T;
                    int sd = best.Side;
                    double colA = sd < 0 ? -plankA - LinkTextGapPaperMm * mm : plankA + LinkTextGapPaperMm * mm;
                    string sideName = horiz ? (sd < 0 ? "trái" : "phải") : (sd < 0 ? "dưới" : "trên");

                    // MRA: có tag (1 khung) / không tag (>= 2 khung)
                    MultiReferenceAnnotation? mra = null;
                    using (var st = new SubTransaction(doc))
                    {
                        try
                        {
                            st.Start();
                            var opt = new MultiReferenceAnnotationOptions(multi ? linkMraType! : mraType)
                            {
                                DimensionStyleType = multi ? linkStyle : styleType,
                                DimensionLineOrigin = AL(best.ShownA, tt),
                                DimensionLineDirection = lineDir,
                                DimensionPlaneNormal = viewDir,
                                TagHasLeader = !multi,
                                TagHeadPosition = AL(colA, tt)
                            };
                            opt.SetElementsToDimension(new List<ElementId> { fr.Rebar.Id });
                            mra = MultiReferenceAnnotation.Create(doc, view.Id, opt);
                            st.Commit();
                            count++;
                        }
                        catch (Exception ex)
                        {
                            if (st.HasStarted()) st.RollBack();
                            Debug.WriteLine($"[PlankPlanViewService.LinkMra] {label}: {ex}");
                            details.Add($"   └─ [Lỗi] MRA link {label}: {ex.Message}");
                            continue;
                        }
                    }
                    doc.Regenerate();
                    XYZ leaderEndPt = AL(sd < 0 ? best.A1 : best.A2, tt);
                    details.Add($"   └─ [Link mặt bằng] {label}: MRA {(multi ? "không tag" : "có tag")} trên Rebar {fr.Rebar.Id}, chữ bên {sideName} (điểm va chạm {best.Pen:F0}, hở {best.Clear / mm:F1}mm giấy).");

                    if (!multi)
                    {
                        if (doc.GetElement(mra!.TagId) is not IndependentTag mTag)
                        {
                            details.Add($"   └─ [Cảnh báo] MRA link {label}: type MRA không có tag.");
                            continue;
                        }
                        var m = MeasureMraTagBox(doc, view, mTag, $"MRA {label}", details);
                        double left = -20 * mm, rightE = 20 * mm, mid = 0.0;
                        if (m != null)
                        {
                            var mv = m.Value;
                            if (sd < 0)
                            {
                                left = mv.Left;   // leader ở bên phải chữ -> mép trái sạch
                                rightE = refAlign is double fa && fa > 0.2 ? -mv.Left / fa : mv.Right;
                            }
                            else
                            {
                                rightE = mv.Right;
                                left = refAlign is double fb ? Math.Min(0.0, -fb * mv.Right) : mv.Left;
                            }
                            mid = refMid ?? (mv.Own && Math.Abs(mv.Mid) <= 3.0 * mm ? mv.Mid : 0.0);
                        }
                        if (horiz)
                        {
                            double headR = sd < 0 ? colA - rightE : colA - left;
                            XYZ freeStart = ToView(sd < 0 ? colA + 0.5 * mm : colA - 0.5 * mm, tt);
                            PlaceMraTag(doc, mTag, ToView(headR, tt - mid), null, freeStart, $"MRA {label}", details);
                        }
                        else
                        {
                            // Đường đứng: chữ ở đầu trên/dưới, căn giữa theo đường
                            double headU = colA + sd * (h / 2.0) - mid;
                            PlaceMraTag(doc, mTag, ToView(tt - (left + rightE) / 2.0, headU), null, null, $"MRA {label}", details);
                        }
                    }
                    else
                    {
                        var mainRef = BarReference(fr.Rebar, fr.Index);
                        var tag = IndependentTag.Create(doc, linkTagSym!.Id, view.Id, mainRef, true, TagOrientation.Horizontal, AL(colA, tt));
                        if (tag == null)
                        {
                            details.Add($"   └─ [Lỗi] Tag link {label}: IndependentTag.Create trả về null.");
                            continue;
                        }
                        var others = frames.Where(f => f != fr).Select(f => BarReference(f.Rebar, f.Index)).ToList();
                        try
                        {
                            tag.AddReferences(others);
                        }
                        catch (Exception exAdd)
                        {
                            Debug.WriteLine($"[PlankPlanViewService.LinkAddReferences] {label}: {exAdd}");
                            details.Add($"   └─ [Lỗi] Tag link {label}: không thêm được {others.Count} khung vào tag (tag type có hỗ trợ nhiều reference?): {exAdd.Message}");
                        }
                        doc.Regenerate();
                        XYZ textPt = horiz ? ToView(colA, tt) : ToView(tt + 2.0 * mm, colA + sd * h);
                        PlaceTagText(doc, view, tag, Rv(textPt), Uv(textPt), alignLeft: !horiz || sd > 0, leaderEnd: leaderEndPt, elbow: null,
                            $"Tag link {label}", details, mainRef);
                        // Ẩn leader khung phụ làm Revit reset leader start/end về Attached -> đặt lại Free sau đó
                        HideOtherLeaders(doc, tag, mainRef, label, details);
                        XYZ? startPt = horiz ? ToView(sd < 0 ? colA + 0.5 * mm : colA - 0.5 * mm, tt) : null;
                        ApplyLinkLeader(doc, tag, mainRef, leaderEndPt, startPt, $"Tag link {label}", details);
                        count++;
                        details.Add($"   └─ [Link mặt bằng] {label}: 1 tag gắn {1 + others.Count} khung, leader tới khung Rebar {fr.Rebar.Id}.");

                        // Đường align nối cây hiện của các khung
                        if (alignStyle != null)
                        {
                            var allShown = frames.SelectMany(f => BarPoints(f.Rebar, f.Index)).ToList();
                            if (allShown.Count > 0)
                            {
                                double aAvg = frames.Select(f => BarPoints(f.Rebar, f.Index)).Where(p => p.Count > 0).Average(p => p.Average(A));
                                double l1 = allShown.Min(Lt), l2 = allShown.Max(Lt);
                                if (l2 - l1 > 1.0 * mm)
                                {
                                    var dc = doc.Create.NewDetailCurve(view, Line.CreateBound(AL(aAvg, l1), AL(aAvg, l2)));
                                    dc.LineStyle = alignStyle;
                                    details.Add($"   └─ [Link mặt bằng] {label}: đã vẽ đường align nối {frames.Count} khung.");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.CreateLinkAnnotations] {label}: {ex}");
                    details.Add($"   └─ [Lỗi] Mặt bằng: không tag được {label}: {ex.Message}");
                }
            }
            return count;
        }

        /// <summary>
        /// Đặt lại leader end Free tại endPt (đầu đường rải) và (Revit 2027) leader start Free tại startPt (mép chữ, cùng cao độ đường),
        /// rồi đọc lại để ghi log; bị reset thì đặt lại thêm 1 lần.
        /// </summary>
        private static void ApplyLinkLeader(Document doc, IndependentTag tag, Reference mainRef, XYZ endPt, XYZ? startPt, string label, List<string> details)
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    if (!tag.HasLeader) tag.HasLeader = true;
                    if (tag.LeaderEndCondition != LeaderEndCondition.Free) tag.LeaderEndCondition = LeaderEndCondition.Free;
                    tag.SetLeaderEnd(mainRef, endPt);
#if REVIT2027
                    if (startPt != null && tag.CanLeaderStartConditionBeAssigned(LeaderStartCondition.Free))
                    {
                        if (tag.LeaderStartCondition != LeaderStartCondition.Free) tag.LeaderStartCondition = LeaderStartCondition.Free;
                        tag.SetLeaderStart(mainRef, startPt);
                    }
#endif
                    doc.Regenerate();

                    // Đọc lại
                    bool endOk = tag.LeaderEndCondition == LeaderEndCondition.Free && tag.GetLeaderEnd(mainRef).IsAlmostEqualTo(endPt, 1e-4);
                    string startInfo = "n/a";
                    bool startOk = true;
#if REVIT2027
                    if (startPt != null)
                    {
                        startOk = tag.LeaderStartCondition == LeaderStartCondition.Free && tag.GetLeaderStart(mainRef).IsAlmostEqualTo(startPt, 1e-4);
                        startInfo = tag.LeaderStartCondition.ToString();
                    }
#endif
                    details.Add($"   └─ [Kiểm tra] {label} lần {attempt}: leaders {tag.LeadersPresentationMode}, end {tag.LeaderEndCondition}{(endOk ? "" : " (lệch)")}, start {startInfo}{(startOk ? "" : " (lệch)")}.");
                    if (endOk && startOk) return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.ApplyLinkLeader] {label}: {ex}");
                    details.Add($"   └─ [Lỗi] {label}: không đặt được leader Free (lần {attempt}): {ex.Message}");
                }
            }
        }

        /// <summary>Tag nhiều reference: chỉ hiện leader tới reference chính.</summary>
        private static void HideOtherLeaders(Document doc, IndependentTag tag, Reference mainRef, string label, List<string> details)
        {
            try
            {
                var refs = tag.GetTaggedReferences();
                if (refs == null || refs.Count < 2) return;
                string mainKey = mainRef.ConvertToStableRepresentation(doc);
                tag.LeadersPresentationMode = LeadersPresentationMode.ShowSpecificLeaders;
                foreach (var r in refs)
                {
                    bool isMain = r.ConvertToStableRepresentation(doc) == mainKey;
                    tag.SetIsLeaderVisible(r, isMain);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.HideOtherLeaders] {label}: {ex}");
                details.Add($"   └─ [Lỗi] Tag link {label}: không ẩn được leader các khung phụ: {ex.Message}");
            }
        }

        /// <summary>Reference subelement của đúng cây index trong bộ (giống tag tay); không có thì subelement đầu / cả rebar.</summary>
        private static Reference BarReference(Rebar r, int index)
        {
            try
            {
                var subs = r.GetSubelements();
                if (subs != null)
                {
                    Reference? firstRef = null;
                    foreach (var s in subs)
                    {
                        var rf = s.GetReference();
                        if (rf == null) continue;
                        firstRef ??= rf;
                        if (r.GetBarIndexFromReference(rf) == index) return rf;
                    }
                    if (firstRef != null) return firstRef;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.BarReference] Rebar {r.Id} bar {index}: {ex}");
            }
            return new Reference(r);
        }

        /// <summary>Khung bao (R, U so với gốc) của dim, tag, detail line, chữ trong view và các thanh thép (không link) đang hiện.</summary>
        private static List<(double R1, double R2, double U1, double U2)> CollectViewObstacles(Document doc, View view, XYZ origin, XYZ right, XYZ up,
            List<ShownBar> shown, double mm)
        {
            var list = new List<(double R1, double R2, double U1, double U2)>();
            double R(XYZ p) => (p - origin).DotProduct(right);
            double U(XYZ p) => (p - origin).DotProduct(up);
            foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
            {
                if (!(e is Dimension || e is IndependentTag || e is CurveElement || e is TextNote)) continue;
                BoundingBoxXYZ? bb;
                try { bb = e.get_BoundingBox(view); }
                catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.CollectViewObstacles] {e.Id}: {ex}"); continue; }
                if (bb == null) continue;
                var cs = new[]
                {
                    bb.Min, bb.Max,
                    new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z),
                    new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z)
                };
                list.Add((cs.Min(R), cs.Max(R), cs.Min(U), cs.Max(U)));
            }
            double g = 0.5 * mm;
            foreach (var sb in shown.Where(s => !s.IsLink))
            {
                var pts = BarPoints(sb.Rebar, sb.Index);
                if (pts.Count == 0) continue;
                list.Add((pts.Min(R) - g, pts.Max(R) + g, pts.Min(U) - g, pts.Max(U) + g));
            }
            return list;
        }

        private static GraphicsStyle? GetLineStyle(Document doc, string? styleName)
        {
            if (string.IsNullOrEmpty(styleName)) return null;
            try
            {
                var sub = Category.GetCategory(doc, BuiltInCategory.OST_Lines)?.SubCategories.Cast<Category>()
                    .FirstOrDefault(c => c.Name == styleName);
                return sub?.GetGraphicsStyle(GraphicsStyleType.Projection);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.GetLineStyle] {ex}");
                return null;
            }
        }

        /// <summary>Tên các line style (subcategory của Lines) trong dự án.</summary>
        internal static List<string> GetLineStyleNames(Document doc)
        {
            try
            {
                var lines = Category.GetCategory(doc, BuiltInCategory.OST_Lines);
                if (lines == null) return new List<string>();
                return lines.SubCategories.Cast<Category>().Select(c => c.Name).OrderBy(n => n).ToList();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.GetLineStyleNames] {ex}");
                return new List<string>();
            }
        }

        /// <summary>
        /// Vẽ đường gióng từ đầu cây hiện tới đường phân bố MRA:
        /// đường đứng (thanh nằm ngang) -> từ đầu phải thanh sang ngang tới đường; đường ngang (thanh đứng) -> từ đầu dưới thanh xuống tới đường.
        /// </summary>
        private static void DrawMraExtensionLines(Document doc, ViewSection view, List<MraJob> jobs, PlankDrawingSettings? settings,
            Func<List<XYZ>, double> maxR, Func<List<XYZ>, double> minU, Func<double, double, XYZ> toView, double mm, List<string> details)
        {
            string? styleName = settings?.PlanExtLineStyleName;
            if (string.IsNullOrEmpty(styleName) || jobs.Count == 0) return;

            GraphicsStyle? gs = null;
            try
            {
                var sub = Category.GetCategory(doc, BuiltInCategory.OST_Lines)?.SubCategories.Cast<Category>()
                    .FirstOrDefault(c => c.Name == styleName);
                gs = sub?.GetGraphicsStyle(GraphicsStyleType.Projection);
            }
            catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.ExtLineStyle] {ex}"); }
            if (gs == null)
            {
                details.Add($"   └─ [Cảnh báo] Mặt bằng: không tìm thấy line style \"{styleName}\" -> không vẽ đường gióng MRA.");
                return;
            }

            int drawn = 0;
            foreach (var j in jobs)
            {
                try
                {
                    var b = j.Bars[0];
                    var pts = BarPoints(b.Rebar, b.Index);
                    if (pts.Count == 0) continue;
                    XYZ a, e;
                    if (j.LineDir.IsAlmostEqualTo(view.UpDirection.Normalize()))
                    {
                        double endR = maxR(pts);
                        if (j.LinePos - endR < 1.0 * mm) continue;   // thanh đã chạm / vượt đường
                        a = toView(endR, j.ShownU);
                        e = toView(j.LinePos, j.ShownU);
                    }
                    else
                    {
                        double endU = minU(pts);
                        if (endU - j.LinePos < 1.0 * mm) continue;
                        a = toView(j.ShownR, endU);
                        e = toView(j.ShownR, j.LinePos);
                    }
                    var dc = doc.Create.NewDetailCurve(view, Line.CreateBound(a, e));
                    dc.LineStyle = gs;
                    drawn++;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.DrawMraExtensionLines] {j.Label}: {ex}");
                    details.Add($"   └─ [Lỗi] Mặt bằng: không vẽ được đường gióng MRA {j.Label}: {ex.Message}");
                }
            }
            details.Add($"   └─ [MRA mặt bằng] Đã vẽ {drawn} đường gióng (line style \"{styleName}\").");
        }

        /// <summary>Phương chính của thanh (đoạn thẳng dài nhất).</summary>
        private static XYZ? MainBarDirection(Rebar r, int index)
        {
            try
            {
                var curves = r.GetTransformedCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, index);
                var longest = curves?.OfType<Line>().OrderByDescending(l => l.Length).FirstOrDefault();
                return longest?.Direction.Normalize();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.MainBarDirection] Rebar {r.Id}: {ex}");
                return null;
            }
        }

        /// <summary>Mép trái / phải của bounding box theo phương ngang view, so với điểm gốc h.</summary>
        private static (double Left, double Right, double Mid)? BoxSpanR(BoundingBoxXYZ? bb, XYZ h, XYZ right, XYZ up)
        {
            if (bb == null) return null;
            var corners = new[]
            {
                bb.Min, bb.Max,
                new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z),
                new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z)
            };
            double midU = (corners.Min(p => (p - h).DotProduct(up)) + corners.Max(p => (p - h).DotProduct(up))) / 2.0;
            return (corners.Min(p => (p - h).DotProduct(right)), corners.Max(p => (p - h).DotProduct(right)), midU);
        }

        /// <summary>
        /// Đo khung chữ tag MRA so với gốc family (mm giấy -> feet), theo phương ngang / đứng của view.
        /// Own = true: đo khi tắt được leader (nhóm đường ngang thì sạch; nhóm đường đứng chỉ mép phải tin được).
        /// Own = false: dự phòng khi còn leader - chỉ mép phải đúng, coi label căn giữa (trái = -phải), tâm đứng 0.
        /// </summary>
        private static (double Left, double Right, double Mid, bool Own)? MeasureMraTagBox(Document doc, View view, IndependentTag tag, string label, List<string> details)
        {
            XYZ right = view.RightDirection.Normalize();
            XYZ up = view.UpDirection.Normalize();
            double mm = Math.Max(1, view.Scale) * MmToFeet;
            var notes = new List<string>();
            try
            {
                bool hadLeader = tag.HasLeader;
                if (hadLeader) { tag.HasLeader = false; doc.Regenerate(); }
                bool off = !tag.HasLeader;
                var span = BoxSpanR(tag.get_BoundingBox(view), tag.TagHeadPosition, right, up);
                if (hadLeader && !tag.HasLeader) { tag.HasLeader = true; doc.Regenerate(); }
                if (span == null) notes.Add("tắt leader: bounding box rỗng");
                else if (!off) notes.Add("không tắt được leader");
                else
                {
                    details.Add($"   └─ [Đo chữ] {label}: tắt leader -> trái {span.Value.Left / mm:F1}, phải {span.Value.Right / mm:F1}, tâm đứng {span.Value.Mid / mm:F1}mm giấy so với gốc.");
                    return (span.Value.Left, span.Value.Right, span.Value.Mid, true);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MeasureMraTagBox.Own] {label}: {ex}");
                notes.Add($"tắt leader lỗi: {ex.Message}");
                try { if (!tag.HasLeader) tag.HasLeader = true; }
                catch (Exception exRestore)
                {
                    Debug.WriteLine($"[MeasureMraTagBox.Restore] {label}: {exRestore}");
                    notes.Add($"không bật lại được leader: {exRestore.Message}");
                }
            }

            try
            {
                doc.Regenerate();
                var span = BoxSpanR(tag.get_BoundingBox(view), tag.TagHeadPosition, right, up);
                if (span != null && span.Value.Right > 0)
                {
                    details.Add($"   └─ [Đo chữ] {label}: dự phòng mép phải {span.Value.Right / mm:F1}mm giấy. {string.Join("; ", notes)}");
                    return (-span.Value.Right, span.Value.Right, 0.0, false);
                }
                notes.Add(span == null ? "dự phòng: bounding box rỗng" : $"dự phòng: mép phải {span.Value.Right / mm:F1}mm giấy không hợp lệ");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MeasureMraTagBox.Fallback] {label}: {ex}");
                notes.Add($"dự phòng lỗi: {ex.Message}");
            }
            details.Add($"   └─ [Kiểm tra] {label}: không đo được chữ: {string.Join("; ", notes)}");
            return null;
        }

        /// <summary>
        /// Tag con của MRA: gốc family đặt tại headPt (đã bù để giữa chữ = cao độ đường), điểm gãy (nếu có) cùng cao độ.
        /// Revit 2027 + có freeStart: leader start Free tại freeStart (mép trái chữ, đúng cao độ đường) -> đoạn đầu ngang tuyệt đối.
        /// Còn lại: leader start Attached (Revit tự nối vào chữ).
        /// </summary>
        private static void PlaceMraTag(Document doc, IndependentTag tag, XYZ headPt, XYZ? elbow, XYZ? freeStart, string label, List<string> details)
        {
            try
            {
#if REVIT2027
                try
                {
                    if (tag.LeaderStartCondition != LeaderStartCondition.Attached
                        && tag.CanLeaderStartConditionBeAssigned(LeaderStartCondition.Attached))
                        tag.LeaderStartCondition = LeaderStartCondition.Attached;
                }
                catch (Exception exStart)
                {
                    Debug.WriteLine($"[PlaceMraTag.LeaderStart] {label}: {exStart}");
                    details.Add($"   └─ [Kiểm tra] {label}: không đặt được leader start Attached: {exStart.Message}");
                }
#endif
                if (!tag.HasLeader) tag.HasLeader = true;
                tag.TagHeadPosition = headPt;
                doc.Regenerate();

                var reference = tag.GetTaggedReferences().FirstOrDefault();
                if (reference == null)
                {
                    details.Add($"   └─ [Cảnh báo] {label}: tag không có tagged reference -> không đặt điểm gãy / điểm xuất phát.");
                    return;
                }
                if (elbow != null) tag.SetLeaderElbow(reference, elbow);
#if REVIT2027
                if (freeStart != null)
                {
                    try
                    {
                        if (tag.CanLeaderStartConditionBeAssigned(LeaderStartCondition.Free))
                        {
                            tag.LeaderStartCondition = LeaderStartCondition.Free;
                            tag.SetLeaderStart(reference, freeStart);
                        }
                        else details.Add($"   └─ [Kiểm tra] {label}: tag không cho leader start Free -> giữ Attached.");
                    }
                    catch (Exception exFree)
                    {
                        Debug.WriteLine($"[PlaceMraTag.FreeStart] {label}: {exFree}");
                        details.Add($"   └─ [Kiểm tra] {label}: không đặt được leader start Free: {exFree.Message} -> giữ Attached.");
                        try
                        {
                            if (tag.LeaderStartCondition != LeaderStartCondition.Attached) tag.LeaderStartCondition = LeaderStartCondition.Attached;
                        }
                        catch (Exception exBack)
                        {
                            Debug.WriteLine($"[PlaceMraTag.BackToAttached] {label}: {exBack}");
                            details.Add($"   └─ [Lỗi] {label}: không trả lại được leader start Attached: {exBack.Message}");
                        }
                    }
                }
#endif
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlaceMraTag] {label}: {ex}");
                details.Add($"   └─ [Lỗi] {label}: không đặt được tag / leader: {ex.Message}");
            }
        }

        /// <summary>
        /// Đặt chữ tag: đo khung chữ khi tắt leader, dời TagHead để mép trái (alignLeft) hoặc mép phải chữ = edgeR, tâm chữ = midU.
        /// leaderEnd != null: leader tự do tới điểm đó. elbow != null: đặt điểm gãy leader.
        /// Revit 2027: điểm xuất phát leader đặt ở mép chữ cùng cao độ midU để đoạn đầu nằm ngang.
        /// </summary>
        private static void PlaceTagText(Document doc, View view, IndependentTag tag, double edgeR, double midU, bool alignLeft,
            XYZ? leaderEnd, XYZ? elbow, string label, List<string> details, Reference? leaderRef = null)
        {
            XYZ right = view.RightDirection.Normalize(), up = view.UpDirection.Normalize();
            XYZ o = view.Origin;
            double R(XYZ p) => (p - o).DotProduct(right);
            double U(XYZ p) => (p - o).DotProduct(up);
            double mm = Math.Max(1, view.Scale) * MmToFeet;

            // edgeR / midU tính theo gốc view.Origin
            try
            {
                double textMidOffset = 0.0;
                BoundingBoxXYZ? bb = null;
                {
                    bool hadLeader = tag.HasLeader;
                    try
                    {
                        if (hadLeader) { tag.HasLeader = false; doc.Regenerate(); }
                        bb = tag.get_BoundingBox(view);
                    }
                    catch (Exception exMeasure)
                    {
                        Debug.WriteLine($"[PlaceTagText.Measure] {label}: {exMeasure}");
                        details.Add($"   └─ [Kiểm tra] {label}: không tắt được leader để đo chữ ({exMeasure.Message}) -> đo cả leader.");
                        bb = tag.get_BoundingBox(view);
                    }
                    finally
                    {
                        if (hadLeader && !tag.HasLeader) tag.HasLeader = true;
                    }
                }

                // Độ lệch tâm chữ so với TagHead (đo khi tắt leader) -> dùng lại để căn chữ theo điểm gãy thật
                if (bb != null)
                {
                    var corners = new[]
                    {
                        bb.Min, bb.Max,
                        new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                        new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z)
                    };
                    double edge = alignLeft ? corners.Min(R) : corners.Max(R);
                    double mid = (corners.Min(U) + corners.Max(U)) / 2.0;
                    textMidOffset = mid - U(tag.TagHeadPosition);
                    tag.TagHeadPosition = tag.TagHeadPosition + right * (edgeR - edge) + up * (midU - mid);
                }

                if (!tag.HasLeader) tag.HasLeader = true;
                var reference = leaderRef ?? tag.GetTaggedReferences().FirstOrDefault();
                if (reference == null)
                {
                    details.Add($"   └─ [Cảnh báo] {label}: tag không có tagged reference -> không chỉnh leader.");
                    return;
                }
                if (leaderEnd != null)
                {
                    tag.LeaderEndCondition = LeaderEndCondition.Free;
                    tag.SetLeaderEnd(reference, leaderEnd);
                }

                double finalMidU = midU;
                if (elbow != null)
                {
                    tag.SetLeaderElbow(reference, elbow);
                    doc.Regenerate();

                    // Đọc lại điểm gãy thật rồi dời chữ cho tâm chữ ngang đúng điểm gãy (chữ và leader luôn khớp)
                    if (tag.HasLeaderElbow(reference))
                    {
                        XYZ realElbow = tag.GetLeaderElbow(reference);
                        double textMid = U(tag.TagHeadPosition) + textMidOffset;
                        double diff = U(realElbow) - textMid;
                        double setDiff = U(realElbow) - U(elbow);
                        if (Math.Abs(diff) > 0.2 * mm)
                        {
                            tag.TagHeadPosition = tag.TagHeadPosition + up * diff;
                            doc.Regenerate();
                            // Dời chữ có thể kéo theo điểm gãy -> đặt lại điểm gãy đúng vị trí đã đọc
                            if (tag.HasLeaderElbow(reference) && Math.Abs(U(tag.GetLeaderElbow(reference)) - U(realElbow)) > 0.2 * mm)
                                tag.SetLeaderElbow(reference, realElbow);
                        }
                        finalMidU = U(realElbow);
                        details.Add($"   └─ [Căn chữ] {label}: điểm gãy đặt/đọc lệch {setDiff / mm:F1}mm giấy; chữ lệch điểm gãy {diff / mm:F1}mm giấy -> đã dời chữ.");
                    }
                    else
                    {
                        details.Add($"   └─ [Kiểm tra] {label}: Revit không giữ điểm gãy leader sau khi đặt.");
                    }
                }
#if REVIT2027
                try
                {
                    if (tag.CanLeaderStartConditionBeAssigned(LeaderStartCondition.Free))
                    {
                        tag.LeaderStartCondition = LeaderStartCondition.Free;
                        double gap = 0.5 * mm;
                        double sx = alignLeft ? edgeR - gap : edgeR + gap;
                        tag.SetLeaderStart(reference, o + right * sx + up * finalMidU);
                    }
                }
                catch (Exception exStart)
                {
                    Debug.WriteLine($"[PlaceTagText.LeaderStart] {label}: {exStart}");
                    details.Add($"   └─ [Kiểm tra] {label}: không đặt được điểm xuất phát leader tự do: {exStart.Message}");
                }
#endif
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlaceTagText] {label}: {ex}");
                details.Add($"   └─ [Lỗi] {label}: không căn được chữ / leader: {ex.Message}");
            }
        }

        private const double SingleAnchorInsetPaperMm = 8.0;  // điểm bám cách đầu thanh vào trong
        private const double SingleTextOutsidePaperMm = 4.0;  // tâm chữ cách mép bê tông ra ngoài
        private const double SingleLeaderRunPaperMm = 6.0;    // đoạn leader nằm ngang từ chữ tới điểm gãy (thanh ngang)

        private static int TagSingleBars(Document doc, View view, List<ShownBar> singles, PlankDrawingSettings? settings,
            XYZ origin, XYZ right, XYZ up, double mm, double plankR, double plankU, Func<double, double, XYZ> toView, List<string> details)
        {
            if (singles.Count == 0) return 0;
            if (string.IsNullOrEmpty(settings?.PlanSingleTagTypeName))
            {
                details.Add("   └─ [Cảnh báo] Mặt bằng: chưa chọn Plan Single Bar Tag -> không tag thanh đơn.");
                return 0;
            }
            var sym = PlankRebarTagService.ResolveTagSymbol(doc, settings!.PlanSingleTagTypeName);
            if (sym == null)
            {
                details.Add("   └─ [Cảnh báo] Mặt bằng: dự án chưa có Rebar Tag type -> không tag thanh đơn.");
                return 0;
            }
            double R(XYZ p) => (p - origin).DotProduct(right);
            double U(XYZ p) => (p - origin).DotProduct(up);
            XYZ vo = view.Origin;
            double Rv(XYZ p) => (p - vo).DotProduct(right);
            double Uv(XYZ p) => (p - vo).DotProduct(up);

            int created = 0;
            foreach (var sb in singles)
            {
                string label = $"{sb.Item.Layer} Rebar {sb.Rebar.Id} (thanh đơn)";
                try
                {
                    var pts = BarPoints(sb.Rebar, sb.Index);
                    XYZ? dir = MainBarDirection(sb.Rebar, sb.Index);
                    if (pts.Count == 0 || dir == null)
                    {
                        details.Add($"   └─ [Cảnh báo] Mặt bằng: {label} không đọc được hình học -> không tag.");
                        continue;
                    }
                    Reference? reference = null;
                    try { reference = sb.Rebar.GetSubelements()?.Select(s => s.GetReference()).FirstOrDefault(r => r != null); }
                    catch (Exception exSub) { Debug.WriteLine($"[TagSingleBars.Subelement] {exSub}"); }
                    reference ??= new Reference(sb.Rebar);

                    // Chữ luôn ngoài bê tông; leader đi ngang từ chữ rồi gãy vuông góc vào thanh.
                    bool horizontal = Math.Abs(dir.DotProduct(right)) >= Math.Abs(dir.DotProduct(up));
                    double inset = SingleAnchorInsetPaperMm * mm, outGap = SingleTextOutsidePaperMm * mm, sideGap = 3.0 * mm;
                    double textEdgeR, textMidU;
                    bool alignLeft;
                    XYZ leaderEndPt;
                    XYZ? elbowPt = null;
                    string how;

                    if (horizontal)
                    {
                        // Thanh ngang: chữ ra ngoài mép trên/dưới gần thanh hơn, ở phần đầu trái; leader ngang rồi đứng vào thanh
                        double barU = pts.Average(U);
                        double leftR = pts.Min(R);
                        int s = barU >= 0 ? 1 : -1;
                        double edgeU = Math.Max(plankU, Math.Abs(barU));
                        double anchorR = leftR + inset;
                        textMidU = s * (edgeU + outGap);
                        textEdgeR = anchorR - SingleLeaderRunPaperMm * mm;   // đoạn leader đi ngang trước khi gãy
                        alignLeft = false;
                        leaderEndPt = toView(anchorR, barU);
                        elbowPt = toView(anchorR, textMidU);
                        how = s > 0 ? "phía trên plank, leader gãy xuống thanh" : "phía dưới plank, leader gãy lên thanh";
                    }
                    else
                    {
                        double barR = pts.Average(R);
                        double topU = pts.Max(U), botU = pts.Min(U);
                        int sR = barR >= 0 ? 1 : -1;               // chữ về phía ngoài (thanh bên phải -> chữ bên phải)
                        alignLeft = sR > 0;
                        textEdgeR = barR + sR * sideGap;
                        double projTop = topU - plankU, projBot = -plankU - botU;
                        if (projTop > 1.0 * MmToFeet || projBot > 1.0 * MmToFeet)
                        {
                            // Dim đoạn lòi ra đặt phía trong plank -> chữ đặt phía ngoài (sR), không đè dim
                            // Thanh đứng lòi ra ngoài bê tông: chữ cạnh đoạn lòi ra, leader thẳng ngang vào thanh
                            bool top = projTop >= projBot;
                            textMidU = top ? (topU + plankU) / 2.0 : (botU - plankU) / 2.0;
                            leaderEndPt = toView(barR, textMidU);
                            how = $"cạnh đoạn lòi ra phía {(top ? "trên" : "dưới")}, leader ngang";
                        }
                        else
                        {
                            // Thanh đứng nằm trong bê tông: chữ ra ngoài mép trên/dưới (đầu thanh gần mép hơn), leader ngang rồi đứng xuống thanh
                            bool top = (plankU - topU) <= (botU + plankU);
                            int s = top ? 1 : -1;
                            textMidU = s * (plankU + outGap);
                            double endU = top ? topU : botU;
                            leaderEndPt = toView(barR, endU - s * inset);
                            elbowPt = toView(barR, textMidU);
                            how = $"ngoài mép {(top ? "trên" : "dưới")} plank, leader gãy vào thanh";
                        }
                    }

                    var tag = IndependentTag.Create(doc, sym.Id, view.Id, reference, true, TagOrientation.Horizontal, leaderEndPt);
                    if (tag == null)
                    {
                        details.Add($"   └─ [Lỗi] Mặt bằng: {label} - IndependentTag.Create trả về null.");
                        continue;
                    }
                    doc.Regenerate();
                    XYZ textPt = toView(textEdgeR, textMidU);
                    PlaceTagText(doc, view, tag, Rv(textPt), Uv(textPt), alignLeft, leaderEndPt, elbowPt, label, details);
                    created++;
                    details.Add($"   └─ [Tag mặt bằng] {label}: chữ {how}.");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[TagSingleBars] {label}: {ex}");
                    details.Add($"   └─ [Lỗi] Mặt bằng: không tag được {label}: {ex.Message}");
                }
            }
            return created;
        }

        private static List<XYZ> BarPoints(Rebar r, int index)
        {
            try
            {
                var curves = r.GetTransformedCenterlineCurves(false, false, true, MultiplanarOption.IncludeOnlyPlanarCurves, index);
                return curves?.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList() ?? new List<XYZ>();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.BarPoints] Rebar {r.Id} bar {index}: {ex}");
                return new List<XYZ>();
            }
        }

        private static IEnumerable<XYZ> AllBarPoints(Rebar r)
        {
            int n = Math.Max(1, r.NumberOfBarPositions);
            for (int i = 0; i < n; i++)
            {
                bool exists;
                try { exists = r.DoesBarExistAtPosition(i); }
                catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.AllBarPoints] {ex}"); exists = true; }
                if (!exists) continue;
                foreach (var p in BarPoints(r, i)) yield return p;
            }
        }

        // =====================================================================
        // DIM ĐOẠN THÉP LÒI RA / THỤT VÀO SO VỚI MÉP BÊ TÔNG (chỉ cây đang hiện, không dim bê tông)
        // =====================================================================
        private const double EndDimOffsetPaperMm = 5.0;   // hàng dim cách cây hiện ngoài cùng
        private const double EndToleranceMm = 1.0;
        private const double EndDimClearPaperMm = 3.0;    // hàng dim cách cây hiện / đường gióng tối thiểu
        private const double EndDimStepPaperMm = 3.0;     // bước lùi khi tìm chỗ trống cho hàng dim
        private const double MarkerLineLengthMm = 1.0;    // detail line phụ ở đầu móc

        private sealed class EndEntry
        {
            public ShownBar Bar = null!;
            public double Coord;          // tọa độ đầu thanh theo trục chiều dài (signed theo phía)
            public Reference Ref = null!;
            public double PerpPaper;      // vị trí ngang của cây trên trục vuông góc dim (để đặt hàng dim)
            public string Note = string.Empty;
            public ElementId? MarkerId;   // detail line phụ (xóa nếu dim lỗi)
        }

        /// <summary>
        /// Mỗi đầu (trái/phải của thép dọc, trên/dưới của thép ngang): gom các đầu thanh lòi ra hoặc thụt vào hơn cover
        /// thành 1 chuỗi dim tham chiếu mặt đầu bê tông. Đầu thụt vào đúng cover thì bỏ qua.
        /// </summary>
        internal static int CreateEndDims(Document doc, ViewSection view, Element host, PlankGeometryModel model,
            List<ShownBar> shown, DimensionType? dimType, double coverMm, PlankDrawingSettings? settings, List<string> details)
        {
            int created = 0;
            XYZ origin = model.Origin;
            XYZ dirL = model.LengthDirection.Normalize();
            XYZ dirW = model.WidthDirection.Normalize();
            XYZ right = view.RightDirection.Normalize();
            XYZ up = view.UpDirection.Normalize();
            XYZ viewDir = view.ViewDirection.Normalize();
            double scale = Math.Max(1, view.Scale);
            double tol = EndToleranceMm * MmToFeet;

            // Vật cản cho hàng dim: các cây đang hiện + đường gióng MRA (nếu có chọn line style).
            // horiz: đoạn nằm ngang trên giấy (U, R1, R2); vert: đoạn đứng (R, U1, U2).
            var horiz = new List<(double Lat, double A, double B)>();
            var vert = new List<(double Lat, double A, double B)>();
            bool extLines = !string.IsNullOrEmpty(settings?.PlanExtLineStyleName);
            foreach (var sb in shown)
            {
                var bp = BarPoints(sb.Rebar, sb.Index);
                XYZ? bd = MainBarDirection(sb.Rebar, sb.Index);
                if (bp.Count == 0 || bd == null) continue;
                var rs = bp.Select(p => (p - origin).DotProduct(right)).ToList();
                var us = bp.Select(p => (p - origin).DotProduct(up)).ToList();
                bool hasMra = extLines && !sb.IsLink && sb.Rebar.NumberOfBarPositions > 1;
                if (Math.Abs(bd.DotProduct(right)) >= Math.Abs(bd.DotProduct(up)))
                {
                    horiz.Add((us.Average(), rs.Min(), rs.Max()));
                    if (hasMra) horiz.Add((us.Average(), rs.Max(), double.MaxValue));   // gióng sang phải tới đường MRA
                }
                else
                {
                    vert.Add((rs.Average(), us.Min(), us.Max()));
                    if (hasMra) vert.Add((rs.Average(), double.MinValue, us.Min()));    // gióng xuống tới đường MRA
                }
            }

            var hostFaces = CollectHostAxisFaces(host, view, dirL, dirW, origin, details);

            // key: (trục chiều dài 0=dirL/1=dirW, phía -1/+1, phía đặt hàng dim theo phương ngang view -1/+1)
            var groups = new Dictionary<(int, int, int), List<EndEntry>>();
            var concreteRef = new Dictionary<(int, int, int), (Reference Ref, double Coord)>();

            // Thép lớp trên thường thụt vào bằng cover -> không dim (user yêu cầu)
            foreach (var sb in shown.Where(s => !s.IsLink && !s.Item.Layer.StartsWith("T", StringComparison.OrdinalIgnoreCase)))
            {
                XYZ lenAxis = sb.Axis.IsAlmostEqualTo(dirW) ? dirL : dirW;
                XYZ latAxis = sb.Axis;
                int axisKey = lenAxis.IsAlmostEqualTo(dirL) ? 0 : 1;
                IList<Curve> curves;
                try
                {
                    curves = sb.Rebar.GetTransformedCenterlineCurves(false, false, true, MultiplanarOption.IncludeOnlyPlanarCurves, sb.Index);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.CreateEndDims] Rebar {sb.Rebar.Id}: {ex}");
                    details.Add($"   └─ [Lỗi] Dim mặt bằng: không đọc được hình học Rebar {sb.Rebar.Id} thanh số {sb.Index}: {ex.Message}");
                    continue;
                }
                if (curves == null || curves.Count == 0) continue;

                double diam = 0;
                try { diam = (doc.GetElement(sb.Rebar.GetTypeId()) as RebarBarType)?.BarModelDiameter ?? 0; }
                catch (Exception ex) { Debug.WriteLine($"[PlankPlanViewService.BarModelDiameter] {ex}"); }

                var pts = curves.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
                double lat = pts.Average(p => (p - origin).DotProduct(latAxis));
                // hàng dim: thép dọc (dài theo L) đặt phía trên cây; thép đứng (dài theo W) đặt phía TRONG plank
                // (thanh nửa phải -> dim bên trái thanh, thanh nửa trái -> dim bên phải), chữ tag thanh đơn ra phía ngoài
                int perpSign = axisKey == 0 ? 1 : (pts.Average(p => (p - origin).DotProduct(right)) >= 0 ? -1 : 1);
                XYZ perp = axisKey == 0 ? up : right * perpSign;
                double perpPaper = pts.Average(p => (p - origin).DotProduct(perp));
                XYZ freeStart = curves.First().GetEndPoint(0);
                XYZ freeEnd = curves.Last().GetEndPoint(1);

                foreach (int side in new[] { -1, 1 })
                {
                    XYZ sideAxis = lenAxis * side;
                    var key = (axisKey, side, perpSign);
                    string endName = axisKey == 0 ? (view.RightDirection.DotProduct(sideAxis) > 0 ? "phải" : "trái")
                                                  : (view.UpDirection.DotProduct(sideAxis) > 0 ? "trên" : "dưới");
                    string label = $"{sb.Item.Layer} Rebar {sb.Rebar.Id} đầu {endName}";

                    // Mép bê tông phía này
                    var face = hostFaces.Where(f => f.Normal.DotProduct(sideAxis) > 0.995)
                                        .OrderByDescending(f => f.Coord * side).FirstOrDefault();
                    if (face.Ref == null)
                    {
                        details.Add($"   └─ [Cảnh báo] Dim mặt bằng: {label} - không tìm thấy mặt đầu bê tông vuông góc phương thanh (plank xiên?) -> bỏ qua.");
                        continue;
                    }
                    double concreteS = face.Coord * side;

                    // Đầu thanh: điểm xa nhất theo phía này
                    XYZ extreme = pts.OrderByDescending(p => (p - origin).DotProduct(sideAxis)).First();
                    double endS = (extreme - origin).DotProduct(sideAxis);
                    bool isFreeEnd = extreme.IsAlmostEqualTo(freeStart, 1e-4) || extreme.IsAlmostEqualTo(freeEnd, 1e-4);
                    var endCurve = curves.FirstOrDefault(c => c.GetEndPoint(0).IsAlmostEqualTo(extreme, 1e-4) || c.GetEndPoint(1).IsAlmostEqualTo(extreme, 1e-4));
                    bool straightEnd = isFreeEnd && endCurve is Line ln && Math.Abs(ln.Direction.DotProduct(lenAxis)) > 0.995;
                    double outerS = straightEnd ? endS : endS + diam / 2.0;

                    double proj = outerS - concreteS;   // > 0: lòi ra
                    double inset = -proj;
                    string kind;
                    if (proj > tol) kind = $"lòi ra {proj * FeetToMm:F0}mm";
                    else if (inset > coverMm * MmToFeet + tol) kind = $"thụt vào {inset * FeetToMm:F0}mm (> cover {coverMm:F0})";
                    else continue; // thụt vào đúng cover: không dim

                    // Đầu thẳng: bắt vào mặt đầu thanh. Đầu có móc (mép ngoài là mặt cong) hoặc không lấy được reference:
                    // vẽ 1 detail line nhỏ (dài = đường kính, vuông góc thanh) tại mép ngoài đầu thanh rồi dim vào line đó.
                    Reference? barRef = straightEnd ? FindBarEndReference(sb.Rebar, view, origin, sideAxis, latAxis, lat, endS, diam) : null;
                    string refNote = string.Empty;
                    ElementId? markerId = null;
                    if (barRef == null)
                    {
                        barRef = CreateMarkerLine(doc, view, origin, sideAxis, latAxis, lat, outerS, diam, out string markerInfo, out markerId);
                        if (barRef == null)
                        {
                            details.Add($"   └─ [Cảnh báo] Dim mặt bằng: {label} {kind} - không tạo được line phụ: {markerInfo} -> bỏ qua.");
                            continue;
                        }
                        refNote = straightEnd ? $" [line phụ {markerInfo}]" : $" [đầu móc, line phụ {markerInfo}]";
                    }

                    if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<EndEntry>();
                    list.Add(new EndEntry { Bar = sb, Coord = outerS, Ref = barRef, PerpPaper = perpPaper, MarkerId = markerId, Note = $"{sb.Item.Layer} {kind}{refNote}" });
                    concreteRef[key] = (face.Ref, face.Coord);
                }
            }

            foreach (var kv in groups)
            {
                var (axisKey, side, perpSign) = kv.Key;
                XYZ lenAxis = axisKey == 0 ? dirL : dirW;
                XYZ perp = axisKey == 0 ? up : right * perpSign;
                var (cRef, cCoord) = concreteRef[kv.Key];

                // Bỏ đầu thanh trùng tọa độ (cùng 1 đoạn dim)
                var entries = new List<EndEntry>();
                foreach (var e in kv.Value.OrderBy(e => e.Coord))
                {
                    if (Math.Abs(e.Coord - cCoord * side) < tol) continue;
                    if (entries.Any(x => Math.Abs(x.Coord - e.Coord) < tol)) continue;
                    entries.Add(e);
                }
                if (entries.Count == 0) continue;

                var refs = new ReferenceArray();
                refs.Append(cRef);
                foreach (var e in entries) refs.Append(e.Ref);

                // Hàng dim: ưu tiên phía perp (trên / phía trong) như cũ; nếu vướng cây hiện hoặc đường gióng
                // (gần hơn EndDimClearPaperMm trong phạm vi dim) thì thử phía đối diện, rồi lùi xa dần.
                double paper = scale * MmToFeet;
                XYZ latUnit = axisKey == 0 ? up : right;          // trục vuông góc dim trên giấy
                double sgn = perp.DotProduct(latUnit) >= 0 ? 1.0 : -1.0;
                var lats = entries.Select(e => e.PerpPaper * sgn).ToList(); // PerpPaper đo theo perp -> đổi về latUnit
                double alongK = lenAxis.DotProduct(axisKey == 0 ? right : up);
                var spanVals = entries.Select(e => e.Coord * side * alongK).Append(cCoord * alongK).ToList();
                double spanA = spanVals.Min() - 1.0 * paper, spanB = spanVals.Max() + 1.0 * paper;
                var obstacles = axisKey == 0 ? horiz : vert;
                bool Clear(double lat) => !obstacles.Any(o => Math.Abs(o.Lat - lat) < EndDimClearPaperMm * paper && o.A < spanB && o.B > spanA);

                double off = EndDimOffsetPaperMm * paper;
                double first = sgn > 0 ? lats.Max() + off : lats.Min() - off;
                double second = sgn > 0 ? lats.Min() - off : lats.Max() + off;
                double rowLat = first;
                string placeNote = string.Empty;
                if (!Clear(first))
                {
                    var cands = new List<double> { second };
                    for (int k = 1; k <= 6; k++)
                    {
                        cands.Add(first + Math.Sign(first - lats.Average()) * k * EndDimStepPaperMm * paper);
                        cands.Add(second + Math.Sign(second - lats.Average()) * k * EndDimStepPaperMm * paper);
                    }
                    double? ok = cands.Cast<double?>().FirstOrDefault(c => Clear(c!.Value));
                    if (ok != null) { rowLat = ok.Value; placeNote = $" [né vật cản: dời {(rowLat - first) / paper:F0}mm giấy]"; }
                    else placeNote = " [không tìm được chỗ trống, giữ vị trí mặc định]";
                }
                XYZ p0 = origin + latUnit * rowLat;
                p0 -= viewDir * (p0 - view.Origin).DotProduct(viewDir); // đưa về mặt phẳng view
                double halfLen = Math.Max(model.LengthMm, model.WidthMm) * MmToFeet;
                var dimLine = Line.CreateBound(p0 - lenAxis * halfLen, p0 + lenAxis * halfLen);

                string what = string.Join(", ", entries.Select(e => e.Note));
                string sideName = axisKey == 0 ? (right.DotProduct(lenAxis * side) > 0 ? "phải" : "trái")
                                               : (up.DotProduct(lenAxis * side) > 0 ? "trên" : "dưới");
                string dirName = axisKey == 0 ? "thép dọc" : "thép ngang";
                if (PlankDrawingService.TryCreateDimensionSafe(doc, view, dimLine, refs, dimType, out _, out string reason))
                {
                    created++;
                    details.Add($"   └─ [Dim mặt bằng] {dirName} đầu {sideName}: {what}{placeNote}");
                }
                else
                {
                    details.Add($"   └─ [Lỗi] Dim mặt bằng {dirName} đầu {sideName} ({what}): {reason}");
                    entries.ForEach(e => DeleteMarker(doc, e, details)); // dim lỗi -> xóa line phụ
                }
                // line phụ của đầu thanh bị loại (trùng tọa độ) không dùng tới -> xóa
                foreach (var e in kv.Value.Where(x => !entries.Contains(x))) DeleteMarker(doc, e, details);
            }

            details.Add($"• Mặt bằng: đã tạo {created} chuỗi dim lòi ra / thụt vào.");
            return created;
        }

        private static void DeleteMarker(Document doc, EndEntry e, List<string> details)
        {
            if (e.MarkerId == null) return;
            try { doc.Delete(e.MarkerId); }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.DeleteMarker] {ex}");
                details.Add($"   └─ [Lỗi] Không xóa được line phụ {e.MarkerId}: {ex.Message}");
            }
            e.MarkerId = null;
        }

        /// <summary>Detail line nhỏ (dài bằng đường kính thanh, vuông góc phương thanh) tại mép ngoài đầu thanh, trả về reference để dim.</summary>
        private static Reference? CreateMarkerLine(Document doc, View view, XYZ origin, XYZ sideAxis, XYZ latAxis,
            double lat, double outerS, double diam, out string info, out ElementId? markerId)
        {
            info = string.Empty;
            markerId = null;
            try
            {
                XYZ viewDir = view.ViewDirection.Normalize();
                XYZ c = origin + sideAxis * outerS + latAxis * lat;
                c -= viewDir * (c - view.Origin).DotProduct(viewDir); // đưa về mặt phẳng view
                double half = MarkerLineLengthMm * MmToFeet / 2.0; // line phụ dài 1mm (user yêu cầu)
                var line = Line.CreateBound(c - latAxis * half, c + latAxis * half);
                var dc = doc.Create.NewDetailCurve(view, line);
                var r = dc?.GeometryCurve?.Reference;
                if (r == null)
                {
                    info = "NewDetailCurve không trả về reference";
                    return null;
                }
                markerId = dc!.Id;
                info = $"Detail Line {dc.Id}";
                return r;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.CreateMarkerLine] {ex}");
                info = ex.Message;
                return null;
            }
        }

        /// <summary>Các mặt phẳng của bê tông có pháp tuyến song song dirL hoặc dirW (mặt đầu / mặt bên), kèm reference đúng instance.</summary>
        private static List<(Reference Ref, XYZ Normal, double Coord)> CollectHostAxisFaces(Element host, View view, XYZ dirL, XYZ dirW, XYZ origin, List<string> details)
        {
            var result = new List<(Reference, XYZ, double)>();
            var optList = new[]
            {
                new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = true },
                new Options { ComputeReferences = true, IncludeNonVisibleObjects = true }
            };
            foreach (var opt in optList)
            {
                try
                {
                    var ge = host.get_Geometry(opt);
                    if (ge != null) TraverseHostFaces(host, ge, null, dirL, dirW, origin, result, details);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.CollectHostAxisFaces] {ex}");
                    details.Add($"   └─ [Lỗi] Dim mặt bằng: không đọc được hình học bê tông: {ex.Message}");
                }
                if (result.Count > 0) break;
            }
            return result;
        }

        private static void TraverseHostFaces(Element host, GeometryElement ge, GeometryInstance? parent, XYZ dirL, XYZ dirW, XYZ origin,
            List<(Reference, XYZ, double)> result, List<string> details)
        {
            foreach (var obj in ge)
            {
                if (obj is GeometryInstance gi)
                {
                    TraverseHostFaces(host, gi.GetInstanceGeometry(), gi, dirL, dirW, origin, result, details);
                    continue;
                }
                if (obj is not Solid solid || solid.Volume < 1e-6) continue;
                foreach (Face f in solid.Faces)
                {
                    if (f is not PlanarFace pf || f.Reference == null) continue;
                    XYZ n = pf.FaceNormal.Normalize();
                    XYZ? axis = Math.Abs(n.DotProduct(dirL)) > 0.995 ? dirL : Math.Abs(n.DotProduct(dirW)) > 0.995 ? dirW : null;
                    if (axis == null) continue;

                    Reference r = f.Reference;
                    if (parent != null)
                    {
                        try
                        {
                            string symStable = f.Reference.ConvertToStableRepresentation(host.Document);
                            r = Reference.ParseFromStableRepresentation(host.Document, $"{host.UniqueId}:0:INSTANCE:{symStable}");
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[PlankPlanViewService.TraverseHostFaces] {ex}");
                            details.Add($"   └─ [Lỗi] Dim mặt bằng: không chuyển được reference mặt bê tông: {ex.Message}");
                            continue;
                        }
                    }
                    result.Add((r, n, (pf.Origin - origin).DotProduct(axis)));
                }
            }
        }

        /// <summary>
        /// Reference đầu thanh thẳng: ưu tiên mặt đầu (solid, pháp tuyến theo phương thanh), sau đó điểm cuối đường tim.
        /// Chỉ nhận hình học nằm đúng cây đang hiện (lệch ngang < đường kính).
        /// </summary>
        private static Reference? FindBarEndReference(Rebar r, View view, XYZ origin, XYZ sideAxis, XYZ latAxis, double lat, double endS, double diam)
        {
            double latTol = Math.Max(diam, 10 * MmToFeet);
            double endTol = 2.0 * MmToFeet;
            Reference? faceRef = null, pointRef = null;

            void Visit(GeometryElement ge)
            {
                foreach (var obj in ge)
                {
                    if (obj is GeometryInstance gi) { Visit(gi.GetInstanceGeometry()); continue; }
                    if (obj is Solid solid && solid.Volume > 1e-9 && faceRef == null)
                    {
                        foreach (Face f in solid.Faces)
                        {
                            if (f is not PlanarFace pf || f.Reference == null) continue;
                            if (pf.FaceNormal.Normalize().DotProduct(sideAxis) < 0.995) continue;
                            XYZ c = f.Evaluate(new UV(0.5, 0.5));
                            if (Math.Abs((c - origin).DotProduct(latAxis) - lat) > latTol) continue;
                            if (Math.Abs((pf.Origin - origin).DotProduct(sideAxis) - endS) > endTol) continue;
                            faceRef = f.Reference;
                            break;
                        }
                    }
                    else if (obj is Line ln && pointRef == null)
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            XYZ p = ln.GetEndPoint(i);
                            if (Math.Abs((p - origin).DotProduct(latAxis) - lat) > latTol) continue;
                            if (Math.Abs((p - origin).DotProduct(sideAxis) - endS) > endTol) continue;
                            var pr = ln.GetEndPointReference(i);
                            if (pr != null) { pointRef = pr; break; }
                        }
                    }
                }
            }

            foreach (bool nonVisible in new[] { false, true })
            {
                try
                {
                    var ge = r.get_Geometry(new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = nonVisible });
                    if (ge != null) Visit(ge);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankPlanViewService.FindBarEndReference] Rebar {r.Id}: {ex}");
                }
                if (faceRef != null) return faceRef;
            }
            return pointRef;
        }

        /// <summary>Ẩn mọi cây trừ cây index. Trả về số cây đã ẩn.</summary>
        private static int ShowSingleBar(View view, BarSet set, int index, List<string> details)
        {
            var r = set.Rebar;
            int n = r.NumberOfBarPositions;
            if (n <= 1) return 0;
            try
            {
                if (!r.CanApplyPresentationMode(view))
                {
                    details.Add($"   └─ [Cảnh báo] Mặt bằng: Rebar {r.Id} không áp dụng được chế độ hiển thị trong view này -> giữ nguyên.");
                    return 0;
                }
                int hidden = 0;
                for (int i = 0; i < n; i++)
                {
                    bool hide = i != index;
                    r.SetBarHiddenStatus(view, i, hide);
                    if (hide) hidden++;
                }
                return hidden;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankPlanViewService.ShowSingleBar] Rebar {r.Id}: {ex}");
                details.Add($"   └─ [Lỗi] Mặt bằng: không ẩn được thanh của Rebar {r.Id}: {ex.Message}");
                return 0;
            }
        }
    }
}
