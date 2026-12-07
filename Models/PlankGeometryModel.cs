using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace ElementCoordinateExtractor.Models
{
    public enum PlankViewMode
    {
        CrossSection,       // Mặt cắt ngang (nhìn dọc trục dài L, thấy mặt cắt W x H)
        LongitudinalSection,// Mặt cắt dọc (nhìn dọc trục ngang W, thấy mặt cắt L x H)
        PlanView            // Mặt bằng (nhìn từ trên xuống, thấy mặt phẳng L x W)
    }

    public class PlankPoint2D
    {
        public double X { get; set; }
        public double Y { get; set; }

        public PlankPoint2D() { }

        public PlankPoint2D(double x, double y)
        {
            X = x;
            Y = y;
        }

        public override string ToString() => $"({X:F1}, {Y:F1})";
    }

    public class PlankLine2D
    {
        public PlankPoint2D Start { get; set; } = new();
        public PlankPoint2D End { get; set; } = new();

        public PlankLine2D() { }

        public PlankLine2D(PlankPoint2D start, PlankPoint2D end)
        {
            Start = start;
            End = end;
        }
    }

    public class PlankGeometryModel
    {
        public ElementId ElementId { get; set; } = ElementId.InvalidElementId;
        public string ElementName { get; set; } = string.Empty;
        public string CategoryName { get; set; } = string.Empty;

        // Kích thước tổng thể (mm)
        public double LengthMm { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }

        // Đa giác bao mặt cắt 2D theo đơn vị mm (tâm gốc tọa độ đặt tại tâm đáy hoặc tâm hình)
        public List<PlankPoint2D> CrossSectionPolygon { get; set; } = new();
        public List<PlankPoint2D> LongitudinalPolygon { get; set; } = new();
        public List<PlankPoint2D> PlanPolygon { get; set; } = new();

        // Đa giác vùng mặt trên cao nhất trên mặt bằng (dùng khi mặt trên bị giật cấp hoặc cắt xéo)
        public List<PlankPoint2D> TopHighPlanPolygon { get; set; } = new();
        public double TopHighMinZMm { get; set; }
        public bool IsSkewedPlan { get; set; }
        public bool HasSteppedTop { get; set; }

        // Các đường nét gân nội bộ trên mặt bằng (ví dụ gờ vát cạnh)
        public List<PlankLine2D> PlanInternalLines { get; set; } = new();

        // Gốc tọa độ và vector chỉ phương 3D trong mô hình Revit
        public XYZ Origin { get; set; } = XYZ.Zero;
        public XYZ LengthDirection { get; set; } = XYZ.BasisX;
        public XYZ WidthDirection { get; set; } = XYZ.BasisY;
        public XYZ HeightDirection { get; set; } = XYZ.BasisZ;

        // Điểm gốc tâm đáy trong không gian 3D của Revit (Bottom-Center Base Point)
        public XYZ BottomCenterPoint { get; set; } = XYZ.Zero;

        public string DimensionSummary =>
            $"L: {LengthMm:F0} mm  ×  W: {WidthMm:F0} mm  ×  H: {HeightMm:F0} mm";
    }
}
