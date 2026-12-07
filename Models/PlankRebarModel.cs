using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;

namespace ElementCoordinateExtractor.Models
{
    public class RebarTypeInfo
    {
        public string Name { get; set; } = string.Empty;
        public double DiameterMm { get; set; } = 20.0;
        public double BarModelDiameterMm { get; set; } = 20.0;
        public double StandardBendDiameterMm { get; set; } = 64.0;
        public double HookBendDiameterMm { get; set; } = 64.0;
        public double StirrupBendDiameterMm { get; set; } = 48.0;

        public override string ToString() => Name;
    }

    public class PlankRebarConfigItem : INotifyPropertyChanged
    {
        public static Func<string, RebarTypeInfo?>? RebarTypeLookup { get; set; }

        public Autodesk.Revit.DB.ElementId? SourceRebarId { get; set; }
        public List<Autodesk.Revit.DB.ElementId> CreatedRebarIds { get; set; } = new();
        public int AssignedEdgeLeftIndex { get; set; } = -1;
        public int AssignedEdgeRightIndex { get; set; } = -1;

        private string _layer = "B1";
        private string _rebarTypeName = "B20";
        private double _diameterMm = 20.0;
        private double _standardBendDiameterMm = 64.0;
        private double _hookBendDiameterMm = 64.0;
        private double _stirrupBendDiameterMm = 48.0;
        private string _direction = "Longitudinal"; // "Longitudinal" hoặc "Transverse"
        private string _layoutRule = "Maximum Spacing"; // "Maximum Spacing", "Fixed Number", "Single", "Number with Spacing"
        private double _spacingMm = 150.0;
        private int _quantity = 14;
        private double _startOffsetMm = 50.0;
        private double _endOffsetMm = 50.0;
        private double _rangeLengthMm = 0.0;
        private string _shapeType = "Straight"; // "Straight", "U-Bar", "L-Bend", "StirrupLink"
        private double _endOffsetLeftMm = -50.0; // Khoảng cách đầu trái tới mép bê tông (+: thò ra, -: thụt vào)
        private double _endOffsetRightMm = -50.0; // Khoảng cách đầu phải tới mép bê tông (+: thò ra, -: thụt vào)
        private string _hookTypeLeft = "None"; // "None", "Hook 90° Up", "Hook 90° Down", "U-Hook", "Z-Crank"
        private double _hookLengthLeftMm = 180.0;
        private double _hookHeightLeftMm = 120.0;
        private string _hookTypeRight = "None";
        private double _hookLengthRightMm = 180.0;
        private double _hookHeightRightMm = 120.0;
        private string _linkType = "Open U-Top"; // "Open U-Top", "Square U-Right", "Square U-Left", "Hooked U-Left", "Hooked U-Right"
        private double _linkWidthMm = 450.0;
        private double _linkHeightMm = 200.0;
        private double _linkHookLengthMm = 60.0;
        private double _linkBottomWidthMm = 120.0;
        private double _linkSubHeightMm = 150.0;
        private List<double> _stirrupPositionsMm = new() { -740.0, 740.0 };
        private bool _isSelected = false;

        public string Layer
        {
            get => _layer;
            set { if (_layer != value) { _layer = value; OnPropertyChanged(); } }
        }

        public string RebarTypeName
        {
            get => _rebarTypeName;
            set 
            { 
                if (_rebarTypeName != value) 
                { 
                    _rebarTypeName = value; 
                    if (RebarTypeLookup != null)
                    {
                        var info = RebarTypeLookup(value);
                        if (info != null)
                        {
                            DiameterMm = info.DiameterMm;
                            StandardBendDiameterMm = info.StandardBendDiameterMm;
                            HookBendDiameterMm = info.HookBendDiameterMm;
                            StirrupBendDiameterMm = info.StirrupBendDiameterMm;
                        }
                    }
                    else
                    {
                        var match = System.Text.RegularExpressions.Regex.Match(value ?? "", @"\d+");
                        if (match.Success && double.TryParse(match.Value, out double d) && d > 0)
                        {
                            DiameterMm = d;
                            StandardBendDiameterMm = d * 4.0;
                            HookBendDiameterMm = d * 4.0;
                            StirrupBendDiameterMm = d * 3.0;
                        }
                    }
                    OnPropertyChanged(); 
                } 
            }
        }

        public double DiameterMm
        {
            get => _diameterMm;
            set { if (Math.Abs(_diameterMm - value) > 1e-4) { _diameterMm = value; OnPropertyChanged(); } }
        }

        public double StandardBendDiameterMm
        {
            get => _standardBendDiameterMm;
            set { if (Math.Abs(_standardBendDiameterMm - value) > 1e-4) { _standardBendDiameterMm = value; OnPropertyChanged(); } }
        }

        public double HookBendDiameterMm
        {
            get => _hookBendDiameterMm;
            set { if (Math.Abs(_hookBendDiameterMm - value) > 1e-4) { _hookBendDiameterMm = value; OnPropertyChanged(); } }
        }

        public double StirrupBendDiameterMm
        {
            get => _stirrupBendDiameterMm;
            set { if (Math.Abs(_stirrupBendDiameterMm - value) > 1e-4) { _stirrupBendDiameterMm = value; OnPropertyChanged(); } }
        }

        public string Direction
        {
            get => _direction;
            set { if (_direction != value) { _direction = value; OnPropertyChanged(); } }
        }

        public string LayoutRule
        {
            get => _layoutRule;
            set { if (_layoutRule != value) { _layoutRule = value; OnPropertyChanged(); } }
        }

        public double SpacingMm
        {
            get => _spacingMm;
            set { if (Math.Abs(_spacingMm - value) > 1e-4) { _spacingMm = value; OnPropertyChanged(); } }
        }

        public int Quantity
        {
            get => _quantity;
            set { if (_quantity != value) { _quantity = value; OnPropertyChanged(); } }
        }

        public double StartOffsetMm
        {
            get => _startOffsetMm;
            set { if (Math.Abs(_startOffsetMm - value) > 1e-4) { _startOffsetMm = value; OnPropertyChanged(); } }
        }

        public double EndOffsetMm
        {
            get => _endOffsetMm;
            set { if (Math.Abs(_endOffsetMm - value) > 1e-4) { _endOffsetMm = value; OnPropertyChanged(); } }
        }

        public double RangeLengthMm
        {
            get => _rangeLengthMm;
            set { if (Math.Abs(_rangeLengthMm - value) > 1e-4) { _rangeLengthMm = value; OnPropertyChanged(); } }
        }

        public string ShapeType
        {
            get => _shapeType;
            set { if (_shapeType != value) { _shapeType = value; OnPropertyChanged(); } }
        }

        public double EndOffsetLeftMm
        {
            get => _endOffsetLeftMm;
            set { if (Math.Abs(_endOffsetLeftMm - value) > 1e-4) { _endOffsetLeftMm = value; OnPropertyChanged(); } }
        }

        public double EndOffsetRightMm
        {
            get => _endOffsetRightMm;
            set { if (Math.Abs(_endOffsetRightMm - value) > 1e-4) { _endOffsetRightMm = value; OnPropertyChanged(); } }
        }

        public string HookTypeLeft
        {
            get => _hookTypeLeft;
            set { if (_hookTypeLeft != value) { _hookTypeLeft = value; OnPropertyChanged(); } }
        }

        public double HookLengthLeftMm
        {
            get => _hookLengthLeftMm;
            set { if (Math.Abs(_hookLengthLeftMm - value) > 1e-4) { _hookLengthLeftMm = value; OnPropertyChanged(); } }
        }

        public double HookHeightLeftMm
        {
            get => _hookHeightLeftMm;
            set { if (Math.Abs(_hookHeightLeftMm - value) > 1e-4) { _hookHeightLeftMm = value; OnPropertyChanged(); } }
        }

        public string HookTypeRight
        {
            get => _hookTypeRight;
            set { if (_hookTypeRight != value) { _hookTypeRight = value; OnPropertyChanged(); } }
        }

        public double HookLengthRightMm
        {
            get => _hookLengthRightMm;
            set { if (Math.Abs(_hookLengthRightMm - value) > 1e-4) { _hookLengthRightMm = value; OnPropertyChanged(); } }
        }

        public double HookHeightRightMm
        {
            get => _hookHeightRightMm;
            set { if (Math.Abs(_hookHeightRightMm - value) > 1e-4) { _hookHeightRightMm = value; OnPropertyChanged(); } }
        }

        public string LinkType
        {
            get => _linkType;
            set { if (_linkType != value) { _linkType = value; OnPropertyChanged(); } }
        }

        public double LinkWidthMm
        {
            get => _linkWidthMm;
            set { if (Math.Abs(_linkWidthMm - value) > 1e-4) { _linkWidthMm = value; OnPropertyChanged(); } }
        }

        public double LinkHeightMm
        {
            get => _linkHeightMm;
            set { if (Math.Abs(_linkHeightMm - value) > 1e-4) { _linkHeightMm = value; OnPropertyChanged(); } }
        }

        public double LinkHookLengthMm
        {
            get => _linkHookLengthMm;
            set { if (Math.Abs(_linkHookLengthMm - value) > 1e-4) { _linkHookLengthMm = value; OnPropertyChanged(); } }
        }

        public double LinkBottomWidthMm
        {
            get => _linkBottomWidthMm;
            set { if (Math.Abs(_linkBottomWidthMm - value) > 1e-4) { _linkBottomWidthMm = value; OnPropertyChanged(); } }
        }

        public double LinkSubHeightMm
        {
            get => _linkSubHeightMm;
            set { if (Math.Abs(_linkSubHeightMm - value) > 1e-4) { _linkSubHeightMm = value; OnPropertyChanged(); } }
        }

        public List<bool> StirrupFlippedFlags { get; set; } = new();

        public string GetEffectiveLinkType(int index)
        {
            bool flipped = StirrupFlippedFlags != null && index >= 0 && index < StirrupFlippedFlags.Count && StirrupFlippedFlags[index];
            if (!flipped) return LinkType;
            return LinkType switch
            {
                "Square U-Right" or "Curved C-Right" or "C-Link Right" or "C-Link" => "Square U-Left",
                "Square U-Left" or "Curved C-Left" or "C-Link Left" => "Square U-Right",
                "Hooked U-Left" => "Hooked U-Right",
                "Hooked U-Right" => "Hooked U-Left",
                _ => LinkType
            };
        }

        public void ToggleStirrupFlip(int index)
        {
            if (StirrupFlippedFlags == null) StirrupFlippedFlags = new List<bool>();
            int needed = Math.Max(StirrupPositionsMm.Count, index + 1);
            while (StirrupFlippedFlags.Count < needed) StirrupFlippedFlags.Add(false);
            if (index >= 0 && index < StirrupFlippedFlags.Count)
            {
                StirrupFlippedFlags[index] = !StirrupFlippedFlags[index];
                OnPropertyChanged(nameof(StirrupFlippedFlags));
            }
        }

        public List<double> StirrupPositionsMm
        {
            get
            {
                if (_stirrupPositionsMm == null || _stirrupPositionsMm.Count == 0)
                {
                    _stirrupPositionsMm = new List<double> { -740.0, 740.0 };
                }
                return _stirrupPositionsMm;
            }
            set
            {
                var newVals = value ?? new List<double>();
                if (_stirrupPositionsMm != null && _stirrupPositionsMm.SequenceEqual(newVals))
                {
                    return;
                }
                _stirrupPositionsMm = newVals;
                OnPropertyChanged();
            }
        }

        // Tương thích ngược
        public string EndTreatmentLeft
        {
            get => _hookTypeLeft;
            set => HookTypeLeft = value;
        }

        public string EndTreatmentRight
        {
            get => _hookTypeRight;
            set => HookTypeRight = value;
        }

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        }

        public static int GetLayerOrderIndex(string layer)
        {
            return (layer ?? "").ToUpperInvariant() switch
            {
                "B1" => 0,
                "B2" => 1,
                "B3" => 2,
                "LINKS" => 3,
                "T1" => 4,
                "T2" => 5,
                "T3" => 6,
                _ => 99
            };
        }

        /// <summary>
        /// Tự động tính toán khoảng lùi mép an toàn (Inward Offset) để tránh giao cắt (No Clash) với móc 90° của lớp thép lân cận
        /// </summary>
        public static (double startOffset, double endOffset) GetEffectiveOffsets(
            PlankRebarConfigItem currentItem,
            IEnumerable<PlankRebarConfigItem> allItems,
            double totalDimension)
        {
            double startOff = Math.Max(0.0, currentItem.StartOffsetMm);
            double endOff = Math.Max(0.0, currentItem.EndOffsetMm);

            if (currentItem == null || allItems == null)
                return (startOff, endOff);

            // 1. Tự động dịch lớp T2 vào trong nếu T1 có móc gập 90° nằm bên trong khối bê tông (EndOffset < 0)
            if (currentItem.Layer == "T2")
            {
                var t1 = allItems.FirstOrDefault(x => x.Layer == "T1");
                if (t1 != null)
                {
                    // T1 dọc, T2 ngang (Mặt cắt dọc L x H, T2 rải dọc L)
                    if (t1.Direction == "Longitudinal" && currentItem.Direction == "Transverse")
                    {
                        if ((t1.HookTypeLeft == "Hook 90° Down" || t1.HookTypeLeft == "Hook 90° Up") && t1.EndOffsetLeftMm < 0)
                        {
                            double shiftLeft = Math.Abs(t1.EndOffsetLeftMm) + (t1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftLeft > startOff) startOff = shiftLeft;
                        }
                        if ((t1.HookTypeRight == "Hook 90° Down" || t1.HookTypeRight == "Hook 90° Up") && t1.EndOffsetRightMm < 0)
                        {
                            double shiftRight = Math.Abs(t1.EndOffsetRightMm) + (t1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftRight > endOff) endOff = shiftRight;
                        }
                    }
                    // T1 ngang, T2 dọc (Mặt cắt ngang W x H, T2 rải ngang W)
                    else if (t1.Direction == "Transverse" && currentItem.Direction == "Longitudinal")
                    {
                        if ((t1.HookTypeLeft == "Hook 90° Down" || t1.HookTypeLeft == "Hook 90° Up") && t1.EndOffsetLeftMm < 0)
                        {
                            double shiftLeft = Math.Abs(t1.EndOffsetLeftMm) + (t1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftLeft > startOff) startOff = shiftLeft;
                        }
                        if ((t1.HookTypeRight == "Hook 90° Down" || t1.HookTypeRight == "Hook 90° Up") && t1.EndOffsetRightMm < 0)
                        {
                            double shiftRight = Math.Abs(t1.EndOffsetRightMm) + (t1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftRight > endOff) endOff = shiftRight;
                        }
                    }
                }
            }
            // 2. Tự động dịch lớp B2 vào trong nếu B1 có móc gập 90° nằm bên trong khối bê tông (EndOffset < 0)
            else if (currentItem.Layer == "B2")
            {
                var b1 = allItems.FirstOrDefault(x => x.Layer == "B1");
                if (b1 != null)
                {
                    if (b1.Direction == "Longitudinal" && currentItem.Direction == "Transverse")
                    {
                        if ((b1.HookTypeLeft == "Hook 90° Up" || b1.HookTypeLeft == "Hook 90° Down") && b1.EndOffsetLeftMm < 0)
                        {
                            double shiftLeft = Math.Abs(b1.EndOffsetLeftMm) + (b1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftLeft > startOff) startOff = shiftLeft;
                        }
                        if ((b1.HookTypeRight == "Hook 90° Up" || b1.HookTypeRight == "Hook 90° Down") && b1.EndOffsetRightMm < 0)
                        {
                            double shiftRight = Math.Abs(b1.EndOffsetRightMm) + (b1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftRight > endOff) endOff = shiftRight;
                        }
                    }
                    else if (b1.Direction == "Transverse" && currentItem.Direction == "Longitudinal")
                    {
                        if ((b1.HookTypeLeft == "Hook 90° Up" || b1.HookTypeLeft == "Hook 90° Down") && b1.EndOffsetLeftMm < 0)
                        {
                            double shiftLeft = Math.Abs(b1.EndOffsetLeftMm) + (b1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftLeft > startOff) startOff = shiftLeft;
                        }
                        if ((b1.HookTypeRight == "Hook 90° Up" || b1.HookTypeRight == "Hook 90° Down") && b1.EndOffsetRightMm < 0)
                        {
                            double shiftRight = Math.Abs(b1.EndOffsetRightMm) + (b1.DiameterMm + currentItem.DiameterMm) / 2.0;
                            if (shiftRight > endOff) endOff = shiftRight;
                        }
                    }
                }
            }

            return (startOff, endOff);
        }

        /// <summary>
        /// Tính toán tọa độ vị trí các thanh thép con trong dải rải
        /// </summary>
        public List<double> ComputeBarOffsets(double totalDimension, double? overrideStartOffset = null, double? overrideEndOffset = null)
        {
            var result = new List<double>();
            double startOff = overrideStartOffset ?? StartOffsetMm;
            double endOff = overrideEndOffset ?? EndOffsetMm;

            if (LayoutRule == "Single")
            {
                Quantity = 1;
                RangeLengthMm = totalDimension;
                double barPos;
                if (startOff > 0 && endOff > 0 && Math.Abs((startOff + endOff) - totalDimension) < 1.0)
                {
                    barPos = startOff;
                }
                else if (startOff > 0)
                {
                    barPos = startOff;
                    EndOffsetMm = Math.Max(0.0, totalDimension - startOff);
                }
                else if (endOff > 0)
                {
                    barPos = totalDimension - endOff;
                    StartOffsetMm = Math.Max(0.0, totalDimension - endOff);
                }
                else
                {
                    barPos = totalDimension / 2.0;
                    StartOffsetMm = barPos;
                    EndOffsetMm = barPos;
                }
                result.Add(barPos);
                return result;
            }

            if (LayoutRule == "Number with Spacing")
            {
                int n = Math.Max(1, Quantity);
                double step = Math.Max(20.0, SpacingMm);
                double totalRebarSpan = (n - 1) * step;

                if (overrideEndOffset != null && overrideStartOffset == null)
                {
                    startOff = Math.Max(0.0, totalDimension - overrideEndOffset.Value - totalRebarSpan);
                    StartOffsetMm = startOff;
                }

                for (int i = 0; i < n; i++)
                {
                    result.Add(startOff + i * step);
                }

                RangeLengthMm = totalRebarSpan;
                EndOffsetMm = Math.Max(0.0, totalDimension - (startOff + totalRebarSpan));
                return result;
            }

            double range = totalDimension - startOff - endOff;
            if (range <= 0) return result;

            RangeLengthMm = range;

            if (LayoutRule == "Fixed Number")
            {
                int n = Math.Max(2, Quantity);
                double step = range / (n - 1);
                for (int i = 0; i < n; i++)
                {
                    result.Add(startOff + i * step);
                }
                SpacingMm = step;
                return result;
            }

            // Default: Maximum Spacing
            double maxStep = Math.Max(20.0, SpacingMm);
            int count = (int)Math.Ceiling(range / maxStep) + 1;
            count = Math.Max(2, count);
            double actualStep = range / (count - 1);

            for (int i = 0; i < count; i++)
            {
                result.Add(startOff + i * actualStep);
            }

            Quantity = count;
            return result;
        }
    }

    public struct LayerElevationInfo
    {
        public double CenterZ;      // Tọa độ tim Z
        public double BottomZ;      // Tọa độ mép đáy Z
        public double TopZ;         // Tọa độ mép đỉnh Z
        public double CoverOffset;  // Khoảng lùi pháp tuyến tính từ mép bê tông (dùng cho contour offset)
    }

    public static class PlankRebarElevationHelper
    {
        public static Dictionary<string, LayerElevationInfo> ComputeLayerElevations(
            IEnumerable<PlankRebarConfigItem> items,
            double heightMm,
            double coverBottom,
            double coverTop)
        {
            var result = new Dictionary<string, LayerElevationInfo>(StringComparer.OrdinalIgnoreCase);
            var itemList = items?.ToList() ?? new List<PlankRebarConfigItem>();

            var linkItems = itemList.Where(x => string.Equals(x.Layer, "Links", StringComparison.OrdinalIgnoreCase)).ToList();
            var b1Items = itemList.Where(x => string.Equals(x.Layer, "B1", StringComparison.OrdinalIgnoreCase)).ToList();
            var b2Items = itemList.Where(x => string.Equals(x.Layer, "B2", StringComparison.OrdinalIgnoreCase)).ToList();
            var b3Items = itemList.Where(x => string.Equals(x.Layer, "B3", StringComparison.OrdinalIgnoreCase)).ToList();

            var linkItem = linkItems.FirstOrDefault();
            var b1Item = b1Items.FirstOrDefault();
            var b2Item = b2Items.FirstOrDefault();
            var b3Item = b3Items.FirstOrDefault();

            // Tính đường kính lớn nhất của từng tầng để bảo đảm lớp trên luôn tựa thoát trên đỉnh thanh lớn nhất của lớp dưới
            double diamLink = linkItems.Count > 0 ? linkItems.Max(x => Math.Max(6.0, x.DiameterMm)) : 0.0;
            double diamB1 = b1Items.Count > 0 ? b1Items.Max(x => Math.Max(6.0, x.DiameterMm)) : 20.0;
            double diamB2 = b2Items.Count > 0 ? b2Items.Max(x => Math.Max(6.0, x.DiameterMm)) : 20.0;
            double diamB3 = b3Items.Count > 0 ? b3Items.Max(x => Math.Max(6.0, x.DiameterMm)) : 20.0;

            string b1Dir = b1Item?.Direction ?? "Longitudinal";
            string linkDir = linkItem?.Direction ?? "Transverse";

            // ===== XẾP TẦNG LỚP ĐÁY (BOTTOM LAYERS) =====
            // Nguyên tắc: lớp dưới vuông góc mặt phẳng khung link tựa lên đáy link;
            // B1 song song mặt phẳng khung link nằm cùng cao độ đáy link, B2 tựa lên B1.
            if (linkItem != null && b1Item != null && string.Equals(b1Dir, linkDir, StringComparison.OrdinalIgnoreCase))
            {
                // B1 và Link CÙNG CHIỀU: B2 chạy vuông góc và tựa gối lên CẢ B1 và Link
                // Top(B1) = Top(Link) = Bottom(B2)
                double maxDiam = Math.Max(diamB1, diamLink);
                double bottomB2 = coverBottom + maxDiam;

                double botB1 = bottomB2 - diamB1;
                double topB1 = bottomB2;
                result["B1"] = new LayerElevationInfo { BottomZ = botB1, TopZ = topB1, CenterZ = botB1 + diamB1 / 2.0, CoverOffset = botB1 };

                double botLink = bottomB2 - diamLink;
                double topLink = bottomB2;
                result["Links"] = new LayerElevationInfo { BottomZ = botLink, TopZ = topLink, CenterZ = botLink + diamLink / 2.0, CoverOffset = botLink };

                double botB2 = bottomB2;
                double topB2 = botB2 + diamB2;
                result["B2"] = new LayerElevationInfo { BottomZ = botB2, TopZ = topB2, CenterZ = botB2 + diamB2 / 2.0, CoverOffset = botB2 };

                double botB3 = topB2;
                double topB3 = botB3 + diamB3;
                result["B3"] = new LayerElevationInfo { BottomZ = botB3, TopZ = topB3, CenterZ = botB3 + diamB3 / 2.0, CoverOffset = botB3 };
            }
            else
            {
                // B1 và Link KHÁC CHIỀU (hoặc không có Link)
                double currBot = coverBottom;
                if (linkItem != null)
                {
                    double botLink = currBot;
                    double topLink = botLink + diamLink;
                    result["Links"] = new LayerElevationInfo { BottomZ = botLink, TopZ = topLink, CenterZ = botLink + diamLink / 2.0, CoverOffset = botLink };
                    currBot = topLink;
                }

                double botB1 = currBot;
                double topB1 = botB1 + diamB1;
                result["B1"] = new LayerElevationInfo { BottomZ = botB1, TopZ = topB1, CenterZ = botB1 + diamB1 / 2.0, CoverOffset = botB1 };
                currBot = topB1;

                double botB2 = currBot;
                double topB2 = botB2 + diamB2;
                result["B2"] = new LayerElevationInfo { BottomZ = botB2, TopZ = topB2, CenterZ = botB2 + diamB2 / 2.0, CoverOffset = botB2 };
                currBot = topB2;

                double botB3 = currBot;
                double topB3 = botB3 + diamB3;
                result["B3"] = new LayerElevationInfo { BottomZ = botB3, TopZ = topB3, CenterZ = botB3 + diamB3 / 2.0, CoverOffset = botB3 };
            }

            // ===== XẾP TẦNG LỚP ĐỈNH (TOP LAYERS: T1, T2, T3) =====
            // T1 luôn là lớp thép gần mặt đỉnh của tấm bê tông nhất (cách mặt đỉnh đúng coverTop)
            // Càng xa mặt đỉnh (nằm sâu xuống dưới hơn) là T2, T3...
            var t1Items = itemList.Where(x => string.Equals(x.Layer, "T1", StringComparison.OrdinalIgnoreCase)).ToList();
            var t2Items = itemList.Where(x => string.Equals(x.Layer, "T2", StringComparison.OrdinalIgnoreCase)).ToList();
            var t3Items = itemList.Where(x => string.Equals(x.Layer, "T3", StringComparison.OrdinalIgnoreCase)).ToList();

            var t1Item = t1Items.FirstOrDefault();
            var t2Item = t2Items.FirstOrDefault();
            var t3Item = t3Items.FirstOrDefault();

            double diamT1 = t1Items.Count > 0 ? t1Items.Max(x => Math.Max(6.0, x.DiameterMm)) : 12.0;
            double diamT2 = t2Items.Count > 0 ? t2Items.Max(x => Math.Max(6.0, x.DiameterMm)) : 12.0;
            double diamT3 = t3Items.Count > 0 ? t3Items.Max(x => Math.Max(6.0, x.DiameterMm)) : 12.0;

            // T1: Sát mặt đỉnh nhất (TopEdge = heightMm - coverTop)
            double topT1 = heightMm - coverTop;
            double botT1 = topT1 - diamT1;
            result["T1"] = new LayerElevationInfo 
            { 
                BottomZ = botT1, TopZ = topT1, CenterZ = botT1 + diamT1 / 2.0, 
                CoverOffset = coverTop + diamT1 / 2.0 
            };

            // T2: Nằm ngay dưới T1 (TopEdge chạm đúng botT1)
            double topT2 = botT1;
            double botT2 = topT2 - diamT2;
            result["T2"] = new LayerElevationInfo 
            { 
                BottomZ = botT2, TopZ = topT2, CenterZ = botT2 + diamT2 / 2.0, 
                CoverOffset = (heightMm - topT2) + diamT2 / 2.0 
            };

            // T3: Nằm ngay dưới T2 (TopEdge chạm đúng botT2)
            double topT3 = botT2;
            double botT3 = topT3 - diamT3;
            result["T3"] = new LayerElevationInfo 
            { 
                BottomZ = botT3, TopZ = topT3, CenterZ = botT3 + diamT3 / 2.0, 
                CoverOffset = (heightMm - topT3) + diamT3 / 2.0 
            };

            return result;
        }
    }

    public class PlankDrawingSettings
    {
        public string? SectionTypeName { get; set; }
        public string? DimTypeName { get; set; }
        public string? SectionViewTemplateName { get; set; }
        public string? ViewTemplateLongName { get; set; }
        public string? PlanViewTemplateName { get; set; }
        public string? MraTypeName { get; set; }   // Multi-Rebar Annotation type cho mặt bằng
        public string? PlanSingleTagTypeName { get; set; } // Rebar Tag cho bộ 1 cây trên mặt bằng (khác tag mặt cắt)
        public string? PlanLinkMraTypeName { get; set; }   // MRA type không tag (chỉ dim) cho link có >= 2 khung giống nhau
        public string? PlanLinkTagTypeName { get; set; }   // Rebar Tag (đếm host count) tag nhiều khung link giống nhau
        public string? PlanExtLineStyleName { get; set; }  // Line style đường gióng từ thanh hiện tới MRA (null = không vẽ)
        public string? ViewTemplateCrossName { get; set; }
        public int Scale { get; set; } = 25;
        public double FarClipDepthMm { get; set; } = 500.0;
        public bool DimEndOffsets { get; set; } = true;
        public bool DimHooks { get; set; } = true;
        public bool CreateRebarTags { get; set; } = true;
        public string? DotTagTypeName { get; set; }
        public string? BarTagTypeName { get; set; }
        public string? LinkTagTypeName { get; set; }
        public string DotTagMode { get; set; } = "Cycle"; // "Cycle" hoặc "All"

        // Ghi thông tin Layer / Shape vào parameter của thép (null = <None>, không ghi)
        public string RebarInfoMode { get; set; } = "Separate"; // "Separate" hoặc "Combined"
        public string? LayerParamName { get; set; }
        public string? ShapeParamName { get; set; }
        public string? CombinedParamName { get; set; }

        public static string GetSettingsFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = System.IO.Path.Combine(appData, "MscTools");
            if (!System.IO.Directory.Exists(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            return System.IO.Path.Combine(dir, "PlankDrawingSettings.json");
        }

        public static PlankDrawingSettings Load()
        {
            try
            {
                string file = GetSettingsFilePath();
                if (System.IO.File.Exists(file))
                {
                    string json = System.IO.File.ReadAllText(file);
                    var settings = System.Text.Json.JsonSerializer.Deserialize<PlankDrawingSettings>(json);
                    if (settings != null) return settings;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PlankDrawingSettings.Load] Error: {ex}");
            }
            return new PlankDrawingSettings();
        }

        public void Save()
        {
            try
            {
                string file = GetSettingsFilePath();
                string json = System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                System.IO.File.WriteAllText(file, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PlankDrawingSettings.Save] Error: {ex}");
            }
        }
    }

    public class PlankLastRebarSettings
    {
        public double CoverBottom { get; set; } = 50.0;
        public double CoverTop { get; set; } = 50.0;
        public double CoverSide { get; set; } = 50.0;
        public double StirrupClearanceMm { get; set; } = 10.0;
        public string InterleavePatternB1 { get; set; } = "User";
        public string InterleavePatternB2 { get; set; } = "User";
        public List<PlankRebarConfigItem> Items { get; set; } = new List<PlankRebarConfigItem>();

        public static string GetSettingsFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = System.IO.Path.Combine(appData, "MscTools");
            if (!System.IO.Directory.Exists(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            return System.IO.Path.Combine(dir, "PlankLastRebarSettings.json");
        }

        public static PlankLastRebarSettings? Load()
        {
            try
            {
                string file = GetSettingsFilePath();
                if (System.IO.File.Exists(file))
                {
                    string json = System.IO.File.ReadAllText(file);
                    var settings = System.Text.Json.JsonSerializer.Deserialize<PlankLastRebarSettings>(json);
                    if (settings != null && settings.Items != null && settings.Items.Count > 0)
                        return settings;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PlankLastRebarSettings.Load] Error: {ex}");
            }
            return null;
        }

        public void Save()
        {
            try
            {
                string file = GetSettingsFilePath();
                string json = System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                System.IO.File.WriteAllText(file, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PlankLastRebarSettings.Save] Error: {ex}");
            }
        }
    }
}
