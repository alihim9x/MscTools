using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    public class CogMakerService
    {
        private readonly Document _doc;

        // Bộ nhớ tạm trong phiên làm việc: Ghi nhớ loại Detail Item COG được nhận diện hoặc chọn gần nhất
        public static string? LastUsedSymbolName { get; set; }

        public CogMakerService(Document doc)
        {
            _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        }

        #region 1. Nhận Diện Từ Khóa Ký Hiệu COG

        /// <summary>
        /// Kiểm tra một chuỗi tên có chứa các từ khóa quy ước COG không (không phân biệt hoa/thường).
        /// Từ khóa quy ước: "COG", "CG", "Center of Gravity".
        /// </summary>
        public static bool IsCogName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            return name.IndexOf("COG", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("CG", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Center of Gravity", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Kiểm tra một Detail Item (FamilyInstance) có phải là ký hiệu COG hay không (dựa vào Tên Family hoặc Tên Type).
        /// </summary>
        public static bool IsCogDetailItem(FamilyInstance? fi)
        {
            if (fi?.Symbol == null) return false;

            string famName = fi.Symbol.Family?.Name ?? string.Empty;
            string typeName = fi.Symbol.Name ?? string.Empty;

            return IsCogName(famName) || IsCogName(typeName);
        }

        #endregion

        #region 2. Danh Sách Detail Item & Thống Kê Riêng Cho Các Ký Hiệu COG Được Nhận Diện

        /// <summary>
        /// Lấy toàn bộ FamilySymbol của Detail Item trong dự án, sau đó:
        /// 1. Nhận diện các Detail Item thỏa mãn từ khóa COG/CG/Center of Gravity trước.
        /// 2. CHỈ thống kê số lần sử dụng cho riêng các ký hiệu COG được nhận diện (nếu có 2 loại trở lên)
        ///    chứ không thống kê toàn bộ các Detail Item khác trong dự án.
        /// </summary>
        public List<DetailItemSymbolItem> GetAvailableDetailItemSymbols()
        {
            var symbols = new FilteredElementCollector(_doc)
                .OfCategory(BuiltInCategory.OST_DetailComponents)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .ToList();

            var result = new List<DetailItemSymbolItem>();
            foreach (var sym in symbols)
            {
                string famName = sym.Family?.Name ?? "Unnamed";
                string typeName = sym.Name ?? "Default";
                bool isLikelyCog = IsCogName(famName) || IsCogName(typeName);

                result.Add(new DetailItemSymbolItem(sym.Id, famName, typeName, isLikelyCog));
            }

            // Bước 1: Nhận diện các Detail Item là ứng viên COG trước
            var cogCandidates = result.Where(s => s.IsLikelyCog).ToList();

            // Bước 2: Chỉ khi có 2 ứng viên COG trở lên, mới đi thống kê số lần sử dụng của riêng các ứng viên này
            if (cogCandidates.Count > 1)
            {
                var candidateSymbolIds = new HashSet<ElementId>(cogCandidates.Select(c => c.SymbolId));

                // Chỉ quét và đếm các instance thuộc về các candidate COG này trong dự án
                var instances = new FilteredElementCollector(_doc)
                    .OfCategory(BuiltInCategory.OST_DetailComponents)
                    .OfClass(typeof(FamilyInstance))
                    .Cast<FamilyInstance>()
                    .Where(fi => candidateSymbolIds.Contains(fi.GetTypeId()))
                    .ToList();

                var usageDict = instances
                    .GroupBy(fi => fi.GetTypeId())
                    .ToDictionary(g => g.Key, g => g.Count());

                foreach (var cog in cogCandidates)
                {
                    if (usageDict.TryGetValue(cog.SymbolId, out int count))
                    {
                        cog.UsageCount = count;
                    }
                }
            }

            return result.OrderBy(s => s.FamilyName).ThenBy(s => s.TypeName).ToList();
        }

        /// <summary>
        /// Tìm loại Detail Item COG tối ưu nhất trong danh sách nhận diện được:
        /// 1. Nếu có nhiều loại thỏa mãn từ khóa COG: Lấy loại có số lần sử dụng nhiều nhất trong dự án.
        /// 2. Nếu số lần sử dụng bằng nhau: Lấy loại xuất hiện đầu tiên trong danh sách nhận diện được.
        /// </summary>
        public static DetailItemSymbolItem? GetBestCandidateCogSymbol(List<DetailItemSymbolItem> symbols)
        {
            if (symbols == null || symbols.Count == 0) return null;

            var cogCandidates = symbols.Where(s => s.IsLikelyCog).ToList();
            if (cogCandidates.Count == 0)
            {
                return symbols.FirstOrDefault();
            }

            if (cogCandidates.Count == 1)
            {
                return cogCandidates[0];
            }

            // Sắp xếp giảm dần theo số lần sử dụng của riêng các ứng viên COG.
            // Do LINQ OrderByDescending là stable sort nên nếu UsageCount bằng nhau sẽ giữ nguyên thứ tự phần tử đầu tiên.
            return cogCandidates.OrderByDescending(s => s.UsageCount).First();
        }

        /// <summary>
        /// Nạp Family Detail Item COG mặc định (MSC_DI_COG.rfa) vào dự án.
        /// Tìm file vật lý trong Resources/Families hoặc trích xuất từ Embedded Resource trong Assembly.
        /// </summary>
        public (bool Success, Family? LoadedFamily, string Message) LoadDefaultCogFamily()
        {
            string rfaFileName = "MSC_DI_COG.rfa";

            // 1. Kiểm tra các đường dẫn file vật lý
            string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            string localPath1 = Path.Combine(assemblyDir, "Resources", "Families", rfaFileName);
            string localPath2 = Path.Combine(assemblyDir, rfaFileName);
            string sourceDevPath = @"C:\Users\924002\OneDrive - Haskoning\Desktop\Addin Revit\Resources\Families\" + rfaFileName;

            string fileToLoad = string.Empty;
            if (File.Exists(localPath1)) fileToLoad = localPath1;
            else if (File.Exists(localPath2)) fileToLoad = localPath2;
            else if (File.Exists(sourceDevPath)) fileToLoad = sourceDevPath;

            // 2. Nếu không tìm thấy file vật lý, trích xuất từ Embedded Resource ra thư mục tạm %TEMP%
            if (string.IsNullOrEmpty(fileToLoad) || !File.Exists(fileToLoad))
            {
                try
                {
                    var assembly = Assembly.GetExecutingAssembly();
                    string? resourceName = assembly.GetManifestResourceNames()
                        .FirstOrDefault(r => r.EndsWith(rfaFileName, StringComparison.OrdinalIgnoreCase));

                    if (!string.IsNullOrEmpty(resourceName))
                    {
                        using var stream = assembly.GetManifestResourceStream(resourceName);
                        if (stream != null)
                        {
                            string tempDir = Path.Combine(Path.GetTempPath(), "MscTools_Families");
                            Directory.CreateDirectory(tempDir);
                            string tempFilePath = Path.Combine(tempDir, rfaFileName);

                            using (var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write))
                            {
                                stream.CopyTo(fs);
                            }
                            fileToLoad = tempFilePath;
                        }
                    }
                }
                catch (Exception ex)
                {
                    return (false, null, $"Lỗi khi trích xuất ký hiệu nhúng: {ex.Message}");
                }
            }

            if (string.IsNullOrEmpty(fileToLoad) || !File.Exists(fileToLoad))
            {
                return (false, null, $"Không tìm thấy file mẫu '{rfaFileName}'.");
            }

            // 3. Thực hiện nạp Family vào Revit Document
            try
            {
                Family? loadedFam = null;
                using (var tx = new Transaction(_doc, "Nạp Family Detail Item COG"))
                {
                    tx.Start();
                    bool loaded = _doc.LoadFamily(fileToLoad, out loadedFam);
                    if (!loaded || loadedFam == null)
                    {
                        // Nếu đã nạp từ trước, tìm lại trong Document
                        string famNameNoExt = Path.GetFileNameWithoutExtension(rfaFileName);
                        loadedFam = new FilteredElementCollector(_doc)
                            .OfClass(typeof(Family))
                            .Cast<Family>()
                            .FirstOrDefault(f => string.Equals(f.Name, famNameNoExt, StringComparison.OrdinalIgnoreCase));
                    }
                    tx.Commit();
                }

                if (loadedFam != null)
                {
                    return (true, loadedFam, $"Đã nạp thành công Family '{loadedFam.Name}' vào dự án.");
                }
                else
                {
                    return (false, null, $"Không thể nạp file '{rfaFileName}' vào dự án.");
                }
            }
            catch (Exception ex)
            {
                return (false, null, $"Lỗi khi nạp Family vào Revit: {ex.Message}");
            }
        }

        #endregion

        #region 3. Tính Toán Trọng Tâm Hình Học (Volumetric Centroid)

        /// <summary>
        /// Tính toán trọng tâm thể tích (Volumetric Centroid) 3D của đối tượng dựa trên các khối Solid thực tế.
        /// </summary>
        public (XYZ CogPoint, double VolumeM3) ComputeVolumetricCog(Element elem)
        {
            if (elem == null) return (XYZ.Zero, 0);

            var opt = new Options
            {
                ComputeReferences = false,
                DetailLevel = ViewDetailLevel.Fine,
                IncludeNonVisibleObjects = false
            };

            var geomElem = elem.get_Geometry(opt);
            var solids = ExtractSolids(geomElem);

            XYZ totalCentroidTimesVolume = XYZ.Zero;
            double totalVolumeFeet3 = 0.0;

            foreach (var solid in solids)
            {
                try
                {
                    if (solid != null && solid.Volume > 1e-6)
                    {
                        XYZ centroid = solid.ComputeCentroid();
                        double vol = solid.Volume;

                        totalCentroidTimesVolume += centroid * vol;
                        totalVolumeFeet3 += vol;
                    }
                }
                catch
                {
                    // Một số solid phức tạp có thể không tính được centroid qua API, bỏ qua để tránh crash
                }
            }

            XYZ cogPoint;
            if (totalVolumeFeet3 > 1e-6)
            {
                cogPoint = totalCentroidTimesVolume / totalVolumeFeet3;
            }
            else
            {
                // Fallback nếu không có Solid: Dùng tâm của BoundingBox
                var bbox = elem.get_BoundingBox(null);
                if (bbox != null)
                {
                    cogPoint = (bbox.Min + bbox.Max) * 0.5;
                }
                else if (elem.Location is LocationPoint lp)
                {
                    cogPoint = lp.Point;
                }
                else
                {
                    cogPoint = XYZ.Zero;
                }
            }

            // Chuyển đổi feet khối sang mét khối: 1 ft³ = 0.028316846592 m³
            double volumeM3 = totalVolumeFeet3 * 0.028316846592;

            return (cogPoint, volumeM3);
        }

        private static List<Solid> ExtractSolids(GeometryElement? geomElem)
        {
            var result = new List<Solid>();
            if (geomElem == null) return result;

            foreach (GeometryObject obj in geomElem)
            {
                if (obj is Solid solid && solid.Volume > 1e-6)
                {
                    result.Add(solid);
                }
                else if (obj is GeometryInstance inst)
                {
                    // Bóc tách hình học của Instance (đã áp dụng Transform tọa độ thế giới)
                    var instGeom = inst.GetInstanceGeometry();
                    if (instGeom != null)
                    {
                        result.AddRange(ExtractSolids(instGeom));
                    }
                }
            }

            return result;
        }

        #endregion

        #region 4. Chiếu Tọa Độ Lên Mặt Phẳng Của View (Plan & Section)

        /// <summary>
        /// Chiếu vuông góc điểm 3D COG lên mặt phẳng làm việc của Active View (Hỗ trợ Mặt bằng, Mặt trần, Mặt cắt ngang/đứng, Mặt đứng).
        /// </summary>
        public static XYZ ProjectPointToViewPlane(View view, XYZ point)
        {
            if (view == null) return point;

            XYZ normal = view.ViewDirection;
            if (normal == null || normal.IsAlmostEqualTo(XYZ.Zero))
            {
                return point;
            }

            normal = normal.Normalize();
            XYZ origin = view.Origin;

            // Khoảng cách theo phương pháp tuyến từ origin tới điểm COG
            double dist = (point - origin).DotProduct(normal);

            // Điểm chiếu vuông góc nằm chính xác trên mặt phẳng quan sát của View
            XYZ projected = point - dist * normal;
            return projected;
        }

        #endregion

        #region 5. Tìm Detail Item COG Đã Có Trong Active View

        /// <summary>
        /// Quét và tìm xem trong Active View đã có Detail Item COG nào thuộc về đối tượng targetElem hay chưa.
        /// Sử dụng phạm vi footprint 2D được trích xuất trực tiếp từ các đỉnh của khối Solid thực tế (Fine Detail)
        /// kết hợp dung sai viền tối thiểu 5mm (chỉ bù sai số tính toán số thực).
        /// Nếu cấu kiện bị dời đi xa hoặc ký hiệu bị kéo ra ngoài mép cấu kiện, hàm sẽ trả về null (để đặt mới CoG).
        /// Có hỗ trợ loại trừ các Detail Item đã được ghép cặp với đối tượng khác để đảm bảo tính 1-đối-1.
        /// </summary>
        public FamilyInstance? FindExistingCogDetailItem(
            View view, 
            Element targetElem, 
            XYZ projectedCog, 
            ISet<ElementId>? excludedDetailItemIds = null)
        {
            if (view == null || targetElem == null) return null;

            // Quét toàn bộ Detail Item trong Active View
            var detailItems = new FilteredElementCollector(_doc, view.Id)
                .OfCategory(BuiltInCategory.OST_DetailComponents)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(fi => IsCogDetailItem(fi) && (excludedDetailItemIds == null || !excludedDetailItemIds.Contains(fi.Id)))
                .ToList();

            if (detailItems.Count == 0) return null;

            XYZ viewRight = view.RightDirection.Normalize();
            XYZ viewUp = view.UpDirection.Normalize();

            double uMin = double.MaxValue;
            double uMax = double.MinValue;
            double vMin = double.MaxValue;
            double vMax = double.MinValue;
            bool hasSolidVertices = false;

            // 1. Trích xuất các đỉnh thực tế từ các khối Solid 3D (Fine Detail)
            try
            {
                var opt = new Options
                {
                    ComputeReferences = false,
                    DetailLevel = ViewDetailLevel.Fine,
                    IncludeNonVisibleObjects = false
                };

                var geomElem = targetElem.get_Geometry(opt);
                var solids = ExtractSolids(geomElem);

                foreach (var solid in solids)
                {
                    if (solid == null || solid.Volume <= 1e-6) continue;

                    foreach (Edge edge in solid.Edges)
                    {
                        var pts = edge.Tessellate();
                        if (pts == null) continue;

                        foreach (var pt in pts)
                        {
                            XYZ rel = pt - projectedCog;
                            double u = rel.DotProduct(viewRight);
                            double v = rel.DotProduct(viewUp);

                            if (u < uMin) uMin = u;
                            if (u > uMax) uMax = u;
                            if (v < vMin) vMin = v;
                            if (v > vMax) vMax = v;
                            hasSolidVertices = true;
                        }
                    }
                }
            }
            catch
            {
                hasSolidVertices = false;
            }

            // 2. Fallback nếu cấu kiện không trích xuất được Solid (ví dụ đối tượng rỗng hoặc đặc thù)
            if (!hasSolidVertices)
            {
                var bbox = targetElem.get_BoundingBox(view) ?? targetElem.get_BoundingBox(null);
                if (bbox != null)
                {
                    XYZ bMin = bbox.Min;
                    XYZ bMax = bbox.Max;
                    XYZ[] corners = new XYZ[]
                    {
                        new XYZ(bMin.X, bMin.Y, bMin.Z),
                        new XYZ(bMin.X, bMin.Y, bMax.Z),
                        new XYZ(bMin.X, bMax.Y, bMin.Z),
                        new XYZ(bMin.X, bMax.Y, bMax.Z),
                        new XYZ(bMax.X, bMin.Y, bMin.Z),
                        new XYZ(bMax.X, bMin.Y, bMax.Z),
                        new XYZ(bMax.X, bMax.Y, bMin.Z),
                        new XYZ(bMax.X, bMax.Y, bMax.Z)
                    };

                    foreach (var pt in corners)
                    {
                        XYZ rel = pt - projectedCog;
                        double u = rel.DotProduct(viewRight);
                        double v = rel.DotProduct(viewUp);

                        if (u < uMin) uMin = u;
                        if (u > uMax) uMax = u;
                        if (v < vMin) vMin = v;
                        if (v > vMax) vMax = v;
                        hasSolidVertices = true;
                    }
                }
            }

            if (!hasSolidVertices)
            {
                // Fallback cuối cùng nếu không lấy được bất kỳ hình học nào: bán kính 100 mm quanh projectedCog
                const double fallbackRadius = 100.0 / 304.8;
                FamilyInstance? fallbackMatch = null;
                double minD = double.MaxValue;
                foreach (var fi in detailItems)
                {
                    if (fi.Location is LocationPoint lp)
                    {
                        XYZ diff = lp.Point - projectedCog;
                        double u = diff.DotProduct(viewRight);
                        double v = diff.DotProduct(viewUp);
                        double d = Math.Sqrt(u * u + v * v);
                        if (d <= fallbackRadius && d < minD)
                        {
                            minD = d;
                            fallbackMatch = fi;
                        }
                    }
                }
                return fallbackMatch;
            }

            // Dung sai viền (margin) cực nhỏ: 5 mm = 5.0 / 304.8 feet (~0.0164 feet)
            // Chỉ dùng để bù sai số làm tròn số thực, không cho phép ký hiệu vươn ra ngoài mép cấu kiện
            const double margin = 5.0 / 304.8;
            uMin -= margin;
            uMax += margin;
            vMin -= margin;
            vMax += margin;

            FamilyInstance? bestMatch = null;
            double minDistance = double.MaxValue;

            foreach (var fi in detailItems)
            {
                if (fi.Location is LocationPoint lp)
                {
                    XYZ diff = lp.Point - projectedCog;
                    double uP = diff.DotProduct(viewRight);
                    double vP = diff.DotProduct(viewUp);

                    // Chỉ chấp nhận ký hiệu COG nếu nằm trong phạm vi footprint 2D (+margin 5mm) của đối tượng
                    if (uP >= uMin && uP <= uMax && vP >= vMin && vP <= vMax)
                    {
                        double inPlaneDist = Math.Sqrt(uP * uP + vP * vP);
                        if (inPlaneDist < minDistance)
                        {
                            minDistance = inPlaneDist;
                            bestMatch = fi;
                        }
                    }
                }
            }

            return bestMatch;
        }

        #endregion

        #region 6. Đặt Mới Hoặc Tự Động Dời Detail Item COG

        /// <summary>
        /// Thực thi đặt mới hoặc dời ký hiệu COG cho danh sách các đối tượng.
        /// </summary>
        public (int PlacedCount, int MovedCount, int CorrectCount, string Message) ExecutePlacement(
            View view,
            List<CogElementItem> items,
            ElementId selectedSymbolId)
        {
            if (view == null)
                return (0, 0, 0, "Không tìm thấy Active View.");

            if (items == null || items.Count == 0)
                return (0, 0, 0, "Không có đối tượng nào được chọn.");

            var symbol = _doc.GetElement(selectedSymbolId) as FamilySymbol;
            if (symbol == null)
                return (0, 0, 0, "Vui lòng chọn loại Detail Item hợp lệ.");

            int placed = 0;
            int moved = 0;
            int correct = 0;

            try
            {
                using (var tx = new Transaction(_doc, "CoG Maker - Đặt/Dời Ký Hiệu"))
                {
                    tx.Start();

                    // Kích hoạt FamilySymbol nếu chưa active
                    if (!symbol.IsActive)
                    {
                        symbol.Activate();
                        _doc.Regenerate();
                    }

                    // Dung sai vị trí: 0.1 mm = 0.1 / 304.8 feet (~0.000328 ft)
                    const double toleranceFeet = 0.1 / 304.8;

                    foreach (var item in items)
                    {
                        if (item.HasExistingCogInView && item.ExistingDetailItemId != null)
                        {
                            var existingFi = _doc.GetElement(item.ExistingDetailItemId) as FamilyInstance;
                            if (existingFi != null && existingFi.Location is LocationPoint lp)
                            {
                                XYZ currentPoint = lp.Point;
                                XYZ delta = item.ProjectedPoint - currentPoint;

                                // Tính khoảng cách phẳng 2D trên mặt phẳng của View (triệt tiêu sai số cao độ Z hoặc phương vuông góc)
                                XYZ normal = view.ViewDirection.Normalize();
                                double outOfPlaneDist = delta.DotProduct(normal);
                                XYZ inPlaneDelta = delta - outOfPlaneDist * normal;
                                double inPlaneDist = inPlaneDelta.GetLength();

                                if (inPlaneDist <= toleranceFeet)
                                {
                                    // TRƯỜNG HỢP 2a: Vị trí CoG hiện tại đang đúng (độ lệch phẳng <= 0.1 mm)
                                    item.Status = "Vị trí CoG hiện tại đang đúng";
                                    correct++;
                                }
                                else
                                {
                                    // TRƯỜNG HỢP 2b: Đã dời CoG đến vị trí mới (khoét lỗ, co giãn làm lệch tâm)
                                    ElementTransformUtils.MoveElement(_doc, existingFi.Id, inPlaneDelta);
                                    item.Status = "Đã dời CoG đến vị trí mới";
                                    moved++;
                                }

                                // Cập nhật Type nếu người dùng đã chọn một Type khác trên ComboBox
                                if (existingFi.GetTypeId() != selectedSymbolId)
                                {
                                    existingFi.ChangeTypeId(selectedSymbolId);
                                }
                            }
                            else
                            {
                                // Ký hiệu cũ bị xóa hoặc lỗi -> Tạo mới bù vào
                                var newFi = _doc.Create.NewFamilyInstance(item.ProjectedPoint, symbol, view);
                                item.ExistingDetailItemId = newFi.Id;
                                item.HasExistingCogInView = true;
                                item.Status = "Đã đặt mới CoG";
                                placed++;
                            }
                        }
                        else
                        {
                            // TRƯỜNG HỢP 1: Đã đặt mới CoG
                            var newFi = _doc.Create.NewFamilyInstance(item.ProjectedPoint, symbol, view);
                            item.ExistingDetailItemId = newFi.Id;
                            item.HasExistingCogInView = true;
                            item.Status = "Đã đặt mới CoG";
                            placed++;
                        }
                    }

                    tx.Commit();
                }

                // Lưu lại loại Symbol vừa sử dụng vào bộ nhớ tạm
                LastUsedSymbolName = $"{symbol.Family?.Name} : {symbol.Name}";

                string msg;
                if (items.Count == 1)
                {
                    if (placed == 1)
                        msg = "Đã đặt mới CoG";
                    else if (correct == 1)
                        msg = "Vị trí CoG hiện tại đang đúng";
                    else
                        msg = "Đã dời CoG đến vị trí mới";
                }
                else
                {
                    msg = $"Kết quả thực hiện:\n- Đã đặt mới CoG: {placed}\n- Đã dời CoG đến vị trí mới: {moved}\n- Vị trí CoG hiện tại đang đúng: {correct}";
                }

                return (placed, moved, correct, msg);
            }
            catch (Exception ex)
            {
                return (placed, moved, correct, $"Lỗi khi thực thi: {ex.Message}");
            }
        }

        #endregion
    }

    /// <summary>
    /// Bộ lọc quét chọn chỉ cho phép chọn các cấu kiện mô hình 3D thực thụ (Cột, Dầm, Sàn, Móng, Tường, Vách, Precast...),
    /// loại bỏ hoàn toàn:
    /// - Đối tượng 2D gắn với View (Dim, Text, Tag, Detail Line, Detail Item)
    /// - Mốc chuẩn (Grid, Level, ReferencePlane)
    /// - Mốc tọa độ (Project Base Point, Survey Base Point)
    /// - Địa hình & Cảnh quan (Toposolid, Pad, Landscape, Topography, Planting)
    /// - Cốt thép & Phụ kiện thép (Rebar, Area Reinforcement, Path Reinforcement, Fabric Sheet/Area, Rebar Coupler)
    /// - Không gian (Room, Space, Area)
    /// - Đường nét mô hình (Model Line, Model Curve)
    /// - Liên kết & Gia cường kết cấu thép (Structural Connections, Structural Stiffeners, Plates, Bolts...)
    /// </summary>
    public class Model3DSelectionFilter : ISelectionFilter
    {
        private static readonly HashSet<long> ExcludedCategoryIds = new()
        {
            // 2D & Annotation
            (long)BuiltInCategory.OST_DetailComponents,
            (long)BuiltInCategory.OST_Grids,
            (long)BuiltInCategory.OST_Levels,
            (long)BuiltInCategory.OST_Dimensions,
            (long)BuiltInCategory.OST_TextNotes,

            // Mốc tọa độ (Base Points)
            (long)BuiltInCategory.OST_ProjectBasePoint,
            (long)BuiltInCategory.OST_SharedBasePoint,

            // Địa hình & Cảnh quan (Topography, Toposolid, Pad, Site, Planting)
            (long)BuiltInCategory.OST_Toposolid,
            (long)BuiltInCategory.OST_BuildingPad,
            (long)BuiltInCategory.OST_Topography,
            (long)BuiltInCategory.OST_Site,
            (long)BuiltInCategory.OST_Planting,

            // Cốt thép & Phụ kiện thép
            (long)BuiltInCategory.OST_Rebar,
            (long)BuiltInCategory.OST_AreaRein,
            (long)BuiltInCategory.OST_PathRein,
            (long)BuiltInCategory.OST_FabricReinforcement,
            (long)BuiltInCategory.OST_FabricAreas,
            (long)BuiltInCategory.OST_Coupler,
            (long)BuiltInCategory.OST_RebarCover,

            // Không gian (Rooms & Spaces)
            (long)BuiltInCategory.OST_Rooms,
            (long)BuiltInCategory.OST_MEPSpaces,
            (long)BuiltInCategory.OST_Areas,

            // Đường nét mô hình (Model Lines)
            (long)BuiltInCategory.OST_Lines,

            // Liên kết & Gia cường kết cấu thép
            (long)BuiltInCategory.OST_StructConnections,
            (long)BuiltInCategory.OST_StructuralStiffener,
            (long)BuiltInCategory.OST_StructConnectionPlates,
            (long)BuiltInCategory.OST_StructConnectionBolts,
            (long)BuiltInCategory.OST_StructConnectionAnchors,
            (long)BuiltInCategory.OST_StructConnectionShearStuds,
            (long)BuiltInCategory.OST_StructConnectionWelds,
            (long)BuiltInCategory.OST_StructConnectionHoles,
            (long)BuiltInCategory.OST_StructSubConnections
        };

        public bool AllowElement(Element elem)
        {
            return IsValid3DModelElement(elem);
        }

        public static bool IsValid3DModelElement(Element elem)
        {
            if (elem == null) return false;

            // 1. Loại bỏ các đối tượng 2D phụ thuộc theo View (View-Specific: Dim, Text, Tag, Detail Line, Detail Item...)
            if (elem.ViewSpecific) return false;

            // 2. Loại bỏ các đối tượng mốc chuẩn (Datum elements: Grid, Level, ReferencePlane)
            if (elem is Grid || elem is Level || elem is ReferencePlane) return false;

            // 3. Loại bỏ View, Dimension, TextNote, Tag, Group
            if (elem is Dimension || elem is TextNote || elem is IndependentTag || elem is View || elem is Group) return false;

            // 4. Loại bỏ mốc tọa độ (BasePoint: Project Base Point, Survey Point)
            if (elem is BasePoint) return false;

            // 5. Loại bỏ đường nét mô hình 3D (CurveElement: ModelCurve, ModelLine...)
            if (elem is CurveElement) return false;

            // 6. Loại bỏ không gian (SpatialElement: Room, Space, Area)
            if (elem is SpatialElement) return false;

            // 7. Loại bỏ đối tượng cốt thép và phụ kiện theo Type
            if (elem is Autodesk.Revit.DB.Structure.Rebar ||
                elem is Autodesk.Revit.DB.Structure.AreaReinforcement ||
                elem is Autodesk.Revit.DB.Structure.PathReinforcement ||
                elem is Autodesk.Revit.DB.Structure.FabricSheet ||
                elem is Autodesk.Revit.DB.Structure.FabricArea ||
                elem is Autodesk.Revit.DB.Structure.RebarCoupler ||
                elem is Autodesk.Revit.DB.Structure.StructuralConnectionHandler)
            {
                return false;
            }

            // 8. Kiểm tra Category: Phải là Model Category hợp lệ
            var cat = elem.Category;
            if (cat == null) return false;
            if (cat.CategoryType != CategoryType.Model) return false;

            // 9. Loại bỏ rõ ràng các category không mong muốn
            long catId = cat.Id.Value;
            if (ExcludedCategoryIds.Contains(catId))
            {
                return false;
            }

            // 10. Phải có BoundingBox 3D hợp lệ
            var bbox = elem.get_BoundingBox(null);
            if (bbox == null) return false;

            return true;
        }

        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}
