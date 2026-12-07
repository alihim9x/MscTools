using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    public class PlankDrawingResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public ElementId? LongitudinalSectionId { get; set; }
        public ElementId? CrossSectionId { get; set; }
        public string LongitudinalSectionName { get; set; } = string.Empty;
        public string CrossSectionName { get; set; } = string.Empty;
        public ElementId? PlanViewId { get; set; }
        public int DimensionsCreated { get; set; }
        public int TagsCreated { get; set; }
        public List<string> Details { get; set; } = new();
    }

    public static class PlankDrawingService
    {
        private const double MmToFeet = 1.0 / 304.8;
        private const double FeetToMm = 304.8;

        /// <summary>
        /// Tạo Mặt cắt dọc (Section 1-1) và Mặt cắt ngang (Section 2-2) tại chính giữa cấu kiện
        /// với Far Clip tự động (mặc định 600mm), bao trọn thép thò và gắn các chuỗi Dim kỹ thuật.
        /// </summary>
        private static ViewSection CreateSectionOrDetailView(Document doc, ViewFamilyType vft, BoundingBoxXYZ bbox)
        {
            return vft.ViewFamily == ViewFamily.Detail
                ? ViewSection.CreateDetail(doc, vft.Id, bbox)
                : ViewSection.CreateSection(doc, vft.Id, bbox);
        }

        /// <summary>
        /// Mặt bằng thép = Section nhìn từ trên xuống (BasisZ = -dirH, Up = dirW).
        /// Mặt cắt đặt trên toàn bộ plank + thép, Far Clip xuống tới dưới đáy thép.
        /// </summary>
        private static ViewSection CreatePlanView(Document doc, ViewFamilyType vft, Element hostElement, PlankGeometryModel model,
            PlankDrawingSettings? settings, double extL, double extW, double extTopH, double extBottomH,
            double padding, int viewScale, List<string> details)
        {
            XYZ dirL = model.LengthDirection.Normalize();
            XYZ dirW = model.WidthDirection.Normalize();
            XYZ dirH = model.HeightDirection.Normalize();
            double halfL = model.LengthMm * MmToFeet / 2.0;
            double halfW = model.WidthMm * MmToFeet / 2.0;
            double halfH = model.HeightMm * MmToFeet / 2.0;

            double above = halfH + extTopH + padding;
            double depth = above + halfH + extBottomH + padding;

            // Revit hiển thị khối nằm phía +BasisZ của hộp (camera nhìn theo +BasisZ) => BasisZ = -dirH để nhìn xuống.
            // Đặt hệ trục giống 2 mặt cắt (X = dirL); Up = dirW cho chiều trái-phải trùng mặt cắt dọc 1-1.
            var t = Transform.Identity;
            t.Origin = model.Origin + dirH * above;
            t.BasisX = dirL;
            t.BasisY = dirW;
            t.BasisZ = dirH.Negate();

            var bbox = new BoundingBoxXYZ
            {
                Transform = t,
                Enabled = true,
                Min = new XYZ(-halfL - extL - padding, -halfW - extW - padding, 0.0),
                Max = new XYZ(halfL + extL + padding, halfW + extW + padding, depth)
            };

            View? planTemplate = null;
            string? tplName = settings?.PlanViewTemplateName;
            if (!string.IsNullOrEmpty(tplName))
            {
                planTemplate = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .FirstOrDefault(v => v.IsTemplate && v.Name == tplName);
                if (planTemplate == null)
                    details.Add($"   └─ [Cảnh báo] Không tìm thấy Plan View Template \"{tplName}\" -> không áp template cho mặt bằng.");
            }

            var plan = CreateSectionOrDetailView(doc, vft, bbox);
            string planName = GetUniqueViewName(doc, $"{hostElement.Name} - PLAN");
            ConfigureSectionView(plan, planName, viewScale, depth, planTemplate);

            // Far Clip phải đủ sâu để thấy cả thép lớp dưới, kể cả khi có template
            var far = plan.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
            if (far != null && !far.IsReadOnly)
            {
                far.Set(depth);
            }
            else if (far != null && far.AsDouble() + 1e-6 < depth)
            {
                details.Add($"   └─ [Cảnh báo] Mặt bằng: Far Clip do View Template khóa ({far.AsDouble() * FeetToMm:F0}mm) < chiều sâu cần ({depth * FeetToMm:F0}mm) -> có thể không thấy thép lớp dưới.");
            }

            details.Add($"• Đã tạo Mặt bằng thép: {planName} (Scale 1:{plan.Scale}, Far Clip {depth * FeetToMm:F0}mm)");
            return plan;
        }

        private static void ConfigureSectionView(ViewSection sectionView, string name, int viewScale, double farClipDepthFt, View? sharedTemplate)
        {
            sectionView.Name = name;
            if (sharedTemplate != null)
            {
                try
                {
                    sectionView.ViewTemplateId = sharedTemplate.Id;
                }
                catch (Exception exVt)
                {
                    Debug.WriteLine($"[ConfigureSectionView.ViewTemplate] {exVt}");
                }
            }
            else
            {
                sectionView.Scale = viewScale;
                sectionView.DetailLevel = ViewDetailLevel.Fine;
                sectionView.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR)?.Set(farClipDepthFt);
            }

            try
            {
                sectionView.CropBoxVisible = false;
            }
            catch (Exception exCrop)
            {
                Debug.WriteLine($"[ConfigureSectionView.CropBoxVisible] {exCrop}");
            }
        }

        public static PlankDrawingResult CreateSectionViewsAndDimensions(
            Document doc,
            Element hostElement,
            PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems,
            double coverBottomMm,
            double coverTopMm,
            double coverSideMm,
            PlankDrawingSettings? settings = null)
        {
            var result = new PlankDrawingResult();

            if (doc == null || hostElement == null || model == null)
            {
                result.Success = false;
                result.Message = "Dữ liệu Document, Host Element hoặc Hình học cấu kiện không hợp lệ.";
                return result;
            }

            try
            {
                // 1. Tìm Section ViewFamilyType trong dự án theo cấu hình hoặc mặc định
                ViewFamilyType? sectionViewType = null;
                if (!string.IsNullOrEmpty(settings?.SectionTypeName))
                {
                    var allTypes = new FilteredElementCollector(doc)
                        .OfClass(typeof(ViewFamilyType))
                        .Cast<ViewFamilyType>()
                        .Where(vft => vft.ViewFamily == ViewFamily.Section || vft.ViewFamily == ViewFamily.Detail)
                        .ToList();

                    string rawTypeName = settings.SectionTypeName;
                    if (rawTypeName.EndsWith(" [Detail]", StringComparison.Ordinal))
                    {
                        string baseName = rawTypeName.Substring(0, rawTypeName.Length - " [Detail]".Length);
                        sectionViewType = allTypes.FirstOrDefault(vft => vft.ViewFamily == ViewFamily.Detail && vft.Name == baseName);
                    }
                    else if (rawTypeName.EndsWith(" [Section]", StringComparison.Ordinal))
                    {
                        string baseName = rawTypeName.Substring(0, rawTypeName.Length - " [Section]".Length);
                        sectionViewType = allTypes.FirstOrDefault(vft => vft.ViewFamily == ViewFamily.Section && vft.Name == baseName);
                    }
                    if (sectionViewType == null)
                    {
                        sectionViewType = allTypes.FirstOrDefault(vft => vft.Name == rawTypeName);
                    }
                }
                if (sectionViewType == null)
                {
                    sectionViewType = new FilteredElementCollector(doc)
                        .OfClass(typeof(ViewFamilyType))
                        .Cast<ViewFamilyType>()
                        .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.Section || vft.ViewFamily == ViewFamily.Detail);
                }

                if (sectionViewType == null)
                {
                    result.Success = false;
                    result.Message = "Không tìm thấy Section hoặc Detail ViewFamilyType trong mô hình Revit.";
                    return result;
                }

                // 2. Thu thập các thanh thép Rebar thuộc Host Element này
                var hostRebars = new FilteredElementCollector(doc)
                    .OfClass(typeof(Rebar))
                    .Cast<Rebar>()
                    .Where(r => r.GetHostId() == hostElement.Id)
                    .ToList();

                // 3. Tính toán phạm vi thò/thụt tối đa để Section Box bao trọn mọi thanh thép
                ComputeExtentsWithRebars(model, rebarItems, hostRebars,
                    out double extLeftL, out double extRightL,
                    out double extLeftW, out double extRightW,
                    out double extTopH, out double extBottomH);

                XYZ origin = model.Origin;
                XYZ dirL = model.LengthDirection.Normalize();
                XYZ dirW = model.WidthDirection.Normalize();
                XYZ dirH = model.HeightDirection.Normalize();

                double halfL = (model.LengthMm * MmToFeet) / 2.0;
                double halfW = (model.WidthMm * MmToFeet) / 2.0;
                double halfH = (model.HeightMm * MmToFeet) / 2.0;

                double padding = 200.0 * MmToFeet; // 200mm padding thoáng
                double farClipMm = (settings != null && settings.FarClipDepthMm > 0) ? settings.FarClipDepthMm : 500.0;
                double farClipDepthFt = farClipMm * MmToFeet;
                int viewScale = (settings != null && settings.Scale > 0) ? settings.Scale : 25;

                string? tplName = settings?.SectionViewTemplateName ?? settings?.ViewTemplateLongName ?? settings?.ViewTemplateCrossName;
                View? sharedTemplate = null;
                if (!string.IsNullOrEmpty(tplName) &&
                    !string.Equals(tplName, "Not applied", StringComparison.OrdinalIgnoreCase) &&
                    tplName != "<Không áp dụng>")
                {
                    sharedTemplate = new FilteredElementCollector(doc)
                        .OfClass(typeof(View))
                        .Cast<View>()
                        .FirstOrDefault(v => v.IsTemplate && v.Name == tplName);
                }

                using (var trans = new Transaction(doc, "Tự động tạo Mặt cắt và Gắn Dim Precast Plank"))
                {
                    trans.Start();

                    // ==============================================================
                    // TẠO MẶT CẮT DỌC (LONGITUDINAL SECTION 1-1)
                    // ==============================================================
                    var tLong = Transform.Identity;
                    tLong.Origin = origin;
                    tLong.BasisX = dirL;
                    tLong.BasisY = dirH;
                    tLong.BasisZ = dirW;

                    var bboxLong = new BoundingBoxXYZ
                    {
                        Transform = tLong,
                        Enabled = true,
                        Min = new XYZ(-halfL - extLeftL - padding, -halfH - extBottomH - padding, 0.0),
                        Max = new XYZ(halfL + extRightL + padding, halfH + extTopH + padding, farClipDepthFt)
                    };

                    var longSection = CreateSectionOrDetailView(doc, sectionViewType, bboxLong);
                    string longName = GetUniqueViewName(doc, $"{hostElement.Name} - SECTION 1-1 (DỌC)");
                    ConfigureSectionView(longSection, longName, viewScale, farClipDepthFt, sharedTemplate);

                    result.LongitudinalSectionId = longSection.Id;
                    result.LongitudinalSectionName = longName;
                    result.Details.Add($"• Đã tạo Mặt cắt dọc: {longName} (Scale 1:{longSection.Scale})");

                    // ==============================================================
                    // TẠO MẶT CẮT NGANG (CROSS SECTION 2-2)
                    // ==============================================================
                    var tCross = Transform.Identity;
                    tCross.Origin = origin;
                    tCross.BasisX = dirW;
                    tCross.BasisY = dirH;
                    tCross.BasisZ = -dirL;

                    var bboxCross = new BoundingBoxXYZ
                    {
                        Transform = tCross,
                        Enabled = true,
                        Min = new XYZ(-halfW - extLeftW - padding, -halfH - extBottomH - padding, 0.0),
                        Max = new XYZ(halfW + extRightW + padding, halfH + extTopH + padding, farClipDepthFt)
                    };

                    var crossSection = CreateSectionOrDetailView(doc, sectionViewType, bboxCross);
                    string crossName = GetUniqueViewName(doc, $"{hostElement.Name} - SECTION 2-2 (NGANG)");
                    ConfigureSectionView(crossSection, crossName, viewScale, farClipDepthFt, sharedTemplate);

                    result.CrossSectionId = crossSection.Id;
                    result.CrossSectionName = crossName;
                    result.Details.Add($"• Đã tạo Mặt cắt ngang: {crossName} (Scale 1:{crossSection.Scale})");

                    // ==============================================================
                    // TẠO MẶT BẰNG THÉP (Section nhìn từ trên xuống)
                    // ==============================================================
                    ViewSection? planView = null;
                    List<PlankPlanViewService.ShownBar>? planShownBars = null;
                    try
                    {
                        planView = CreatePlanView(doc, sectionViewType, hostElement, model, settings,
                            Math.Max(extLeftL, extRightL), Math.Max(extLeftW, extRightW), extTopH, extBottomH,
                            padding, viewScale, result.Details);
                        result.PlanViewId = planView.Id;
                    }
                    catch (Exception exPlan)
                    {
                        Debug.WriteLine($"[PlankDrawingService.CreatePlanView] {exPlan}");
                        result.Details.Add($"   └─ [Lỗi] Không tạo được mặt bằng thép: {exPlan.Message}\n{exPlan}");
                    }

                    // Bắt buộc gọi Regenerate sau khi tạo xong các View
                    doc.Regenerate();

                    if (planView != null)
                    {
                        foreach (var r in hostRebars)
                        {
                            try { r.SetUnobscuredInView(planView, true); }
                            catch (Exception exUnob)
                            {
                                Debug.WriteLine($"[PlanView.SetUnobscuredInView] Rebar {r.Id}: {exUnob}");
                                result.Details.Add($"   └─ [Lỗi] Mặt bằng: Rebar {r.Id} không đặt được View Unobscured: {exUnob.Message}");
                            }
                        }
                        planShownBars = PlankPlanViewService.ApplyShownBars(doc, planView, model, rebarItems, hostRebars, result.Details);
                    }

                    // 4. Lấy DimensionType loại Linear theo cài đặt hoặc mặc định
                    DimensionType? dimType = null;
                    if (!string.IsNullOrEmpty(settings?.DimTypeName))
                    {
                        dimType = new FilteredElementCollector(doc)
                            .OfClass(typeof(DimensionType))
                            .Cast<DimensionType>()
                            .FirstOrDefault(dt => dt.Name == settings.DimTypeName);
                    }
                    if (dimType == null)
                    {
                        dimType = new FilteredElementCollector(doc)
                            .OfClass(typeof(DimensionType))
                            .Cast<DimensionType>()
                            .FirstOrDefault(dt => dt.StyleType == DimensionStyleType.Linear);
                    }

                    // ==============================================================
                    // 5. GẮN DIM TRÊN MẶT CẮT DỌC (SECTION 1-1)
                    // ==============================================================
                    int dimCount = 0;
                    dimCount += CreateDimensionsForSection(
                        doc, longSection, hostElement, model, rebarItems, hostRebars,
                        isLongitudinal: true, origin, dirL, dirW, dirH,
                        halfL, halfW, halfH,
                        coverSideMm, coverBottomMm, coverTopMm, dimType, settings, result.Details);

                    // Dim điển hình khoảng cách link + "(TYP.)" trên mặt cắt dọc
                    dimCount += CreateTypicalLinkSpacingDim(doc, longSection, model, rebarItems, hostRebars, dimType, result.Details);

                    // ==============================================================
                    // 6. GẮN DIM TRÊN MẶT CẮT NGANG (SECTION 2-2)
                    // ==============================================================
                    dimCount += CreateDimensionsForSection(
                        doc, crossSection, hostElement, model, rebarItems, hostRebars,
                        isLongitudinal: false, origin, dirL, dirW, dirH,
                        halfL, halfW, halfH,
                        coverSideMm, coverBottomMm, coverTopMm, dimType, settings, result.Details);

                    // ==============================================================
                    // 6b. DIM LÒI RA / THỤT VÀO TRÊN MẶT BẰNG
                    // ==============================================================
                    if (planView != null && planShownBars != null && planShownBars.Count > 0)
                    {
                        doc.Regenerate();
                        dimCount += PlankPlanViewService.CreateEndDims(doc, planView, hostElement, model, planShownBars,
                            dimType, coverSideMm, settings, result.Details);

                        // Multi-Rebar Annotation (đường phân bố + tag) cho thép lớp trên / dưới, đặt ngoài plank
                        doc.Regenerate();
                        result.TagsCreated += PlankPlanViewService.CreateDistributionAnnotations(doc, planView, model, planShownBars,
                            hostRebars, settings, result.Details);
                    }

                    // ==============================================================
                    // 7. GẮN REBAR TAG TỰ ĐỘNG (chống chồng lấn với dim & tag khác)
                    // ==============================================================
                    if (settings == null || settings.CreateRebarTags)
                    {
                        doc.Regenerate();
                        result.TagsCreated += PlankRebarTagService.TagSectionView(
                            doc, longSection, model, rebarItems, hostRebars, settings, result.Details, "Section 1-1");
                        result.TagsCreated += PlankRebarTagService.TagSectionView(
                            doc, crossSection, model, rebarItems, hostRebars, settings, result.Details, "Section 2-2");
                    }

                    // Trước khi commit transaction, ép Revit tái tạo và dựng lại toàn bộ hình học view & annotation
                    doc.Regenerate();

                    trans.Commit();

                    result.Success = true;
                    result.DimensionsCreated = dimCount;
                    result.Message = $"Đã tạo thành công 2 mặt cắt tại chính giữa cấu kiện (Far Clip = {farClipMm:F0}mm, Scale 1:{viewScale}), gắn {dimCount} kích thước và {result.TagsCreated} rebar tag tự động.";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankDrawingService.CreateSectionViewsAndDimensions] Exception: {ex}");
                result.Success = false;
                result.Message = $"Lỗi khi tạo mặt cắt và gắn dim: {ex.Message}";
                result.Details.Add($"[Exception Chi Tiết]: {ex}");
            }

            return result;
        }

        /// <summary>
        /// Tính toán phạm vi thò/thụt của cốt thép để Section Box mở rộng bao trọn
        /// </summary>
        private static void ComputeExtentsWithRebars(
            PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems,
            IList<Rebar> hostRebars,
            out double extLeftL, out double extRightL,
            out double extLeftW, out double extRightW,
            out double extTopH, out double extBottomH)
        {
            extLeftL = 0;
            extRightL = 0;
            extLeftW = 0;
            extRightW = 0;
            extTopH = 0;
            extBottomH = 0;

            foreach (var item in rebarItems)
            {
                if (item.Direction == "Longitudinal")
                {
                    if (item.EndOffsetLeftMm > 0)
                    {
                        double ft = item.EndOffsetLeftMm * MmToFeet;
                        if (ft > extLeftL) extLeftL = ft;
                    }
                    if (item.EndOffsetRightMm > 0)
                    {
                        double ft = item.EndOffsetRightMm * MmToFeet;
                        if (ft > extRightL) extRightL = ft;
                    }

                    if (item.HookTypeLeft.Contains("Up") && item.HookLengthLeftMm > 0)
                    {
                        double hookFt = item.HookLengthLeftMm * MmToFeet;
                        if (hookFt > extTopH) extTopH = hookFt;
                    }
                    if (item.HookTypeRight.Contains("Up") && item.HookLengthRightMm > 0)
                    {
                        double hookFt = item.HookLengthRightMm * MmToFeet;
                        if (hookFt > extTopH) extTopH = hookFt;
                    }
                }
                else // Transverse
                {
                    if (item.EndOffsetLeftMm > 0)
                    {
                        double ft = item.EndOffsetLeftMm * MmToFeet;
                        if (ft > extLeftW) extLeftW = ft;
                    }
                    if (item.EndOffsetRightMm > 0)
                    {
                        double ft = item.EndOffsetRightMm * MmToFeet;
                        if (ft > extRightW) extRightW = ft;
                    }

                    if (item.HookTypeLeft.Contains("Up") && item.HookLengthLeftMm > 0)
                    {
                        double hookFt = item.HookLengthLeftMm * MmToFeet;
                        if (hookFt > extTopH) extTopH = hookFt;
                    }
                    if (item.HookTypeRight.Contains("Up") && item.HookLengthRightMm > 0)
                    {
                        double hookFt = item.HookLengthRightMm * MmToFeet;
                        if (hookFt > extTopH) extTopH = hookFt;
                    }
                }
            }

            // Kiểm tra thêm hình học thực tế của các thanh Rebar đã tạo trong mô hình (nếu có)
            foreach (var r in hostRebars)
            {
                try
                {
                    var curves = r.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, 0);
                    if (curves != null)
                    {
                        foreach (var c in curves)
                        {
                            XYZ p0 = c.GetEndPoint(0);
                            XYZ p1 = c.GetEndPoint(1);

                            CheckPointExtents(p0, model, ref extLeftL, ref extRightL, ref extLeftW, ref extRightW, ref extTopH, ref extBottomH);
                            CheckPointExtents(p1, model, ref extLeftL, ref extRightL, ref extLeftW, ref extRightW, ref extTopH, ref extBottomH);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ComputeExtentsWithRebars] Error reading curve: {ex}");
                }
            }
        }

        private static void CheckPointExtents(
            XYZ pt, PlankGeometryModel model,
            ref double extLeftL, ref double extRightL,
            ref double extLeftW, ref double extRightW,
            ref double extTopH, ref double extBottomH)
        {
            XYZ diff = pt - model.Origin;
            double l = diff.DotProduct(model.LengthDirection.Normalize());
            double w = diff.DotProduct(model.WidthDirection.Normalize());
            double h = diff.DotProduct(model.HeightDirection.Normalize());

            double halfL = (model.LengthMm * MmToFeet) / 2.0;
            double halfW = (model.WidthMm * MmToFeet) / 2.0;
            double halfH = (model.HeightMm * MmToFeet) / 2.0;

            if (l < -halfL)
            {
                double d = -halfL - l;
                if (d > extLeftL) extLeftL = d;
            }
            else if (l > halfL)
            {
                double d = l - halfL;
                if (d > extRightL) extRightL = d;
            }

            if (w < -halfW)
            {
                double d = -halfW - w;
                if (d > extLeftW) extLeftW = d;
            }
            else if (w > halfW)
            {
                double d = w - halfW;
                if (d > extRightW) extRightW = d;
            }

            if (h > halfH)
            {
                double d = h - halfH;
                if (d > extTopH) extTopH = d;
            }
            else if (h < -halfH)
            {
                double d = -halfH - h;
                if (d > extBottomH) extBottomH = d;
            }
        }

        /// <summary>
        /// Tạo các kích thước tuyến tính cho Mặt cắt bắt trực tiếp vào Face, Edge, hoặc Curve của Bê tông và Cốt thép.
        /// Tuyệt đối KHÔNG sử dụng ReferencePlane phụ trợ.
        /// </summary>
        private static int CreateDimensionsForSection(
            Document doc,
            ViewSection view,
            Element hostElement,
            PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems,
            IList<Rebar> hostRebars,
            bool isLongitudinal,
            XYZ origin,
            XYZ dirL,
            XYZ dirW,
            XYZ dirH,
            double halfL,
            double halfW,
            double halfH,
            double coverSideMm,
            double coverBottomMm,
            double coverTopMm,
            DimensionType? dimType,
            PlankDrawingSettings? settings,
            List<string> details)
        {
            int count = 0;
            string targetDir = isLongitudinal ? "Longitudinal" : "Transverse";
            XYZ modelAxis = isLongitudinal ? dirL : dirW;
            XYZ axisMeasure = view.RightDirection.Normalize();
            bool sameDirAsView = modelAxis.DotProduct(axisMeasure) > 0;
            double halfSpan = isLongitudinal ? halfL : halfW;
            double defaultCoverMm = coverSideMm;

            bool enableDimOffsets = settings == null || settings.DimEndOffsets;
            bool enableDimHooks = settings == null || settings.DimHooks;

            var relevantLayers = rebarItems.Where(it => it.Direction == targetDir).ToList();
            if (relevantLayers.Count == 0) return 0;

            // 1. Trích xuất Reference thật của Bê tông (Host Element) ở 2 biên
            var concreteRefs = ExtractConcreteBoundaryReferences(hostElement, view, origin, axisMeasure, dirH, halfSpan);
            var usedRebarIds = new HashSet<ElementId>();

            // ==============================================================
            // NHÓM 1: THÉP LỚP DƯỚI (BOTTOM LAYER - 'B')
            // Quy tắc:
            // 1. Gộp nhóm các Rebar có cùng quy cách (Hình dạng, Đường kính, Móc, Thò/thụt)
            //    -> Mỗi loại chỉ tạo 1 bộ Dim đại diện, tránh lặp lại giữa các rebar set.
            // 2. Toàn bộ các đường Dim ngang của lớp dưới được đặt ở PHÍA DƯỚI ĐÁY CẤU KIỆN.
            //    Mỗi loại thép khác nhau nằm trên một tầng Dim (tier) riêng biệt.
            // 3. Đo chiều cao móc đứng từ ĐỈNH MÓC XUỐNG ĐÁY BÊ TÔNG (áp dụng cho cả 90° và chữ U).
            // ==============================================================
            var bottomLayers = relevantLayers
                .Where(it => it.Layer.StartsWith("B", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var uniqueBottomGroups = bottomLayers
                .GroupBy(it => new
                {
                    Diam = it.DiameterMm,
                    Shape = it.ShapeType,
                    HookL = it.HookTypeLeft,
                    LenL = it.HookLengthLeftMm,
                    HgtL = it.HookHeightLeftMm,
                    OffL = it.EndOffsetLeftMm,
                    HookR = it.HookTypeRight,
                    LenR = it.HookLengthRightMm,
                    HgtR = it.HookHeightRightMm,
                    OffR = it.EndOffsetRightMm
                })
                .ToList();

            var resolvedBottomGroups = new List<(PlankRebarConfigItem Item, Rebar Rebar, RebarBoundaryReferences Refs)>();
            foreach (var group in uniqueBottomGroups)
            {
                var item = group.First();

                var rebar = FindRepresentativeRebarForLayer(hostRebars, item, model, origin, dirL, dirW, dirH, coverBottomMm, coverTopMm, usedRebarIds, rebarItems);
                if (rebar == null)
                {
                    details.Add($"   └─ [Cảnh báo] Chưa tìm thấy Rebar của lớp {item.Layer} ({group.Key.Shape}, D{group.Key.Diam:F0}) trong mô hình để gắn Dim.");
                    continue;
                }
                usedRebarIds.Add(rebar.Id);

                var rebarRefs = ExtractRebarBoundaryReferences(rebar, view, origin, axisMeasure, dirH);
                resolvedBottomGroups.Add((item, rebar, rebarRefs));
            }

            // Cao độ đường Dim ngang đặt ở PHÍA DƯỚI đáy cấu kiện:
            // Tất cả các thanh lớp dưới đặt CÙNG 1 HÀNG (cách đáy 10mm thực tế trên giấy)
            double dimOffsetBelow = -halfH - (10.0 * Math.Max(1, view.Scale) * MmToFeet);

            if (enableDimOffsets)
            {
                var dimmedOffsetsLeft = new HashSet<int>();
                var dimmedOffsetsRight = new HashSet<int>();

                foreach (var entry in resolvedBottomGroups)
                {
                    var item = entry.Item;
                    var rebarRefs = entry.Refs;
                    bool viewSideForItemLeft = sameDirAsView;
                    bool viewSideForItemRight = !sameDirAsView;

                    // 1. Kiểm tra Mép Trái (Left của item theo model)
                    double valLeft = item.EndOffsetLeftMm;
                    bool hasHookL = item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "U-Hook";
                    bool isLeftVary = IsEndOnVaryEdge(model, item, true);
                    bool needDimLeft = !isLeftVary && (hasHookL || valLeft > 0 || (valLeft < 0 && Math.Abs(Math.Abs(valLeft) - defaultCoverMm) > 5.0));

                    if (needDimLeft)
                    {
                        var targetSet = viewSideForItemLeft ? dimmedOffsetsLeft : dimmedOffsetsRight;
                        int keyOff = (int)Math.Round(valLeft);
                        if (targetSet.Add(keyOff))
                        {
                            if (CreateDimensionBetweenConcreteAndRebar(
                                doc, view, concreteRefs, rebarRefs, isLeft: viewSideForItemLeft,
                                origin, axisMeasure, dirH, halfH, valLeft, item.Layer, dimType, details,
                                explicitDimOffset: dimOffsetBelow))
                            {
                                count++;
                            }
                        }
                    }

                    // 2. Kiểm tra Mép Phải (Right của item theo model)
                    double valRight = item.EndOffsetRightMm;
                    bool hasHookR = item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "U-Hook";
                    bool isRightVary = IsEndOnVaryEdge(model, item, false);
                    bool needDimRight = !isRightVary && (hasHookR || valRight > 0 || (valRight < 0 && Math.Abs(Math.Abs(valRight) - defaultCoverMm) > 5.0));

                    if (needDimRight)
                    {
                        var targetSet = viewSideForItemRight ? dimmedOffsetsLeft : dimmedOffsetsRight;
                        int keyOff = (int)Math.Round(valRight);
                        if (targetSet.Add(keyOff))
                        {
                            if (CreateDimensionBetweenConcreteAndRebar(
                                doc, view, concreteRefs, rebarRefs, isLeft: viewSideForItemRight,
                                origin, axisMeasure, dirH, halfH, valRight, item.Layer, dimType, details,
                                explicitDimOffset: dimOffsetBelow))
                            {
                                count++;
                            }
                        }
                    }
                }
            }

            // Chiều cao móc đứng từ Đỉnh móc xuống Đáy bê tông & Chiều dài đoạn ngang móc U-Hook
            // Ưu tiên đầu móc ở NGOÀI bê tông (EndOffset > 0), gộp các móc cùng chiều cao/chiều dài ở cùng 1 bên
            double maxHookHorizDimZ = double.MinValue;
            double paper10Mm = 10.0 * Math.Max(1, view.Scale) * MmToFeet;
            if (enableDimHooks)
            {
                var sideHookEntries = new List<(bool ViewIsLeft, double EndOffsetMm, double HookHeightMm, string HookType, double HookLengthMm, string Layer, RebarBoundaryReferences Refs)>();
                foreach (var entry in resolvedBottomGroups)
                {
                    var item = entry.Item;
                    bool hasHookL = item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "U-Hook";
                    if (hasHookL && !IsEndOnVaryEdge(model, item, true))
                    {
                        sideHookEntries.Add((sameDirAsView, item.EndOffsetLeftMm, item.HookHeightLeftMm, item.HookTypeLeft, item.HookLengthLeftMm, item.Layer, entry.Refs));
                    }

                    bool hasHookR = item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "U-Hook";
                    if (hasHookR && !IsEndOnVaryEdge(model, item, false))
                    {
                        sideHookEntries.Add((!sameDirAsView, item.EndOffsetRightMm, item.HookHeightRightMm, item.HookTypeRight, item.HookLengthRightMm, item.Layer, entry.Refs));
                    }
                }

                foreach (bool isViewLeft in new[] { true, false })
                {
                    var sideEntries = sideHookEntries
                        .Where(h => h.ViewIsLeft == isViewLeft)
                        .OrderByDescending(h => h.EndOffsetMm > 0 ? 1 : 0)
                        .ThenByDescending(h => h.EndOffsetMm)
                        .ToList();

                    var dimmedHeightsMm = new HashSet<int>();
                    var dimmedHorizMm = new HashSet<int>();
                    int sideTier = 0;

                    foreach (var h in sideEntries)
                    {
                        double topZ = isViewLeft ? h.Refs.LeftTopZ : h.Refs.RightTopZ;
                        if (topZ <= double.MinValue + 1.0) topZ = h.Refs.TopCoord;
                        double bottomZ = concreteRefs.BottomCoord != double.MaxValue && concreteRefs.BottomCoord < 0
                            ? concreteRefs.BottomCoord
                            : -halfH;
                        int actualHeightMm = (int)Math.Round((topZ - bottomZ) * FeetToMm / 2.0) * 2;
                        if (actualHeightMm <= 0) actualHeightMm = (int)Math.Round(h.HookHeightMm);

                        bool createdAny = false;
                        if (dimmedHeightsMm.Add(actualHeightMm))
                        {
                            if (CreateHookHeightDimension(
                                doc, view, concreteRefs, h.Refs, isLeft: isViewLeft, sideTier,
                                origin, axisMeasure, dirH, halfH, h.Layer, dimType, details))
                            {
                                count++;
                                createdAny = true;
                            }
                        }

                        if (h.HookType == "U-Hook")
                        {
                            int horizKey = (int)Math.Round(h.HookLengthMm / 2.0) * 2;
                            if (dimmedHorizMm.Add(horizKey))
                            {
                                if (CreateHookHorizontalDimension(
                                    doc, view, h.Refs, isLeft: isViewLeft, sideTier,
                                    origin, axisMeasure, dirH, halfH, h.Layer, dimType, details))
                                {
                                    count++;
                                    createdAny = true;
                                    double hookTopZ = (topZ > double.MinValue + 1.0) ? topZ : halfH;
                                    double thisHookDimZ = hookTopZ + paper10Mm + sideTier * (8.0 * Math.Max(1, view.Scale) * MmToFeet);
                                    if (thisHookDimZ > maxHookHorizDimZ) maxHookHorizDimZ = thisHookDimZ;
                                }
                            }
                        }

                        if (createdAny) sideTier++;
                    }
                }
            }

            // ==============================================================
            // NHÓM 2: CÁC LỚP THÉP KHÁC (LINKS) — Bỏ qua lớp TOP (T1, T2, T3) theo yêu cầu
            // Dim chuỗi liên tiếp từ Mép bê tông -> Mép khung 1 -> Mép khung 2 -> ...
            // và Dim chiều cao từ Mặt trên bê tông -> Đỉnh Link (gộp các Link cùng chiều cao)
            // ==============================================================
            var otherLayers = relevantLayers
                .Where(it => !it.Layer.StartsWith("B", StringComparison.OrdinalIgnoreCase) &&
                             !it.Layer.StartsWith("T", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (otherLayers.Count > 0)
            {
                var linkRebarSet = new Dictionary<ElementId, Rebar>();
                foreach (var item in otherLayers)
                {
                    if (item.CreatedRebarIds != null)
                    {
                        foreach (var cid in item.CreatedRebarIds)
                        {
                            if (cid == null || cid == ElementId.InvalidElementId) continue;
                            var rCreated = hostRebars.FirstOrDefault(r => r.Id == cid);
                            if (rCreated != null) linkRebarSet[rCreated.Id] = rCreated;
                        }
                    }

                    if (item.SourceRebarId != null && item.SourceRebarId != ElementId.InvalidElementId)
                    {
                        var rSrc = hostRebars.FirstOrDefault(r => r.Id == item.SourceRebarId);
                        if (rSrc != null) linkRebarSet[rSrc.Id] = rSrc;
                    }
                }

                // Dự phòng khi gắn Dim trực tiếp trên model có sẵn (CreatedRebarIds chưa có đủ):
                // Phân biệt Links bằng tỷ lệ nhịp phủ (spanRatio = barSpanMm / maxDimMm < 0.45) theo logic chuẩn của PlankRebarWindow
                if (linkRebarSet.Count <= 1)
                {
                    double maxDimMm = isLongitudinal ? model.LengthMm : model.WidthMm;
                    foreach (var r in hostRebars)
                    {
                        if (usedRebarIds.Contains(r.Id) || linkRebarSet.ContainsKey(r.Id)) continue;
                        try
                        {
                            var curves = r.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, 0);
                            if (curves == null || curves.Count == 0) continue;

                            var mainCurve = curves.OrderByDescending(c => c.Length).First();
                            XYZ tangent = (mainCurve.GetEndPoint(1) - mainCurve.GetEndPoint(0)).Normalize();
                            if (Math.Abs(tangent.DotProduct(modelAxis)) < 0.7) continue;

                            var allPts = curves.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
                            double minCoordMm = allPts.Min(pt => (pt - origin).DotProduct(modelAxis)) * FeetToMm;
                            double maxCoordMm = allPts.Max(pt => (pt - origin).DotProduct(modelAxis)) * FeetToMm;
                            double barSpanMm = maxCoordMm - minCoordMm;
                            double spanRatio = maxDimMm > 1.0 ? (barSpanMm / maxDimMm) : 1.0;

                            if (spanRatio < 0.45)
                            {
                                linkRebarSet[r.Id] = r;
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[LinksSpanFilter] Error: {ex.Message}");
                        }
                    }
                }

                if (linkRebarSet.Count == 0)
                {
                    foreach (var item in otherLayers)
                    {
                        var rRep = FindRepresentativeRebarForLayer(hostRebars, item, model, origin, dirL, dirW, dirH, coverBottomMm, coverTopMm, usedRebarIds, rebarItems);
                        if (rRep != null) linkRebarSet[rRep.Id] = rRep;
                    }
                }

                var linkInfos = new List<(Rebar Rebar, RebarBoundaryReferences Refs, double CoordM, Reference? VertRef, double RightCoordM, Reference? RightVertRef, double TopZ, Reference? TopRef)>();
                foreach (var r in linkRebarSet.Values)
                {
                    usedRebarIds.Add(r.Id);
                    var rRefs = ExtractRebarBoundaryReferences(r, view, origin, axisMeasure, dirH);

                    Reference? vertRef = rRefs.LeftmostVerticalRef ?? rRefs.LeftVerticalLineRef ?? rRefs.LeftFaceRef ?? rRefs.LeftEdgeRef ?? rRefs.RightVerticalLineRef ?? rRefs.RightFaceRef ?? rRefs.RightEdgeRef;
                    double coordM = rRefs.LeftmostCoord < double.MaxValue - 1.0
                        ? rRefs.LeftmostCoord
                        : (rRefs.LeftCoord < double.MaxValue - 1.0 ? rRefs.LeftCoord : rRefs.RightCoord);

                    Reference? rightVertRef = rRefs.RightmostVerticalRef ?? rRefs.RightVerticalLineRef ?? rRefs.RightFaceRef ?? rRefs.RightEdgeRef;
                    double rightCoordM = rRefs.RightmostCoord > double.MinValue + 1.0
                        ? rRefs.RightmostCoord
                        : (rRefs.RightCoord > double.MinValue + 1.0 ? rRefs.RightCoord : coordM);

                    double topZ = Math.Max(rRefs.TopCoord, Math.Max(rRefs.LeftTopZ, rRefs.RightTopZ));
                    Reference? topRef = rRefs.TopFaceOrEdgeRef ?? rRefs.LeftTopCurveRef ?? rRefs.RightTopCurveRef;

                    if (vertRef != null && coordM < double.MaxValue - 1.0 && coordM > double.MinValue + 1.0)
                    {
                        linkInfos.Add((r, rRefs, coordM, vertRef, rightCoordM, rightVertRef, topZ, topRef));
                    }
                }

                var sortedLinks = linkInfos
                    .OrderBy(x => x.CoordM)
                    .ToList();

                // Khử trùng các Link trùng vị trí (trong 5mm)
                var distinctLinks = new List<(Rebar Rebar, RebarBoundaryReferences Refs, double CoordM, Reference? VertRef, double RightCoordM, Reference? RightVertRef, double TopZ, Reference? TopRef)>();
                foreach (var lk in sortedLinks)
                {
                    if (distinctLinks.Count == 0 || Math.Abs(lk.CoordM - distinctLinks[distinctLinks.Count - 1].CoordM) * FeetToMm > 5.0)
                    {
                        distinctLinks.Add(lk);
                    }
                }

                if (distinctLinks.Count > 0)
                {
                    XYZ viewOrigin = view.Origin;
                    XYZ viewDir = view.ViewDirection.Normalize();
                    XYZ rightDir = view.RightDirection.Normalize();
                    XYZ upDir = view.UpDirection.Normalize();
                    XYZ cutCenter = origin - (origin - viewOrigin).DotProduct(viewDir) * viewDir;

                    // 1. Dim cặp (X: Bề rộng khung, Y: Chiều cao lòi lên từ mặt trên bê tông)
                    // Tách riêng X và Y: nếu Y bằng nhau hết thì chỉ dim 1 cái điển hình (ưu tiên đặt ở khung 2 nhánh), cách thép 5mm trên giấy
                    double maxLinkWidthDimZ = double.MinValue;
                    if (enableDimHooks)
                    {
                        bool isFlatTop = concreteRefs.BestDotTop > 0.999;
                        Reference? cTopRef = isFlatTop
                            ? (concreteRefs.TopFaceRef ?? concreteRefs.TopLowestPointRef ?? concreteRefs.TopEdgeRef)
                            : (concreteRefs.TopLowestPointRef ?? concreteRefs.TopEdgeRef ?? concreteRefs.TopFaceRef);
                        double cTopZ = isFlatTop
                            ? (concreteRefs.TopCoord > double.MinValue + 1.0 ? concreteRefs.TopCoord : halfH)
                            : (concreteRefs.TopLowestCoord < double.MaxValue - 1.0
                                ? concreteRefs.TopLowestCoord
                                : (concreteRefs.TopCoord > double.MinValue + 1.0 ? concreteRefs.TopCoord : halfH));
                        var dimmedLinkWidthsMm = new HashSet<int>();
                        var dimmedLinkHeightsMm = new HashSet<int>();
                        double paper5Mm = 5.0 * Math.Max(1, view.Scale) * MmToFeet;

                        // Ưu tiên duyệt khung có 2 nhánh đứng trước để dim điển hình Y gắn cùng khung với X
                        var orderedForXY = distinctLinks
                            .OrderByDescending(x => ((x.RightCoordM - x.CoordM) * FeetToMm > 30.0 && x.RightVertRef != null) ? 1 : 0)
                            .ThenBy(x => x.CoordM)
                            .ToList();

                        foreach (var lk in orderedForXY)
                        {
                            double wMm = (lk.RightCoordM - lk.CoordM) * FeetToMm;
                            bool hasTwoLegs = wMm > 30.0 && lk.RightVertRef != null && lk.VertRef != null;
                            int wKey = hasTwoLegs ? (int)Math.Round(wMm / 2.0) * 2 : 0;

                            double hMm = (lk.TopZ > double.MinValue + 1.0) ? (lk.TopZ - cTopZ) * FeetToMm : 0.0;
                            int hKey = (hMm >= 10.0) ? (int)Math.Round(hMm / 2.0) * 2 : 0;

                            // Dim X (bề rộng khung Link) — đặt cùng tầng với dim móc ngang U-Hook (nếu có), hoặc cách đỉnh Link 10mm trên giấy
                            if (hasTwoLegs && wKey > 0 && dimmedLinkWidthsMm.Add(wKey))
                            {
                                double lkTopZ = lk.TopZ > double.MinValue + 1.0 ? lk.TopZ : halfH;
                                double baseXDimZ = Math.Max(halfH, lkTopZ) + paper10Mm;
                                double xDimZ = (maxHookHorizDimZ > double.MinValue + 1.0)
                                    ? Math.Max(baseXDimZ, maxHookHorizDimZ)
                                    : baseXDimZ;
                                XYZ pL = cutCenter + rightDir * lk.CoordM + upDir * xDimZ;
                                XYZ pR = cutCenter + rightDir * lk.RightCoordM + upDir * xDimZ;
                                if ((pR - pL).DotProduct(rightDir) < 0)
                                {
                                    var tmp = pL; pL = pR; pR = tmp;
                                }
                                if (pL.DistanceTo(pR) > 1e-3)
                                {
                                    Line wLine = Line.CreateBound(pL, pR);
                                    var wRefs = new ReferenceArray();
                                    wRefs.Append(lk.VertRef);
                                    wRefs.Append(lk.RightVertRef);
                                    if (TryCreateDimensionSafe(doc, view, wLine, wRefs, dimType, out _, out string failReasonW))
                                    {
                                        count++;
                                        if (xDimZ > maxLinkWidthDimZ) maxLinkWidthDimZ = xDimZ;
                                        details.Add($"   └─ Gắn Dim Bề rộng Link (X): {wMm:F0}mm");
                                    }
                                    else
                                    {
                                        Debug.WriteLine($"[LinksWidthDim] Failed: {failReasonW}");
                                    }
                                }
                            }

                            // Dim Y (chiều cao từ mặt trên bê tông -> đỉnh Link, cách nhánh đứng 5mm trên giấy)
                            if (cTopRef != null && lk.TopRef != null && hKey > 0 && dimmedLinkHeightsMm.Add(hKey))
                            {
                                double dimX = (hasTwoLegs ? lk.RightCoordM : lk.CoordM) + paper5Mm;
                                XYZ pBot = cutCenter + rightDir * dimX + upDir * cTopZ;
                                XYZ pTop = cutCenter + rightDir * dimX + upDir * lk.TopZ;
                                if (pBot.DistanceTo(pTop) > 1e-3)
                                {
                                    Line vLine = Line.CreateBound(pBot, pTop);
                                    var vRefs = new ReferenceArray();
                                    vRefs.Append(cTopRef);
                                    vRefs.Append(lk.TopRef);

                                    if (TryCreateDimensionSafe(doc, view, vLine, vRefs, dimType, out _, out string failReasonH))
                                    {
                                        count++;
                                        details.Add($"   └─ Gắn Dim Chiều cao Link (Y - từ mặt trên bê tông): {hMm:F0}mm");
                                    }
                                    else
                                    {
                                        Debug.WriteLine($"[LinksHeightDim] Failed: {failReasonH}");
                                    }
                                }
                            }
                        }
                    }

                    // 2. Dim ngang chuỗi liên tiếp (vị trí Link): Mép bê tông trái -> Mép khung 1 -> Mép khung 2 -> ...
                    // Luôn đặt trên cùng, cách vị trí cao nhất bên dưới (đỉnh Link cao nhất, dim móc ngang, hoặc dim bề rộng Link) 10mm trên giấy
                    if (enableDimOffsets)
                    {
                        Reference? cLeftRef = concreteRefs.LeftFaceRef ?? concreteRefs.LeftEdgeRef;
                        if (cLeftRef != null)
                        {
                            double maxLinkTop = distinctLinks.Max(x => x.TopZ > double.MinValue + 1.0 ? x.TopZ : halfH);
                            double highestBelowZ = Math.Max(halfH, maxLinkTop);
                            if (maxHookHorizDimZ > double.MinValue + 1.0)
                                highestBelowZ = Math.Max(highestBelowZ, maxHookHorizDimZ);
                            if (maxLinkWidthDimZ > double.MinValue + 1.0)
                                highestBelowZ = Math.Max(highestBelowZ, maxLinkWidthDimZ);
                            double chainDimZ = highestBelowZ + paper10Mm;

                            var chainRefs = new ReferenceArray();
                            chainRefs.Append(cLeftRef);
                            foreach (var lk in distinctLinks)
                            {
                                if (lk.VertRef != null) chainRefs.Append(lk.VertRef);
                            }

                            if (chainRefs.Size >= 2)
                            {
                                XYZ pStart = cutCenter + rightDir * concreteRefs.LeftCoord + upDir * chainDimZ;
                                XYZ pEnd = cutCenter + rightDir * distinctLinks[distinctLinks.Count - 1].CoordM + upDir * chainDimZ;
                                if ((pEnd - pStart).DotProduct(rightDir) < 0)
                                {
                                    var tmp = pStart; pStart = pEnd; pEnd = tmp;
                                }
                                if (pStart.DistanceTo(pEnd) > 1e-3)
                                {
                                    Line chainLine = Line.CreateBound(pStart, pEnd);
                                    if (TryCreateDimensionSafe(doc, view, chainLine, chainRefs, dimType, out _, out string failReason))
                                    {
                                        count++;
                                        details.Add($"   └─ Gắn Dim chuỗi liên tiếp Links ({distinctLinks.Count} khung từ mép bê tông trái)");
                                    }
                                    else
                                    {
                                        Debug.WriteLine($"[LinksChainDim] Failed: {failReason}");
                                    }
                                }
                            }
                        }
                    }
                }
            }

            return count;
        }

        private class ConcreteBoundaryReferences
        {
            public Reference? LeftFaceRef { get; set; }
            public Reference? RightFaceRef { get; set; }
            public Reference? LeftEdgeRef { get; set; }
            public Reference? RightEdgeRef { get; set; }
            public Reference? LeftEndPointRef { get; set; }
            public Reference? RightEndPointRef { get; set; }
            public Reference? BottomFaceRef { get; set; }
            public Reference? BottomEdgeRef { get; set; }
            public Reference? TopFaceRef { get; set; }
            public Reference? TopEdgeRef { get; set; }
            public Reference? TopLowestPointRef { get; set; }
            public XYZ? LeftPt { get; set; }
            public XYZ? RightPt { get; set; }
            public XYZ? BottomPt { get; set; }
            public XYZ? TopPt { get; set; }
            public double LeftCoord { get; set; }
            public double RightCoord { get; set; }
            public double BottomCoord { get; set; } = double.MaxValue;
            public double TopCoord { get; set; } = double.MinValue;
            public double TopLowestCoord { get; set; } = double.MaxValue;
            public double BestDotTop { get; set; } = -1.0;
        }

        private class RebarBoundaryReferences
        {
            public Reference? LeftFaceRef { get; set; }
            public Reference? RightFaceRef { get; set; }
            public Reference? LeftEdgeRef { get; set; }
            public Reference? RightEdgeRef { get; set; }
            public Reference? LeftVerticalLineRef { get; set; }
            public Reference? RightVerticalLineRef { get; set; }
            public Reference? LeftEndPointRef { get; set; }
            public Reference? RightEndPointRef { get; set; }

            public Reference? TopFaceOrEdgeRef { get; set; }
            public Reference? BottomFaceOrEdgeRef { get; set; }
            public Reference? HorizontalBarCurveRef { get; set; }

            public Reference? LeftTopEndPointRef { get; set; }
            public Reference? RightTopEndPointRef { get; set; }
            public Reference? LeftTopCurveRef { get; set; }
            public Reference? RightTopCurveRef { get; set; }
            public double LeftTopZ { get; set; } = double.MinValue;
            public double RightTopZ { get; set; } = double.MinValue;

            public Reference? LeftHookTipRef { get; set; }
            public Reference? RightHookTipRef { get; set; }
            public Reference? LeftHookTipEndPointRef { get; set; }
            public Reference? RightHookTipEndPointRef { get; set; }
            public double LeftHookTipCoord { get; set; } = double.MinValue;
            public double RightHookTipCoord { get; set; } = double.MaxValue;

            public Reference? LeftmostVerticalRef { get; set; }
            public double LeftmostCoord { get; set; } = double.MaxValue;
            public double BestCutDistLeftmost { get; set; } = double.MaxValue;

            public Reference? RightmostVerticalRef { get; set; }
            public double RightmostCoord { get; set; } = double.MinValue;
            public double BestCutDistRightmost { get; set; } = double.MaxValue;

            public XYZ? LeftPt { get; set; }
            public XYZ? RightPt { get; set; }
            public XYZ? TopPt { get; set; }
            public XYZ? BottomPt { get; set; }

            public double LeftCoord { get; set; } = double.MaxValue;
            public double RightCoord { get; set; } = double.MinValue;
            public double TopCoord { get; set; } = double.MinValue;
            public double BottomCoord { get; set; } = double.MaxValue;

            public double BestCutDistLeft { get; set; } = double.MaxValue;
            public double BestCutDistRight { get; set; } = double.MaxValue;
            public double BestCutDistLeftTip { get; set; } = double.MaxValue;
            public double BestCutDistRightTip { get; set; } = double.MaxValue;
        }

        private static ConcreteBoundaryReferences ExtractConcreteBoundaryReferences(
            Element hostElement,
            ViewSection view,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH,
            double halfSpan)
        {
            var result = new ConcreteBoundaryReferences
            {
                LeftCoord = -halfSpan,
                RightCoord = halfSpan
            };

            var optList = new[]
            {
                new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = true },
                new Options { ComputeReferences = true, IncludeNonVisibleObjects = true }
            };

            foreach (var opt in optList)
            {
                var geomElem = hostElement.get_Geometry(opt);
                if (geomElem == null) continue;

                TraverseHostGeom(hostElement, geomElem, result, origin, measureAxis, dirH, halfSpan, view, null);
                if (result.LeftFaceRef != null || result.RightFaceRef != null ||
                    result.LeftEdgeRef != null || result.RightEdgeRef != null)
                {
                    break;
                }
            }

            if (hostElement is FamilyInstance fi)
            {
                try
                {
                    var leftRefs = fi.GetReferences(FamilyInstanceReferenceType.Left);
                    if (leftRefs != null && leftRefs.Count > 0 && result.LeftFaceRef == null)
                    {
                        result.LeftFaceRef = leftRefs[0];
                    }
                    var rightRefs = fi.GetReferences(FamilyInstanceReferenceType.Right);
                    if (rightRefs != null && rightRefs.Count > 0 && result.RightFaceRef == null)
                    {
                        result.RightFaceRef = rightRefs[0];
                    }
                    var bottomRefs = fi.GetReferences(FamilyInstanceReferenceType.Bottom);
                    if (bottomRefs != null && bottomRefs.Count > 0 && result.BottomFaceRef == null)
                    {
                        result.BottomFaceRef = bottomRefs[0];
                    }
                }
                catch { }
            }

            return result;
        }

        private static void TraverseHostGeom(
            Element hostElement,
            GeometryElement geomElem,
            ConcreteBoundaryReferences res,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH,
            double halfSpan,
            ViewSection view,
            GeometryInstance? parentInst = null)
        {
            if (geomElem == null) return;

            XYZ upNorm = view.UpDirection.Normalize();

            foreach (var geomObj in geomElem)
            {
                if (geomObj is GeometryInstance inst)
                {
                    TraverseHostGeom(hostElement, inst.GetInstanceGeometry(), res, origin, measureAxis, dirH, halfSpan, view, inst);
                }
                else if (geomObj is Solid solid && solid.Volume > 1e-6)
                {
                    foreach (Face face in solid.Faces)
                    {
                        if (face.Reference == null) continue;
                        if (face is PlanarFace pf)
                        {
                            XYZ norm = pf.FaceNormal.Normalize();
                            double dotLeft = norm.DotProduct(-measureAxis);
                            double dotRight = norm.DotProduct(measureAxis);
                            double coord = (pf.Origin - origin).DotProduct(measureAxis);

                            // BẮT BUỘC: Gắn thẻ định danh Instance bằng ParseFromStableRepresentation
                            // để tạo chuỗi chính xác dạng <host.UniqueId>:0:INSTANCE:<symbolRef> như RevitLookup hiển thị
                            Reference faceRef = face.Reference;
                            if (parentInst != null && hostElement != null)
                            {
                                try
                                {
                                    string symStable = face.Reference.ConvertToStableRepresentation(view.Document);
                                    string instStable = $"{hostElement.UniqueId}:0:INSTANCE:{symStable}";
                                    faceRef = Reference.ParseFromStableRepresentation(view.Document, instStable);
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"[ParseFromStableRepresentation Face] Error: {ex.Message}");
                                }
                            }

                            // Mép trái bê tông (pháp tuyến ngược measureAxis)
                            if (dotLeft > 0.85 && Math.Abs(coord - (-halfSpan)) < halfSpan * 0.5)
                            {
                                if (res.LeftFaceRef == null || Math.Abs(coord - (-halfSpan)) < Math.Abs(res.LeftCoord - (-halfSpan)))
                                {
                                    res.LeftFaceRef = faceRef;
                                    res.LeftCoord = coord;
                                    if (res.LeftPt == null) res.LeftPt = pf.Origin;
                                }
                            }
                            // Mép phải bê tông (pháp tuyến cùng chiều measureAxis)
                            else if (dotRight > 0.85 && Math.Abs(coord - halfSpan) < halfSpan * 0.5)
                            {
                                if (res.RightFaceRef == null || Math.Abs(coord - halfSpan) < Math.Abs(res.RightCoord - halfSpan))
                                {
                                    res.RightFaceRef = faceRef;
                                    res.RightCoord = coord;
                                    if (res.RightPt == null) res.RightPt = pf.Origin;
                                }
                            }

                            // Đáy bê tông (pháp tuyến hướng xuống dưới so với UpDirection của View)
                            double dotBottom = norm.DotProduct(-upNorm);
                            double coordH = (pf.Origin - origin).DotProduct(upNorm);
                            if (dotBottom > 0.85)
                            {
                                if (res.BottomFaceRef == null || coordH < res.BottomCoord)
                                {
                                    res.BottomFaceRef = faceRef;
                                    res.BottomCoord = coordH;
                                    res.BottomPt = pf.Origin;
                                }
                            }
                            // Mặt trên bê tông (pháp tuyến hướng lên trên so với UpDirection của View)
                            // Lọc dotTop > 0.98 để loại bỏ 2 mặt vát nghiêng (~15-25 độ), đồng thời hỗ trợ mặt trên có dốc thoát nước nhẹ
                            double dotTop = norm.DotProduct(upNorm);
                            if (dotTop > 0.98)
                            {
                                XYZ fMid = face.Evaluate(new UV(0.5, 0.5));
                                double fCoordH = (fMid - origin).DotProduct(upNorm);
                                if (res.TopFaceRef == null || dotTop > res.BestDotTop + 0.002 || (Math.Abs(dotTop - res.BestDotTop) <= 0.002 && fCoordH > res.TopCoord))
                                {
                                    res.TopFaceRef = faceRef;
                                    res.TopCoord = fCoordH;
                                    res.TopPt = fMid;
                                    res.BestDotTop = dotTop;

                                    // Tìm điểm thấp nhất trên các cạnh thuộc mặt trên (dùng khi mặt trên có dốc thoát nước)
                                    res.TopLowestCoord = double.MaxValue;
                                    res.TopLowestPointRef = null;
                                    foreach (EdgeArray loop in pf.EdgeLoops)
                                    {
                                        foreach (Edge fe in loop)
                                        {
                                            var fc = fe.AsCurve();
                                            if (fc == null) continue;
                                            for (int ei = 0; ei < 2; ei++)
                                            {
                                                var epRef = fc.GetEndPointReference(ei);
                                                if (epRef == null) continue;
                                                double epH = (fc.GetEndPoint(ei) - origin).DotProduct(upNorm);
                                                if (epH < res.TopLowestCoord)
                                                {
                                                    Reference finalEpRef = epRef;
                                                    if (parentInst != null && hostElement != null)
                                                    {
                                                        try
                                                        {
                                                            string symStable = epRef.ConvertToStableRepresentation(view.Document);
                                                            string instStable = $"{hostElement.UniqueId}:0:INSTANCE:{symStable}";
                                                            finalEpRef = Reference.ParseFromStableRepresentation(view.Document, instStable);
                                                        }
                                                        catch (Exception ex)
                                                        {
                                                            Debug.WriteLine($"[ParseFromStableRepresentation TopEndPt] Error: {ex.Message}");
                                                        }
                                                    }
                                                    res.TopLowestCoord = epH;
                                                    res.TopLowestPointRef = finalEpRef;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    foreach (Edge edge in solid.Edges)
                    {
                        if (edge.Reference == null) continue;
                        var edgeCurve = edge.AsCurve();
                        XYZ p0 = edgeCurve.GetEndPoint(0);
                        XYZ p1 = edgeCurve.GetEndPoint(1);
                        XYZ edgeVec = (p1 - p0).Normalize();

                        Reference edgeRef = edge.Reference;
                        if (parentInst != null && hostElement != null)
                        {
                            try
                            {
                                string symStable = edge.Reference.ConvertToStableRepresentation(view.Document);
                                string instStable = $"{hostElement.UniqueId}:0:INSTANCE:{symStable}";
                                edgeRef = Reference.ParseFromStableRepresentation(view.Document, instStable);
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"[ParseFromStableRepresentation Edge] Error: {ex.Message}");
                            }
                        }

                        // Cạnh đứng (song song upNorm)
                        if (Math.Abs(edgeVec.DotProduct(upNorm)) > 0.85)
                        {
                            XYZ mid = edge.Evaluate(0.5);
                            double coord = (mid - origin).DotProduct(measureAxis);

                            if (Math.Abs(coord - (-halfSpan)) < 1.0)
                            {
                                if (res.LeftEdgeRef == null)
                                {
                                    res.LeftEdgeRef = edgeRef;
                                    res.LeftEndPointRef = edgeCurve.GetEndPointReference(0);
                                    res.LeftPt = mid;
                                }
                            }
                            else if (Math.Abs(coord - halfSpan) < 1.0)
                            {
                                if (res.RightEdgeRef == null)
                                {
                                    res.RightEdgeRef = edgeRef;
                                    res.RightEndPointRef = edgeCurve.GetEndPointReference(0);
                                    res.RightPt = mid;
                                }
                            }
                        }
                        // Cạnh đáy/đỉnh ngang (vuông góc upNorm)
                        else if (Math.Abs(edgeVec.DotProduct(upNorm)) < 0.05)
                        {
                            XYZ mid = edge.Evaluate(0.5);
                            double coordH = (mid - origin).DotProduct(upNorm);
                            if (coordH < -0.05 && (res.BottomEdgeRef == null || coordH < res.BottomCoord))
                            {
                                res.BottomEdgeRef = edgeRef;
                                if (res.BottomCoord == double.MaxValue) res.BottomCoord = coordH;
                            }
                            else if (coordH > 0.05 && (res.TopEdgeRef == null || coordH > res.TopCoord))
                            {
                                res.TopEdgeRef = edgeRef;
                                if (res.TopCoord == double.MinValue) res.TopCoord = coordH;
                            }
                        }
                    }
                }
            }
        }

        private static bool IsEndOnVaryEdge(PlankGeometryModel model, PlankRebarConfigItem item, bool isLeftEnd)
        {
            if (model == null || !model.IsSkewedPlan || model.PlanPolygon == null || model.PlanPolygon.Count < 3)
                return false;

            int edgeIdx = isLeftEnd ? item.AssignedEdgeLeftIndex : item.AssignedEdgeRightIndex;
            if (edgeIdx < 0 || edgeIdx >= model.PlanPolygon.Count)
                return false;

            var p1 = model.PlanPolygon[edgeIdx];
            var p2 = model.PlanPolygon[(edgeIdx + 1) % model.PlanPolygon.Count];
            double dx = Math.Abs(p2.X - p1.X);
            double dy = Math.Abs(p2.Y - p1.Y);

            return item.Direction == "Transverse" ? (dy > 5.0) : (dx > 5.0);
        }

        private static RebarBoundaryReferences ExtractRebarBoundaryReferences(
            Rebar rebar,
            ViewSection view,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH)
        {
            var res = new RebarBoundaryReferences();

            // Ưu tiên trích xuất hình học theo ViewSection để lấy đúng thanh và đối tượng hiển thị trong View
            var optList = new[]
            {
                new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = false },
                new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = true },
                new Options { ComputeReferences = true, IncludeNonVisibleObjects = false },
                new Options { ComputeReferences = true, IncludeNonVisibleObjects = true }
            };

            foreach (var opt in optList)
            {
                var geomElem = rebar.get_Geometry(opt);
                if (geomElem == null) continue;

                TraverseRebarGeom(geomElem, res, origin, measureAxis, dirH, view);
                bool hasBasicBoundary = res.LeftVerticalLineRef != null || res.RightVerticalLineRef != null ||
                                        res.LeftFaceRef != null || res.RightFaceRef != null ||
                                        res.LeftEdgeRef != null || res.RightEdgeRef != null ||
                                        res.LeftEndPointRef != null || res.RightEndPointRef != null ||
                                        res.LeftmostVerticalRef != null;
                if (hasBasicBoundary)
                {
                    break;
                }
            }

            return res;
        }

        private static void TraverseRebarGeom(
            GeometryElement geomElem,
            RebarBoundaryReferences res,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH,
            ViewSection view)
        {
            if (geomElem == null) return;

            XYZ viewOrigin = view.Origin;
            XYZ viewDir = view.ViewDirection.Normalize();

            foreach (var geomObj in geomElem)
            {
                if (geomObj is GeometryInstance inst)
                {
                    TraverseRebarGeom(inst.GetInstanceGeometry(), res, origin, measureAxis, dirH, view);
                }
                else if (geomObj is Solid solid && solid.Volume > 1e-6)
                {
                    foreach (Face face in solid.Faces)
                    {
                        if (face.Reference == null) continue;
                        XYZ pt = face.Evaluate(new UV(0.5, 0.5));
                        double cutDist = Math.Abs((pt - viewOrigin).DotProduct(viewDir));
                        if (cutDist > 2.0) continue;

                        double coordM = (pt - origin).DotProduct(measureAxis);
                        double coordH = (pt - origin).DotProduct(dirH);

                        if (face is PlanarFace pf)
                        {
                            XYZ norm = pf.FaceNormal.Normalize();
                            if (norm.DotProduct(-measureAxis) > 0.995)
                            {
                                if (coordM < 0)
                                {
                                    if (cutDist < res.BestCutDistLeft || res.LeftFaceRef == null)
                                    {
                                        res.LeftFaceRef = face.Reference;
                                        res.LeftCoord = coordM;
                                        res.LeftPt = pt;
                                        res.BestCutDistLeft = cutDist;
                                    }
                                }
                                else if (coordH > -0.15)
                                {
                                    // Mặt đầu mút bên trong của móc U bên phải (hướng vào trong -measureAxis)
                                    if (cutDist < res.BestCutDistRightTip || res.RightHookTipRef == null)
                                    {
                                        res.RightHookTipRef = face.Reference;
                                        res.RightHookTipCoord = coordM;
                                        res.BestCutDistRightTip = cutDist;
                                    }
                                }
                            }
                            else if (norm.DotProduct(measureAxis) > 0.995)
                            {
                                if (coordM > 0)
                                {
                                    if (cutDist < res.BestCutDistRight || res.RightFaceRef == null)
                                    {
                                        res.RightFaceRef = face.Reference;
                                        res.RightCoord = coordM;
                                        res.RightPt = pt;
                                        res.BestCutDistRight = cutDist;
                                    }
                                }
                                else if (coordH > -0.15)
                                {
                                    // Mặt đầu mút bên trong của móc U bên trái (hướng vào trong +measureAxis)
                                    if (cutDist < res.BestCutDistLeftTip || res.LeftHookTipRef == null)
                                    {
                                        res.LeftHookTipRef = face.Reference;
                                        res.LeftHookTipCoord = coordM;
                                        res.BestCutDistLeftTip = cutDist;
                                    }
                                }
                            }

                            if (norm.DotProduct(dirH) > 0.995)
                            {
                                if (coordM < 0 && coordH > res.LeftTopZ)
                                {
                                    res.LeftTopZ = coordH;
                                    res.LeftTopCurveRef = face.Reference;
                                }
                                else if (coordM >= 0 && coordH > res.RightTopZ)
                                {
                                    res.RightTopZ = coordH;
                                    res.RightTopCurveRef = face.Reference;
                                }

                                if (coordH > res.TopCoord)
                                {
                                    res.TopCoord = coordH;
                                    res.TopFaceOrEdgeRef = face.Reference;
                                    res.TopPt = pt;
                                }
                            }
                            else if (norm.DotProduct(-dirH) > 0.995)
                            {
                                if (coordH < res.BottomCoord)
                                {
                                    res.BottomCoord = coordH;
                                    res.BottomFaceOrEdgeRef = face.Reference;
                                    res.BottomPt = pt;
                                }
                            }
                        }
                    }

                    foreach (Edge edge in solid.Edges)
                    {
                        if (edge.Reference == null) continue;
                        XYZ midPt = edge.Evaluate(0.5);
                        double cutDist = Math.Abs((midPt - viewOrigin).DotProduct(viewDir));
                        if (cutDist > 2.0) continue;

                        double coordM = (midPt - origin).DotProduct(measureAxis);
                        double coordH = (midPt - origin).DotProduct(dirH);

                        var edgeCurve = edge.AsCurve();
                        bool isStraightLine = edgeCurve is Line;
                        XYZ edgeVec = (edgeCurve.GetEndPoint(1) - edgeCurve.GetEndPoint(0)).Normalize();
                        if (isStraightLine && Math.Abs(edgeVec.DotProduct(dirH)) > 0.995)
                        {
                            // Track leftmost & rightmost full-height vertical edges across the whole rebar (for Links chain & X width dim)
                            if (edgeCurve.Length > 0.25)
                            {
                                if (cutDist < res.BestCutDistLeftmost - 0.05 ||
                                    (Math.Abs(cutDist - res.BestCutDistLeftmost) <= 0.05 && coordM < res.LeftmostCoord) ||
                                    res.LeftmostVerticalRef == null)
                                {
                                    res.LeftmostVerticalRef = edge.Reference;
                                    res.LeftmostCoord = coordM;
                                    res.BestCutDistLeftmost = cutDist;
                                }

                                if (cutDist < res.BestCutDistRightmost - 0.05 ||
                                    (Math.Abs(cutDist - res.BestCutDistRightmost) <= 0.05 && coordM > res.RightmostCoord) ||
                                    res.RightmostVerticalRef == null)
                                {
                                    res.RightmostVerticalRef = edge.Reference;
                                    res.RightmostCoord = coordM;
                                    res.BestCutDistRightmost = cutDist;
                                }
                            }

                            if (coordM < 0)
                            {
                                if (cutDist < res.BestCutDistLeft || res.LeftVerticalLineRef == null)
                                {
                                    res.LeftVerticalLineRef = edge.Reference;
                                    res.LeftCoord = coordM;
                                    res.LeftPt = midPt;
                                    res.BestCutDistLeft = cutDist;
                                }
                            }
                            else
                            {
                                if (cutDist < res.BestCutDistRight || res.RightVerticalLineRef == null)
                                {
                                    res.RightVerticalLineRef = edge.Reference;
                                    res.RightCoord = coordM;
                                    res.RightPt = midPt;
                                    res.BestCutDistRight = cutDist;
                                }
                            }
                        }

                        if (coordM < res.LeftCoord)
                        {
                            res.LeftCoord = coordM;
                            if (isStraightLine && Math.Abs(edgeVec.DotProduct(dirH)) > 0.995)
                                res.LeftEdgeRef = edge.Reference;
                            if (res.LeftPt == null) res.LeftPt = midPt;
                        }
                        if (coordM > res.RightCoord)
                        {
                            res.RightCoord = coordM;
                            if (isStraightLine && Math.Abs(edgeVec.DotProduct(dirH)) > 0.995)
                                res.RightEdgeRef = edge.Reference;
                            if (res.RightPt == null) res.RightPt = midPt;
                        }

                        double h0 = (edgeCurve.GetEndPoint(0) - origin).DotProduct(dirH);
                        double h1 = (edgeCurve.GetEndPoint(1) - origin).DotProduct(dirH);
                        double maxEdgeH = Math.Max(h0, h1);
                        int topEdgePtIdx = (h0 >= h1) ? 0 : 1;

                        if (coordM < 0)
                        {
                            if (isStraightLine && Math.Abs(edgeVec.DotProduct(measureAxis)) > 0.995 && maxEdgeH >= res.LeftTopZ - 1e-4)
                            {
                                res.LeftTopZ = Math.Max(res.LeftTopZ, maxEdgeH);
                                res.LeftTopCurveRef = edge.Reference;
                            }
                            else if (maxEdgeH > res.LeftTopZ)
                            {
                                res.LeftTopZ = maxEdgeH;
                            }

                            if (isStraightLine && Math.Abs(edgeVec.DotProduct(measureAxis)) > 0.995 && coordH > -0.15 && edgeCurve.Length < 2.0)
                            {
                                double cm0 = (edgeCurve.GetEndPoint(0) - origin).DotProduct(measureAxis);
                                double cm1 = (edgeCurve.GetEndPoint(1) - origin).DotProduct(measureAxis);
                                int innerIdx = cm0 > cm1 ? 0 : 1;
                                double innerM = Math.Max(cm0, cm1);
                                var epRef = edgeCurve.GetEndPointReference(innerIdx);
                                if (epRef != null && (cutDist < res.BestCutDistLeftTip || res.LeftHookTipEndPointRef == null))
                                {
                                    res.LeftHookTipEndPointRef = epRef;
                                    if (res.LeftHookTipRef == null) res.LeftHookTipCoord = innerM;
                                }
                            }
                        }
                        else if (coordM >= 0)
                        {
                            if (isStraightLine && Math.Abs(edgeVec.DotProduct(measureAxis)) > 0.995 && maxEdgeH >= res.RightTopZ - 1e-4)
                            {
                                res.RightTopZ = Math.Max(res.RightTopZ, maxEdgeH);
                                res.RightTopCurveRef = edge.Reference;
                            }
                            else if (maxEdgeH > res.RightTopZ)
                            {
                                res.RightTopZ = maxEdgeH;
                            }

                            if (isStraightLine && Math.Abs(edgeVec.DotProduct(measureAxis)) > 0.995 && coordH > -0.15 && edgeCurve.Length < 2.0)
                            {
                                double cm0 = (edgeCurve.GetEndPoint(0) - origin).DotProduct(measureAxis);
                                double cm1 = (edgeCurve.GetEndPoint(1) - origin).DotProduct(measureAxis);
                                int innerIdx = cm0 < cm1 ? 0 : 1;
                                double innerM = Math.Min(cm0, cm1);
                                var epRef = edgeCurve.GetEndPointReference(innerIdx);
                                if (epRef != null && (cutDist < res.BestCutDistRightTip || res.RightHookTipEndPointRef == null))
                                {
                                    res.RightHookTipEndPointRef = epRef;
                                    if (res.RightHookTipRef == null) res.RightHookTipCoord = innerM;
                                }
                            }
                        }

                        if (coordH > res.TopCoord)
                        {
                            res.TopCoord = coordH;
                            if (res.TopFaceOrEdgeRef == null && isStraightLine && Math.Abs(edgeVec.DotProduct(measureAxis)) > 0.995)
                                res.TopFaceOrEdgeRef = edge.Reference;
                            if (res.TopPt == null) res.TopPt = midPt;
                        }
                        if (coordH < res.BottomCoord)
                        {
                            res.BottomCoord = coordH;
                            if (res.BottomFaceOrEdgeRef == null && isStraightLine && Math.Abs(edgeVec.DotProduct(measureAxis)) > 0.995)
                                res.BottomFaceOrEdgeRef = edge.Reference;
                            if (res.BottomPt == null) res.BottomPt = midPt;
                        }
                    }
                }
                else if (geomObj is Curve curve)
                {
                    if (!curve.IsBound) continue;
                    XYZ p0 = curve.GetEndPoint(0);
                    XYZ p1 = curve.GetEndPoint(1);
                    XYZ midPt = (p0 + p1) * 0.5;

                    double cutDist = Math.Abs((midPt - viewOrigin).DotProduct(viewDir));
                    if (cutDist > 2.0) continue;

                    bool isLineCurve = curve is Line;
                    XYZ cDir = (p1 - p0).Normalize();
                    double dotH = Math.Abs(cDir.DotProduct(dirH));
                    double dotM = Math.Abs(cDir.DotProduct(measureAxis));

                    // 1. Phân loại đoạn thẳng đứng (Hook hoặc đoạn uốn đứng)
                    if (isLineCurve && dotH > 0.99 && curve.Reference != null)
                    {
                        double coordM = (midPt - origin).DotProduct(measureAxis);
                        double topZ = Math.Max((p0 - origin).DotProduct(dirH), (p1 - origin).DotProduct(dirH));
                        int topIdx = (p0 - origin).DotProduct(dirH) > (p1 - origin).DotProduct(dirH) ? 0 : 1;

                        if (curve.Length > 0.25)
                        {
                            if (cutDist < res.BestCutDistLeftmost - 0.05 ||
                                (Math.Abs(cutDist - res.BestCutDistLeftmost) <= 0.05 && coordM < res.LeftmostCoord) ||
                                res.LeftmostVerticalRef == null)
                            {
                                res.LeftmostVerticalRef = curve.Reference;
                                res.LeftmostCoord = coordM;
                                res.BestCutDistLeftmost = cutDist;
                            }

                            if (cutDist < res.BestCutDistRightmost - 0.05 ||
                                (Math.Abs(cutDist - res.BestCutDistRightmost) <= 0.05 && coordM > res.RightmostCoord) ||
                                res.RightmostVerticalRef == null)
                            {
                                res.RightmostVerticalRef = curve.Reference;
                                res.RightmostCoord = coordM;
                                res.BestCutDistRightmost = cutDist;
                            }
                        }

                        if (coordM < 0)
                        {
                            // Luôn ưu tiên đoạn thẳng đứng ở mép ngoài cùng (coordM nhỏ nhất / âm nhất)
                            if (res.LeftVerticalLineRef == null || coordM < res.LeftCoord)
                            {
                                res.LeftVerticalLineRef = curve.Reference;
                                res.LeftCoord = coordM;
                                res.LeftPt = midPt;
                                res.BestCutDistLeft = cutDist;
                            }
                            // Đoạn Line thẳng đứng ngắn (~đường kính thép) ở trên cao = mặt cắt đầu mút móc U-Hook bên trái
                            if (curve.Length <= 0.2 && topZ > -0.15)
                            {
                                if (cutDist < res.BestCutDistLeftTip - 0.05 ||
                                    (Math.Abs(cutDist - res.BestCutDistLeftTip) <= 0.05 && coordM > res.LeftHookTipCoord) ||
                                    res.LeftHookTipRef == null)
                                {
                                    res.LeftHookTipRef = curve.Reference;
                                    res.LeftHookTipCoord = coordM;
                                    res.BestCutDistLeftTip = cutDist;
                                }
                            }
                            if (topZ > res.LeftTopZ)
                            {
                                res.LeftTopZ = topZ;
                                res.LeftTopEndPointRef = curve.GetEndPointReference(topIdx);
                            }
                        }
                        else
                        {
                            // Luôn ưu tiên đoạn thẳng đứng ở mép ngoài cùng (coordM lớn nhất / dương nhất)
                            if (res.RightVerticalLineRef == null || coordM > res.RightCoord)
                            {
                                res.RightVerticalLineRef = curve.Reference;
                                res.RightCoord = coordM;
                                res.RightPt = midPt;
                                res.BestCutDistRight = cutDist;
                            }
                            // Đoạn Line thẳng đứng ngắn (~đường kính thép) ở trên cao = mặt cắt đầu mút móc U-Hook bên phải
                            if (curve.Length <= 0.2 && topZ > -0.15)
                            {
                                if (cutDist < res.BestCutDistRightTip - 0.05 ||
                                    (Math.Abs(cutDist - res.BestCutDistRightTip) <= 0.05 && coordM < res.RightHookTipCoord) ||
                                    res.RightHookTipRef == null)
                                {
                                    res.RightHookTipRef = curve.Reference;
                                    res.RightHookTipCoord = coordM;
                                    res.BestCutDistRightTip = cutDist;
                                }
                            }
                            if (topZ > res.RightTopZ)
                            {
                                res.RightTopZ = topZ;
                                res.RightTopEndPointRef = curve.GetEndPointReference(topIdx);
                            }
                        }

                        if (topZ > res.TopCoord)
                        {
                            res.TopCoord = topZ;
                            res.TopPt = p0.Z > p1.Z ? p0 : p1;
                        }
                    }
                    // 2. Phân loại thân thanh ngang (Horizontal bar)
                    else if (isLineCurve && dotM > 0.99 && curve.Reference != null)
                    {
                        double segZ = (midPt - origin).DotProduct(dirH);
                        double segM = (midPt - origin).DotProduct(measureAxis);
                        // Nếu đoạn ngang này ở trên cao (móc U bẻ ngang): đoạn ngắn hơn thân chính và có Z cao hơn đáy
                        bool isHookTopSegment = curve.Length < 2.0 && (segZ > res.BottomCoord + 0.05 || segZ > -0.2);
                        if (isHookTopSegment)
                        {
                            double cM0 = (p0 - origin).DotProduct(measureAxis);
                            double cM1 = (p1 - origin).DotProduct(measureAxis);
                            if (segM < 0)
                            {
                                if (res.LeftTopCurveRef == null || segZ > res.LeftTopZ)
                                {
                                    if (segZ > res.LeftTopZ) res.LeftTopZ = segZ;
                                    res.LeftTopCurveRef = curve.Reference;
                                }
                                if (segZ >= res.TopCoord - 1e-4)
                                {
                                    res.TopCoord = Math.Max(res.TopCoord, segZ);
                                    res.TopFaceOrEdgeRef = curve.Reference;
                                }
                                int innerIdx = (cM0 > cM1) ? 0 : 1;
                                double innerM = Math.Max(cM0, cM1);
                                if (innerM > res.LeftHookTipCoord && res.LeftHookTipRef == null)
                                {
                                    res.LeftHookTipCoord = innerM;
                                }
                                if (res.LeftHookTipEndPointRef == null)
                                {
                                    res.LeftHookTipEndPointRef = curve.GetEndPointReference(innerIdx);
                                }
                            }
                            else
                            {
                                if (res.RightTopCurveRef == null || segZ > res.RightTopZ)
                                {
                                    if (segZ > res.RightTopZ) res.RightTopZ = segZ;
                                    res.RightTopCurveRef = curve.Reference;
                                }
                                if (segZ >= res.TopCoord - 1e-4)
                                {
                                    res.TopCoord = Math.Max(res.TopCoord, segZ);
                                    res.TopFaceOrEdgeRef = curve.Reference;
                                }
                                int innerIdx = (cM0 < cM1) ? 0 : 1;
                                double innerM = Math.Min(cM0, cM1);
                                if (innerM < res.RightHookTipCoord && res.RightHookTipRef == null)
                                {
                                    res.RightHookTipCoord = innerM;
                                }
                                if (res.RightHookTipEndPointRef == null)
                                {
                                    res.RightHookTipEndPointRef = curve.GetEndPointReference(innerIdx);
                                }
                            }
                        }
                        else
                        {
                            res.HorizontalBarCurveRef = curve.Reference;
                            double botZ = (midPt - origin).DotProduct(dirH);
                            if (botZ < res.BottomCoord)
                            {
                                res.BottomCoord = botZ;
                                res.BottomFaceOrEdgeRef = curve.Reference;
                                res.BottomPt = midPt;
                            }
                        }
                    }

                    // 3. Trích xuất Reference các điểm đầu mút (EndPointReference)
                    try
                    {
                        var ref0 = curve.GetEndPointReference(0);
                        if (ref0 != null)
                        {
                            double coordM0 = (p0 - origin).DotProduct(measureAxis);
                            if (coordM0 < 0)
                            {
                                if (cutDist < res.BestCutDistLeft || res.LeftEndPointRef == null)
                                {
                                    if (res.LeftVerticalLineRef == null) res.LeftCoord = coordM0;
                                    res.LeftEndPointRef = ref0;
                                    if (res.LeftPt == null) res.LeftPt = p0;
                                }
                            }
                            else
                            {
                                if (cutDist < res.BestCutDistRight || res.RightEndPointRef == null)
                                {
                                    if (res.RightVerticalLineRef == null) res.RightCoord = coordM0;
                                    res.RightEndPointRef = ref0;
                                    if (res.RightPt == null) res.RightPt = p0;
                                }
                            }
                        }

                        var ref1 = curve.GetEndPointReference(1);
                        if (ref1 != null)
                        {
                            double coordM1 = (p1 - origin).DotProduct(measureAxis);
                            if (coordM1 < 0)
                            {
                                if (cutDist < res.BestCutDistLeft || res.LeftEndPointRef == null)
                                {
                                    if (res.LeftVerticalLineRef == null) res.LeftCoord = coordM1;
                                    res.LeftEndPointRef = ref1;
                                    if (res.LeftPt == null) res.LeftPt = p1;
                                }
                            }
                            else
                            {
                                if (cutDist < res.BestCutDistRight || res.RightEndPointRef == null)
                                {
                                    if (res.RightVerticalLineRef == null) res.RightCoord = coordM1;
                                    res.RightEndPointRef = ref1;
                                    if (res.RightPt == null) res.RightPt = p1;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[TraverseRebarGeom] Error reading EndPointReference: {ex.Message}");
                    }
                }
            }
        }

        private static bool CreateDimensionBetweenConcreteAndRebar(
            Document doc,
            ViewSection view,
            ConcreteBoundaryReferences concreteRefs,
            RebarBoundaryReferences rebarRefs,
            bool isLeft,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH,
            double halfH,
            double offsetMm,
            string layerName,
            DimensionType? dimType,
            List<string> details,
            double? explicitDimOffset = null)
        {
            double concreteCoord = isLeft ? concreteRefs.LeftCoord : concreteRefs.RightCoord;
            double barCoord = isLeft ? rebarRefs.LeftCoord : rebarRefs.RightCoord;

            var candidatePairs = new List<(Reference cRef, Reference rRef, string desc)>();

            Reference? cFace = isLeft ? concreteRefs.LeftFaceRef : concreteRefs.RightFaceRef;
            Reference? cEdge = isLeft ? concreteRefs.LeftEdgeRef : concreteRefs.RightEdgeRef;
            Reference? cEndPt = isLeft ? concreteRefs.LeftEndPointRef : concreteRefs.RightEndPointRef;

            Reference? rVertLine = isLeft ? rebarRefs.LeftVerticalLineRef : rebarRefs.RightVerticalLineRef;
            Reference? rFace = isLeft ? rebarRefs.LeftFaceRef : rebarRefs.RightFaceRef;
            Reference? rEdge = isLeft ? rebarRefs.LeftEdgeRef : rebarRefs.RightEdgeRef;
            Reference? rEndPt = isLeft ? rebarRefs.LeftEndPointRef : rebarRefs.RightEndPointRef;

            // 1. Ưu tiên cao nhất: Bắt Face-to-Line hoặc Edge-to-Line (Chuẩn Revit UI khi người dùng vẽ tay)
            if (cFace != null && rVertLine != null) candidatePairs.Add((cFace, rVertLine, "ConcretePlanarFace-to-RebarVerticalHookLine"));
            if (cEdge != null && rVertLine != null) candidatePairs.Add((cEdge, rVertLine, "ConcreteVerticalEdge-to-RebarVerticalHookLine"));

            // 2. Bắt Face-to-Face hoặc Edge-to-Edge nếu có Solid
            if (cFace != null && rFace != null) candidatePairs.Add((cFace, rFace, "Face-to-Face"));
            if (cEdge != null && rEdge != null) candidatePairs.Add((cEdge, rEdge, "Edge-to-Edge"));
            if (cFace != null && rEdge != null) candidatePairs.Add((cFace, rEdge, "ConcreteFace-to-RebarEdge"));
            if (cEdge != null && rFace != null) candidatePairs.Add((cEdge, rFace, "ConcreteEdge-to-RebarFace"));

            // 3. Bắt Face-to-EndPoint hoặc Edge-to-EndPoint (cho thép thẳng)
            if (cFace != null && rEndPt != null) candidatePairs.Add((cFace, rEndPt, "ConcreteFace-to-RebarEndPoint"));
            if (cEdge != null && rEndPt != null) candidatePairs.Add((cEdge, rEndPt, "ConcreteEdge-to-RebarEndPoint"));
            if (cEndPt != null && rEndPt != null) candidatePairs.Add((cEndPt, rEndPt, "ConcreteCornerPoint-to-RebarEndPoint"));

            if (candidatePairs.Count == 0)
            {
                details.Add($"      [Bỏ qua {layerName} {(isLeft ? "Trái" : "Phải")}]: Không tìm thấy Geometric Reference hợp lệ trên Bê tông hoặc Thép.");
                return false;
            }

            XYZ viewOrigin = view.Origin;
            XYZ viewDir = view.ViewDirection.Normalize();
            XYZ rightDir = view.RightDirection.Normalize();
            XYZ upDir = view.UpDirection.Normalize();

            // Đảm bảo tâm mặt cắt (cutCenter) nằm CHÍNH XÁC trên mặt phẳng chiếu 2D của ViewSection (Z-Depth = 0)
            XYZ cutCenter = origin - (origin - viewOrigin).DotProduct(viewDir) * viewDir;

            double dimOffsetFromOrigin;
            if (explicitDimOffset.HasValue)
            {
                dimOffsetFromOrigin = explicitDimOffset.Value;
            }
            else
            {
                bool hasVerticalHook = rVertLine != null || (rebarRefs.TopCoord > rebarRefs.BottomCoord + 0.1);
                bool isTopLayer = layerName.StartsWith("T", StringComparison.OrdinalIgnoreCase);

                if (hasVerticalHook)
                {
                    double topZ = Math.Max(halfH, rebarRefs.TopCoord);
                    dimOffsetFromOrigin = topZ + 80.0 * MmToFeet;
                }
                else if (isTopLayer)
                {
                    double layerStagger = layerName.Contains("2") ? 180.0 : 120.0;
                    dimOffsetFromOrigin = halfH + layerStagger * MmToFeet;
                }
                else
                {
                    double layerStagger = 120.0;
                    if (layerName.Contains("B2") || layerName.Contains("2")) layerStagger = 180.0;
                    else if (layerName.IndexOf("Link", StringComparison.OrdinalIgnoreCase) >= 0) layerStagger = 240.0;
                    dimOffsetFromOrigin = -halfH - layerStagger * MmToFeet;
                }
            }

            // Điểm đầu và điểm cuối của đường Dim nằm chuẩn xác 100% trên mặt phẳng cắt Z=0 của Section
            XYZ p1 = cutCenter + rightDir * concreteCoord + upDir * dimOffsetFromOrigin;
            XYZ p2 = cutCenter + rightDir * barCoord + upDir * dimOffsetFromOrigin;

            double dist = p1.DistanceTo(p2);
            if (dist < 1e-3)
            {
                details.Add($"      [Bỏ qua {layerName}]: Khoảng cách đo quá nhỏ ({dist * FeetToMm:F1}mm).");
                return false;
            }

            if ((p2 - p1).DotProduct(rightDir) < 0)
            {
                var temp = p1; p1 = p2; p2 = temp;
            }

            Line dimLine = Line.CreateBound(p1, p2);

            foreach (var pair in candidatePairs)
            {
                var refArray = new ReferenceArray();
                refArray.Append(pair.cRef);
                refArray.Append(pair.rRef);

                if (TryCreateDimensionSafe(doc, view, dimLine, refArray, dimType, out _, out string failReason))
                {
                    string typeStr = offsetMm > 0 ? $"Thò +{offsetMm:F0}mm" : $"Thụt vào {Math.Abs(offsetMm):F0}mm";
                    details.Add($"   └─ Gắn Dim {layerName} Mép {(isLeft ? "Trái" : "Phải")}: {typeStr} [Bắt trực tiếp {pair.desc}]");
                    return true;
                }
                Debug.WriteLine($"[CreateDimensionBetweenConcreteAndRebar] Pair {pair.desc} failed: {failReason}");
            }

            details.Add($"      [Cảnh báo {layerName} {(isLeft ? "Trái" : "Phải")}]: Đã thử các cặp Reference nhưng Revit không tạo được Dim.");
            return false;
        }

        private static bool CreateHookHeightDimension(
            Document doc,
            ViewSection view,
            ConcreteBoundaryReferences concreteRefs,
            RebarBoundaryReferences rebarRefs,
            bool isLeft,
            int tierIndex,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH,
            double halfH,
            string layerName,
            DimensionType? dimType,
            List<string> details)
        {
            double topZ = isLeft ? rebarRefs.LeftTopZ : rebarRefs.RightTopZ;
            if (topZ <= double.MinValue + 1.0)
            {
                topZ = rebarRefs.TopCoord;
            }

            double bottomZ = concreteRefs.BottomCoord != double.MaxValue && concreteRefs.BottomCoord < 0
                ? concreteRefs.BottomCoord
                : -halfH;

            double hookHeightMm = (topZ - bottomZ) * FeetToMm;
            if (hookHeightMm < 20.0)
            {
                return false;
            }

            XYZ viewOrigin = view.Origin;
            XYZ viewDir = view.ViewDirection.Normalize();
            XYZ rightDir = view.RightDirection.Normalize();
            XYZ upDir = view.UpDirection.Normalize();

            XYZ cutCenter = origin - (origin - viewOrigin).DotProduct(viewDir) * viewDir;

            double concX = isLeft ? concreteRefs.LeftCoord : concreteRefs.RightCoord;
            double barX = isLeft ? rebarRefs.LeftCoord : rebarRefs.RightCoord;

            // Đặt đường Dim thẳng đứng ở mép ngoài cấu kiện:
            double sideDist = (70.0 + tierIndex * 50.0) * MmToFeet;
            double dimX = isLeft ? Math.Min(concX, barX) - sideDist : Math.Max(concX, barX) + sideDist;

            XYZ p1 = cutCenter + rightDir * dimX + upDir * bottomZ;
            XYZ p2 = cutCenter + rightDir * dimX + upDir * topZ;

            if (p1.DistanceTo(p2) < 1e-3) return false;

            if ((p2 - p1).DotProduct(upDir) < 0)
            {
                var temp = p1; p1 = p2; p2 = temp;
            }

            Line dimLine = Line.CreateBound(p1, p2);

            var candidatePairs = new List<(Reference bRef, Reference tRef, string desc)>();
            Reference? cBotFace = concreteRefs.BottomFaceRef;
            Reference? cBotEdge = concreteRefs.BottomEdgeRef;
            Reference? rTopCurve = isLeft ? rebarRefs.LeftTopCurveRef : rebarRefs.RightTopCurveRef;
            Reference? rTopEndPt = isLeft ? rebarRefs.LeftTopEndPointRef : rebarRefs.RightTopEndPointRef;
            Reference? rTopGen = rebarRefs.TopFaceOrEdgeRef;

            if (cBotFace != null && rTopCurve != null) candidatePairs.Add((cBotFace, rTopCurve, "ConcreteBottomFace-to-RebarTopCurve"));
            if (cBotEdge != null && rTopCurve != null) candidatePairs.Add((cBotEdge, rTopCurve, "ConcreteBottomEdge-to-RebarTopCurve"));
            if (rTopCurve == null)
            {
                if (cBotFace != null && rTopGen != null) candidatePairs.Add((cBotFace, rTopGen, "ConcreteBottomFace-to-RebarTopFaceOrEdge"));
                if (cBotEdge != null && rTopGen != null) candidatePairs.Add((cBotEdge, rTopGen, "ConcreteBottomEdge-to-RebarTopFaceOrEdge"));
            }

            if (candidatePairs.Count == 0)
            {
                details.Add($"   └─ [Cảnh báo Móc {layerName} {(isLeft ? "Trái" : "Phải")}]: Không tìm thấy cặp Reference hợp lệ giữa Đáy bê tông và Đỉnh móc.");
                return false;
            }

            foreach (var pair in candidatePairs)
            {
                var refArray = new ReferenceArray();
                refArray.Append(pair.bRef);
                refArray.Append(pair.tRef);

                if (TryCreateDimensionSafe(doc, view, dimLine, refArray, dimType, out _, out string failReason))
                {
                    details.Add($"   └─ Gắn Dim Chiều cao Móc {layerName} Mép {(isLeft ? "Trái" : "Phải")}: {hookHeightMm:F0}mm [Bắt {pair.desc}]");
                    return true;
                }
                Debug.WriteLine($"[CreateHookHeightDimension] Candidate {pair.desc} failed: {failReason}");
            }

            details.Add($"   └─ [Cảnh báo Móc {layerName} {(isLeft ? "Trái" : "Phải")}]: Đã thử các cặp Reference nhưng Revit không tạo được Dim hiển thị.");
            return false;
        }

        private static bool CreateHookHorizontalDimension(
            Document doc,
            ViewSection view,
            RebarBoundaryReferences rebarRefs,
            bool isLeft,
            int tierIndex,
            XYZ origin,
            XYZ measureAxis,
            XYZ dirH,
            double halfH,
            string layerName,
            DimensionType? dimType,
            List<string> details)
        {
            var tipCandidates = new List<(Reference? r, string desc)>();
            if (isLeft)
            {
                tipCandidates.Add((rebarRefs.LeftHookTipRef, "InnerHookTipLineOrFace"));
                tipCandidates.Add((rebarRefs.LeftHookTipEndPointRef, "InnerHookTipEndPoint"));
            }
            else
            {
                tipCandidates.Add((rebarRefs.RightHookTipRef, "InnerHookTipLineOrFace"));
                tipCandidates.Add((rebarRefs.RightHookTipEndPointRef, "InnerHookTipEndPoint"));
            }

            if (tipCandidates.All(t => t.r == null))
            {
                details.Add($"   └─ [Cảnh báo Đoạn ngang Móc {layerName} {(isLeft ? "Trái" : "Phải")}]: Không tìm thấy Reference đầu mút trong của móc.");
                return false;
            }

            var outerCandidates = new List<(Reference? r, string desc)>();
            if (isLeft)
            {
                outerCandidates.Add((rebarRefs.LeftVerticalLineRef, "OuterLeftVerticalEdge"));
                outerCandidates.Add((rebarRefs.LeftFaceRef, "OuterLeftFace"));
                outerCandidates.Add((rebarRefs.LeftEdgeRef, "OuterLeftEdge"));
                outerCandidates.Add((rebarRefs.LeftEndPointRef, "OuterLeftEndPoint"));
            }
            else
            {
                outerCandidates.Add((rebarRefs.RightVerticalLineRef, "OuterRightVerticalEdge"));
                outerCandidates.Add((rebarRefs.RightFaceRef, "OuterRightFace"));
                outerCandidates.Add((rebarRefs.RightEdgeRef, "OuterRightEdge"));
                outerCandidates.Add((rebarRefs.RightEndPointRef, "OuterRightEndPoint"));
            }

            double topZ = isLeft ? rebarRefs.LeftTopZ : rebarRefs.RightTopZ;
            if (topZ <= double.MinValue + 1.0)
            {
                topZ = rebarRefs.TopCoord > double.MinValue + 1.0 ? rebarRefs.TopCoord : halfH;
            }

            double paper10Mm = 10.0 * Math.Max(1, view.Scale) * MmToFeet;
            double dimZ = topZ + paper10Mm + tierIndex * (8.0 * Math.Max(1, view.Scale) * MmToFeet);

            XYZ viewOrigin = view.Origin;
            XYZ viewDir = view.ViewDirection.Normalize();
            XYZ rightDir = view.RightDirection.Normalize();
            XYZ upDir = view.UpDirection.Normalize();
            XYZ cutCenter = origin - (origin - viewOrigin).DotProduct(viewDir) * viewDir;

            double xStart = isLeft ? rebarRefs.LeftCoord : rebarRefs.RightHookTipCoord;
            double xEnd = isLeft ? rebarRefs.LeftHookTipCoord : rebarRefs.RightCoord;
            if (xStart >= double.MaxValue - 1.0 || xStart <= double.MinValue + 1.0 ||
                xEnd >= double.MaxValue - 1.0 || xEnd <= double.MinValue + 1.0 ||
                Math.Abs(xEnd - xStart) < 1e-3)
            {
                xStart = isLeft ? -0.5 : 0.2;
                xEnd = isLeft ? -0.2 : 0.5;
            }

            XYZ p1 = cutCenter + rightDir * xStart + upDir * dimZ;
            XYZ p2 = cutCenter + rightDir * xEnd + upDir * dimZ;
            if ((p2 - p1).DotProduct(rightDir) < 0)
            {
                var tmp = p1; p1 = p2; p2 = tmp;
            }
            if (p1.DistanceTo(p2) < 1e-3) return false;

            Line dimLine = Line.CreateBound(p1, p2);

            foreach (var cand in outerCandidates)
            {
                if (cand.r == null) continue;
                foreach (var tip in tipCandidates)
                {
                    if (tip.r == null) continue;

                    var refArray = new ReferenceArray();
                    if (isLeft)
                    {
                        refArray.Append(cand.r);
                        refArray.Append(tip.r);
                    }
                    else
                    {
                        refArray.Append(tip.r);
                        refArray.Append(cand.r);
                    }

                    if (TryCreateDimensionSafe(doc, view, dimLine, refArray, dimType, out _, out string failReason))
                    {
                        double valMm = p1.DistanceTo(p2) * FeetToMm;
                        details.Add($"   └─ Gắn Dim Đoạn ngang Móc {layerName} Mép {(isLeft ? "Trái" : "Phải")}: {valMm:F0}mm [Bắt {cand.desc} - {tip.desc}]");
                        return true;
                    }
                    Debug.WriteLine($"[CreateHookHorizontalDimension] {cand.desc} + {tip.desc} failed: {failReason}");
                }
            }

            details.Add($"   └─ [Cảnh báo Đoạn ngang Móc {layerName} {(isLeft ? "Trái" : "Phải")}]: Không tạo được Dim hiển thị.");
            return false;
        }

        private static Rebar? FindRepresentativeRebarForLayer(
            IList<Rebar> hostRebars,
            PlankRebarConfigItem layerItem,
            PlankGeometryModel model,
            XYZ origin,
            XYZ dirL,
            XYZ dirW,
            XYZ dirH,
            double coverBottomMm,
            double coverTopMm,
            HashSet<ElementId>? usedRebarIds = null,
            IEnumerable<PlankRebarConfigItem>? allRebarItems = null)
        {
            if (hostRebars == null || hostRebars.Count == 0) return null;

            // 0. Ưu tiên cao nhất: Tìm theo SourceRebarId nếu đã được xác định trực tiếp
            if (layerItem.SourceRebarId != null && layerItem.SourceRebarId != ElementId.InvalidElementId)
            {
                var bySource = hostRebars.FirstOrDefault(r => r.Id == layerItem.SourceRebarId);
                if (bySource != null) return bySource;
            }

            // 1. Tìm theo Comments
            var byComment = hostRebars.FirstOrDefault(r =>
            {
                if (usedRebarIds != null && usedRebarIds.Contains(r.Id)) return false;
                string? c = r.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                return c != null && c.IndexOf(layerItem.Layer, StringComparison.OrdinalIgnoreCase) >= 0;
            });
            if (byComment != null) return byComment;

            // 2. Tính toán cao độ kỳ vọng (Expected Elevation)
            double expectedZ = 0;
            var layerElevations = PlankRebarElevationHelper.ComputeLayerElevations(
                allRebarItems ?? new List<PlankRebarConfigItem> { layerItem }, model.HeightMm, coverBottomMm, coverTopMm);
            if (layerElevations.TryGetValue(layerItem.Layer, out var elevInfo))
            {
                double zFromBottomFt = elevInfo.CenterZ * MmToFeet;
                double halfHFt = (model.HeightMm * MmToFeet) / 2.0;
                expectedZ = zFromBottomFt - halfHFt;
            }

            bool isLongitudinal = layerItem.Direction == "Longitudinal";
            XYZ targetDir = isLongitudinal ? dirL : dirW;

            Rebar? bestRebar = null;
            double bestDiff = double.MaxValue;

            foreach (var r in hostRebars)
            {
                if (usedRebarIds != null && usedRebarIds.Contains(r.Id)) continue;
                try
                {
                    var curves = r.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, 0);
                    if (curves == null || curves.Count == 0) continue;

                    // Tìm đoạn thẳng dài nhất trong thanh thép (chính là thân thanh chính, không bị nhầm lẫn với đoạn uốn móc đứng)
                    Curve? longestCurve = null;
                    double maxLen = 0;
                    foreach (var c in curves)
                    {
                        double len = c.Length;
                        if (len > maxLen)
                        {
                            maxLen = len;
                            longestCurve = c;
                        }
                    }
                    if (longestCurve == null) continue;

                    XYZ p0 = longestCurve.GetEndPoint(0);
                    XYZ p1 = longestCurve.GetEndPoint(1);
                    XYZ barDir = (p1 - p0).Normalize();

                    if (Math.Abs(barDir.DotProduct(targetDir)) < 0.7) continue;

                    double barZ = ((p0 + p1) * 0.5 - origin).DotProduct(dirH);
                    double diff = Math.Abs(barZ - expectedZ);

                    // Khớp độ ưu tiên: thanh có móc khớp với layer cấu hình có móc, thanh thẳng khớp với layer thẳng
                    bool layerHasHook = (layerItem.HookTypeLeft != "None" && layerItem.HookLengthLeftMm > 10.0) ||
                                        (layerItem.HookTypeRight != "None" && layerItem.HookLengthRightMm > 10.0);
                    bool rebarHasMultipleCurves = curves.Count > 1;
                    if (layerHasHook && rebarHasMultipleCurves)
                    {
                        diff -= 1.0;
                    }
                    else if (!layerHasHook && !rebarHasMultipleCurves)
                    {
                        diff -= 1.0;
                    }

                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestRebar = r;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[FindRepresentativeRebarForLayer] Error: {ex}");
                }
            }

            return bestRebar;
        }

        /// <summary>
        /// Mặt cắt dọc: 1 dim điển hình khoảng cách giữa 2 nhánh link liền kề gần giữa cấu kiện,
        /// đặt phía trên đỉnh link, dòng dưới số dim ghi "(TYP.)".
        /// Reference lấy từ hình học thanh trong view (giống các dim thép khác).
        /// </summary>
        private static int CreateTypicalLinkSpacingDim(
            Document doc,
            ViewSection view,
            PlankGeometryModel model,
            IList<PlankRebarConfigItem> rebarItems,
            IList<Rebar> hostRebars,
            DimensionType? dimType,
            List<string> details)
        {
            try
            {
                XYZ origin = model.Origin;
                XYZ rightDir = view.RightDirection.Normalize();
                XYZ upDir = view.UpDirection.Normalize();
                XYZ viewDir = view.ViewDirection.Normalize();
                XYZ cutCenter = origin - (origin - view.Origin).DotProduct(viewDir) * viewDir;
                double clusterTol = 25.0 * MmToFeet; // các cạnh của cùng 1 thanh nằm trong khoảng này; khoảng rải link luôn lớn hơn nhiều

                // Link rải theo chiều dài (khung nằm trong mặt phẳng W-H)
                var linkRebars = new List<Rebar>();
                foreach (var item in rebarItems.Where(it => it.Layer == "Links" && it.Direction == "Transverse"))
                {
                    if (item.CreatedRebarIds == null) continue;
                    foreach (var id in item.CreatedRebarIds)
                    {
                        var r = hostRebars.FirstOrDefault(x => x.Id == id);
                        if (r != null && !linkRebars.Contains(r)) linkRebars.Add(r);
                    }
                }
                if (linkRebars.Count == 0) return 0;

                // Vùng nhìn sâu của view: depth = (P - view.Origin)·(-ViewDirection), thấy được khi 0..FarClip
                XYZ back = viewDir.Negate();
                double farDepth = double.MaxValue;
                try
                {
                    var clipMode = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
                    var farParam = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                    bool clipOn = clipMode == null || clipMode.AsInteger() != 0;
                    if (clipOn && farParam != null && farParam.AsDouble() > 0) farDepth = farParam.AsDouble();
                }
                catch (Exception exFar)
                {
                    Debug.WriteLine($"[TypicalLinkSpacingDim.FarClip] {exFar}");
                }
                double depthTol = 1.0 * MmToFeet;

                var linkLegs = new List<(Rebar Link, List<(double X, double TopZ, double Depth, Reference Ref, int Kind)> Legs)>();
                foreach (var link in linkRebars)
                {
                    var legs = new List<(double X, double TopZ, double Depth, Reference Ref, int Kind)>();
                    // IncludeNonVisibleObjects = true: ở Fine, đường tim rebar là đối tượng "không hiển thị" (giống cách bắt dim móc B1)
                    var opt = new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = true };
                    CollectVerticalLegReferences(link.get_Geometry(opt), origin, rightDir, upDir, view.Origin, back, legs);
                    legs = legs.Where(l => l.Depth >= -depthTol && l.Depth <= farDepth + depthTol).ToList();
                    if (legs.Count >= 2) linkLegs.Add((link, legs));
                }

                // Ưu tiên bộ link gần mặt cắt nhất (đang hiện rõ trong view)
                foreach (var (link, legs) in linkLegs.OrderBy(x => x.Legs.Min(l => l.Depth)))
                {

                    // Gom theo vị trí X (mỗi cụm = 1 thanh trong bộ link)
                    var clusters = new List<List<(double X, double TopZ, double Depth, Reference Ref, int Kind)>>();
                    foreach (var lg in legs.OrderBy(l => l.X))
                    {
                        if (clusters.Count > 0 && Math.Abs(lg.X - clusters[clusters.Count - 1][clusters[clusters.Count - 1].Count - 1].X) <= clusterTol)
                            clusters[clusters.Count - 1].Add(lg);
                        else
                            clusters.Add(new List<(double X, double TopZ, double Depth, Reference Ref, int Kind)> { lg });
                    }
                    if (clusters.Count < 2) continue;

                    // Cặp liền kề có điểm giữa gần tâm cấu kiện nhất
                    int bestI = -1;
                    double bestD = double.MaxValue;
                    for (int i = 0; i < clusters.Count - 1; i++)
                    {
                        double mid = (clusters[i][0].X + clusters[i + 1][0].X) / 2.0;
                        if (Math.Abs(mid) < bestD) { bestD = Math.Abs(mid); bestI = i; }
                    }
                    if (bestI < 0) continue;

                    // Ưu tiên tim thanh (Kind 0) như khi dim tay; chỉ dùng cạnh solid khi không có tim thanh.
                    int kind = (clusters[bestI].Any(l => l.Kind == 0) && clusters[bestI + 1].Any(l => l.Kind == 0)) ? 0 : 1;
                    var candA = clusters[bestI].Where(l => l.Kind == kind).ToList();
                    var candB = clusters[bestI + 1].Where(l => l.Kind == kind).ToList();
                    if (candA.Count == 0 || candB.Count == 0) continue;
                    // Hai nhánh cùng độ sâu (cùng phía khung link, gần mặt cắt nhất) để 2 reference đồng phẳng
                    var a = candA.OrderBy(l => l.Depth).ThenBy(l => l.X).First();
                    var b = candB.OrderBy(l => Math.Abs(l.Depth - a.Depth)).ThenBy(l => l.X).First();
                    if (kind == 1)
                    {
                        details.Add($"   └─ [Kiểm tra] Dim điển hình Link (Rebar {link.Id}): không lấy được tim thanh, dùng cạnh thanh thép.");
                    }
                    double topZ = Math.Max(clusters[bestI].Max(l => l.TopZ), clusters[bestI + 1].Max(l => l.TopZ));
                    double paper5Mm = 5.0 * Math.Max(1, view.Scale) * MmToFeet;
                    double dimZ = topZ + paper5Mm;

                    XYZ pA = cutCenter + rightDir * a.X + upDir * dimZ;
                    XYZ pB = cutCenter + rightDir * b.X + upDir * dimZ;
                    if (pA.DistanceTo(pB) < 1e-3) continue;

                    var refs = new ReferenceArray();
                    refs.Append(a.Ref);
                    refs.Append(b.Ref);
                    if (TryCreateDimensionSafe(doc, view, Line.CreateBound(pA, pB), refs, dimType, out Dimension? dim, out string failReason) && dim != null)
                    {
                        try
                        {
                            dim.Below = "(TYP.)";
                        }
                        catch (Exception exBelow)
                        {
                            Debug.WriteLine($"[TypicalLinkSpacingDim.Below] {exBelow}");
                            details.Add($"   └─ [Lỗi] Không ghi được chữ (TYP.) cho dim khoảng cách link: {exBelow.Message}");
                        }
                        string tilt = string.Empty;
                        try
                        {
                            if (dim.Curve is Line dl)
                            {
                                double deg = Math.Acos(Math.Min(1.0, Math.Abs(dl.Direction.Normalize().DotProduct(rightDir)))) * 180.0 / Math.PI;
                                tilt = $", lệch ngang {deg:F2}°";
                            }
                        }
                        catch (Exception exTilt)
                        {
                            Debug.WriteLine($"[TypicalLinkSpacingDim.Tilt] {exTilt}");
                        }
                        details.Add($"   └─ Gắn Dim điển hình khoảng cách Link: {(b.X - a.X) * FeetToMm:F0}mm (TYP.) [{(kind == 0 ? "tim thanh" : "cạnh thanh")}, lệch sâu {Math.Abs(b.Depth - a.Depth) * FeetToMm:F0}mm{tilt}]");
                        return 1;
                    }

                    Debug.WriteLine($"[TypicalLinkSpacingDim] Rebar {link.Id}: {failReason}");
                    details.Add($"   └─ [Lỗi] Không tạo được dim điển hình khoảng cách Link (Rebar {link.Id}): {failReason}");
                }

                details.Add("   └─ [Kiểm tra] Không tìm được 2 nhánh link liền kề để dim khoảng cách điển hình.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CreateTypicalLinkSpacingDim] {ex}");
                details.Add($"   └─ [Lỗi] Dim điển hình khoảng cách Link thất bại: {ex.Message}");
            }
            return 0;
        }

        /// <summary>Kind: 0 = curve, 1 = cạnh solid. Chỉ lấy đoạn thẳng đứng theo phương Up của view.</summary>
        private static void CollectVerticalLegReferences(
            GeometryElement? geo, XYZ origin, XYZ rightDir, XYZ upDir, XYZ cutOrigin, XYZ back,
            List<(double X, double TopZ, double Depth, Reference Ref, int Kind)> output)
        {
            if (geo == null) return;
            foreach (GeometryObject obj in geo)
            {
                if (obj is GeometryInstance gi)
                {
                    CollectVerticalLegReferences(gi.GetInstanceGeometry(), origin, rightDir, upDir, cutOrigin, back, output);
                }
                else if (obj is Line ln && ln.Reference != null)
                {
                    AddVerticalLeg(ln, ln.Reference, 0, origin, rightDir, upDir, cutOrigin, back, output);
                }
                else if (obj is Solid s && s.Edges.Size > 0)
                {
                    foreach (Edge e in s.Edges)
                    {
                        if (e.Reference == null) continue;
                        if (e.AsCurve() is Line el) AddVerticalLeg(el, e.Reference, 1, origin, rightDir, upDir, cutOrigin, back, output);
                    }
                }
            }
        }

        private static void AddVerticalLeg(Line ln, Reference reference, int kind, XYZ origin, XYZ rightDir, XYZ upDir, XYZ cutOrigin, XYZ back,
            List<(double X, double TopZ, double Depth, Reference Ref, int Kind)> output)
        {
            XYZ p0 = ln.GetEndPoint(0);
            XYZ p1 = ln.GetEndPoint(1);
            XYZ d = p1 - p0;
            if (d.GetLength() < 20.0 * MmToFeet) return;
            // Chỉ nhận đoạn thẳng đứng tuyệt đối theo phương Up của view (tránh dim bị xoay xiên)
            if (Math.Abs(d.Normalize().DotProduct(upDir)) < 0.99999) return;
            XYZ mid = (p0 + p1) / 2.0;
            double x = (mid - origin).DotProduct(rightDir);
            double depth = (mid - cutOrigin).DotProduct(back); // khoảng cách phía trước mặt cắt (vùng nhìn)
            double top = Math.Max((p0 - origin).DotProduct(upDir), (p1 - origin).DotProduct(upDir));
            output.Add((x, top, depth, reference, kind));
        }

        internal static bool TryCreateDimensionSafe(
            Document doc,
            View view,
            Line dimLine,
            ReferenceArray refArray,
            DimensionType? dimType,
            out Dimension? createdDim,
            out string failReason)
        {
            createdDim = null;
            failReason = string.Empty;

            using (var subTx = new SubTransaction(doc))
            {
                try
                {
                    subTx.Start();
                    Dimension dim = dimType != null
                        ? doc.Create.NewDimension(view, dimLine, refArray, dimType)
                        : doc.Create.NewDimension(view, dimLine, refArray);

                    if (dim == null || !dim.IsValidObject)
                    {
                        subTx.RollBack();
                        failReason = "NewDimension trả về null hoặc không hợp lệ.";
                        return false;
                    }

                    subTx.Commit();
                    createdDim = dim;
                    return true;
                }
                catch (Exception ex)
                {
                    if (subTx.HasStarted())
                    {
                        try { subTx.RollBack(); } catch (Exception rbEx) { Debug.WriteLine($"[TryCreateDimensionSafe] RollBack error: {rbEx.Message}"); }
                    }
                    failReason = ex.Message;
                    return false;
                }
            }
        }

        private static string GetUniqueViewName(Document doc, string baseName)
        {
            string targetName = baseName;
            int counter = 1;

            var existingNames = new HashSet<string>(
                new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Select(v => v.Name),
                StringComparer.OrdinalIgnoreCase);

            while (existingNames.Contains(targetName))
            {
                targetName = $"{baseName}_{counter++}";
            }

            return targetName;
        }
    }
}
