using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ElementCoordinateExtractor.Services
{
    public class DimHitInfo
    {
        public string Label { get; set; } = string.Empty;
        public Point D1 { get; set; }
        public Point D2 { get; set; }
        public Point MidDim { get; set; }
        public Vector Normal { get; set; } // Hướng vector vuông góc đẩy ra ngoài
        public double CurrentOffset { get; set; }
        public bool IsHook { get; set; }

        public double DistanceTo(Point pt)
        {
            Vector ab = D2 - D1;
            double len2 = ab.LengthSquared;
            double distLine;
            if (len2 < 1e-4)
            {
                distLine = (pt - MidDim).Length;
            }
            else
            {
                double t = Math.Clamp(((pt.X - D1.X) * ab.X + (pt.Y - D1.Y) * ab.Y) / len2, 0.0, 1.0);
                Point proj = new Point(D1.X + t * ab.X, D1.Y + t * ab.Y);
                distLine = (pt - proj).Length;
            }
            double distText = (pt - MidDim).Length;
            return Math.Min(distLine, distText);
        }
    }

    public static class RebarImageRenderer
    {
        // Độ phân giải cao (800 x 400 px, tỉ lệ 2:1 chuẩn ô bảng thống kê Revit Schedule)
        // Đường nét vector và chữ Arial Italic luôn to, sắc nét, không bị mờ hay vỡ hạt
        public const int CanvasWidth = 934;
        public const int CanvasHeight = 570;

        private const double MarginX = 60.0;
        private const double MarginY = 50.0;
        private const double BarThickness = 15.0; // Bề dày thân thép thanh mảnh (15px)
        private const double BarOutlineWidth = 5.0; // Độ dày nét viền đen của thân thép (5px)
        private const double NominalBendRadius = 26.75; // Co dinh duong kinh uon trong 2.0mm tren Schedule // Bán kính uốn cong mặc định tự nhiên, mềm mại

        public static RenderTargetBitmap RenderShapeBitmap(
            RebarShape2D shape, 
            Dictionary<string, double>? legFactors = null, 
            double globalStretch = 1.0,
            bool flipX = false,
            bool flipY = false,
            double dimOffset = 38.0,
            int horizontalLegIndex = 0,
            double bendRadius = 26.75,
            Dictionary<string, double>? customDimOffsets = null,
            string? selectedDimLabel = null,
            List<DimHitInfo>? outHitInfos = null,
            double fontSize = 28.0)
        {
            var visual = new DrawingVisual();

            using (DrawingContext dc = visual.RenderOpen())
            {
                // 1. Nền trắng tinh khiết
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, CanvasWidth, CanvasHeight));

                if (shape.Legs.Count == 0)
                {
                    DrawEmptyPlaceholder(dc, shape.ShapeName);
                }
                else if (shape.Legs.All(l => l.IsArc))
                {
                    // Thép có đoạn cong (Arc / Circle / Spiral / RebarShapeDefinitionByArc)
                    var arcLeg = shape.Legs.First(l => l.IsArc);
                    double f = 1.0;
                    if (legFactors != null && legFactors.TryGetValue(arcLeg.Label, out double fVal)) f = fVal;
                    else if (arcLeg.DisplayScaleFactor > 0.01) f = arcLeg.DisplayScaleFactor;
                    DrawArcHollowBar(dc, arcLeg, f * globalStretch, flipX, flipY, dimOffset, customDimOffsets, selectedDimLabel, outHitInfos, fontSize);
                }
                else if ((shape.Legs.Count == 1 || shape.Height < 1e-4) && shape.StartHook?.HasHook != true && shape.EndHook?.HasHook != true)
                {
                    // Thép thẳng (Shape 00) - 2 nét line liền mảnh, rỗng ruột, vạch chặn đen ở 2 đầu
                    double f = 1.0;
                    if (legFactors != null && legFactors.TryGetValue(shape.Legs[0].Label, out double fVal)) f = fVal;
                    else if (shape.Legs[0].DisplayScaleFactor > 0.01) f = shape.Legs[0].DisplayScaleFactor;
                    DrawStraightHollowBar(dc, shape.Legs[0], f, flipY, dimOffset, customDimOffsets, selectedDimLabel, outHitInfos, fontSize);
                }
                else
                {
                    // Thép uốn (Shape 14, 15, Rebar Shape custom...)
                    DrawBendedHollowBar(dc, shape, legFactors, globalStretch, flipX, flipY, dimOffset, horizontalLegIndex, bendRadius, customDimOffsets, selectedDimLabel, outHitInfos, fontSize);
                }
            }

            // Kết xuất ra ảnh Bitmap độ phân giải cao
            var rtb = new RenderTargetBitmap(CanvasWidth, CanvasHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            return rtb;
        }

        public static string RenderShapeImage(
            RebarShape2D shape, 
            string outputFolderPath, 
            Dictionary<string, double>? legFactors = null, 
            double globalStretch = 1.0,
            bool flipX = false,
            bool flipY = false,
            double dimOffset = 38.0,
            int horizontalLegIndex = 0,
            double bendRadius = 26.75,
            Dictionary<string, double>? customDimOffsets = null,
            double fontSize = 28.0)
        {
            if (!Directory.Exists(outputFolderPath))
            {
                Directory.CreateDirectory(outputFolderPath);
            }

            string safeName = GetSafeFileName(shape.ShapeName);
            string filePath = Path.Combine(outputFolderPath, $"Shape_{safeName}.png");

            var rtb = RenderShapeBitmap(shape, legFactors, globalStretch, flipX, flipY, dimOffset, horizontalLegIndex, bendRadius, customDimOffsets, fontSize: fontSize);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));

            using (var fileStream = new FileStream(filePath, FileMode.Create))
            {
                encoder.Save(fileStream);
            }

            return filePath;
        }

        private static void DrawStraightHollowBar(
            DrawingContext dc, 
            RebarLeg2D leg, 
            double factor = 1.0, 
            bool flipY = false, 
            double dimOffset = 38.0,
            Dictionary<string, double>? customDimOffsets = null,
            string? selectedDimLabel = null,
            List<DimHitInfo>? outHitInfos = null,
            double fontSize = 28.0)
        {
            double yBar = 255.0;
            double barH = BarThickness; // 15.0

            double safeFactor = Math.Max(0.3, Math.Min(1.3, factor));
            // Chuẩn BS 8666: Thanh thẳng dài vừa vặn (~680px, chiếm ~73% bề rộng canvas), 2 bên thoáng đãng
            double totalW = 680.0 * safeFactor;
            double x1 = (CanvasWidth - totalW) / 2.0;
            double x2 = (CanvasWidth + totalW) / 2.0;

            // 1. Thân thép: 2 nét line liền mảnh, ở giữa là rỗng (nền trắng)
            var outlinePen = new Pen(Brushes.Black, BarOutlineWidth);
            var barRect = new Rect(x1, yBar - barH / 2.0, x2 - x1, barH);
            dc.DrawRectangle(Brushes.White, outlinePen, barRect);

            // 2. Đầu thanh thép: 2 vạch chặn đen ở 2 đầu
            double capW = 5.5;
            dc.DrawRectangle(Brushes.Black, null, new Rect(x1, yBar - barH / 2.0, capW, barH));
            dc.DrawRectangle(Brushes.Black, null, new Rect(x2 - capW, yBar - barH / 2.0, capW, barH));

            // 3. Đường gióng kích thước
            string label = string.IsNullOrEmpty(leg.Label) ? "A" : leg.Label;
            double actualOffset = Math.Max(15.0, Math.Min(150.0, dimOffset));
            if (customDimOffsets != null && customDimOffsets.TryGetValue(label, out double cOffset))
            {
                actualOffset = Math.Max(-300.0, cOffset);
            }

            bool isSelected = !string.IsNullOrEmpty(selectedDimLabel) &&
                              string.Equals(selectedDimLabel, label, StringComparison.OrdinalIgnoreCase);

            double yDim = flipY ? (yBar - barH / 2.0 - actualOffset) : (yBar + barH / 2.0 + actualOffset);
            var dimPen = isSelected
                ? new Pen(new SolidColorBrush(Color.FromRgb(0, 102, 204)), 2.6)
                : new Pen(new SolidColorBrush(Color.FromRgb(40, 40, 40)), 1.5);

            if (isSelected)
            {
                var haloPen = new Pen(new SolidColorBrush(Color.FromArgb(60, 0, 102, 204)), 10.0)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                dc.DrawLine(haloPen, new Point(x1, yDim), new Point(x2, yDim));
            }

            double extStart = flipY ? (yBar - barH / 2.0 - 4.0) : (yBar + barH / 2.0 + 4.0);
            double extEnd = flipY ? (yDim - 7.0) : (yDim + 7.0);

            dc.DrawLine(dimPen, new Point(x1, extStart), new Point(x1, extEnd));
            dc.DrawLine(dimPen, new Point(x2, extStart), new Point(x2, extEnd));
            dc.DrawLine(dimPen, new Point(x1, yDim), new Point(x2, yDim));

            // Mũi tên tam giác đặc ở 2 đầu
            Brush arrowBrush = isSelected ? Brushes.DodgerBlue : Brushes.Black;
            DrawArrowhead(dc, new Point(x1, yDim), new Vector(1, 0), 16.0, 4.5, arrowBrush);
            DrawArrowhead(dc, new Point(x2, yDim), new Vector(-1, 0), 16.0, 4.5, arrowBrush);

            // 4. Nhãn chữ cái "A" font Arial Italic đậm, to rõ đặt PHÍA TRÊN đường dim
            Point midDim = new Point((x1 + x2) / 2.0, yDim);
            Point textPos = midDim + new Vector(0, -(fontSize * 0.55 + 4.0));
            DrawTextLabel(dc, label, textPos, fontSize, isSelected ? Brushes.DodgerBlue : Brushes.Black);

            outHitInfos?.Add(new DimHitInfo
            {
                Label = label,
                D1 = new Point(x1, yDim),
                D2 = new Point(x2, yDim),
                MidDim = textPos,
                Normal = new Vector(0, flipY ? -1 : 1),
                CurrentOffset = actualOffset,
                IsHook = false
            });
        }

        private static void DrawArcHollowBar(
            DrawingContext dc, 
            RebarLeg2D leg, 
            double factor = 1.0, 
            bool flipX = false, 
            bool flipY = false, 
            double dimOffset = 38.0,
            Dictionary<string, double>? customDimOffsets = null,
            string? selectedDimLabel = null,
            List<DimHitInfo>? outHitInfos = null,
            double fontSize = 28.0)
        {
            double cx = CanvasWidth / 2.0;
            double cy = CanvasHeight / 2.0 + (flipY ? -15.0 : 20.0);
            double barT = BarThickness; // 15.0
            double halfT = barT / 2.0;

            // Bán kính hiển thị tối ưu trên canvas, vừa nhỏ và cân đối chuẩn BS 8666
            double visualR = 150.0 * Math.Clamp(factor, 0.4, 1.4);
            double rOuter = visualR + halfT;
            double rInner = Math.Max(visualR - halfT, 10.0);

            // Kiểm tra đường tròn kín (hoặc gần kín >= 1.95 * PI)
            bool isFullCircle = leg.SweepAngleRad >= (2.0 * Math.PI - 0.15);
            double sweepRad = isFullCircle ? (2.0 * Math.PI) : Math.Clamp(leg.SweepAngleRad, 0.2, 2.0 * Math.PI);

            // Cung tròn mặc định vòm cong hướng lên trên (Arch)
            double startAngle = -Math.PI / 2.0 - sweepRad / 2.0;
            double endAngle = startAngle + sweepRad;

            if (flipY)
            {
                startAngle = Math.PI / 2.0 - sweepRad / 2.0;
                endAngle = startAngle + sweepRad;
            }

            var barPen = new Pen(Brushes.Black, BarOutlineWidth);
            var capPen = new Pen(Brushes.Black, 5.5);
            var dimPen = new Pen(new SolidColorBrush(Color.FromRgb(40, 40, 40)), 1.5);

            if (isFullCircle)
            {
                // 1. Thép tròn kín (LappedCircle / Shape 75)
                var circleGeo = new StreamGeometry();
                using (var ctx = circleGeo.Open())
                {
                    ctx.BeginFigure(new Point(cx + rOuter, cy), true, true);
                    ctx.ArcTo(new Point(cx - rOuter, cy), new Size(rOuter, rOuter), 0, true, SweepDirection.Clockwise, true, false);
                    ctx.ArcTo(new Point(cx + rOuter, cy), new Size(rOuter, rOuter), 0, true, SweepDirection.Clockwise, true, false);

                    ctx.BeginFigure(new Point(cx + rInner, cy), true, true);
                    ctx.ArcTo(new Point(cx - rInner, cy), new Size(rInner, rInner), 0, true, SweepDirection.Counterclockwise, true, false);
                    ctx.ArcTo(new Point(cx + rInner, cy), new Size(rInner, rInner), 0, true, SweepDirection.Counterclockwise, true, false);
                }
                dc.DrawGeometry(Brushes.White, barPen, circleGeo);

                string label = string.IsNullOrEmpty(leg.Label) ? "R" : leg.Label;
                bool isSelected = !string.IsNullOrEmpty(selectedDimLabel) &&
                                  string.Equals(selectedDimLabel, label, StringComparison.OrdinalIgnoreCase);
                var curDimPen = isSelected 
                    ? new Pen(new SolidColorBrush(Color.FromRgb(0, 102, 204)), 2.6) 
                    : dimPen;

                // Đường kích thước đường kính D hoặc bán kính R
                Point pCenter = new Point(cx, cy);
                Point pRim = new Point(cx + rOuter, cy);
                dc.DrawLine(curDimPen, pCenter, pRim);
                DrawArrowhead(dc, pRim, new Vector(-1, 0), 16.0, 4.5, isSelected ? Brushes.DodgerBlue : Brushes.Black);

                DrawTextLabel(dc, label, new Point(cx + rOuter / 2.0, cy - 18.0), fontSize, isSelected ? Brushes.DodgerBlue : Brushes.Black);

                outHitInfos?.Add(new DimHitInfo
                {
                    Label = label,
                    D1 = pCenter,
                    D2 = pRim,
                    MidDim = new Point(cx + rOuter / 2.0, cy - 18.0),
                    Normal = new Vector(1, 0),
                    CurrentOffset = visualR,
                    IsHook = false
                });
            }
            else
            {
                // 2. Thép cung cong (Arc)
                Point pStartOuter = new Point(cx + rOuter * Math.Cos(startAngle), cy + rOuter * Math.Sin(startAngle));
                Point pEndOuter = new Point(cx + rOuter * Math.Cos(endAngle), cy + rOuter * Math.Sin(endAngle));
                Point pStartInner = new Point(cx + rInner * Math.Cos(startAngle), cy + rInner * Math.Sin(startAngle));
                Point pEndInner = new Point(cx + rInner * Math.Cos(endAngle), cy + rInner * Math.Sin(endAngle));

                bool isLargeArc = sweepRad > Math.PI;

                var arcGeo = new StreamGeometry();
                using (var ctx = arcGeo.Open())
                {
                    ctx.BeginFigure(pStartOuter, true, true);
                    ctx.ArcTo(pEndOuter, new Size(rOuter, rOuter), 0, isLargeArc, SweepDirection.Clockwise, true, false);
                    ctx.LineTo(pEndInner, true, false);
                    ctx.ArcTo(pStartInner, new Size(rInner, rInner), 0, isLargeArc, SweepDirection.Counterclockwise, true, false);
                    ctx.LineTo(pStartOuter, true, false);
                }
                dc.DrawGeometry(Brushes.White, barPen, arcGeo);

                // Hai vạch chặn đen đặc ở 2 đầu thanh thép
                dc.DrawLine(capPen, pStartInner, pStartOuter);
                dc.DrawLine(capPen, pEndInner, pEndOuter);

                // 3. Đường Kích thước (Dim)
                string label = string.IsNullOrEmpty(leg.Label) ? "A" : leg.Label;
                double actualOffset = Math.Max(18.0, Math.Min(120.0, dimOffset));
                if (customDimOffsets != null && customDimOffsets.TryGetValue(label, out double cOffset))
                {
                    actualOffset = Math.Max(-300.0, cOffset);
                }

                bool isSelected = !string.IsNullOrEmpty(selectedDimLabel) &&
                                  string.Equals(selectedDimLabel, label, StringComparison.OrdinalIgnoreCase);
                var curDimPen = isSelected 
                    ? new Pen(new SolidColorBrush(Color.FromRgb(0, 102, 204)), 2.6) 
                    : dimPen;

                double rDim = rOuter + actualOffset;

                Point pDimStart = new Point(cx + rDim * Math.Cos(startAngle), cy + rDim * Math.Sin(startAngle));
                Point pDimEnd = new Point(cx + rDim * Math.Cos(endAngle), cy + rDim * Math.Sin(endAngle));

                // Đường gióng từ 2 đầu mút
                dc.DrawLine(curDimPen, pStartOuter, new Point(cx + (rDim + 7.0) * Math.Cos(startAngle), cy + (rDim + 7.0) * Math.Sin(startAngle)));
                dc.DrawLine(curDimPen, pEndOuter, new Point(cx + (rDim + 7.0) * Math.Cos(endAngle), cy + (rDim + 7.0) * Math.Sin(endAngle)));

                // Cung kích thước ôm song song
                var dimArcGeo = new StreamGeometry();
                using (var ctx = dimArcGeo.Open())
                {
                    ctx.BeginFigure(pDimStart, false, false);
                    ctx.ArcTo(pDimEnd, new Size(rDim, rDim), 0, isLargeArc, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(null, curDimPen, dimArcGeo);

                // Mũi tên tam giác ở 2 đầu cung kích thước (tiếp tuyến với cung)
                Vector tanStart = new Vector(-Math.Sin(startAngle), Math.Cos(startAngle));
                Vector tanEnd = new Vector(Math.Sin(endAngle), -Math.Cos(endAngle));
                DrawArrowhead(dc, pDimStart, tanStart, 15.0, 4.2, isSelected ? Brushes.DodgerBlue : Brushes.Black);
                DrawArrowhead(dc, pDimEnd, tanEnd, 15.0, 4.2, isSelected ? Brushes.DodgerBlue : Brushes.Black);

                // Nhãn kích thước ở đỉnh vòm cung (A hoặc R)
                double midAngle = (startAngle + endAngle) / 2.0;
                Point midDim = new Point(cx + (rDim + 16.0) * Math.Cos(midAngle), cy + (rDim + 16.0) * Math.Sin(midAngle));
                DrawTextLabel(dc, label, midDim, fontSize, isSelected ? Brushes.DodgerBlue : Brushes.Black);

                outHitInfos?.Add(new DimHitInfo
                {
                    Label = label,
                    D1 = pDimStart,
                    D2 = pDimEnd,
                    MidDim = midDim,
                    Normal = new Vector(Math.Cos(midAngle), Math.Sin(midAngle)),
                    CurrentOffset = actualOffset,
                    IsHook = false
                });

                // Nếu có bán kính R độc lập và nhãn chính không phải là R, vẽ thêm đường chỉ bán kính R từ tâm
                if (leg.RadiusMm > 1.0 && label != "R")
                {
                    Point rStart = new Point(cx + (visualR * 0.3) * Math.Cos(midAngle), cy + (visualR * 0.3) * Math.Sin(midAngle));
                    Point rEnd = new Point(cx + rInner * Math.Cos(midAngle), cy + rInner * Math.Sin(midAngle));
                    dc.DrawLine(dimPen, rStart, rEnd);
                    DrawArrowhead(dc, rEnd, new Vector(-Math.Cos(midAngle), -Math.Sin(midAngle)), 14.0, 4.0);
                    DrawTextLabel(dc, "R", new Point(cx + (visualR * 0.15) * Math.Cos(midAngle), cy + (visualR * 0.15) * Math.Sin(midAngle)), 26.0);
                }
            }
        }

        private static void DrawBendedHollowBar(
            DrawingContext dc, 
            RebarShape2D shape, 
            Dictionary<string, double>? legFactors = null, 
            double globalStretch = 1.0,
            bool flipX = false,
            bool flipY = false,
            double dimOffset = 38.0,
            int horizontalLegIndex = 0,
            double bendRadius = 26.75,
            Dictionary<string, double>? customDimOffsets = null,
            string? selectedDimLabel = null,
            List<DimHitInfo>? outHitInfos = null,
            double fontSize = 28.0)
        {
            var rawLegs = new List<(Vector dir, double len, string label, double factor)>();
            for (int i = 0; i < shape.Legs.Count; i++)
            {
                var leg = shape.Legs[i];
                double dx = leg.End.X - leg.Start.X;
                // Ánh xạ trục Y hướng lên của Revit khớp với hướng lên trực quan của màn hình WPF
                double dy = -(leg.End.Y - leg.Start.Y);
                double l = Math.Sqrt(dx * dx + dy * dy);
                if (l < 1e-4) continue;

                double factor = leg.DisplayScaleFactor > 0.01 ? leg.DisplayScaleFactor : 1.0;
                if (legFactors != null)
                {
                    if (legFactors.TryGetValue(leg.Label, out double fByLabel)) factor = fByLabel;
                    else if (legFactors.TryGetValue(i.ToString(), out double fByIndex)) factor = fByIndex;
                }
                if (factor <= 0.05) factor = 1.0;

                rawLegs.Add((new Vector(dx / l, dy / l), l, leg.Label, factor));
            }

            if (rawLegs.Count == 0) return;

            // ĐẢM BẢO CÓ 1 CẠNH LUÔN LUÔN NẰM NGANG
            // Chọn cạnh horizontalLegIndex (hoặc cạnh 0 nếu ngoài dải) làm cạnh chuẩn nằm ngang
            int hIdx = Math.Clamp(horizontalLegIndex, 0, rawLegs.Count - 1);
            if (string.IsNullOrEmpty(rawLegs[hIdx].label))
            {
                int bIdx = rawLegs.FindIndex(l => l.label == "B");
                if (bIdx >= 0) hIdx = bIdx;
                else
                {
                    int validIdx = rawLegs.FindIndex(l => !string.IsNullOrEmpty(l.label));
                    if (validIdx >= 0) hIdx = validIdx;
                }
            }
            Vector hDir = rawLegs[hIdx].dir;
            double rotAngle = -Math.Atan2(hDir.Y, hDir.X);

            Vector RotateVec(Vector v, double angle)
            {
                double cos = Math.Cos(angle);
                double sin = Math.Sin(angle);
                return new Vector(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
            }

            for (int i = 0; i < rawLegs.Count; i++)
            {
                var rotated = RotateVec(rawLegs[i].dir, rotAngle);
                // Triệt tiêu sai số số thực để cạnh chuẩn có Y = 0 tuyệt đối và cạnh đứng có X = 0 tuyệt đối
                if (i == hIdx || Math.Abs(rotated.Y) < 1e-4)
                {
                    rotated.Y = 0;
                    rotated.X = Math.Sign(rotated.X) != 0 ? Math.Sign(rotated.X) : 1.0;
                }
                else if (Math.Abs(rotated.X) < 1e-4)
                {
                    rotated.X = 0;
                    rotated.Y = Math.Sign(rotated.Y) != 0 ? Math.Sign(rotated.Y) : 1.0;
                }
                rawLegs[i] = (rotated, rawLegs[i].len, rawLegs[i].label, rawLegs[i].factor);
            }

            // Kéo dài các đoạn thẳng minh họa theo tỉ lệ tương quan
            double maxL = rawLegs.Max(l => l.len);
            var schematicLens = new List<double>();
            for (int i = 0; i < rawLegs.Count; i++)
            {
                

                double r = rawLegs[i].len / maxL;
                double baseLen;
                if (r < 0.22)
                {
                    // Các đoạn móc ngắn (Hook 140mm): tỉ lệ nhỏ gọn 38-50px không chiếm hết khung hình
                    double sRatio = 0.22 + 0.45 * r;
                    baseLen = Math.Max(38.0, sRatio * 150.0);
                }
                else
                {
                    // Thân thép chính (A, B...): tỉ lệ tiêu chuẩn
                    double sRatio = 0.55 + 0.45 * Math.Sqrt(r);
                    baseLen = sRatio * 150.0;
                }

                schematicLens.Add(baseLen * rawLegs[i].factor * globalStretch);
            }

            var poly = new List<Point> { new Point(0, 0) };
            for (int i = 0; i < rawLegs.Count; i++)
            {
                poly.Add(poly.Last() + rawLegs[i].dir * schematicLens[i]);
            }

            // Áp dụng Lật Trái / Phải (Flip X) và Lật Lên / Xuống (Flip Y)
            if (flipX)
            {
                for (int i = 0; i < poly.Count; i++)
                {
                    poly[i] = new Point(-poly[i].X, poly[i].Y);
                }
            }
            if (flipY)
            {
                for (int i = 0; i < poly.Count; i++)
                {
                    poly[i] = new Point(poly[i].X, -poly[i].Y);
                }
            }

            // Đưa về gốc (0, 0)
            double minX = poly.Min(p => p.X);
            double minY = poly.Min(p => p.Y);
            for (int i = 0; i < poly.Count; i++)
            {
                poly[i] = new Point(poly[i].X - minX, poly[i].Y - minY);
            }

            Point shapeCenter = new Point(poly.Average(p => p.X), poly.Average(p => p.Y));

            // Dành khoảng viền an toàn cố định cho đường dim
            // DÃ nh khoáº£ng viá»n an toÃ n thÃ´ng minh thÃ­ch á»©ng Ä‘á»™ng vá»›i Offset Dim vÃ  Hook
            double actualDimOffset = Math.Max(25.0, Math.Min(80.0, dimOffset));
            bool hasAnyHook = (shape.StartHook?.HasHook == true) || (shape.EndHook?.HasHook == true);

            // Khoáº£ng Ä‘á»‡m cáº§n chá»«a bÃªn ngoÃ i thÃ¢n thÃ©p cho:
            // 1. Khoáº£ng cÃ¡ch Ä‘Æ°á»ng Dim (actualDimOffset) + bá» rá»™ng/chiá»u cao chá»¯ sá»‘ vÃ  mÅ©i tÃªn (~36px)
            // 2. Äá»™ vÆ°Æ¡n ra ngoÃ i cá»§a vÃ²m uá»‘n hook vÃ  Ä‘uÃ´i mÃ³c (~50px náº¿u cÃ³ hook)



            double reserveMarginX = hasAnyHook ? 85.0 : 65.0;
            double reserveMarginY = hasAnyHook ? 70.0 : 55.0;

            double availW = CanvasWidth - 2 * reserveMarginX;
            double availH = CanvasHeight - 2 * reserveMarginY;

            // TÃ­nh toÃ¡n poly cÆ¡ sá»Ÿ (vá»›i factor = 1.0) Ä‘á»ƒ xÃ¡c Ä‘á»‹nh baseScale chuáº©n á»•n Ä‘á»‹nh
            var basePoly = new List<Point> { new Point(0, 0) };
            for (int i = 0; i < rawLegs.Count; i++)
            {
                double f = rawLegs[i].factor > 0.05 ? rawLegs[i].factor : 1.0;
                double bLen = schematicLens[i] / f;
                basePoly.Add(basePoly.Last() + rawLegs[i].dir * bLen);
            }
            double baseBw = Math.Max(basePoly.Max(p => p.X) - basePoly.Min(p => p.X), 1.0);
            double baseBh = Math.Max(basePoly.Max(p => p.Y) - basePoly.Min(p => p.Y), 1.0);
            double baseScale = Math.Min(availW / baseBw, availH / baseBh);

            double bw = Math.Max(poly.Max(p => p.X), 1.0);
            double bh = Math.Max(poly.Max(p => p.Y), 1.0);

            // AUTO-FIT TO CANVAS THÃ”NG MINH:
            // Khi ngÆ°á»i dÃ¹ng kÃ©o thanh trÆ°á»£t phÃ³ng lá»›n báº¥t ká»³ Ä‘oáº¡n nÃ o (dÃ¹ x1.5, x2.0 hay x3.0),
            // maxFitScale sáº½ tá»± Ä‘á»™ng co tá»‰ lá»‡ Ä‘á»ƒ toÃ n bá»™ thÃ¢n thÃ©p, hook, dim vÃ  chá»¯ sá»‘
            // luÃ´n náº±m trá»n váº¹n 100% bÃªn trong khung 800 x 400 px, tuyá»‡t Ä‘á»‘i khÃ´ng bá»‹ cáº¯t xÃ©n!
            // Bỏ auto-fit canvas thông minh (giữ scale cố định theo baseScale)
            double scale = baseScale;

            double actualW = bw * scale;
            double actualH = bh * scale;

            double offX = reserveMarginX + (availW - actualW) / 2.0;
            double offY = reserveMarginY + (availH - actualH) / 2.0;

            Point ToCanvas(Point p)
            {
                double cx = offX + p.X * scale;
                double cy = offY + p.Y * scale;
                return new Point(cx, cy);
            }

            var cPts = poly.Select(ToCanvas).ToList();
            Point cShapeCenter = ToCanvas(shapeCenter);

            // =========================================================================
            // LỚP 1 (LAYER 1): VẼ THÂN THÉP RỖNG NÉT ĐÔI RUỘT TRẮNG Ở LỚP DƯỚI CÙNG TRƯỚC
            // =========================================================================
            bool hasStartHook = shape.StartHook != null && shape.StartHook.HasHook;
            bool hasEndHook = shape.EndHook != null && shape.EndHook.HasHook;
            DrawHollowBarWithFillet(dc, cPts, BarThickness, bendRadius, hasStartHook, hasEndHook);

            if (hasStartHook && cPts.Count >= 2)
            {
                Vector vStart = cPts[1] - cPts[0];
                DrawHook(dc, cPts[0], vStart, shape.StartHook!, legFactors, dimOffset, true, cShapeCenter, customDimOffsets, selectedDimLabel, outHitInfos, fontSize);
            }

            if (hasEndHook && cPts.Count >= 2)
            {
                Vector vEnd = cPts.Last() - cPts[cPts.Count - 2];
                DrawHook(dc, cPts.Last(), vEnd, shape.EndHook!, legFactors, dimOffset, false, cShapeCenter, customDimOffsets, selectedDimLabel, outHitInfos, fontSize);
            }

            // =========================================================================
            // LỚP 2 (LAYER 2): VẼ CÁC ĐƯỜNG KÍCH THƯỚC VÀ MŨI TÊN Ở LỚP TRÊN CÙNG
            // (Đảm bảo mũi tên nằm đè lên trên thân thép, tuyệt đối không bao giờ bị che!)
            // =========================================================================
            var dimPen = new Pen(new SolidColorBrush(Color.FromRgb(40, 40, 40)), 1.4);
            double halfT = BarThickness / 2.0;

            for (int i = 0; i < cPts.Count - 1; i++)
            {
                // Bỏ qua đoạn cầu nối rỗng không có nhãn
                if (string.IsNullOrEmpty(rawLegs[i].label)) continue;

                Point p1 = cPts[i];
                Point p2 = cPts[i + 1];
                Vector dir = p2 - p1;
                double l = dir.Length;
                if (l < 5.0) continue;

                Vector u = dir / l;
                Vector n = new Vector(-u.Y, u.X);

                Point midBar = new Point((p1.X + p2.X) / 2.0, (p1.Y + p2.Y) / 2.0);
                if (Vector.Multiply(n, midBar - cShapeCenter) < 0) n = -n;

                string legLabel = rawLegs[i].label;
                double legOffset = actualDimOffset;
                if (customDimOffsets != null && customDimOffsets.TryGetValue(legLabel, out double cOffset))
                {
                    legOffset = cOffset;
                }
                double segDimOffset = Math.Max(-300.0, legOffset);

                // ĐO PHỦ BÌ (OUT-TO-OUT) & ĐO TANGENT LENGTH CHO HOOK 180°
                // =====================================================================

                Point p1_dim = p1;
                Point p2_dim = p2;
                bool p1IsPointC = false;
                bool p2IsPointC = false;
                bool p1IsAcuteBend = false;
                bool p2IsAcuteBend = false;

                double hookROut = (31.5 / 2.0) + BarThickness; // 37.75 px: Ban kinh dinh ngoai cung cua cung uon hook

                // Diem bat dau p1 cua doan:
                if (i == 0 && hasStartHook)
                {
                    if (shape.StartHook!.HookAngleRad <= (Math.PI / 2.0 + 0.05))
                    {
                        p1_dim = CalculateHookPointC(p1, u, shape.StartHook!, true);
                        p1IsPointC = true;
                    }
                    else
                    {
                        p1_dim = p1 - u * hookROut;
                    }
                }
                else if (i > 0)
                {
                    Vector uPrev = cPts[i] - cPts[i - 1];
                    if (uPrev.Length > 1e-4)
                    {
                        uPrev.Normalize();
                        double dotPrev = Vector.Multiply(uPrev, u);
                        // Chá»‰ Ã¡p dá»¥ng khi gÃ³c quay lá»›n hÆ¡n 90Â° vÃ  nhá» hÆ¡n 180Â° (dotPrev < -0.05)
                        if (dotPrev < -0.05 && dotPrev > -0.99 && i + 1 < cPts.Count)
                        {
                            p1_dim = CalculateBendApexPointO(cPts[i - 1], cPts[i], cPts[i + 1], bendRadius, halfT);
                            p1IsAcuteBend = true;
                        }
                        else if (Math.Abs(dotPrev) < 0.95)
                        {
                            p1_dim = p1 - u * halfT;
                        }
                    }
                }

                // Diem ket thuc p2 cua doan:
                if (i == rawLegs.Count - 1 && hasEndHook)
                {
                    if (shape.EndHook!.HookAngleRad <= (Math.PI / 2.0 + 0.05))
                    {
                        p2_dim = CalculateHookPointC(p2, u, shape.EndHook!, false);
                        p2IsPointC = true;
                    }
                    else
                    {
                        p2_dim = p2 + u * hookROut;
                    }
                }
                else if (i + 1 < rawLegs.Count && i + 2 < cPts.Count)
                {
                    Vector uNext = cPts[i + 2] - cPts[i + 1];
                    if (uNext.Length > 1e-4)
                    {
                        uNext.Normalize();
                        double dotNext = Vector.Multiply(u, uNext);
                        // Chá»‰ Ã¡p dá»¥ng khi gÃ³c quay lá»›n hÆ¡n 90Â° vÃ  nhá» hÆ¡n 180Â° (dotNext < -0.05)
                        if (dotNext < -0.05 && dotNext > -0.99)
                        {
                            p2_dim = CalculateBendApexPointO(cPts[i], cPts[i + 1], cPts[i + 2], bendRadius, halfT);
                            p2IsAcuteBend = true;
                        }
                        else if (Math.Abs(dotNext) < 0.95)
                        {
                            p2_dim = p2 + u * halfT;
                        }
                    }
                }

                Point baseDim = p1 + n * (segDimOffset + halfT);
                double proj1 = Vector.Multiply(p1_dim - p1, u);
                double proj2 = Vector.Multiply(p2_dim - p1, u);
                Point d1 = baseDim + u * proj1;
                Point d2 = baseDim + u * proj2;
                Point midDim = new Point((d1.X + d2.X) / 2.0, (d1.Y + d2.Y) / 2.0);

                bool isSelected = !string.IsNullOrEmpty(selectedDimLabel) &&
                                  string.Equals(selectedDimLabel, rawLegs[i].label, StringComparison.OrdinalIgnoreCase);

                var curDimPen = isSelected 
                    ? new Pen(new SolidColorBrush(Color.FromRgb(0, 102, 204)), 2.6) 
                    : dimPen;

                if (isSelected)
                {
                    var haloPen = new Pen(new SolidColorBrush(Color.FromArgb(60, 0, 102, 204)), 10.0)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round
                    };
                    dc.DrawLine(haloPen, d1, d2);
                }

                // ÄÆ°á»ng giÃ³ng: Náº¿u lÃ  Point C hoáº·c gÃ³c quay > 90Â° thÃ¬ giÃ³ng trá»±c tiáº¿p tá»« Ä‘á»‰nh mÃ©p ngoÃ i ra Ä‘Æ°á»ng Dim
                if (p1IsPointC || p1IsAcuteBend)
                {
                    dc.DrawLine(curDimPen, p1_dim, d1 + n * 4.0);
                }
                else
                {
                    dc.DrawLine(curDimPen, p1_dim + n * (halfT + 2.0), d1 + n * 4.0);
                }

                if (p2IsPointC || p2IsAcuteBend)
                {
                    dc.DrawLine(curDimPen, p2_dim, d2 + n * 4.0);
                }
                else
                {
                    dc.DrawLine(curDimPen, p2_dim + n * (halfT + 2.0), d2 + n * 4.0);
                }
                // Đường kích thước nối d1 -> d2
                dc.DrawLine(curDimPen, d1, d2);

                // Mũi tên tam giác đặc ở 2 đầu (Layer 2: vẽ đè lên trên thân thép, không bao giờ bị che!)
                Vector uDim = d2 - d1;
                double lDim = uDim.Length;
                if (lDim > 5.0)
                {
                    uDim.Normalize();
                    double arrowLen = Math.Min(15.0, lDim / 2.8);
                    Brush arrowBrush = isSelected ? Brushes.DodgerBlue : Brushes.Black;
                    DrawArrowhead(dc, d1, uDim, arrowLen, arrowLen * 0.28, arrowBrush);
                    DrawArrowhead(dc, d2, -uDim, arrowLen, arrowLen * 0.28, arrowBrush);
                }

                // Nhãn chữ cái to, đậm, Arial Italic đặt ở PHÍA TRÊN đường dim theo chuẩn bản vẽ kỹ thuật
                Vector vAbove = new Vector(0, -1);
                if (lDim > 0.001)
                {
                    Vector uRead = (d2 - d1) / lDim;
                    if (uRead.X < -0.001 || (Math.Abs(uRead.X) <= 0.001 && uRead.Y > 0))
                    {
                        uRead = -uRead;
                    }
                    vAbove = new Vector(uRead.Y, -uRead.X);
                }
                double textGap = fontSize * 0.55 + 4.0;
                Point textPos = midDim + vAbove * textGap;
                DrawTextLabel(dc, rawLegs[i].label, textPos, fontSize, isSelected ? Brushes.DodgerBlue : Brushes.Black);

                outHitInfos?.Add(new DimHitInfo
                {
                    Label = rawLegs[i].label,
                    D1 = d1,
                    D2 = d2,
                    MidDim = textPos,
                    Normal = n,
                    CurrentOffset = segDimOffset,
                    IsHook = false
                });
            }
        }

        private static double MinDistToOtherSegments(Point pt, List<Point> pts, int currentSegIdx)
        {
            double minDist = double.MaxValue;
            for (int j = 0; j < pts.Count - 1; j++)
            {
                // Bỏ qua chính đoạn này và các đoạn nối liền kề trực tiếp tại các đỉnh
                if (Math.Abs(j - currentSegIdx) <= 1) continue;

                Point a = pts[j];
                Point b = pts[j + 1];
                Vector ab = b - a;
                double len2 = ab.X * ab.X + ab.Y * ab.Y;
                if (len2 < 1e-4) continue;
                double t = Math.Clamp(((pt.X - a.X) * ab.X + (pt.Y - a.Y) * ab.Y) / len2, 0.0, 1.0);
                Point proj = new Point(a.X + t * ab.X, a.Y + t * ab.Y);
                double d = (pt - proj).Length;
                if (d < minDist) minDist = d;
            }
            return minDist;
        }


        private static Point CalculateBendApexPointO(Point prev, Point curr, Point next, double nominalR, double halfT)
        {
            Vector v1 = curr - prev;
            Vector v2 = next - curr;
            double len1 = v1.Length;
            double len2 = v2.Length;
            if (len1 < 1e-4 || len2 < 1e-4) return curr;

            Vector u1 = v1 / len1;
            Vector u2 = v2 / len2;

            double cross = u1.X * u2.Y - u1.Y * u2.X;
            double dot = Math.Max(-1.0, Math.Min(1.0, u1.X * u2.X + u1.Y * u2.Y));
            double turnAngle = Math.Acos(dot);

            if (Math.Abs(cross) < 1e-4 || turnAngle < 0.05)
            {
                return curr;
            }

            double halfTurn = turnAngle / 2.0;
            double maxT = 0.45 * Math.Min(len1, len2);
            double T = nominalR * Math.Tan(halfTurn);
            double R = nominalR;
            if (T > maxT)
            {
                T = maxT;
                R = T / Math.Tan(halfTurn);
            }

            Point t1 = curr - u1 * T;
            Vector norm1 = cross > 0 ? new Vector(-u1.Y, u1.X) : new Vector(u1.Y, -u1.X);
            Point cCenter = t1 + norm1 * R;

            Vector vApex = u1 - u2;
            if (vApex.Length > 1e-4)
            {
                vApex.Normalize();
                Vector toCurr = curr - cCenter;
                if (Vector.Multiply(vApex, toCurr) < 0) vApex = -vApex;

                double rOuter = R + halfT;
                return cCenter + vApex * rOuter;
            }

            return curr;
        }

        private static Point CalculateHookPointC(
            Point pBase,
            Vector vBar,
            RebarHookInfo hook,
            bool isStart)
        {
            double thickness = BarThickness; // 15.0
            double halfT = thickness / 2.0;

            double dIn = 31.5;
            double rIn = dIn / 2.0;
            double rTim = rIn + halfT;
            double rOut = rTim + halfT;

            double hookAngle = hook.HookAngleRad > 0.05 ? hook.HookAngleRad : Math.PI;

            Vector v = vBar;
            if (v.Length < 1e-4) v = new Vector(1, 0);
            else v.Normalize();

            Vector uLeft = new Vector(v.Y, -v.X);
            Vector uRight = new Vector(-v.Y, v.X);
            Vector uSide = hook.Orientation.Equals("Left", StringComparison.OrdinalIgnoreCase) ? uLeft : uRight;

            Point cCenter = pBase + uSide * rTim;
            double phi0 = Math.Atan2(pBase.Y - cCenter.Y, pBase.X - cCenter.X);

            double sweepSign = isStart
                ? (hook.Orientation.Equals("Left", StringComparison.OrdinalIgnoreCase) ? 1.0 : -1.0)
                : (hook.Orientation.Equals("Left", StringComparison.OrdinalIgnoreCase) ? -1.0 : 1.0);

            double endAng = phi0 + sweepSign * hookAngle;
            Point p1 = cCenter + new Vector(Math.Cos(endAng), Math.Sin(endAng)) * rTim;

            Vector vTail = (sweepSign > 0)
                ? new Vector(-Math.Sin(endAng), Math.Cos(endAng))
                : new Vector(Math.Sin(endAng), -Math.Cos(endAng));
            vTail.Normalize();

            // Mép ngoài thân thép (ở phía đối diện hướng uốn uSide)
            Point pBarOuter = pBase - uSide * halfT;

            // Mép ngoài đuôi móc (ở phía bán kính rOut xa tâm uốn)
            Vector nTailOut = (p1 - cCenter);
            if (nTailOut.Length > 1e-4) nTailOut.Normalize();
            else nTailOut = isStart ? -v : v;
            Point pTailOuter = p1 + nTailOut * halfT;

            // Giao điểm giữa đường mép ngoài thân thép (theo hướng v) và mép ngoài đuôi móc (theo hướng vTail)
            double denom = v.X * vTail.Y - v.Y * vTail.X;
            if (Math.Abs(denom) > 1e-4)
            {
                Vector delta = pTailOuter - pBarOuter;
                double t = (delta.X * vTail.Y - delta.Y * vTail.X) / denom;
                return pBarOuter + v * t;
            }

            return isStart ? (pBase - v * rOut - uSide * halfT) : (pBase + v * rOut - uSide * halfT);
        }

        private static void DrawHook(
            DrawingContext dc,
            Point pBase,
            Vector vBar,
            RebarHookInfo hook,
            Dictionary<string, double>? legFactors,
            double dimOffset,
            bool isStart,
            Point shapeCenter,
            Dictionary<string, double>? customDimOffsets = null,
            string? selectedDimLabel = null,
            List<DimHitInfo>? outHitInfos = null,
            double fontSize = 28.0)
        {
            if (hook == null || !hook.HasHook) return;

            double thickness = BarThickness; // 15.0
            double halfT = thickness / 2.0;

            // Đường kính uốn trong = 2.0 mm trên Schedule ~ 31.5 px trên canvas
            double dIn = 31.5;
            double rIn = dIn / 2.0; // 15.75
            double rTim = rIn + halfT; // 26.75
            double rOut = rTim + halfT; // 37.75

            double hookAngle = hook.HookAngleRad > 0.05 ? hook.HookAngleRad : Math.PI;

            // Vector đơn vị của thân thép tại vị trí hook (theo chiều từ Start đến End)
            Vector v = vBar;
            if (v.Length < 1e-4) v = new Vector(1, 0);
            else v.Normalize();

            // Vector vuông góc theo chiều chạy thân thép (X sang phải, Y xuống dưới trong WPF)
            Vector uLeft = new Vector(v.Y, -v.X);
            Vector uRight = new Vector(-v.Y, v.X);
            Vector uSide = hook.Orientation.Equals("Left", StringComparison.OrdinalIgnoreCase) ? uLeft : uRight;

            // Tâm của cung uốn (Center)
            Point cCenter = pBase + uSide * rTim;

            // Góc bắt đầu tại pBase
            double phi0 = Math.Atan2(pBase.Y - cCenter.Y, pBase.X - cCenter.X);

            // Chiều quay của cung tròn:
            // Tại Start: rẽ từ -v sang uSide
            // Tại End: rẽ từ +v sang uSide
            double sweepSign = isStart
                ? (hook.Orientation.Equals("Left", StringComparison.OrdinalIgnoreCase) ? 1.0 : -1.0)
                : (hook.Orientation.Equals("Left", StringComparison.OrdinalIgnoreCase) ? -1.0 : 1.0);

            int steps = 16;
            var arcOuterPts = new List<Point>();
            var arcInnerPts = new List<Point>();
            Point p1 = pBase; // Điểm 1: Cuối cung uốn

            for (int s = 0; s <= steps; s++)
            {
                double frac = s / (double)steps;
                double ang = phi0 + sweepSign * hookAngle * frac;
                Vector dirFromCenter = new Vector(Math.Cos(ang), Math.Sin(ang));

                Point ptOut = cCenter + dirFromCenter * rOut;
                Point ptIn = cCenter + dirFromCenter * rIn;
                Point ptMid = cCenter + dirFromCenter * rTim;

                arcOuterPts.Add(ptOut);
                arcInnerPts.Add(ptIn);
                if (s == steps) p1 = ptMid;
            }

            // Vector tiếp tuyến tại Điểm 1 (hướng của đuôi móc)
            double endAng = phi0 + sweepSign * hookAngle;
            Vector vTail = (sweepSign > 0)
                ? new Vector(-Math.Sin(endAng), Math.Cos(endAng))
                : new Vector(Math.Sin(endAng), -Math.Cos(endAng));
            vTail.Normalize();

            // Vector vuông góc với đuôi móc
            Vector uTailNorm = new Vector(vTail.Y, -vTail.X);

            // Chiều dài đoạn định danh số 5 (Tangent Hook Length)
            double factor = 1.0;
            if (legFactors != null)
            {
                if (!string.IsNullOrEmpty(hook.Label) && legFactors.TryGetValue(hook.Label, out double fVal)) factor = fVal;
                else if (legFactors.TryGetValue(isStart ? "StartHook" : "EndHook", out double fHook)) factor = fHook;
            }
            if (factor <= 0.05) factor = 1.0;

            double baseTangentLen = 75.0;
            double totalLen5 = Math.Max(35.0, baseTangentLen * factor);
            double tailLen = Math.Max(12.0, totalLen5 - rTim);

            // Điểm 2: Đầu mút cắt cuối cùng của đuôi móc (chỉ có điểm 2 chạy khi kéo slider!)
            Point p2 = p1 + vTail * tailLen;

            // Đỉnh ngoài tiếp tuyến của vòm cong (Apex)
            double phiApex = phi0 + sweepSign * Math.Min(hookAngle, Math.PI / 2.0);
            Point pApex = cCenter + new Vector(Math.Cos(phiApex), Math.Sin(phiApex)) * rOut;

            // Hai điểm mép cắt ở đầu mút số 2
            Point p2Out = p2 + uTailNorm * (sweepSign > 0 ? halfT : -halfT);
            Point p2In = p2 - uTailNorm * (sweepSign > 0 ? halfT : -halfT);

            // 1. VẼ THÂN MÓC RỖNG (CUNG UỐN + ĐUÔI MÓC)
            // 1.1. Fill trắng ruột móc khép kín (không viền)
            var hookFillGeo = new StreamGeometry();
            using (var ctx = hookFillGeo.Open())
            {
                ctx.BeginFigure(arcOuterPts[0], true, true);
                for (int i = 1; i < arcOuterPts.Count; i++) ctx.LineTo(arcOuterPts[i], true, false);
                ctx.LineTo(p2Out, true, false);
                ctx.LineTo(p2In, true, false);
                ctx.LineTo(arcInnerPts.Last(), true, false);
                for (int i = arcInnerPts.Count - 2; i >= 0; i--) ctx.LineTo(arcInnerPts[i], true, false);
            }
            dc.DrawGeometry(Brushes.White, null, hookFillGeo);

            // 1.2. Stroke 2 mép hông của hook (không vẽ nét nối ngang tại pBase để hoàn toàn liền mạch với thân thép)
            var outlinePen = new Pen(Brushes.Black, BarOutlineWidth) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            // Mép ngoài của hook: từ arcOuterPts[0] tới p2Out
            var outerGeo = new StreamGeometry();
            using (var ctx = outerGeo.Open())
            {
                ctx.BeginFigure(arcOuterPts[0], false, false);
                for (int i = 1; i < arcOuterPts.Count; i++) ctx.LineTo(arcOuterPts[i], true, false);
                ctx.LineTo(p2Out, true, false);
            }
            dc.DrawGeometry(null, outlinePen, outerGeo);

            // Mép trong của hook: từ arcInnerPts[0] tới p2In
            var innerGeo = new StreamGeometry();
            using (var ctx = innerGeo.Open())
            {
                ctx.BeginFigure(arcInnerPts[0], false, false);
                for (int i = 1; i < arcInnerPts.Count; i++) ctx.LineTo(arcInnerPts[i], true, false);
                ctx.LineTo(p2In, true, false);
            }
            dc.DrawGeometry(null, outlinePen, innerGeo);

            // Vạch chặn đen đặc ở đầu mút số 2 (đầu mút cắt của đuôi móc)
            double capW = 5.5;
            var capPen = new Pen(Brushes.Black, capW);
            dc.DrawLine(capPen, p2In, p2Out);

            // 2. VẼ ĐƯỜNG KÍCH THƯỚC DIM (ĐOẠN SỐ 5)
            // 2. Váº¼ ÄÆ¯á»œNG KÃCH THÆ¯á»šC DIM (ÄOáº N Äá»ŠNH DANH HOOK)
            string label = string.IsNullOrEmpty(hook.Label) ? (isStart ? "D" : "E") : hook.Label;
            double hookOffset = Math.Max(25.0, Math.Min(150.0, dimOffset));
            if (customDimOffsets != null && customDimOffsets.TryGetValue(label, out double cOffset))
            {
                hookOffset = Math.Max(-300.0, cOffset);
            }
            double actualDimOffset = hookOffset;

            bool isSelected = !string.IsNullOrEmpty(selectedDimLabel) &&
                              string.Equals(selectedDimLabel, label, StringComparison.OrdinalIgnoreCase);

            Vector nDim = uTailNorm;
            Point testDimPt = p1 + nDim * 40.0;
            Point testDimAlt = p1 - nDim * 40.0;
            if ((testDimAlt - shapeCenter).LengthSquared > (testDimPt - shapeCenter).LengthSquared)
            {
                nDim = -nDim;
            }

            // GiÃ³ng song song vá»›i vTail
            Point baseLine = p1 + nDim * (halfT + actualDimOffset);

            // Xá»­ lÃ½ gÃ³c uá»‘n:
            // - Náº¿u gÃ³c uá»‘n <= 90 Ä‘á»™: Äo tá»« Äiá»ƒm C (giao Ä‘iá»ƒm mÃ©p ngoÃ i thÃ¢n thÃ©p vÃ  mÃ©p ngoÃ i Ä‘uÃ´i mÃ³c)
            // - Náº¿u gÃ³c uá»‘n > 90 Ä‘á»™ Ä‘áº¿n 180 Ä‘á»™: Äo tá»« Ä‘á»‰nh vÃ²m uá»‘n (Apex)
            bool isAngleSmall = hookAngle <= (Math.PI / 2.0 + 0.05);
            Point pStartRef = isAngleSmall ? CalculateHookPointC(pBase, vBar, hook, isStart) : pApex;

            double projStart = Vector.Multiply(pStartRef - p1, vTail);
            double proj2 = Vector.Multiply(p2 - p1, vTail);

            Point dStart = baseLine + vTail * Math.Min(projStart, proj2);
            Point dEnd = baseLine + vTail * Math.Max(projStart, proj2);

            var dimPen = new Pen(new SolidColorBrush(Color.FromRgb(40, 40, 40)), 1.4);
            var activeDimPen = isSelected ? new Pen(new SolidColorBrush(Color.FromRgb(0, 102, 204)), 2.6) : dimPen;
            Brush arrowBrush = isSelected ? new SolidColorBrush(Color.FromRgb(0, 102, 204)) : Brushes.Black;
            Brush textBrush = isSelected ? new SolidColorBrush(Color.FromRgb(0, 102, 204)) : Brushes.Black;

            if (isSelected)
            {
                var haloPen = new Pen(new SolidColorBrush(Color.FromArgb(90, 0, 120, 215)), 9.0);
                dc.DrawLine(haloPen, dStart, dEnd);
            }

            if (isAngleSmall)
            {
                dc.DrawLine(activeDimPen, pStartRef, dStart + nDim * 4.0);
            }
            else
            {
                dc.DrawLine(activeDimPen, pApex + nDim * (halfT + 2.0), dStart + nDim * 4.0);
            }
            dc.DrawLine(activeDimPen, p2 + nDim * (halfT + 2.0), dEnd + nDim * 4.0);
            dc.DrawLine(activeDimPen, dStart, dEnd);

            Vector uDim = dEnd - dStart;
            double lDim = uDim.Length;
            if (lDim > 5.0)
            {
                uDim.Normalize();
                double arrowLen = Math.Min(15.0, lDim / 2.8);
                DrawArrowhead(dc, dStart, uDim, arrowLen, arrowLen * 0.28, arrowBrush);
                DrawArrowhead(dc, dEnd, -uDim, arrowLen, arrowLen * 0.28, arrowBrush);
            }

            Point midDim = new Point((dStart.X + dEnd.X) / 2.0, (dStart.Y + dEnd.Y) / 2.0);
            Vector vAbove = new Vector(0, -1);
            if (lDim > 0.001)
            {
                Vector uRead = (dEnd - dStart) / lDim;
                if (uRead.X < -0.001 || (Math.Abs(uRead.X) <= 0.001 && uRead.Y > 0))
                {
                    uRead = -uRead;
                }
                vAbove = new Vector(uRead.Y, -uRead.X);
            }
            double textGap = fontSize * 0.55 + 4.0;
            Point textPos = midDim + vAbove * textGap;
            DrawTextLabel(dc, label, textPos, fontSize, textBrush);

            outHitInfos?.Add(new DimHitInfo
            {
                Label = label,
                D1 = dStart,
                D2 = dEnd,
                MidDim = textPos,
                Normal = nDim,
                CurrentOffset = actualDimOffset,
                IsHook = true
            });
        }

        private static void DrawHollowBarWithFillet(DrawingContext dc, List<Point> pts, double thickness, double nominalR, bool hasStartHook = false, bool hasEndHook = false)
        {
            double halfT = thickness / 2.0;
            int n = pts.Count;
            if (n < 2) return;

            var leftContour = new List<Point>();
            var rightContour = new List<Point>();

            for (int i = 0; i < n; i++)
            {
                if (i == 0)
                {
                    Vector d = pts[1] - pts[0];
                    d.Normalize();
                    Vector norm = new Vector(-d.Y, d.X);
                    leftContour.Add(pts[0] + norm * halfT);
                    rightContour.Add(pts[0] - norm * halfT);
                    continue;
                }
                if (i == n - 1)
                {
                    Vector d = pts[n - 1] - pts[n - 2];
                    d.Normalize();
                    Vector norm = new Vector(-d.Y, d.X);
                    leftContour.Add(pts[n - 1] + norm * halfT);
                    rightContour.Add(pts[n - 1] - norm * halfT);
                    continue;
                }

                // Các góc uốn thông thường (bo tròn Fillet chuẩn)
                Point prev = pts[i - 1];
                Point curr = pts[i];
                Point next = pts[i + 1];

                Vector v1 = curr - prev;
                Vector v2 = next - curr;
                double len1 = v1.Length;
                double len2 = v2.Length;
                Vector normU1 = v1 / len1;
                Vector normU2 = v2 / len2;

                double normCross = normU1.X * normU2.Y - normU1.Y * normU2.X;
                double dot = Math.Max(-1.0, Math.Min(1.0, normU1.X * normU2.X + normU1.Y * normU2.Y));
                double turnAngle = Math.Acos(dot);

                if (Math.Abs(normCross) < 1e-4 || turnAngle < 0.05)
                {
                    Vector norm = new Vector(-normU1.Y, normU1.X);
                    leftContour.Add(curr + norm * halfT);
                    rightContour.Add(curr - norm * halfT);
                    continue;
                }

                // Tính toán góc lượn tròn (Fillet)
                double halfTurn = turnAngle / 2.0;
                double maxT = 0.45 * Math.Min(len1, len2);
                double T = nominalR * Math.Tan(halfTurn);
                double R = nominalR;
                if (T > maxT)
                {
                    T = maxT;
                    R = T / Math.Tan(halfTurn);
                }

                Point t1 = curr - normU1 * T;
                Point t2 = curr + normU2 * T;

                Vector norm1 = normCross > 0 ? new Vector(-normU1.Y, normU1.X) : new Vector(normU1.Y, -normU1.X);
                Point cCenter = t1 + norm1 * R;

                double cROuter = R + halfT;
                double cRInner = Math.Max(R - halfT, 4.0);

                int cSteps = 12;
                double cStartAng = Math.Atan2(t1.Y - cCenter.Y, t1.X - cCenter.X);
                double cEndAng = Math.Atan2(t2.Y - cCenter.Y, t2.X - cCenter.X);

                double cDiff = cEndAng - cStartAng;
                while (cDiff > Math.PI) cDiff -= 2 * Math.PI;
                while (cDiff < -Math.PI) cDiff += 2 * Math.PI;

                if (normCross > 0)
                {
                    // Cua phải (Clockwise trên màn hình WPF): góc phải tăng (diff > 0)
                    if (cDiff < 0) cDiff += 2 * Math.PI;
                    for (int s = 0; s <= cSteps; s++)
                    {
                        double ang = cStartAng + cDiff * (s / (double)cSteps);
                        leftContour.Add(new Point(cCenter.X + cRInner * Math.Cos(ang), cCenter.Y + cRInner * Math.Sin(ang)));
                        rightContour.Add(new Point(cCenter.X + cROuter * Math.Cos(ang), cCenter.Y + cROuter * Math.Sin(ang)));
                    }
                }
                else
                {
                    // Cua trái (Counter-Clockwise trên màn hình WPF): góc phải giảm (diff < 0)
                    if (cDiff > 0) cDiff -= 2 * Math.PI;
                    for (int s = 0; s <= cSteps; s++)
                    {
                        double ang = cStartAng + cDiff * (s / (double)cSteps);
                        leftContour.Add(new Point(cCenter.X + cROuter * Math.Cos(ang), cCenter.Y + cROuter * Math.Sin(ang)));
                        rightContour.Add(new Point(cCenter.X + cRInner * Math.Cos(ang), cCenter.Y + cRInner * Math.Sin(ang)));
                    }
                }
            }

            // 1. Fill trắng ruột thanh thép khép kín (không viền)
            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                ctx.BeginFigure(leftContour[0], true, true);
                for (int i = 1; i < leftContour.Count; i++) ctx.LineTo(leftContour[i], true, false);
                for (int i = rightContour.Count - 1; i >= 0; i--) ctx.LineTo(rightContour[i], true, false);
            }
            dc.DrawGeometry(Brushes.White, null, fillGeo);

            // 2. Stroke 2 mép hông riêng biệt (mở, không khép ngang ở 2 đầu)
            var outlinePen = new Pen(Brushes.Black, BarOutlineWidth) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            var leftGeo = new StreamGeometry();
            using (var ctx = leftGeo.Open())
            {
                ctx.BeginFigure(leftContour[0], false, false);
                for (int i = 1; i < leftContour.Count; i++) ctx.LineTo(leftContour[i], true, false);
            }
            dc.DrawGeometry(null, outlinePen, leftGeo);

            var rightGeo = new StreamGeometry();
            using (var ctx = rightGeo.Open())
            {
                ctx.BeginFigure(rightContour[0], false, false);
                for (int i = 1; i < rightContour.Count; i++) ctx.LineTo(rightContour[i], true, false);
            }
            dc.DrawGeometry(null, outlinePen, rightGeo);

            // 3. Hai vạch chặn đen đặc ở 2 đầu thanh thép (CHỈ vẽ khi KHÔNG có hook)
            double capW = 5.5;
            var capPen = new Pen(Brushes.Black, capW);
            if (!hasStartHook) dc.DrawLine(capPen, leftContour[0], rightContour[0]);
            if (!hasEndHook) dc.DrawLine(capPen, leftContour.Last(), rightContour.Last());
        }

        private static void DrawArrowhead(DrawingContext dc, Point tip, Vector dir, double len = 16.0, double halfW = 4.5, Brush? fillBrush = null)
        {
            dir.Normalize();
            Vector normal = new Vector(-dir.Y, dir.X);

            Point pBase = tip + dir * len;
            Point p1 = pBase + normal * halfW;
            Point p2 = pBase - normal * halfW;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(tip, true, true);
                ctx.LineTo(p1, false, false);
                ctx.LineTo(p2, false, false);
            }
            dc.DrawGeometry(fillBrush ?? Brushes.Black, null, geo);
        }

        private static void DrawTextLabel(DrawingContext dc, string text, Point center, double fontSize = 30.0, Brush? textBrush = null)
        {
            var typeface = new Typeface(new FontFamily("Arial"), FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
            var formattedText = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                textBrush ?? Brushes.Black,
                1.0);

            double textW = formattedText.Width;
            double textH = formattedText.Height;

            Point origin = new Point(center.X - textW / 2.0, center.Y - textH / 2.0);

            // Nền trắng nhỏ gọn chỉ che nền xung quanh chữ
            var maskRect = new Rect(origin.X - 3.0, origin.Y - 1.0, textW + 6.0, textH + 2.0);
            dc.DrawRectangle(Brushes.White, null, maskRect);

            dc.DrawText(formattedText, origin);
        }

        private static void DrawEmptyPlaceholder(DrawingContext dc, string shapeName)
        {
            var typeface = new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var text = new FormattedText(
                $"Shape {shapeName}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                24.0,
                Brushes.Gray,
                1.0);

            dc.DrawText(text, new Point((CanvasWidth - text.Width) / 2.0, (CanvasHeight - text.Height) / 2.0));
        }

        private static string GetSafeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return name.Trim();
        }
    }
}
