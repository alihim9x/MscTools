using System.Collections.Generic;

namespace ElementCoordinateExtractor.Models
{
    /// <summary>Điểm 2D (mm) trên mặt phẳng hình vẽ.</summary>
    public readonly struct FPoint2
    {
        public FPoint2(double x, double y) { X = x; Y = y; }
        public double X { get; }
        public double Y { get; }
    }

    /// <summary>
    /// Điểm 3D (mm) trong hệ trục cục bộ của khối:
    /// X = dọc chiều dài (từ đầu trái, nhìn từ mặt trước),
    /// Y = chiều sâu tính từ MẶT TRƯỚC (fender) đi về phía sau,
    /// Z = chiều cao tính từ đáy.
    /// </summary>
    public readonly struct FPoint3
    {
        public FPoint3(double x, double y, double z) { X = x; Y = y; Z = z; }
        public double X { get; }
        public double Y { get; }
        public double Z { get; }
    }

    public readonly struct FSegment3
    {
        public FSegment3(FPoint3 a, FPoint3 b) { A = a; B = b; }
        public FPoint3 A { get; }
        public FPoint3 B { get; }
    }

    /// <summary>Phương của mặt phẳng cắt (mặt cắt vuông góc với trục này).</summary>
    public enum FenderCutAxis
    {
        /// <summary>Cắt ngang: vuông góc chiều dài.</summary>
        Length,
        /// <summary>Cắt dọc: vuông góc chiều sâu (song song mặt trước).</summary>
        Depth,
        /// <summary>Mặt bằng: vuông góc chiều cao.</summary>
        Height
    }

    public sealed class FenderLoop
    {
        public List<FPoint2> Points { get; } = new();
        /// <summary>EdgeFaces[i] = chỉ số mặt (FenderFace.Index) chứa cạnh Points[i] → Points[i+1]; -1 nếu không xác định.</summary>
        public List<int> EdgeFaces { get; } = new();
        public bool IsOuter { get; set; }
    }

    /// <summary>Một mặt của khối bê tông, dùng để pick và gán cover riêng.</summary>
    public sealed class FenderFace
    {
        public int Index { get; set; }
        public string Name { get; set; } = "";
        /// <summary>Mặt phẳng, không phải mặt vát: cho phép pick.</summary>
        public bool Pickable { get; set; }
        public bool IsChamfer { get; set; }
        /// <summary>Pháp tuyến trong hệ cục bộ (X dài, Y sâu từ mặt trước, Z cao).</summary>
        public FPoint3 Normal { get; set; }
        public FPoint3 Centroid { get; set; }
        public List<FPoint3[]> Triangles { get; } = new();
    }

    public sealed class FenderRange
    {
        public FenderRange(double from, double to) { From = from; To = to; }
        public double From { get; }
        public double To { get; }
    }

    public sealed class FenderSection
    {
        public string Name { get; set; } = "";
        public FenderCutAxis Axis { get; set; }
        /// <summary>Vị trí mặt cắt (mm) theo trục cục bộ tương ứng.</summary>
        public double PositionMm { get; set; }
        public bool IsUserDefined { get; set; }
        public List<FenderLoop> Loops { get; } = new();
        /// <summary>Các đoạn (mm) có cùng tiết diện với mặt cắt này.</summary>
        public List<FenderRange> Ranges { get; } = new();
        public string Signature { get; set; } = "";

        public string AxisLabel => Axis switch
        {
            FenderCutAxis.Length => "Cắt ngang",
            FenderCutAxis.Depth => "Cắt dọc",
            _ => "Mặt bằng"
        };

        public string PositionLabel => Axis switch
        {
            FenderCutAxis.Length => "cách đầu trái",
            FenderCutAxis.Depth => "cách mặt trước",
            _ => "cao từ đáy"
        };

        public string DisplayText
        {
            get
            {
                string text = $"{Name}   {AxisLabel} – {PositionLabel} {PositionMm:0} mm";
                if (Ranges.Count > 1) text += $"   (giống {Ranges.Count} đoạn)";
                if (IsUserDefined) text += "   [thêm tay]";
                if (Loops.Count == 0) text += "   (không cắt qua khối)";
                return text;
            }
        }
    }

    public sealed class FenderGeometryModel
    {
        public string Title { get; set; } = "";
        public double LengthMm { get; set; }
        public double DepthMm { get; set; }
        public double HeightMm { get; set; }

        public List<FenderFace> Faces { get; } = new();
        public List<FPoint3[]> EmbeddedTriangles { get; } = new();
        public List<FSegment3> Edges { get; } = new();
        public List<FSegment3> EmbeddedEdges { get; } = new();

        public List<FenderSection> Sections { get; } = new();
        public List<string> Warnings { get; } = new();

        public bool FrontFlipped { get; set; }
    }
}
