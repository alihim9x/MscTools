using System;
using Autodesk.Revit.DB;

namespace ElementCoordinateExtractor.Models
{
    /// <summary>
    /// Thông tin đối tượng được tính toán trọng tâm (CoG).
    /// </summary>
    public class CogElementItem
    {
        public long ElementId { get; set; }
        public string ElementName { get; set; } = string.Empty;
        public string FamilyName { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string CategoryName { get; set; } = string.Empty;

        // Tọa độ trọng tâm thực tế 3D (Feet - Hệ tọa độ Revit)
        public XYZ Cog3D { get; set; } = XYZ.Zero;

        // Tọa độ trọng tâm sau khi chiếu lên mặt phẳng của Active View (Feet)
        public XYZ ProjectedPoint { get; set; } = XYZ.Zero;

        // Thể tích tổng hợp của đối tượng (m3)
        public double VolumeM3 { get; set; }

        // Trạng thái ký hiệu COG trong View hiện tại
        public bool HasExistingCogInView { get; set; }
        public ElementId? ExistingDetailItemId { get; set; }
        public string Status { get; set; } = "Sẵn sàng";

        // Định dạng hiển thị tọa độ COG (mm)
        public double X_mm => Cog3D.X * 304.8;
        public double Y_mm => Cog3D.Y * 304.8;
        public double Z_mm => Cog3D.Z * 304.8;

        public string FormattedCog3D => $"({X_mm:F1}, {Y_mm:F1}, {Z_mm:F1})";
        public string FormattedVolume => $"{VolumeM3:F3} m³";
        public string DisplayStatus
        {
            get
            {
                if (!string.IsNullOrEmpty(Status) && Status != "Sẵn sàng" && Status != "Chưa có ký hiệu" && Status != "Đã có ký hiệu trong View")
                {
                    return Status;
                }
                return HasExistingCogInView 
                    ? "Đã có ký hiệu trong View" 
                    : "Chưa có ký hiệu";
            }
        }
    }

    /// <summary>
    /// Đại diện cho một FamilySymbol thuộc danh mục Detail Item (OST_DetailComponents),
    /// kèm theo số lần đã được sử dụng trong toàn bộ dự án nếu là ký hiệu COG.
    /// </summary>
    public class DetailItemSymbolItem
    {
        public ElementId SymbolId { get; }
        public string FamilyName { get; }
        public string TypeName { get; }
        public bool IsLikelyCog { get; }
        public int UsageCount { get; set; }

        public string DisplayName
        {
            get
            {
                string usageSuffix = UsageCount > 0 ? $" (Dùng {UsageCount} lần)" : "";
                return $"{FamilyName} : {TypeName}{usageSuffix}";
            }
        }

        public DetailItemSymbolItem(ElementId symbolId, string familyName, string typeName, bool isLikelyCog, int usageCount = 0)
        {
            SymbolId = symbolId;
            FamilyName = familyName;
            TypeName = typeName;
            IsLikelyCog = isLikelyCog;
            UsageCount = usageCount;
        }

        public override string ToString() => DisplayName;
    }
}
