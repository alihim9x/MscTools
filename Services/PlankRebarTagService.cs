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
    /// Tự động gắn Rebar Tag trên mặt cắt Precast Plank, chống chồng lấn.
    ///
    /// Quy tắc (đã thống nhất với User):
    /// - Thép chấm (vuông góc mặt cắt): dùng Dot Tag type.
    ///   + Lớp dưới: tag phía dưới đáy bê tông, chữ cách mép 3mm giấy, leader thẳng về tâm chấm.
    ///     Hàng so le: Tag All hoặc Tag by Cycle (chu kỳ đầu + chu kỳ kế cuối + phần lẻ cuối).
    ///     Hàng không so le: chỉ chấm đầu và chấm cuối. Chữ chồng nhau -> xếp so le 2 hàng (cách H + 1.5mm).
    ///   + Lớp trên: chỉ chấm đầu + chấm cuối, chữ cách mặt trên 1.5mm, tự dịch ngang né nhánh link, leader xiên.
    /// - Thép thanh (song song mặt cắt): dùng Bar Tag type, leader gãy (ngang rồi đâm xuống/xiên).
    ///   + Đầu thẳng thò ra: chữ phía trên đoạn thò. Đầu móc thò ra: chữ bên hông, leader ngang vào nhánh móc.
    ///   + 2 đầu cùng thò: ưu tiên đầu thẳng; cùng thẳng -> đoạn thò dài hơn (bằng nhau -> phải); cùng móc -> trái.
    ///   + Thanh lớp dưới nằm trong bê tông: chữ dưới đáy (khe trống tầng 1, hoặc tầng mới bên dưới).
    ///   + Thanh lớp trên & Link: hàng tag phía trên tất cả các hàng dim (cách H + 1mm).
    /// - Leader được cắt đường dim nhưng không cắt chữ số dim / chữ tag khác.
    /// </summary>
    public static class PlankRebarTagService
    {
        private const double FeetToMm = 304.8;
        private const double DotEdgeGapMm = 1.5; // khoảng cách (giấy) từ mép bê tông tới chữ tag thép chấm
        private const double DotRowGapMm = 1.5;  // khe (giấy) giữa 2 hàng tag thép chấm so le

        // ------------------------------------------------------------------
        // Kiểu dữ liệu hình học 2D trong hệ toạ độ View (x = RightDirection, y = UpDirection)
        // ------------------------------------------------------------------
        private readonly struct Rect2
        {
            public readonly double MinX, MinY, MaxX, MaxY;
            public Rect2(double minX, double minY, double maxX, double maxY)
            {
                MinX = Math.Min(minX, maxX); MaxX = Math.Max(minX, maxX);
                MinY = Math.Min(minY, maxY); MaxY = Math.Max(minY, maxY);
            }
            public static Rect2 FromCenter(double cx, double cy, double w, double h)
                => new Rect2(cx - w / 2.0, cy - h / 2.0, cx + w / 2.0, cy + h / 2.0);
            public Rect2 Inflate(double d) => new Rect2(MinX - d, MinY - d, MaxX + d, MaxY + d);
            public bool Intersects(Rect2 o) => MinX < o.MaxX && MaxX > o.MinX && MinY < o.MaxY && MaxY > o.MinY;
        }

        private readonly struct Seg2
        {
            public readonly double X1, Y1, X2, Y2;
            public Seg2(double x1, double y1, double x2, double y2) { X1 = x1; Y1 = y1; X2 = x2; Y2 = y2; }
            public double Dx => X2 - X1;
            public double Dy => Y2 - Y1;
            public double Length => Math.Sqrt(Dx * Dx + Dy * Dy);
            public bool IsVertical => Math.Abs(Dy) > 3.0 * Math.Abs(Dx) && Math.Abs(Dy) > 1e-6;
            public bool IsHorizontal => Math.Abs(Dx) > 3.0 * Math.Abs(Dy) && Math.Abs(Dx) > 1e-6;
            public double YAtX(double x)
            {
                if (Math.Abs(Dx) < 1e-9) return (Y1 + Y2) / 2.0;
                double t = (x - X1) / Dx;
                return Y1 + t * Dy;
            }
        }

        private sealed class ViewFrame
        {
            public XYZ O = XYZ.Zero;
            public XYZ R = XYZ.BasisX;
            public XYZ U = XYZ.BasisZ;
            public XYZ V = XYZ.BasisY;
            public int Scale = 25;
            public double P(double paperMm) => paperMm * Scale / FeetToMm;
            public (double X, double Y) To2D(XYZ p) { var d = p - O; return (d.DotProduct(R), d.DotProduct(U)); }
            public XYZ To3D(double x, double y) => O + R * x + U * y;
        }

        private sealed class PlannedTag
        {
            public IndependentTag Tag = null!;
            public Reference TaggedRef = null!;
            public string Label = string.Empty;
            public string TypeName = string.Empty;
            public bool IsDot;
            public double W, H;         // kích thước khung chữ (feet model trong view)
            public double OffX, OffY;    // tâm khung chữ - vị trí TagHead
            public double CenterX, CenterY;
            public double AnchorX, AnchorY;
            public bool UseElbow;
            public double ElbowX, ElbowY;
            public bool Placed;
            public Rect2 TextRect => Rect2.FromCenter(CenterX, CenterY, W, H);
        }

        private sealed class DotInfo
        {
            public double X, Y;
            public int BarIndex = -1;
            public PlankRebarConfigItem Item = null!;
            public Rebar Rebar = null!;
        }

        private sealed class Context
        {
            public Document Doc = null!;
            public View View = null!;
            public ViewFrame F = new ViewFrame();
            public double HalfSpanX;
            public double HalfH;
            public List<Rect2> DimTexts = new();
            public List<Rect2> LinkLegs = new();
            public List<Rect2> PlacedTexts = new();
            public double MaxAnnotationTopY = double.MinValue;
            public List<double> BottomTierCenters = new(); // tâm các tầng tag dưới đáy (giảm dần)
            public double BottomTierH;
            public List<string> Details = null!;
            public string ViewLabel = string.Empty;
            public int Warnings;
            public List<(double X, double Y)> DotPoints = new(); // tâm mọi thép chấm trong view (để leader thép thanh né)
            public HashSet<long> FailedRebars = new();          // rebar đã thử mọi reference đều lỗi -> không thử lại
            // Vùng nhìn sâu của mặt cắt: depth = (P - CutOrigin)·Back, thấy được khi 0 <= depth <= FarDepth
            public XYZ CutOrigin = XYZ.Zero;
            public XYZ Back = XYZ.BasisY;
            public double FarDepth = double.MaxValue;
            public Dictionary<long, Dictionary<int, Reference>> SubRefMaps = new(); // cây -> reference subelement
        }

        // ==================================================================
        // ENTRY POINT
        // ==================================================================
        public static int TagSectionView(
            Document doc,
            ViewSection view,
            PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems,
            IList<Rebar> hostRebars,
            PlankDrawingSettings? settings,
            List<string> details,
            string viewLabel)
        {
            int created = 0;
            var ctx = new Context { Doc = doc, View = view, Details = details, ViewLabel = viewLabel };

            try
            {
                var dotSym = ResolveTagSymbol(doc, settings?.DotTagTypeName);
                var barSym = ResolveTagSymbol(doc, settings?.BarTagTypeName);
                var linkSym = ResolveTagSymbol(doc, settings?.LinkTagTypeName) ?? barSym;
                if (dotSym == null || barSym == null)
                {
                    details.Add($"   └─ [Cảnh báo] {viewLabel}: Dự án chưa có Rebar Tag family (hoặc chưa chọn Tag type) - bỏ qua gắn tag.");
                    return 0;
                }

                ctx.F = new ViewFrame
                {
                    O = model.Origin,
                    R = view.RightDirection.Normalize(),
                    U = view.UpDirection.Normalize(),
                    V = view.ViewDirection.Normalize(),
                    Scale = Math.Max(1, view.Scale)
                };
                double halfL = model.LengthMm / FeetToMm / 2.0;
                double halfW = model.WidthMm / FeetToMm / 2.0;
                ctx.HalfSpanX = Math.Abs(model.LengthDirection.Normalize().DotProduct(ctx.F.R)) > 0.7 ? halfL : halfW;
                ctx.HalfH = model.HeightMm / FeetToMm / 2.0;
                InitViewDepth(ctx, view);

                string dotMode = settings?.DotTagMode ?? "Cycle";

                // 1. Gom thông tin rebar theo từng dòng cấu hình
                var itemRebars = new List<(PlankRebarConfigItem Item, List<Rebar> Rebars)>();
                foreach (var item in rebarItems)
                {
                    var list = ResolveItemRebars(item, hostRebars);
                    if (list.Count == 0)
                    {
                        details.Add($"   └─ [Cảnh báo] {viewLabel}: Không tìm thấy Rebar của dòng {item.Layer} ({item.RebarTypeName}) để gắn tag.");
                        ctx.Warnings++;
                        continue;
                    }
                    itemRebars.Add((item, list));
                }

                // 2. Thu thập vật cản: chữ dim, nhánh link, đỉnh annotation
                doc.Regenerate();
                CollectDimensionObstacles(ctx);
                foreach (var (item, rebars) in itemRebars.Where(x => IsLink(x.Item)))
                {
                    foreach (var r in rebars) CollectLinkLegObstacles(ctx, r);
                }
                foreach (var (_, rebars) in itemRebars)
                {
                    foreach (var r in rebars)
                    {
                        foreach (var s in GetProjectedSegments(ctx, r, -1))
                        {
                            ctx.MaxAnnotationTopY = Math.Max(ctx.MaxAnnotationTopY, Math.Max(s.Y1, s.Y2));
                        }
                    }
                }
                ctx.MaxAnnotationTopY = Math.Max(ctx.MaxAnnotationTopY, ctx.HalfH);

                // 3. Phân loại: thép chấm / thép thanh / link
                var dotRows = new Dictionary<string, List<DotInfo>>(StringComparer.OrdinalIgnoreCase);
                var barItems = new List<(PlankRebarConfigItem Item, Rebar Rebar, int Index)>();
                var linkItems = new List<(PlankRebarConfigItem Item, Rebar Rebar, int Index)>();

                foreach (var (item, rebars) in itemRebars)
                {
                    if (IsLink(item))
                    {
                        var visLink = PickVisibleBar(ctx, rebars);
                        if (visLink == null)
                        {
                            details.Add($"   └─ [Tag] {viewLabel}: {item.Layer} (link) không có thanh nào hiện trong view (ngoài vùng nhìn sâu) -> không tag.");
                            continue;
                        }
                        linkItems.Add((item, visLink.Value.Rebar, visLink.Value.Index));
                        details.Add($"   └─ [Tag] {viewLabel}: {item.Layer} (link) -> Rebar {visLink.Value.Rebar.Id}, thanh số {visLink.Value.Index} (bộ rải có thanh gần mặt cắt nhất cách {visLink.Value.Depth * FeetToMm:F0}mm).");
                        continue;
                    }

                    var rebar = rebars[0];
                    bool isDot = IsPerpendicularToView(ctx, rebar);
                    if (isDot)
                    {
                        if (!dotRows.TryGetValue(item.Layer, out var row))
                        {
                            row = new List<DotInfo>();
                            dotRows[item.Layer] = row;
                        }
                        foreach (var r in rebars)
                        {
                            foreach (var (x, y, bi) in GetDotPositions(ctx, r))
                            {
                                row.Add(new DotInfo { X = x, Y = y, BarIndex = bi, Item = item, Rebar = r });
                                ctx.DotPoints.Add((x, y));
                            }
                        }
                    }
                    else
                    {
                        // Tag thép thanh vào thanh hiện trong view, gần mặt cắt nhất (thanh ẩn -> Revit ẩn luôn tag)
                        var vis = PickVisibleBar(ctx, rebars);
                        if (vis == null)
                        {
                            details.Add($"   └─ [Tag] {viewLabel}: {item.Layer} (thanh) không có thanh nào hiện trong view (ngoài vùng nhìn sâu) -> không tag.");
                            continue;
                        }
                        barItems.Add((item, vis.Value.Rebar, vis.Value.Index));
                        details.Add($"   └─ [Tag] {viewLabel}: {item.Layer} (thanh) -> Rebar {vis.Value.Rebar.Id}, thanh số {vis.Value.Index} (bộ rải có thanh gần mặt cắt nhất cách {vis.Value.Depth * FeetToMm:F0}mm).");
                    }
                }

                // 4. Lên kế hoạch & tạo tag (chưa leader) để đo kích thước chữ
                var dotPlans = new List<(string Layer, bool IsTop, List<(DotInfo Dot, PlannedTag Plan)> Tags)>();
                foreach (var kv in dotRows)
                {
                    var dots = DedupeDots(kv.Value);
                    if (dots.Count == 0) continue;
                    bool isTop = kv.Key.StartsWith("T", StringComparison.OrdinalIgnoreCase);
                    var keys = GetDotTagKeys(ctx, dotSym, dots);
                    var picked = SelectDotsToTag(dots, keys, isTop, dotMode, out string seqDesc);
                    details.Add($"   └─ [Tag] {viewLabel}: {kv.Key} {seqDesc} -> tag {picked.Count}/{dots.Count} chấm.");
                    var plans = new List<(DotInfo, PlannedTag)>();
                    foreach (var d in picked)
                    {
                        var p = CreateUnplacedTag(ctx, dotSym, d.Rebar, d.BarIndex);
                        if (p == null) continue;
                        p.AnchorX = d.X; p.AnchorY = d.Y;
                        p.Label = $"{d.Item.Layer} (chấm)";
                        plans.Add((d, p));
                    }
                    dotPlans.Add((kv.Key, isTop, plans));
                }

                var barPlans = new List<(PlankRebarConfigItem Item, Rebar Rebar, int Index, PlannedTag Plan)>();
                foreach (var (item, rebar, index) in barItems)
                {
                    var p = CreateUnplacedTag(ctx, barSym, rebar, index, isDot: false);
                    if (p == null) continue;
                    p.Label = $"{item.Layer} (thanh)";
                    barPlans.Add((item, rebar, index, p));
                }

                var linkPlans = new List<(PlankRebarConfigItem Item, Rebar Rebar, int Index, PlannedTag Plan)>();
                foreach (var (item, rebar, index) in linkItems)
                {
                    var p = CreateUnplacedTag(ctx, linkSym!, rebar, index, isDot: false);
                    if (p == null) continue;
                    p.Label = $"{item.Layer} (link)";
                    linkPlans.Add((item, rebar, index, p));
                }

                doc.Regenerate();
                foreach (var p in dotPlans.SelectMany(x => x.Tags.Select(t => t.Plan))
                             .Concat(barPlans.Select(x => x.Plan))
                             .Concat(linkPlans.Select(x => x.Plan)))
                {
                    MeasureTag(ctx, p);
                }

                // 5. Bố trí theo thứ tự: chấm dưới -> chấm trên -> thanh dưới -> thanh trên -> link
                foreach (var row in dotPlans.Where(r => !r.IsTop).OrderBy(r => r.Tags.Count > 0 ? r.Tags.Min(t => t.Dot.Y) : 0))
                {
                    PlaceBottomDotRow(ctx, row.Tags.Select(t => t.Plan).ToList());
                }
                foreach (var row in dotPlans.Where(r => r.IsTop).OrderByDescending(r => r.Tags.Count > 0 ? r.Tags.Max(t => t.Dot.Y) : 0))
                {
                    PlaceTopDotRow(ctx, row.Tags.Select(t => t.Plan).ToList());
                }

                var topRowPlans = new List<(PlannedTag Plan, List<(double X, double Y)> AnchorCandidates)>();
                foreach (var (item, rebar, index, plan) in barPlans.OrderBy(b => b.Item.Layer.StartsWith("T", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
                {
                    bool isTopBar = item.Layer.StartsWith("T", StringComparison.OrdinalIgnoreCase);
                    var segs = GetProjectedSegments(ctx, rebar, 0); // thanh giữa của bộ (như trước)
                    if (segs.Count == 0) { ctx.Warnings++; continue; }

                    if (TryPlaceProjectingEnd(ctx, segs, plan)) continue;

                    if (isTopBar)
                    {
                        topRowPlans.Add((plan, TopBarAnchorCandidates(ctx, segs)));
                    }
                    else
                    {
                        PlaceBottomInsideBar(ctx, segs, plan);
                    }
                }

                foreach (var (item, rebar, index, plan) in linkPlans)
                {
                    topRowPlans.Add((plan, LinkAnchorCandidates(ctx, rebar)));
                }

                PlaceTopRow(ctx, topRowPlans);

                // 6. Áp vị trí & leader vào Revit
                foreach (var p in dotPlans.SelectMany(x => x.Tags.Select(t => t.Plan))
                             .Concat(barPlans.Select(x => x.Plan))
                             .Concat(linkPlans.Select(x => x.Plan)))
                {
                    if (!p.Placed)
                    {
                        details.Add($"   └─ [Tag] {viewLabel}: {p.Label} ({p.TypeName}) chưa được bố trí vị trí -> xoá tag tạm.");
                        try
                        {
                            doc.Delete(p.Tag.Id);
                        }
                        catch (Exception exDel)
                        {
                            Debug.WriteLine($"[PlankRebarTagService.DeleteUnplaced] {exDel}");
                            details.Add($"   └─ [Lỗi] {viewLabel}: Không xoá được tag tạm {p.Label}: {exDel.Message}");
                        }
                        continue;
                    }
                    if (ApplyPlacement(ctx, p))
                    {
                        created++;
                        if (!p.IsDot)
                        {
                            details.Add($"   └─ [Tag] {viewLabel}: {p.Label} ({p.TypeName}) -> chữ tại ({p.CenterX * FeetToMm:F0}, {p.CenterY * FeetToMm:F0}), leader tới ({p.AnchorX * FeetToMm:F0}, {p.AnchorY * FeetToMm:F0}) mm so với tâm cấu kiện.");
                        }
                    }
                }

                // Tóm tắt số tag theo loại để dễ đối chiếu
                details.Add($"   └─ [Tag] {viewLabel}: chấm {dotPlans.Sum(x => x.Tags.Count)}, thanh {barPlans.Count}, link {linkPlans.Count} (số dòng Links trong cấu hình: {linkItems.Count}).");

                details.Add($"• {viewLabel}: Đã gắn {created} Rebar Tag" + (ctx.Warnings > 0 ? $" ({ctx.Warnings} vị trí cần kiểm tra lại bằng tay)" : string.Empty));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankRebarTagService.TagSectionView] {ex}");
                details.Add($"   └─ [Lỗi] {viewLabel}: Gắn tag thất bại: {ex.Message}");
                details.Add($"[Exception Chi Tiết Tag]: {ex}");
            }

            return created;
        }

        // ==================================================================
        // CHỌN TAG TYPE
        // ==================================================================
        public static List<FamilySymbol> GetRebarTagSymbols(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .OfCategory(BuiltInCategory.OST_RebarTags)
                .Cast<FamilySymbol>()
                .OrderBy(s => s.FamilyName)
                .ThenBy(s => s.Name)
                .ToList();
        }

        public static string GetTagDisplayName(FamilySymbol s) => $"{s.FamilyName} : {s.Name}";

        internal static FamilySymbol? ResolveTagSymbol(Document doc, string? displayName)
        {
            var all = GetRebarTagSymbols(doc);
            if (all.Count == 0) return null;
            FamilySymbol? sym = null;
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                sym = all.FirstOrDefault(s => string.Equals(GetTagDisplayName(s), displayName, StringComparison.Ordinal));
            }
            sym ??= all[0];
            if (!sym.IsActive)
            {
                sym.Activate();
            }
            return sym;
        }

        // ==================================================================
        // DỮ LIỆU REBAR
        // ==================================================================
        internal static bool IsLink(PlankRebarConfigItem item)
            => !item.Layer.StartsWith("B", StringComparison.OrdinalIgnoreCase)
            && !item.Layer.StartsWith("T", StringComparison.OrdinalIgnoreCase);

        internal static List<Rebar> ResolveItemRebars(PlankRebarConfigItem item, IList<Rebar> hostRebars)
        {
            var result = new List<Rebar>();
            if (item.CreatedRebarIds != null)
            {
                foreach (var id in item.CreatedRebarIds)
                {
                    var r = hostRebars.FirstOrDefault(x => x.Id == id);
                    if (r != null && !result.Contains(r)) result.Add(r);
                }
            }
            if (result.Count == 0 && item.SourceRebarId != null && item.SourceRebarId != ElementId.InvalidElementId)
            {
                var r = hostRebars.FirstOrDefault(x => x.Id == item.SourceRebarId);
                if (r != null) result.Add(r);
            }
            return result;
        }

        /// <summary>Vùng nhìn sâu: ViewDirection hướng về người xem, nên phần thấy được nằm phía -ViewDirection, tới Far Clip Offset.</summary>
        private static void InitViewDepth(Context ctx, View view)
        {
            ctx.CutOrigin = view.Origin;
            ctx.Back = view.ViewDirection.Normalize().Negate();
            ctx.FarDepth = double.MaxValue;
            try
            {
                var clipMode = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
                var farParam = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                bool clipOn = clipMode == null || clipMode.AsInteger() != 0;
                if (clipOn && farParam != null && farParam.AsDouble() > 0) ctx.FarDepth = farParam.AsDouble();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[InitViewDepth] {ex}");
                ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Không đọc được Far Clip của view, coi như không giới hạn: {ex.Message}");
            }
        }

        /// <summary>Khoảng cách gần nhất từ mặt cắt tới phần thanh nằm trong vùng nhìn; null nếu thanh không hiện trong view.</summary>
        private static double? VisibleDepth(Context ctx, Rebar r, int index)
        {
            double tol = 1.0 / FeetToMm;
            double? best = null;
            foreach (var c in GetBarCurves3D(r, index))
            {
                var pts = c is Line ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate().ToList();
                for (int k = 0; k < pts.Count - 1; k++)
                {
                    double d1 = (pts[k] - ctx.CutOrigin).DotProduct(ctx.Back);
                    double d2 = (pts[k + 1] - ctx.CutOrigin).DotProduct(ctx.Back);
                    double lo = Math.Min(d1, d2), hi = Math.Max(d1, d2);
                    if (hi < -tol || lo > ctx.FarDepth + tol) continue;
                    double nearest = Math.Max(0.0, lo);
                    if (best == null || nearest < best.Value) best = nearest;
                }
            }
            return best;
        }

        private static List<int> VisibleBarIndices(Context ctx, Rebar r)
            => ExistingBarIndices(r).Where(i => VisibleDepth(ctx, r, i).HasValue).ToList();

        /// <summary>
        /// Chọn rebar (bộ rải) có thanh hiện trong view, ưu tiên bộ gần mặt cắt nhất; null nếu không có.
        /// Tag gắn vào thanh đầu tiên của bộ đó (thanh gần mặt cắt có thể bị Revit ẩn tag; thanh đầu đã kiểm chứng hiện tag).
        /// </summary>
        private static (Rebar Rebar, int Index, double Depth)? PickVisibleBar(Context ctx, IEnumerable<Rebar> rebars)
        {
            (Rebar, int, double)? best = null;
            double bestD = double.MaxValue;
            foreach (var r in rebars)
            {
                double? rd = null;
                foreach (int i in ExistingBarIndices(r))
                {
                    var d = VisibleDepth(ctx, r, i);
                    if (d.HasValue && (rd == null || d.Value < rd.Value)) rd = d.Value;
                }
                if (rd.HasValue && rd.Value < bestD - 1e-9)
                {
                    bestD = rd.Value;
                    best = (r, ExistingBarIndices(r).DefaultIfEmpty(0).First(), rd.Value);
                }
            }
            return best;
        }

        private static List<Seg2> GetProjectedSegmentsAt(Context ctx, Rebar r, IEnumerable<int> indices)
        {
            var result = new List<Seg2>();
            foreach (int i in indices)
            {
                foreach (var c in GetBarCurves3D(r, i))
                {
                    var pts = c is Line ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate().ToList();
                    for (int k = 0; k < pts.Count - 1; k++)
                    {
                        var a = ctx.F.To2D(pts[k]);
                        var b = ctx.F.To2D(pts[k + 1]);
                        result.Add(new Seg2(a.X, a.Y, b.X, b.Y));
                    }
                }
            }
            return result;
        }

        private static IEnumerable<int> ExistingBarIndices(Rebar r)
        {
            int n = Math.Max(1, r.NumberOfBarPositions);
            for (int i = 0; i < n; i++)
            {
                bool exists;
                try { exists = r.DoesBarExistAtPosition(i); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ExistingBarIndices] {ex}");
                    exists = true;
                }
                if (exists) yield return i;
            }
        }

        private static List<Curve> GetBarCurves3D(Rebar r, int index)
        {
            try
            {
                var curves = r.GetTransformedCenterlineCurves(false, false, true, MultiplanarOption.IncludeOnlyPlanarCurves, index);
                return curves?.ToList() ?? new List<Curve>();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GetBarCurves3D] Rebar {r.Id}: {ex}");
                return new List<Curve>();
            }
        }

        /// <summary>index = -1: lấy tất cả vị trí thanh; index >= 0: chỉ lấy 1 vị trí (vị trí giữa nếu out-of-range).</summary>
        private static List<Seg2> GetProjectedSegments(Context ctx, Rebar r, int index)
        {
            var result = new List<Seg2>();
            IEnumerable<int> indices;
            if (index < 0)
            {
                indices = ExistingBarIndices(r);
            }
            else
            {
                var existing = ExistingBarIndices(r).ToList();
                indices = existing.Count == 0 ? new[] { 0 } : new[] { existing[existing.Count / 2] };
            }

            foreach (int i in indices)
            {
                foreach (var c in GetBarCurves3D(r, i))
                {
                    var pts = c is Line ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate().ToList();
                    for (int k = 0; k < pts.Count - 1; k++)
                    {
                        var a = ctx.F.To2D(pts[k]);
                        var b = ctx.F.To2D(pts[k + 1]);
                        result.Add(new Seg2(a.X, a.Y, b.X, b.Y));
                    }
                }
            }
            return result;
        }

        private static bool IsPerpendicularToView(Context ctx, Rebar r)
        {
            var existing = ExistingBarIndices(r).ToList();
            int idx = existing.Count == 0 ? 0 : existing[0];
            var curves = GetBarCurves3D(r, idx);
            if (curves.Count == 0) return false;
            var main = curves.OrderByDescending(c => c.Length).First();
            XYZ d = (main.GetEndPoint(1) - main.GetEndPoint(0)).Normalize();
            return Math.Abs(d.DotProduct(ctx.F.V)) > 0.7;
        }

        private static List<(double X, double Y, int BarIndex)> GetDotPositions(Context ctx, Rebar r)
        {
            var result = new List<(double, double, int)>();
            foreach (int i in ExistingBarIndices(r))
            {
                var curves = GetBarCurves3D(r, i);
                if (curves.Count == 0) continue;
                var main = curves.OrderByDescending(c => c.Length).First();
                XYZ mid = (main.GetEndPoint(0) + main.GetEndPoint(1)) / 2.0;
                var (x, y) = ctx.F.To2D(mid);
                result.Add((x, y, i));
            }
            return result;
        }

        private static List<DotInfo> DedupeDots(List<DotInfo> dots)
        {
            var sorted = dots.OrderBy(d => d.X).ToList();
            var result = new List<DotInfo>();
            double tol = 1.0 / FeetToMm;
            foreach (var d in sorted)
            {
                if (result.Count == 0 || Math.Abs(d.X - result[result.Count - 1].X) > tol || Math.Abs(d.Y - result[result.Count - 1].Y) > tol)
                    result.Add(d);
            }
            return result;
        }

        /// <summary>Chọn chấm cần tag theo quy tắc Tag All / Tag by Cycle / chấm đầu-cuối.</summary>
        /// <summary>
        /// Khóa so sánh từng chấm = chữ thật của tag thép chấm (theo type tag đang chọn: Rebar Number, Diameter...).
        /// Mỗi bộ rebar tạo tạm 1 tag, đọc TagText rồi xoá. Không đọc được -> dùng dòng cấu hình làm khóa.
        /// </summary>
        private static List<string> GetDotTagKeys(Context ctx, FamilySymbol dotSym, List<DotInfo> dots)
        {
            var textByRebar = new Dictionary<long, string>();
            var probes = new List<(long RebarId, IndependentTag Tag)>();
            foreach (var d in dots)
            {
                long id = d.Rebar.Id.Value;
                if (textByRebar.ContainsKey(id) || probes.Any(p => p.RebarId == id)) continue;
                var p = CreateUnplacedTag(ctx, dotSym, d.Rebar, d.BarIndex);
                if (p != null) probes.Add((id, p.Tag));
            }

            if (probes.Count > 0)
            {
                try
                {
                    ctx.Doc.Regenerate();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[GetDotTagKeys.Regenerate] {ex}");
                }
                foreach (var (rebarId, tag) in probes)
                {
                    try
                    {
                        string text = tag.TagText ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(text)) textByRebar[rebarId] = text.Trim();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[GetDotTagKeys.TagText] Rebar {rebarId}: {ex}");
                    }
                    try
                    {
                        ctx.Doc.Delete(tag.Id);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[GetDotTagKeys.Delete] Rebar {rebarId}: {ex}");
                        ctx.Details.Add($"   └─ [Lỗi] {ctx.ViewLabel}: Không xoá được tag tạm {tag.Id}: {ex.Message}");
                    }
                }
            }

            var itemOrdinal = new Dictionary<PlankRebarConfigItem, int>();
            var keys = new List<string>();
            bool fallbackUsed = false;
            foreach (var d in dots)
            {
                if (textByRebar.TryGetValue(d.Rebar.Id.Value, out var t))
                {
                    keys.Add(t);
                }
                else
                {
                    if (!itemOrdinal.TryGetValue(d.Item, out int ord)) { ord = itemOrdinal.Count + 1; itemOrdinal[d.Item] = ord; }
                    keys.Add($"#dòng{ord}");
                    fallbackUsed = true;
                }
            }
            if (fallbackUsed)
            {
                ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Không đọc được chữ tag thép chấm của một số bộ thép -> so chu kỳ theo dòng cấu hình.");
            }
            return keys;
        }

        /// <param name="keys">Khóa so sánh từng chấm = chữ hiển thị trên tag thép chấm (Rebar Number hoặc Diameter...).</param>
        private static List<DotInfo> SelectDotsToTag(List<DotInfo> dots, List<string> keys, bool isTop, string mode, out string desc)
        {
            int n = dots.Count;
            string seqText = n <= 12
                ? string.Join("-", keys)
                : string.Join("-", keys.Take(6)) + "-…-" + string.Join("-", keys.Skip(n - 6));
            desc = $"dãy tag = {seqText}";
            if (n <= 2) return dots.ToList();

            bool staggered = keys.Distinct().Count() > 1;
            if (isTop || !staggered)
            {
                desc += isTop ? " (lớp trên -> chấm đầu + cuối)" : " (một loại -> chấm đầu + cuối)";
                return new List<DotInfo> { dots[0], dots[n - 1] };
            }

            if (string.Equals(mode, "All", StringComparison.OrdinalIgnoreCase))
            {
                desc += " (Tag All)";
                return dots.ToList();
            }

            // Tag by Cycle: dãy = [phần đầu không lặp] + [lõi lặp chu kỳ p >= 1] + [phần đuôi không lặp]
            // (VD: 138, 137, 137, ..., 137, 138 -> đầu = 138, lõi = 137 chu kỳ 1, đuôi = 138).
            // Chọn cách tách có phần đầu + đuôi ngắn nhất, rồi chu kỳ ngắn nhất; lõi phải có >= 2 chu kỳ đầy đủ.
            var seq = keys;
            int bestHead = -1, bestEnd = -1, bestP = 0, bestExtra = int.MaxValue;
            for (int p = 1; p <= n / 2; p++)
            {
                for (int h = 0; h + 2 * p <= n; h++)
                {
                    if (h >= bestExtra) break;
                    int e = h + p;
                    while (e < n && string.Equals(seq[e], seq[e - p], StringComparison.Ordinal)) e++;
                    if (e - h < 2 * p) continue;
                    int extra = h + (n - e);
                    if (extra < bestExtra)
                    {
                        bestExtra = extra; bestHead = h; bestEnd = e; bestP = p;
                    }
                }
            }

            var indices = new SortedSet<int>();
            if (bestP == 0)
            {
                // Không có lõi lặp: mỗi loại thanh chỉ tag chấm đầu và chấm cuối của loại đó
                foreach (var grp in Enumerable.Range(0, n).GroupBy(i => seq[i]))
                {
                    indices.Add(grp.Min());
                    indices.Add(grp.Max());
                }
                desc += " (không có chu kỳ -> chấm đầu + cuối mỗi loại)";
                return indices.Select(i => dots[i]).ToList();
            }
            desc += $" (chu kỳ {bestP}, đầu {bestHead}, đuôi {n - bestEnd})";

            for (int i = 0; i < bestHead; i++) indices.Add(i);            // phần đầu không lặp
            for (int i = bestEnd; i < n; i++) indices.Add(i);             // phần đuôi không lặp
            int coreLen = bestEnd - bestHead;
            int remainder = coreLen % bestP;
            for (int i = bestHead; i < bestHead + bestP; i++) indices.Add(i);   // chu kỳ đầu
            int lastStart = bestEnd - remainder - bestP;
            for (int i = lastStart; i < bestEnd; i++) indices.Add(i);     // chu kỳ kế cuối + phần lẻ cuối
            return indices.Select(i => dots[i]).ToList();
        }

        // ==================================================================
        // VẬT CẢN
        // ==================================================================
        private static void CollectDimensionObstacles(Context ctx)
        {
            var dims = new FilteredElementCollector(ctx.Doc, ctx.View.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .ToList();

            foreach (var d in dims)
            {
                try
                {
                    var bb = d.get_BoundingBox(ctx.View);
                    if (bb != null)
                    {
                        foreach (var c in BoxCorners(bb))
                        {
                            var p = ctx.F.To2D(c);
                            ctx.MaxAnnotationTopY = Math.Max(ctx.MaxAnnotationTopY, p.Y);
                        }
                    }

                    double textH = ctx.F.P(2.5);
                    var sizeParam = d.DimensionType?.get_Parameter(BuiltInParameter.TEXT_SIZE);
                    if (sizeParam != null && sizeParam.HasValue && sizeParam.AsDouble() > 1e-9)
                        textH = sizeParam.AsDouble() * ctx.F.Scale;

                    bool isVertical = false;
                    if (d.Curve is Line dl)
                    {
                        isVertical = Math.Abs(dl.Direction.Normalize().DotProduct(ctx.F.U)) > 0.7;
                    }

                    if (d.NumberOfSegments > 1)
                    {
                        foreach (DimensionSegment seg in d.Segments)
                        {
                            AddDimText(ctx, seg.TextPosition, seg.ValueString, textH, isVertical);
                        }
                    }
                    else
                    {
                        AddDimText(ctx, d.TextPosition, d.ValueString, textH, isVertical);

                        // Chữ dòng dưới số dim (vd "(TYP.)") cũng là vật cản
                        string below = d.Below ?? string.Empty;
                        if (!isVertical && below.Length > 0 && d.TextPosition != null)
                        {
                            var tp = ctx.F.To2D(d.TextPosition);
                            double w = below.Length * 0.75 * textH + 0.5 * textH;
                            ctx.DimTexts.Add(Rect2.FromCenter(tp.X, tp.Y - 1.4 * textH, w, 1.4 * textH));
                            ctx.MaxAnnotationTopY = Math.Max(ctx.MaxAnnotationTopY, tp.Y + 0.7 * textH);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CollectDimensionObstacles] Dim {d.Id}: {ex}");
                }
            }
        }

        private static void AddDimText(Context ctx, XYZ? pos, string? value, double textH, bool isVertical)
        {
            if (pos == null) return;
            var p = ctx.F.To2D(pos);
            int len = Math.Max(1, (value ?? string.Empty).Length);
            double w = len * 0.75 * textH + 0.5 * textH;
            double h = 1.4 * textH;
            ctx.DimTexts.Add(isVertical
                ? Rect2.FromCenter(p.X, p.Y, h, w)
                : Rect2.FromCenter(p.X, p.Y, w, h));
        }

        private static void CollectLinkLegObstacles(Context ctx, Rebar link)
        {
            double halfBar = 0.5 * GetBarDiameterFt(link);
            foreach (var s in GetProjectedSegments(ctx, link, -1))
            {
                if (!s.IsVertical) continue;
                double x = (s.X1 + s.X2) / 2.0;
                ctx.LinkLegs.Add(new Rect2(x - halfBar, Math.Min(s.Y1, s.Y2), x + halfBar, Math.Max(s.Y1, s.Y2)).Inflate(ctx.F.P(1.0)));
            }
        }

        private static double GetBarDiameterFt(Rebar r)
        {
            try
            {
                if (r.Document.GetElement(r.GetTypeId()) is RebarBarType bt)
                    return bt.BarModelDiameter;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GetBarDiameterFt] {ex}");
            }
            return 12.0 / FeetToMm;
        }

        private static IEnumerable<XYZ> BoxCorners(BoundingBoxXYZ bb)
        {
            var t = bb.Transform ?? Transform.Identity;
            for (int i = 0; i < 8; i++)
            {
                var local = new XYZ(
                    (i & 1) == 0 ? bb.Min.X : bb.Max.X,
                    (i & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                    (i & 4) == 0 ? bb.Min.Z : bb.Max.Z);
                yield return t.OfPoint(local);
            }
        }

        private static bool RectIsFree(Context ctx, Rect2 r, bool avoidLinkLegs)
        {
            var test = r.Inflate(ctx.F.P(0.5));
            if (ctx.PlacedTexts.Any(o => o.Intersects(test))) return false;
            if (ctx.DimTexts.Any(o => o.Intersects(test))) return false;
            if (avoidLinkLegs && ctx.LinkLegs.Any(o => o.Intersects(test))) return false;
            return true;
        }

        private static bool SegmentIsFree(Context ctx, double x1, double y1, double x2, double y2, bool avoidLinkLegs, Rect2? ownText = null)
        {
            IEnumerable<Rect2> obs = ctx.PlacedTexts.Concat(ctx.DimTexts);
            if (avoidLinkLegs) obs = obs.Concat(ctx.LinkLegs);
            foreach (var o in obs)
            {
                if (ownText.HasValue && SameRect(o, ownText.Value)) continue;
                if (SegmentIntersectsRect(x1, y1, x2, y2, o)) return false;
            }
            return true;
        }

        private static bool SameRect(Rect2 a, Rect2 b)
            => Math.Abs(a.MinX - b.MinX) < 1e-9 && Math.Abs(a.MaxX - b.MaxX) < 1e-9
            && Math.Abs(a.MinY - b.MinY) < 1e-9 && Math.Abs(a.MaxY - b.MaxY) < 1e-9;

        /// <summary>Liang–Barsky: đoạn thẳng có cắt hình chữ nhật không.</summary>
        private static bool SegmentIntersectsRect(double x1, double y1, double x2, double y2, Rect2 r)
        {
            double dx = x2 - x1, dy = y2 - y1;
            double t0 = 0, t1 = 1;
            double[] p = { -dx, dx, -dy, dy };
            double[] q = { x1 - r.MinX, r.MaxX - x1, y1 - r.MinY, r.MaxY - y1 };
            for (int i = 0; i < 4; i++)
            {
                if (Math.Abs(p[i]) < 1e-12)
                {
                    if (q[i] < 0) return false;
                }
                else
                {
                    double t = q[i] / p[i];
                    if (p[i] < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
                    else { if (t < t0) return false; if (t < t1) t1 = t; }
                }
            }
            return t1 - t0 > 1e-9;
        }

        // ==================================================================
        // TẠO TAG TẠM & ĐO KÍCH THƯỚC CHỮ
        // ==================================================================
        /// <summary>
        /// Tạo tag (chưa leader) bằng Reference SUBELEMENT của đúng cây thép trong bộ
        /// (đã kiểm chứng bằng RevitLookup: tag tay trên rebar dùng REFERENCE_TYPE_SUBELEMENT).
        ///   - Thép chấm: barIndex = cây của chấm đó.
        ///   - Thép thanh / link (barIndex = -1): cây đầu tiên còn tồn tại trong bộ (giống tag tay).
        /// Ánh xạ cây -> reference: Rebar.GetSubelements() -> Subelement.GetReference()
        /// -> Rebar.GetBarIndexFromReference(). Không có subelement thì mới thử new Reference(rebar).
        /// Rebar lỗi được ghi log 1 lần và bỏ qua các tag sau của nó.
        /// </summary>
        private static PlannedTag? CreateUnplacedTag(Context ctx, FamilySymbol sym, Rebar rebar, int barIndex = -1, bool? isDot = null)
        {
            long key = rebar.Id.Value;
            if (ctx.FailedRebars.Contains(key)) return null;

            var errors = new List<string>();
            var map = GetSubelementReferenceMap(ctx, rebar, errors);

            int targetIndex = barIndex;
            if (targetIndex < 0)
            {
                targetIndex = ExistingBarIndices(rebar).DefaultIfEmpty(0).First();
            }

            var candidates = new List<(string Source, Reference Ref)>();
            if (map.TryGetValue(targetIndex, out var exact))
            {
                candidates.Add(($"Subelement(bar {targetIndex})", exact));
            }
            else if (map.Count > 0)
            {
                // Không khớp đúng cây: lấy cây gần nhất theo chỉ số
                var nearest = map.OrderBy(kv => Math.Abs(kv.Key - targetIndex)).First();
                candidates.Add(($"Subelement(bar {nearest.Key}, thay cho bar {targetIndex})", nearest.Value));
            }
            else
            {
                candidates.Add(("ElementRef", new Reference(rebar)));
            }

            foreach (var (source, reference) in candidates)
            {
                try
                {
                    var tag = IndependentTag.Create(ctx.Doc, sym.Id, ctx.View.Id, reference, false, TagOrientation.Horizontal, ctx.F.O);
                    if (tag == null)
                    {
                        errors.Add($"{source}: IndependentTag.Create trả về null");
                        continue;
                    }
                    var tagged = tag.GetTaggedReferences();
                    var tRef = (tagged != null && tagged.Count > 0) ? tagged[0] : reference;
                    return new PlannedTag { Tag = tag, TaggedRef = tRef, TypeName = GetTagDisplayName(sym), IsDot = isDot ?? barIndex >= 0 };
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CreateUnplacedTag] Rebar {rebar.Id} via {source}: {ex}");
                    errors.Add($"{source}: {ex.Message}");
                }
            }

            ctx.FailedRebars.Add(key);
            string reasons = errors.Count > 0 ? string.Join(" | ", errors.Distinct().Take(6)) : "không có reference nào";
            ctx.Details.Add($"   └─ [Lỗi] {ctx.ViewLabel}: Không tạo được tag cho Rebar {rebar.Id}. Chi tiết: {reasons}");
            return null;
        }

        /// <summary>Bảng chỉ số cây -> Reference subelement của rebar (cache theo rebar).</summary>
        private static Dictionary<int, Reference> GetSubelementReferenceMap(Context ctx, Rebar rebar, List<string> errors)
        {
            long key = rebar.Id.Value;
            if (ctx.SubRefMaps.TryGetValue(key, out var cached)) return cached;

            var map = new Dictionary<int, Reference>();
            IList<Subelement>? subs = null;
            try
            {
                subs = rebar.GetSubelements();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GetSubelementReferenceMap.GetSubelements] Rebar {rebar.Id}: {ex}");
                errors.Add($"GetSubelements: {ex.Message}");
            }

            if (subs != null)
            {
                foreach (var s in subs)
                {
                    try
                    {
                        var r = s.GetReference();
                        if (r == null) continue;
                        int idx = rebar.GetBarIndexFromReference(r);
                        if (idx >= 0 && !map.ContainsKey(idx)) map[idx] = r;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[GetSubelementReferenceMap.Subelement] Rebar {rebar.Id}: {ex}");
                        errors.Add($"Subelement: {ex.Message}");
                    }
                }
            }

            ctx.SubRefMaps[key] = map;
            return map;
        }

        private static void MeasureTag(Context ctx, PlannedTag p)
        {
            var head = ctx.F.To2D(p.Tag.TagHeadPosition);
            BoundingBoxXYZ? bb = null;
            try
            {
                bb = p.Tag.get_BoundingBox(ctx.View);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MeasureTag] {ex}");
            }

            if (bb != null)
            {
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                foreach (var c in BoxCorners(bb))
                {
                    var q = ctx.F.To2D(c);
                    minX = Math.Min(minX, q.X); maxX = Math.Max(maxX, q.X);
                    minY = Math.Min(minY, q.Y); maxY = Math.Max(maxY, q.Y);
                }
                p.W = Math.Max(ctx.F.P(1.0), maxX - minX);
                p.H = Math.Max(ctx.F.P(1.0), maxY - minY);
                p.OffX = (minX + maxX) / 2.0 - head.X;
                p.OffY = (minY + maxY) / 2.0 - head.Y;
                return;
            }

            // Dự phòng: ước lượng theo số ký tự
            string text = string.Empty;
            try { text = p.Tag.TagText ?? string.Empty; }
            catch (Exception ex) { Debug.WriteLine($"[MeasureTag.TagText] {ex}"); }
            p.H = ctx.F.P(2.5);
            p.W = Math.Max(1, text.Length) * ctx.F.P(1.9);
            p.OffX = 0; p.OffY = 0;
        }

        // ==================================================================
        // BỐ TRÍ TAG THÉP CHẤM
        // ==================================================================
        private static void PlaceBottomDotRow(Context ctx, List<PlannedTag> tags)
        {
            if (tags.Count == 0) return;
            double rowH = tags.Max(t => t.H);
            double step = rowH + ctx.F.P(DotRowGapMm);
            double sameRowClear = ctx.F.P(1.0);

            // Tầng đầu tiên của hàng này: ngay dưới tầng thấp nhất đã dùng (hoặc cách đáy DotEdgeGapMm)
            double tier1 = ctx.BottomTierCenters.Count == 0
                ? -ctx.HalfH - ctx.F.P(DotEdgeGapMm) - rowH / 2.0
                : ctx.BottomTierCenters.Min() - step;
            double tier2 = tier1 - step;
            bool usedTier2 = false;

            var ordered = tags.OrderBy(t => t.AnchorX).ToList();
            int n = ordered.Count;
            Rect2 RectAt(PlannedTag t, double cy) => Rect2.FromCenter(t.AnchorX, cy, t.W, t.H);

            // Tag chấm luôn ưu tiên hàng 1 sát bê tông; chỉ bị buộc xuống hàng 2 khi đụng chữ tag khác.
            // Dim KHÔNG đẩy tag chấm (người dùng tự chỉnh chân dim nếu chồng lên tag).
            bool FreeOfTags(Rect2 r) => !ctx.PlacedTexts.Any(o => o.Intersects(r.Inflate(ctx.F.P(0.5))));
            var forced2 = ordered.Select(t => !FreeOfTags(RectAt(t, tier1))).ToArray();
            // Hai tag liền kề chạm nhau nếu đặt cùng hàng
            bool ClashNext(int i) => RectAt(ordered[i], tier1).Inflate(sameRowClear).Intersects(RectAt(ordered[i + 1], tier1));

            // Gom nhóm các tag liền kề chạm nhau; trong nhóm xen kẽ hàng 1/2, lấy tag bị buộc xuống hàng 2 làm mốc
            // (lan ra cả 2 phía) để hai đầu đối xứng, không phụ thuộc chẵn/lẻ tính từ trái.
            var row = new int[n];
            int start = 0;
            while (start < n)
            {
                int end = start;
                while (end < n - 1 && ClashNext(end)) end++;

                int pivot = -1;
                for (int i = start; i <= end; i++) { if (forced2[i]) { pivot = i; break; } }
                for (int i = start; i <= end; i++)
                {
                    row[i] = pivot >= 0
                        ? (Math.Abs(i - pivot) % 2 == 0 ? 2 : 1)
                        : ((i - start) % 2 == 0 ? 1 : 2);
                }
                for (int i = start; i <= end; i++)
                {
                    if (forced2[i] && row[i] == 1)
                    {
                        row[i] = 2;
                        ctx.Warnings++;
                        ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Tag {ordered[i].Label} không xen kẽ được hàng 1/2 (vật cản ở cả hai phía).");
                    }
                }
                start = end + 1;
            }

            for (int i = 0; i < n; i++)
            {
                var t = ordered[i];
                t.CenterX = t.AnchorX;
                t.CenterY = row[i] == 1 ? tier1 : tier2;
                if (row[i] == 2) usedTier2 = true;
                t.UseElbow = false;
                t.Placed = true;
            }

            // Kiểm tra chồng chữ còn sót (cùng hàng hoặc với vật cản)
            for (int i = 0; i < n; i++)
            {
                var r = ordered[i].TextRect;
                bool clash = !FreeOfTags(r);
                for (int j = i + 1; j < n && !clash; j++)
                {
                    if (row[j] == row[i] && r.Inflate(sameRowClear).Intersects(ordered[j].TextRect)) clash = true;
                }
                if (clash)
                {
                    ctx.Warnings++;
                    ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Tag {ordered[i].Label} vẫn còn chồng chữ (khoảng rải quá dày).");
                }
                else if (ctx.DimTexts.Any(o => o.Intersects(r.Inflate(ctx.F.P(0.5)))))
                {
                    ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Tag {ordered[i].Label} chồng lên chữ dim -> chỉnh chân dim thủ công.");
                }
            }

            foreach (var t in tags) ctx.PlacedTexts.Add(t.TextRect);
            ctx.BottomTierCenters.Add(tier1);
            if (usedTier2) ctx.BottomTierCenters.Add(tier2);
            ctx.BottomTierH = Math.Max(ctx.BottomTierH, rowH);
        }

        private static void PlaceTopDotRow(Context ctx, List<PlannedTag> tags)
        {
            if (tags.Count == 0) return;
            var ordered = tags.OrderBy(t => t.AnchorX).ToList();
            double stepX = ctx.F.P(1.0);
            int maxSteps = 60;

            for (int idx = 0; idx < ordered.Count; idx++)
            {
                var t = ordered[idx];
                double cy = ctx.HalfH + ctx.F.P(DotEdgeGapMm) + t.H / 2.0;
                // chấm đầu (trái) dịch ra ngoài về bên trái, chấm cuối dịch về bên phải
                double outward = (idx == 0 && ordered.Count > 1) ? -1.0 : (idx == ordered.Count - 1 ? 1.0 : (t.AnchorX < 0 ? -1.0 : 1.0));

                bool found = false;
                foreach (double sign in new[] { outward, -outward })
                {
                    for (int k = 0; k <= maxSteps && !found; k++)
                    {
                        if (sign != outward && k == 0) continue;
                        double cx = t.AnchorX + sign * k * stepX;
                        var rect = Rect2.FromCenter(cx, cy, t.W, t.H);
                        if (!RectIsFree(ctx, rect, true)) continue;
                        double lx = cx, ly = cy - t.H / 2.0;
                        if (!SegmentIsFree(ctx, lx, ly, t.AnchorX, t.AnchorY, false)) continue;
                        t.CenterX = cx; t.CenterY = cy;
                        found = true;
                    }
                    if (found) break;
                }

                if (!found)
                {
                    t.CenterX = t.AnchorX + outward * ctx.F.P(4.0);
                    t.CenterY = cy;
                    ctx.Warnings++;
                    ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Không tìm được khe trống né link cho tag {t.Label}.");
                }

                t.UseElbow = false;
                t.Placed = true;
                ctx.PlacedTexts.Add(t.TextRect);
            }
        }

        // ==================================================================
        // BỐ TRÍ TAG THÉP THANH
        // ==================================================================
        private sealed class EndInfo
        {
            public bool Projects;
            public bool Hooked;
            public double Sign;          // -1 trái, +1 phải (theo view)
            public double TipX, TipY;
            public double LegX, LegYMin, LegYMax;
            public double ProjLength;
            public Seg2 EndSeg;
        }

        private static List<EndInfo> AnalyzeEnds(Context ctx, List<Seg2> segs)
        {
            var result = new List<EndInfo>();
            if (segs.Count == 0) return result;
            double eps = 1.0 / FeetToMm;

            var first = segs[0];
            var last = segs[segs.Count - 1];
            var candidates = new[]
            {
                (Seg: first, TipX: first.X1, TipY: first.Y1),
                (Seg: last, TipX: last.X2, TipY: last.Y2)
            };

            foreach (var c in candidates)
            {
                var e = new EndInfo { EndSeg = c.Seg, TipX = c.TipX, TipY = c.TipY };
                e.Hooked = c.Seg.IsVertical;
                if (e.Hooked)
                {
                    e.LegX = (c.Seg.X1 + c.Seg.X2) / 2.0;
                    e.LegYMin = Math.Min(c.Seg.Y1, c.Seg.Y2);
                    e.LegYMax = Math.Max(c.Seg.Y1, c.Seg.Y2);
                    e.Sign = e.LegX < 0 ? -1.0 : 1.0;
                    e.Projects = Math.Abs(e.LegX) > ctx.HalfSpanX + eps;
                    e.ProjLength = Math.Abs(e.LegX) - ctx.HalfSpanX;
                }
                else
                {
                    e.Sign = e.TipX < 0 ? -1.0 : 1.0;
                    e.Projects = Math.Abs(e.TipX) > ctx.HalfSpanX + eps;
                    e.ProjLength = Math.Abs(e.TipX) - ctx.HalfSpanX;
                }
                result.Add(e);
            }

            // Thanh U 2 đầu cùng một phía (hiếm) -> giữ nguyên; trường hợp 2 đầu trùng phía chọn đầu xa hơn
            return result;
        }

        private static bool TryPlaceProjectingEnd(Context ctx, List<Seg2> segs, PlannedTag p)
        {
            var ends = AnalyzeEnds(ctx, segs).Where(e => e.Projects).ToList();
            if (ends.Count == 0) return false;

            EndInfo chosen;
            if (ends.Count == 1)
            {
                chosen = ends[0];
            }
            else
            {
                var straight = ends.Where(e => !e.Hooked).ToList();
                if (straight.Count == 1) chosen = straight[0];
                else if (straight.Count == 2)
                {
                    double diff = straight[0].ProjLength - straight[1].ProjLength;
                    chosen = Math.Abs(diff) * FeetToMm < 1.0
                        ? straight.OrderByDescending(e => e.Sign).First()
                        : straight.OrderByDescending(e => e.ProjLength).First();
                }
                else
                {
                    chosen = ends.OrderBy(e => e.Sign).First();
                }
            }

            double gap = ctx.F.P(3.0);
            double step = p.H + ctx.F.P(1.0);

            if (!chosen.Hooked)
            {
                // Đầu thẳng thò ra: chữ phía trên đoạn thò, leader gãy (ngang rồi đâm thẳng xuống)
                double edgeX = chosen.Sign * ctx.HalfSpanX;
                double ax = (edgeX + chosen.TipX) / 2.0;
                double ay = chosen.EndSeg.YAtX(ax);
                p.AnchorX = ax; p.AnchorY = ay;

                for (int k = 0; k < 10; k++)
                {
                    double cy = ay + gap + p.H / 2.0 + k * step;
                    foreach (double side in new[] { chosen.Sign, -chosen.Sign })
                    {
                        double cx = ax + side * (gap + p.W / 2.0);
                        var rect = Rect2.FromCenter(cx, cy, p.W, p.H);
                        if (!RectIsFree(ctx, rect, false)) continue;
                        if (!SegmentIsFree(ctx, ax, cy, ax, ay, false)) continue;
                        Commit(ctx, p, cx, cy, true, ax, cy);
                        return true;
                    }
                }
                double fy = ay + gap + p.H / 2.0;
                Commit(ctx, p, ax + chosen.Sign * (gap + p.W / 2.0), fy, true, ax, fy);
                Warn(ctx, p);
                return true;
            }
            else
            {
                // Đầu móc thò ra: chữ bên hông phía ngoài, leader ngang vào nhánh đứng của móc
                double ax = chosen.LegX;
                double ay = (chosen.LegYMin + chosen.LegYMax) / 2.0;
                p.AnchorX = ax; p.AnchorY = ay;

                for (int k = 0; k < 12; k++)
                {
                    int s = (k % 2 == 0) ? 1 : -1;
                    double cy = ay + s * ((k + 1) / 2) * step;
                    double cx = ax + chosen.Sign * (gap + p.W / 2.0);
                    var rect = Rect2.FromCenter(cx, cy, p.W, p.H);
                    if (!RectIsFree(ctx, rect, false)) continue;
                    double lx = cx - chosen.Sign * p.W / 2.0;
                    if (!SegmentIsFree(ctx, lx, cy, ax, ay, false)) continue;
                    Commit(ctx, p, cx, cy, false, 0, 0);
                    return true;
                }
                Commit(ctx, p, ax + chosen.Sign * (gap + p.W / 2.0), ay, false, 0, 0);
                Warn(ctx, p);
                return true;
            }
        }

        private static Seg2? MainHorizontalSegment(List<Seg2> segs)
        {
            var hs = segs.Where(s => s.IsHorizontal).ToList();
            if (hs.Count == 0) return null;
            return hs.OrderByDescending(s => Math.Abs(s.Dx)).First();
        }

        private static void PlaceBottomInsideBar(Context ctx, List<Seg2> segs, PlannedTag p)
        {
            var mainN = MainHorizontalSegment(segs);
            if (mainN == null)
            {
                ctx.Warnings++;
                ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Không xác định được đoạn thẳng chính của {p.Label}, bỏ qua tag.");
                return;
            }
            var main = mainN.Value;

            double gap = ctx.F.P(3.0);
            double stepAnchor = ctx.F.P(2.0);
            double minX = Math.Max(Math.Min(main.X1, main.X2), -ctx.HalfSpanX);
            double maxX = Math.Min(Math.Max(main.X1, main.X2), ctx.HalfSpanX);
            double midX = (minX + maxX) / 2.0;
            int maxK = (int)Math.Ceiling((maxX - minX) / 2.0 / stepAnchor);

            double rowStep = Math.Max(ctx.BottomTierH, p.H) + ctx.F.P(1.0);
            var tiers = new List<double>();
            if (ctx.BottomTierCenters.Count > 0) tiers.Add(ctx.BottomTierCenters.Max());
            else tiers.Add(-ctx.HalfH - gap - p.H / 2.0);
            double newTier = (ctx.BottomTierCenters.Count > 0 ? ctx.BottomTierCenters.Min() : tiers[0]) - rowStep;
            if (!tiers.Contains(newTier)) tiers.Add(newTier);

            foreach (double cy in tiers)
            {
                for (int k = 0; k <= maxK; k++)
                {
                    foreach (int s in k == 0 ? new[] { 1 } : new[] { 1, -1 })
                    {
                        double ax = midX + s * k * stepAnchor;
                        if (ax < minX || ax > maxX) continue;
                        double ay = main.YAtX(ax);
                        foreach (double side in new[] { 1.0, -1.0 })
                        {
                            double cx = ax + side * (gap + p.W / 2.0);
                            var rect = Rect2.FromCenter(cx, cy, p.W, p.H);
                            if (!RectIsFree(ctx, rect, false)) continue;
                            if (!SegmentIsFree(ctx, ax, cy, ax, ay, false)) continue;
                            p.AnchorX = ax; p.AnchorY = ay;
                            Commit(ctx, p, cx, cy, true, ax, cy);
                            if (!ctx.BottomTierCenters.Contains(cy)) ctx.BottomTierCenters.Add(cy);
                            return;
                        }
                    }
                }
            }

            // Dự phòng: leader xiên từ tầng mới về giữa thanh
            p.AnchorX = midX; p.AnchorY = main.YAtX(midX);
            Commit(ctx, p, midX + gap + p.W / 2.0, newTier, true, midX + gap, newTier);
            Warn(ctx, p);
        }

        private static List<(double X, double Y)> TopBarAnchorCandidates(Context ctx, List<Seg2> segs)
        {
            var result = new List<(double, double)>();
            var mainN = MainHorizontalSegment(segs);
            if (mainN == null) return result;
            var main = mainN.Value;
            double minX = Math.Max(Math.Min(main.X1, main.X2), -ctx.HalfSpanX);
            double maxX = Math.Min(Math.Max(main.X1, main.X2), ctx.HalfSpanX);
            double midX = (minX + maxX) / 2.0;

            // Thép chấm nằm sát thanh này (cùng lớp trên): leader không được chỉ trùng vị trí chấm
            double nearBarY = ctx.F.P(4.0);
            double dotClear = ctx.F.P(1.5);
            var nearDots = ctx.DotPoints
                .Where(d => d.X >= minX - dotClear && d.X <= maxX + dotClear && Math.Abs(d.Y - main.YAtX(Math.Max(minX, Math.Min(maxX, d.X)))) < nearBarY)
                .Select(d => d.X)
                .OrderBy(x => x)
                .ToList();
            bool HitsDot(double ax) => nearDots.Any(dx => Math.Abs(dx - ax) < dotClear);

            // 1. Ưu tiên giữa khe hai chấm liền kề (gần giữa thanh trước)
            var gapMids = new List<double>();
            for (int i = 0; i < nearDots.Count - 1; i++)
            {
                double gapW = nearDots[i + 1] - nearDots[i];
                if (gapW < 2.0 * dotClear) continue;
                double m = (nearDots[i] + nearDots[i + 1]) / 2.0;
                if (m >= minX && m <= maxX) gapMids.Add(m);
            }
            foreach (double m in gapMids.OrderBy(m => Math.Abs(m - midX)))
            {
                result.Add((m, main.YAtX(m)));
            }

            // 2. Các vị trí dò bước 2 mm giấy, bỏ qua vị trí trùng chấm
            double step = ctx.F.P(2.0);
            int maxK = (int)Math.Ceiling((maxX - minX) / 2.0 / step);
            for (int k = 0; k <= maxK; k++)
            {
                foreach (int s in k == 0 ? new[] { 1 } : new[] { 1, -1 })
                {
                    double ax = midX + s * k * step;
                    if (ax < minX || ax > maxX) continue;
                    if (HitsDot(ax)) continue;
                    result.Add((ax, main.YAtX(ax)));
                }
            }
            return result;
        }

        private static List<(double X, double Y)> LinkAnchorCandidates(Context ctx, Rebar link)
        {
            var legs = new List<(double X, double YLow, double YHigh)>();
            var horizontals = new List<Seg2>();
            bool seenAsFrame = false;
            double frameTol = 30.0 / FeetToMm;
            // Chỉ các thanh của bộ link được tag và hiện trong view (thanh ẩn -> leader chỉ vào chỗ không có gì)
            foreach (var r in new[] { link })
            {
                foreach (var s in GetProjectedSegmentsAt(ctx, r, VisibleBarIndices(ctx, r)))
                {
                    if (s.IsHorizontal && Math.Abs(s.Dx) > frameTol) seenAsFrame = true;
                    if (s.IsHorizontal && Math.Abs(s.Dx) > 20.0 / FeetToMm) horizontals.Add(s);
                    if (!s.IsVertical) continue;
                    double yLow = Math.Max(Math.Min(s.Y1, s.Y2), ctx.HalfH);
                    double yHigh = Math.Max(s.Y1, s.Y2);
                    if (yHigh - yLow < ctx.F.P(1.0)) continue;
                    double x = (s.X1 + s.X2) / 2.0;
                    if (legs.Any(l => Math.Abs(l.X - x) < 1.0 / FeetToMm)) continue;
                    legs.Add((x, yLow, yHigh));
                }
            }

            var result = new List<(double X, double Y)>();

            // Mặt cắt thấy cả khung: ưu tiên giữa đoạn móc ngang trên đỉnh link (nằm trên mặt bê tông),
            // móc ngoài cùng trước (móc của nhánh ngoài của khung ngoài cùng).
            if (seenAsFrame && horizontals.Count > 0)
            {
                double topY = horizontals.Max(s => Math.Max(s.Y1, s.Y2));
                double yTol = ctx.F.P(1.0);
                var hooks = new List<(double X, double Y)>();
                foreach (var s in horizontals)
                {
                    double y = (s.Y1 + s.Y2) / 2.0;
                    if (Math.Min(s.Y1, s.Y2) <= ctx.HalfH) continue;
                    if (Math.Abs(y - topY) > yTol) continue;
                    double mx = (s.X1 + s.X2) / 2.0;
                    if (hooks.Any(h => Math.Abs(h.X - mx) < 1.0 / FeetToMm)) continue;
                    hooks.Add((mx, y));
                }
                result.AddRange(hooks.OrderByDescending(h => Math.Abs(h.X)));
            }

            // Dự phòng (hoặc mặt cắt thấy cạnh link): nhánh đứng. Thấy khung -> nhánh ngoài cùng; thấy cạnh -> gần giữa
            var ordered = seenAsFrame
                ? legs.OrderByDescending(l => Math.Abs(l.X))
                : legs.OrderBy(l => Math.Abs(l.X));
            result.AddRange(ordered.Select(l => (l.X, (l.YLow + l.YHigh) / 2.0)));
            return result;
        }

        private static void PlaceTopRow(Context ctx, List<(PlannedTag Plan, List<(double X, double Y)> AnchorCandidates)> plans)
        {
            if (plans.Count == 0) return;
            double rowH = plans.Max(x => x.Plan.H);
            double baseY = ctx.MaxAnnotationTopY + rowH + ctx.F.P(1.0) + rowH / 2.0;
            double rowStep = rowH + ctx.F.P(1.0);
            double gap = ctx.F.P(3.0);

            // Chọn điểm chạm trước (để sắp xếp trái -> phải theo điểm leader)
            var chosen = new List<(PlannedTag Plan, List<(double X, double Y)> Cands)>();
            foreach (var (plan, cands) in plans)
            {
                if (cands.Count == 0)
                {
                    ctx.Warnings++;
                    ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Không tìm được điểm chạm leader cho {plan.Label}, bỏ qua tag.");
                    continue;
                }
                chosen.Add((plan, cands));
            }

            var usedAnchors = new List<(double X, double Y)>();
            double anchorClear = ctx.F.P(1.5);
            foreach (var (plan, cands) in chosen.OrderBy(c => c.Cands[0].X))
            {
                bool done = false;
                for (int row = 0; row < 6 && !done; row++)
                {
                    double cy = baseY + row * rowStep;
                    foreach (bool avoidLegs in new[] { true, false })
                    {
                        foreach (var (ax, ay) in cands)
                        {
                            // Hai tag không chỉ chung một điểm / leader trùng đường
                            if (usedAnchors.Any(u => Math.Abs(u.X - ax) < anchorClear)) continue;
                            if (!SegmentIsFree(ctx, ax, cy, ax, ay, avoidLegs)) continue;
                            double outward = ax < 0 ? -1.0 : 1.0;
                            foreach (double side in new[] { outward, -outward })
                            {
                                double cx = ax + side * (gap + plan.W / 2.0);
                                var rect = Rect2.FromCenter(cx, cy, plan.W, plan.H);
                                if (!RectIsFree(ctx, rect, false)) continue;
                                plan.AnchorX = ax; plan.AnchorY = ay;
                                Commit(ctx, plan, cx, cy, true, ax, cy);
                                usedAnchors.Add((ax, ay));
                                done = true;
                                break;
                            }
                            if (done) break;
                        }
                        if (done) break;
                    }
                }

                if (!done)
                {
                    var (ax, ay) = cands[0];
                    plan.AnchorX = ax; plan.AnchorY = ay;
                    double cy = baseY;
                    Commit(ctx, plan, ax + gap + plan.W / 2.0, cy, true, ax, cy);
                    usedAnchors.Add((ax, ay));
                    Warn(ctx, plan);
                }
            }
        }

        private static void Commit(Context ctx, PlannedTag p, double cx, double cy, bool elbow, double ex, double ey)
        {
            p.CenterX = cx; p.CenterY = cy;
            p.UseElbow = elbow; p.ElbowX = ex; p.ElbowY = ey;
            p.Placed = true;
            ctx.PlacedTexts.Add(p.TextRect);
        }

        private static void Warn(Context ctx, PlannedTag p)
        {
            ctx.Warnings++;
            ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Tag {p.Label} chưa tìm được vị trí trống hoàn toàn, cần kiểm tra lại.");
            if (!p.Placed)
            {
                p.Placed = true;
                p.CenterX = p.AnchorX + ctx.F.P(3.0) + p.W / 2.0;
                p.CenterY = p.AnchorY + ctx.F.P(5.0);
                ctx.PlacedTexts.Add(p.TextRect);
            }
        }

        // ==================================================================
        // ÁP VỊ TRÍ VÀO REVIT
        // ==================================================================
        private static bool ApplyPlacement(Context ctx, PlannedTag p)
        {
            try
            {
                // Tâm khung chữ mong muốn -> vị trí TagHead
                double hx = p.CenterX - p.OffX;
                double hy = p.CenterY - p.OffY;
                p.Tag.TagHeadPosition = ctx.F.To3D(hx, hy);

                p.Tag.HasLeader = true;
                p.Tag.LeaderEndCondition = LeaderEndCondition.Free;
                p.Tag.SetLeaderEnd(p.TaggedRef, ctx.F.To3D(p.AnchorX, p.AnchorY));
                if (p.UseElbow)
                {
                    double elbowY = p.ElbowY;
#if REVIT2027
                    // Revit 2027: điểm xuất phát leader để Free, đặt tại mép chữ cùng cao độ điểm gãy
                    // -> đoạn đầu luôn nằm ngang, không phụ thuộc điểm gốc của family tag.
                    bool freeStart = false;
                    try
                    {
                        if (p.Tag.CanLeaderStartConditionBeAssigned(LeaderStartCondition.Free))
                        {
                            p.Tag.LeaderStartCondition = LeaderStartCondition.Free;
                            double startGap = ctx.F.P(0.5);
                            double sx = p.ElbowX >= p.CenterX
                                ? p.CenterX + p.W / 2.0 + startGap
                                : p.CenterX - p.W / 2.0 - startGap;
                            p.Tag.SetLeaderStart(p.TaggedRef, ctx.F.To3D(sx, elbowY));
                            freeStart = true;
                        }
                    }
                    catch (Exception exStart)
                    {
                        Debug.WriteLine($"[ApplyPlacement.LeaderStart] {p.Label}: {exStart}");
                        ctx.Details.Add($"   └─ [Kiểm tra] {ctx.ViewLabel}: Không đặt được điểm xuất phát leader tự do cho {p.Label}: {exStart.Message}");
                    }
                    if (!freeStart)
                    {
                        elbowY = hy; // dự phòng: leader xuất phát ngang cao độ điểm gốc tag
                    }
#else
                    // Revit 2025 không có API đặt điểm xuất phát leader: đặt điểm gãy ngang cao độ điểm gốc tag
                    elbowY = hy;
#endif
                    p.Tag.SetLeaderElbow(p.TaggedRef, ctx.F.To3D(p.ElbowX, elbowY));
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ApplyPlacement] {p.Label}: {ex}");
                ctx.Details.Add($"   └─ [Lỗi] {ctx.ViewLabel}: Không đặt được leader cho tag {p.Label}: {ex.Message}");
                return false;
            }
        }
    }
}
