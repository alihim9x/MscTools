using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;

namespace ElementCoordinateExtractor.Views
{
    public partial class PlankRebarWindow : Window
    {
        private readonly Autodesk.Revit.DB.Document? _doc;
        private readonly Autodesk.Revit.DB.Element? _hostElement;
        private readonly PlankGeometryModel _model;
        private PlankViewMode _currentViewMode = PlankViewMode.CrossSection;

        // Tùy chọn thuần chuỗi cho ComboBox (loại bỏ hoàn toàn lỗi gán ComboBoxItem)
        public static List<string> LayerOptions { get; } = new() { "B1", "B2", "B3", "Links", "T1", "T2", "T3" };
        public static List<string> RebarTypeOptions { get; set; } = new() { "B10", "B12", "B16", "B20", "B25", "B32" };
        public static List<RebarTypeInfo> RebarTypeSpecs { get; set; } = new();
        public static List<string> LayoutRuleOptions { get; } = new() { "Maximum Spacing", "Fixed Number", "Single", "Number with Spacing" };
        public static List<string> DirectionOptions { get; } = new() { "Longitudinal", "Transverse" };
        public static List<string> HookTypeOptions { get; } = new() { "None", "Hook 90° Up", "Hook 90° Down", "U-Hook", "Z-Crank" };
        public static List<string> StirrupTypeOptions { get; } = new() { "Open U-Top", "Square U-Right", "Square U-Left", "Hooked U-Left", "Hooked U-Right" };
        public static List<string> EndTreatmentOptions { get; } = new() { "Flush", "Protrude 700mm", "Bend 90°", "U-Hook", "Z-Crank" };

        // Tương tác Zoom & Pan
        private double _zoom = 1.0;
        private Point _panOffset = new(0, 0);
        private bool _isPanning = false;
        private Point _lastMousePosition;
        private bool _autoFitNeeded = true;

        // Danh sách toàn bộ các thanh thép trong tấm bản (All-in-one Rebar Table)
        private readonly ObservableCollection<PlankRebarConfigItem> _rebarItems = new();

        // Cờ an toàn kiểm soát chu trình khởi tạo WPF, ngăn chặn TextChanged gọi vẽ khi control chưa nạp xong
        private bool _isUiInitialized = false;

        // Lớp bê tông bảo vệ (Cover) có thể chỉnh sửa trực tiếp trên giao diện
        private double _coverBottom = 50.0;
        private double _coverTop = 50.0;
        private double _coverSide = 50.0;

        public double CoverBottom
        {
            get => _coverBottom;
            set { _coverBottom = value; if (_isUiInitialized) RenderCurrentView(); }
        }
        public double CoverTop
        {
            get => _coverTop;
            set { _coverTop = value; if (_isUiInitialized) RenderCurrentView(); }
        }
        public double CoverSide
        {
            get => _coverSide;
            set { _coverSide = value; if (_isUiInitialized) RenderCurrentView(); }
        }

        private void Cover_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isUiInitialized) return;
            if (TxtCoverBottom == null || TxtCoverTop == null || TxtCoverSide == null) return;

            if (double.TryParse(TxtCoverBottom.Text, out double cb) && cb >= 0)
                _coverBottom = cb;
            if (double.TryParse(TxtCoverTop.Text, out double ct) && ct >= 0)
                _coverTop = ct;
            if (double.TryParse(TxtCoverSide.Text, out double cs) && cs >= 0)
                _coverSide = cs;

            if (_interleavePatternB1 != "User") SyncInterleavePattern("B1");
            if (_interleavePatternB2 != "User") SyncInterleavePattern("B2");

            RenderCurrentView();
            DgRebarItems?.Items?.Refresh();
        }

        public PlankRebarWindow(PlankGeometryModel model)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            InitializeComponent();

            InitializeHeader();
            InitializeRebarData();
            _isUiInitialized = true; // Bật cờ khi toàn bộ UI và dữ liệu đã sẵn sàng 100%
        }

        public PlankRebarWindow(Autodesk.Revit.DB.Document doc, Autodesk.Revit.DB.Element hostElement, PlankGeometryModel model) : this(model)
        {
            _doc = doc;
            _hostElement = hostElement;
            InitializeHeader(); // đọc lại Type Mark khi đã có Document + Host (constructor gốc chạy trước khi gán)
            if (doc != null)
            {
                if (hostElement != null)
                {
                    PlankRebarCreationService.EnsureHostCoverZero(doc, hostElement);
                }
                PopulateRebarTypes(doc);
                SyncRebarItemSpecs();

                if (hostElement != null)
                {
                    TryLoadFromExistingHostRebars();
                }

                PopulateDrawingSettingsOptions();
            }
        }

        public static void PopulateRebarTypes(Autodesk.Revit.DB.Document doc)
        {
            if (doc == null) return;
            try
            {
                var specs = new List<RebarTypeInfo>();
                var collector = new Autodesk.Revit.DB.FilteredElementCollector(doc)
                    .OfClass(typeof(Autodesk.Revit.DB.Structure.RebarBarType))
                    .Cast<Autodesk.Revit.DB.Structure.RebarBarType>();

                foreach (var t in collector)
                {
                    if (string.IsNullOrWhiteSpace(t.Name)) continue;

                    double GetParamMm(Autodesk.Revit.DB.BuiltInParameter bip, double fallbackMm)
                    {
                        var p = t.get_Parameter(bip);
                        if (p != null && p.HasValue && p.AsDouble() > 1e-6)
                            return p.AsDouble() * 304.8;
                        return fallbackMm;
                    }

                    double barDiam = GetParamMm(Autodesk.Revit.DB.BuiltInParameter.REBAR_BAR_DIAMETER, t.BarNominalDiameter * 304.8);
                    double modelDiam = GetParamMm(Autodesk.Revit.DB.BuiltInParameter.REBAR_MODEL_BAR_DIAMETER, t.BarModelDiameter * 304.8);
                    double stdBend = GetParamMm(Autodesk.Revit.DB.BuiltInParameter.REBAR_STANDARD_BEND_DIAMETER, t.StandardBendDiameter * 304.8);
                    double hookBend = GetParamMm(Autodesk.Revit.DB.BuiltInParameter.REBAR_STANDARD_HOOK_BEND_DIAMETER, t.StandardHookBendDiameter * 304.8);
                    double stirrupBend = GetParamMm(Autodesk.Revit.DB.BuiltInParameter.REBAR_BAR_STIRRUP_BEND_DIAMETER, t.StirrupTieBendDiameter * 304.8);

                    if (modelDiam <= 0) modelDiam = barDiam > 0 ? barDiam : 16.0;
                    if (barDiam <= 0) barDiam = modelDiam;
                    if (stdBend <= 0) stdBend = barDiam * 4.0;
                    if (hookBend <= 0) hookBend = barDiam * 4.0;
                    if (stirrupBend <= 0) stirrupBend = barDiam * 3.0;

                    specs.Add(new RebarTypeInfo
                    {
                        Name = t.Name,
                        DiameterMm = modelDiam,
                        BarModelDiameterMm = modelDiam,
                        StandardBendDiameterMm = stdBend,
                        HookBendDiameterMm = hookBend,
                        StirrupBendDiameterMm = stirrupBend
                    });
                }

                if (specs.Count > 0)
                {
                    RebarTypeSpecs = specs;
                    RebarTypeOptions = specs.Select(s => s.Name).OrderBy(n => n).ToList();
                    PlankRebarConfigItem.RebarTypeLookup = name =>
                        specs.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PlankRebarWindow.PopulateRebarTypes] Error: {ex.Message}");
            }
        }

        private void SyncRebarItemSpecs()
        {
            if (RebarTypeSpecs == null || RebarTypeSpecs.Count == 0) return;
            foreach (var item in _rebarItems)
            {
                var spec = RebarTypeSpecs.FirstOrDefault(s => string.Equals(s.Name, item.RebarTypeName, StringComparison.OrdinalIgnoreCase));
                if (spec != null)
                {
                    item.DiameterMm = spec.DiameterMm;
                    item.StandardBendDiameterMm = spec.StandardBendDiameterMm;
                    item.HookBendDiameterMm = spec.HookBendDiameterMm;
                    item.StirrupBendDiameterMm = spec.StirrupBendDiameterMm;
                }
            }
        }

        private void InitializeHeader()
        {
            string typeMark = string.Empty;
            try
            {
                if (_doc != null && _hostElement != null)
                {
                    var typeId = _hostElement.GetTypeId();
                    if (typeId != null && typeId != Autodesk.Revit.DB.ElementId.InvalidElementId)
                    {
                        var elemType = _doc.GetElement(typeId);
                        typeMark = elemType?.get_Parameter(Autodesk.Revit.DB.BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? string.Empty;
                    }
                }
            }
            catch (Exception exTm)
            {
                Debug.WriteLine($"[InitializeHeader.TypeMark] {exTm}");
            }

            TxtElementName.Text = $"{_model.ElementName}  |  Type Mark: {typeMark}";
            TxtElementCategory.Text = $"Element ID: {_model.ElementId}";
            TxtDimensions.Text = _model.DimensionSummary;
        }

        #region Rải Xen Kẽ Cốt Thép (Interleaved Rebar Patterns: 1-2-1, 1-2-1-3, 1-2-3-1)

        private string _interleavePatternB1 = "User";
        private string _interleavePatternB2 = "User";
        private bool _isSyncingInterleave = false;

        private void CboInterleaveB1_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CboInterleaveB1?.SelectedItem is ComboBoxItem cbi)
            {
                _interleavePatternB1 = cbi.Content?.ToString() ?? "User";
                if (_isUiInitialized)
                {
                    SyncInterleavePattern("B1");
                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                }
            }
        }

        private void CboInterleaveB2_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CboInterleaveB2?.SelectedItem is ComboBoxItem cbi)
            {
                _interleavePatternB2 = cbi.Content?.ToString() ?? "User";
                if (_isUiInitialized)
                {
                    SyncInterleavePattern("B2");
                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                }
            }
        }

        private void SyncInterleavePattern(string targetLayer)
        {
            if (_isSyncingInterleave || _model == null) return;

            string pattern = (targetLayer == "B1") ? _interleavePatternB1 : ((targetLayer == "B2") ? _interleavePatternB2 : "User");
            if (pattern == "User") return;

            try
            {
                _isSyncingInterleave = true;

                var layerItems = _rebarItems.Where(x => x.Layer == targetLayer).ToList();
                if (layerItems.Count == 0) return;

                var item1 = layerItems[0];
                string primaryDirection = item1.Direction;
                double totalDim = (primaryDirection == "Longitudinal") ? _model.WidthMm : _model.LengthMm;

                double a = Math.Max(0.0, item1.StartOffsetMm);
                double b = Math.Max(0.0, item1.EndOffsetMm);
                double sMax = Math.Max(20.0, item1.SpacingMm);
                double lRange = Math.Max(50.0, totalDim - a - b);
                int m = Math.Max(1, (int)Math.Ceiling(lRange / sMax));
                double sActual = lRange / m;

                // Cập nhật Cây 1
                item1.LayoutRule = "Maximum Spacing";
                item1.Quantity = m + 1;
                item1.RangeLengthMm = lRange;

                int requiredRows = (pattern == "1 - 2 - 1") ? 2 : 3;

                // Thêm các hàng còn thiếu nếu chưa đủ
                while (layerItems.Count < requiredRows)
                {
                    int idx = layerItems.Count + 1;
                    string altType = GetAlternativeRebarType(item1.RebarTypeName, idx);
                    double altDiam = GetDiameterForTypeName(altType);

                    var newItem = new PlankRebarConfigItem
                    {
                        Layer = targetLayer,
                        Direction = primaryDirection, // CHỈ kế thừa phương thép
                        RebarTypeName = altType,     // Không kế thừa đường kính
                        DiameterMm = altDiam,
                        LayoutRule = "Maximum Spacing",
                        HookTypeLeft = "None",       // Người dùng tự chỉnh
                        HookLengthLeftMm = 0,
                        HookTypeRight = "None",
                        HookLengthRightMm = 0,
                        EndOffsetLeftMm = -_coverSide,
                        EndOffsetRightMm = -_coverSide
                    };

                    AttachItemEvents(newItem);

                    int insertIdx = _rebarItems.IndexOf(layerItems.Last()) + 1;
                    if (insertIdx <= 0 || insertIdx > _rebarItems.Count)
                        _rebarItems.Add(newItem);
                    else
                        _rebarItems.Insert(insertIdx, newItem);

                    layerItems.Add(newItem);
                }

                // Xóa bớt nếu từ kiểu 3 cây chuyển sang kiểu 2 cây
                while (layerItems.Count > requiredRows)
                {
                    var extra = layerItems.Last();
                    layerItems.RemoveAt(layerItems.Count - 1);
                    _rebarItems.Remove(extra);
                }

                // Cập nhật Cây 2 và Cây 3 theo từng kiểu rải
                if (pattern == "1 - 2 - 1")
                {
                    var item2 = layerItems[1];
                    item2.Direction = primaryDirection;
                    item2.LayoutRule = "Maximum Spacing";
                    item2.SpacingMm = sMax;
                    item2.StartOffsetMm = a + 0.5 * sActual;
                    item2.EndOffsetMm = b + 0.5 * sActual;
                    item2.Quantity = m;
                    item2.RangeLengthMm = Math.Max(0.0, totalDim - item2.StartOffsetMm - item2.EndOffsetMm);
                }
                else if (pattern == "1 - 2 - 1 - 3")
                {
                    var item2 = layerItems[1];
                    item2.Direction = primaryDirection;
                    item2.LayoutRule = "Maximum Spacing";
                    item2.SpacingMm = sMax * 2.0;
                    item2.StartOffsetMm = a + 0.5 * sActual;
                    item2.EndOffsetMm = (m % 2 == 0) ? (b + 1.5 * sActual) : (b + 0.5 * sActual);
                    item2.Quantity = (m % 2 == 0) ? (m / 2) : ((m + 1) / 2);
                    item2.RangeLengthMm = Math.Max(0.0, totalDim - item2.StartOffsetMm - item2.EndOffsetMm);

                    var item3 = layerItems[2];
                    item3.Direction = primaryDirection;
                    item3.LayoutRule = "Maximum Spacing";
                    item3.SpacingMm = sMax * 2.0;
                    item3.StartOffsetMm = a + 1.5 * sActual;
                    item3.EndOffsetMm = (m % 2 == 0) ? (b + 0.5 * sActual) : (b + 1.5 * sActual);
                    item3.Quantity = (m % 2 == 0) ? (m / 2) : ((m - 1) / 2);
                    item3.RangeLengthMm = Math.Max(0.0, totalDim - item3.StartOffsetMm - item3.EndOffsetMm);
                }
                else if (pattern == "1 - 2 - 3 - 1")
                {
                    var item2 = layerItems[1];
                    item2.Direction = primaryDirection;
                    item2.LayoutRule = "Maximum Spacing";
                    item2.SpacingMm = sMax;
                    item2.StartOffsetMm = a + (1.0 / 3.0) * sActual;
                    item2.EndOffsetMm = b + (2.0 / 3.0) * sActual;
                    item2.Quantity = m;
                    item2.RangeLengthMm = Math.Max(0.0, totalDim - item2.StartOffsetMm - item2.EndOffsetMm);

                    var item3 = layerItems[2];
                    item3.Direction = primaryDirection;
                    item3.LayoutRule = "Maximum Spacing";
                    item3.SpacingMm = sMax;
                    item3.StartOffsetMm = a + (2.0 / 3.0) * sActual;
                    item3.EndOffsetMm = b + (1.0 / 3.0) * sActual;
                    item3.Quantity = m;
                    item3.RangeLengthMm = Math.Max(0.0, totalDim - item3.StartOffsetMm - item3.EndOffsetMm);
                }
            }
            finally
            {
                _isSyncingInterleave = false;
            }
        }

        private string GetAlternativeRebarType(string currentType, int index)
        {
            if (currentType == "B16") return index == 2 ? "B20" : "B20";
            if (currentType == "B20") return index == 2 ? "B16" : "B16";
            if (currentType == "B12") return index == 2 ? "B16" : "B20";
            if (currentType == "B25") return index == 2 ? "B20" : "B20";
            return "B20";
        }

        private double GetDiameterForTypeName(string typeName)
        {
            var spec = RebarTypeSpecs?.FirstOrDefault(x => x.Name == typeName);
            if (spec != null && spec.DiameterMm > 0) return spec.DiameterMm;

            if (!string.IsNullOrEmpty(typeName))
            {
                string numStr = new string(typeName.Where(char.IsDigit).ToArray());
                if (double.TryParse(numStr, out double d) && d > 0) return d;
            }
            return 20.0;
        }

        #endregion

        #region Đai Ôm 2 Thép Chấm Trên Preview (Pick 2 Longitudinal/Transverse Bars)

        private bool _isPickStirrupBarsMode = false;
        private int _selectedStirrupIndex = 0;
        private PlankRebarConfigItem? _pickTargetLinksItem = null;
        private (double xMm, double zMm, double diam)? _pickedFirstBar = null;

        private void BtnFlipStirrup_Click(object sender, RoutedEventArgs e)
        {
            var linksItem = DgRebarItems?.SelectedItem as PlankRebarConfigItem;
            if (linksItem == null || linksItem.Layer != "Links")
            {
                linksItem = _rebarItems.FirstOrDefault(x => x.Layer == "Links");
            }
            if (linksItem == null) return;

            int count = linksItem.StirrupPositionsMm?.Count ?? 0;
            if (count == 0) return;

            int idx = Math.Max(0, Math.Min(_selectedStirrupIndex, count - 1));
            linksItem.ToggleStirrupFlip(idx);

            if (DgRebarItems != null) DgRebarItems.SelectedItem = linksItem;
            RenderCurrentView();
            DgRebarItems?.Items?.Refresh();
        }

        private void BtnPickStirrupBars_Click(object sender, RoutedEventArgs e)
        {
            if (BtnPickStirrupBars?.IsChecked == true)
            {
                PlankRebarConfigItem? linksItem = null;
                if (DgRebarItems?.SelectedItem is PlankRebarConfigItem sel && sel.Layer == "Links")
                {
                    linksItem = sel;
                }
                else
                {
                    linksItem = _rebarItems.FirstOrDefault(x => x.Layer == "Links" &&
                        ((_currentViewMode == PlankViewMode.CrossSection && x.Direction == "Transverse") ||
                         (_currentViewMode == PlankViewMode.LongitudinalSection && x.Direction == "Longitudinal")))
                        ?? _rebarItems.FirstOrDefault(x => x.Layer == "Links");
                }

                if (linksItem == null)
                {
                    BtnPickStirrupBars.IsChecked = false;
                    MessageBox.Show("Chưa có lớp thép đai (Links) nào để căn chỉnh.", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                double span = (linksItem.Direction == "Transverse") ? _model.WidthMm : _model.LengthMm;
                if (linksItem.StirrupPositionsMm == null || linksItem.StirrupPositionsMm.Count == 0)
                {
                    linksItem.StirrupPositionsMm = new List<double> { -span * 0.25, span * 0.25 };
                }

                if (_selectedStirrupIndex < 0 || _selectedStirrupIndex >= linksItem.StirrupPositionsMm.Count)
                {
                    _selectedStirrupIndex = 0;
                }

                _pickTargetLinksItem = linksItem;
                _pickedFirstBar = null;
                _isPickStirrupBarsMode = true;

                if (DgRebarItems != null) DgRebarItems.SelectedItem = linksItem;
                if (CanvasContainer != null) CanvasContainer.Cursor = Cursors.Cross;

                RenderCurrentView();
            }
            else
            {
                ExitPickStirrupBarsMode();
            }
        }

        private void ExitPickStirrupBarsMode()
        {
            _isPickStirrupBarsMode = false;
            _pickedFirstBar = null;
            _pickTargetLinksItem = null;
            if (BtnPickStirrupBars != null) BtnPickStirrupBars.IsChecked = false;
            if (CanvasContainer != null) CanvasContainer.Cursor = Cursors.Arrow;
            RenderCurrentView();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _isPickStirrupBarsMode)
            {
                ExitPickStirrupBarsMode();
                e.Handled = true;
            }
        }

        private static bool IsSingleLegLinkType(string? linkType)
        {
            return linkType == "Square U-Right" || linkType == "Curved C-Right" || linkType == "C-Link Right" || linkType == "C-Link" ||
                   linkType == "Square U-Left" || linkType == "Curved C-Left" || linkType == "C-Link Left";
        }

        private void OnRebarDotClicked(double dotXMm, double dotZMm, double dotDiamMm, PlankRebarConfigItem item)
        {
            if (_isPickStirrupBarsMode && _pickTargetLinksItem != null)
            {
                if (IsSingleLegLinkType(_pickTargetLinksItem.LinkType))
                {
                    var bar = (xMm: dotXMm, zMm: dotZMm, diam: dotDiamMm);
                    ApplyStirrupHugOneBar(_pickTargetLinksItem, _selectedStirrupIndex, bar);
                    ExitPickStirrupBarsMode();
                    DgRebarItems?.Items?.Refresh();
                    return;
                }

                if (!_pickedFirstBar.HasValue)
                {
                    _pickedFirstBar = (dotXMm, dotZMm, dotDiamMm);
                    RenderCurrentView();
                }
                else
                {
                    var bar1 = _pickedFirstBar.Value;
                    var bar2 = (xMm: dotXMm, zMm: dotZMm, diam: dotDiamMm);
                    ApplyStirrupHugTwoBars(_pickTargetLinksItem, _selectedStirrupIndex, bar1, bar2);
                    ExitPickStirrupBarsMode();
                    DgRebarItems?.Items?.Refresh();
                }
                return;
            }

            if (DgRebarItems != null) DgRebarItems.SelectedItem = item;
            RenderCurrentView();
        }

        private void ApplyStirrupHugOneBar(
            PlankRebarConfigItem linksItem,
            int stirrupIdx,
            (double xMm, double zMm, double diam) bar)
        {
            double clearance = 10.0;
            if (TxtStirrupClearance != null &&
                double.TryParse(TxtStirrupClearance.Text, out double parsedClearance) &&
                parsedClearance >= 0)
            {
                clearance = parsedClearance;
            }

            double dLink = Math.Max(6.0, linksItem.DiameterMm);
            double linkW = Math.Max(100.0, linksItem.LinkWidthMm);

            double span = (linksItem.Direction == "Transverse") ? _model.WidthMm : _model.LengthMm;
            var posList = (linksItem.StirrupPositionsMm != null && linksItem.StirrupPositionsMm.Count > 0)
                ? new List<double>(linksItem.StirrupPositionsMm.OrderBy(x => x))
                : new List<double> { -span * 0.25, span * 0.25 };

            int idx = Math.Max(0, Math.Min(stirrupIdx, posList.Count - 1));
            string effLinkType = linksItem.GetEffectiveLinkType(idx);
            bool isOpenLeft = effLinkType == "Square U-Left" || effLinkType == "Curved C-Left" || effLinkType == "C-Link Left" ||
                              effLinkType == "Hooked U-Left";

            double newCenter;
            if (isOpenLeft)
            {
                // Nhánh đứng bên phải (x2 = cx + linkW/2) ôm sát mép ngoài bên phải của thép chấm
                double xLegRight = bar.xMm + bar.diam / 2.0 + clearance + dLink / 2.0;
                newCenter = Math.Round(xLegRight - linkW / 2.0, 1);
            }
            else
            {
                // Nhánh đứng bên trái (x1 = cx - linkW/2) ôm sát mép ngoài bên trái của thép chấm
                double xLegLeft = bar.xMm - bar.diam / 2.0 - clearance - dLink / 2.0;
                newCenter = Math.Round(xLegLeft + linkW / 2.0, 1);
            }

            posList[idx] = newCenter;
            linksItem.StirrupPositionsMm = posList;
        }

        private void ApplyStirrupHugTwoBars(
            PlankRebarConfigItem linksItem,
            int stirrupIdx,
            (double xMm, double zMm, double diam) bar1,
            (double xMm, double zMm, double diam) bar2)
        {
            var leftBar = bar1.xMm <= bar2.xMm ? bar1 : bar2;
            var rightBar = bar1.xMm <= bar2.xMm ? bar2 : bar1;

            double clearance = 10.0;
            if (TxtStirrupClearance != null &&
                double.TryParse(TxtStirrupClearance.Text, out double parsedClearance) &&
                parsedClearance >= 0)
            {
                clearance = parsedClearance;
            }

            double dLink = Math.Max(6.0, linksItem.DiameterMm);
            double xLegLeft = leftBar.xMm - leftBar.diam / 2.0 - clearance - dLink / 2.0;
            double xLegRight = rightBar.xMm + rightBar.diam / 2.0 + clearance + dLink / 2.0;

            double span = (linksItem.Direction == "Transverse") ? _model.WidthMm : _model.LengthMm;
            var posList = (linksItem.StirrupPositionsMm != null && linksItem.StirrupPositionsMm.Count > 0)
                ? new List<double>(linksItem.StirrupPositionsMm.OrderBy(x => x))
                : new List<double> { -span * 0.25, span * 0.25 };

            int idx = Math.Max(0, Math.Min(stirrupIdx, posList.Count - 1));
            string effLinkType = linksItem.GetEffectiveLinkType(idx);

            double newWidth = Math.Round(Math.Max(40.0, xLegRight - xLegLeft), 1);
            double newCenter;

            if (effLinkType == "Hooked U-Left")
            {
                double topW = Math.Max(100.0, linksItem.LinkWidthMm);
                linksItem.LinkBottomWidthMm = newWidth;
                newCenter = Math.Round(xLegRight - topW / 2.0, 1);
            }
            else if (effLinkType == "Hooked U-Right")
            {
                double topW = Math.Max(100.0, linksItem.LinkWidthMm);
                linksItem.LinkBottomWidthMm = newWidth;
                newCenter = Math.Round(xLegLeft + topW / 2.0, 1);
            }
            else
            {
                newCenter = Math.Round((xLegLeft + xLegRight) / 2.0, 1);
                linksItem.LinkWidthMm = Math.Max(60.0, newWidth);
            }

            posList[idx] = newCenter;
            linksItem.StirrupPositionsMm = posList;
        }

        #endregion

        private bool _isSyncingDirection = false;

        private void AttachItemEvents(PlankRebarConfigItem item)
        {
            item.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(PlankRebarConfigItem.Direction))
                {
                    OnItemDirectionChanged(item);
                }

                if (!_isSyncingInterleave)
                {
                    if (e.PropertyName == nameof(PlankRebarConfigItem.SpacingMm) ||
                        e.PropertyName == nameof(PlankRebarConfigItem.StartOffsetMm) ||
                        e.PropertyName == nameof(PlankRebarConfigItem.EndOffsetMm) ||
                        e.PropertyName == nameof(PlankRebarConfigItem.Direction))
                    {
                        if (item.Layer == "B1" && _interleavePatternB1 != "User")
                        {
                            var firstB1 = _rebarItems.FirstOrDefault(x => x.Layer == "B1");
                            if (item == firstB1)
                            {
                                SyncInterleavePattern("B1");
                            }
                        }
                        else if (item.Layer == "B2" && _interleavePatternB2 != "User")
                        {
                            var firstB2 = _rebarItems.FirstOrDefault(x => x.Layer == "B2");
                            if (item == firstB2)
                            {
                                SyncInterleavePattern("B2");
                            }
                        }
                    }
                }

                Dispatcher.BeginInvoke((Action)RenderCurrentView);
            };
        }

        private void OnItemDirectionChanged(PlankRebarConfigItem changedItem)
        {
            if (_isSyncingDirection || changedItem == null) return;

            try
            {
                _isSyncingDirection = true;
                string layer = changedItem.Layer?.Trim().ToUpperInvariant() ?? "";
                string oppositeDir = (changedItem.Direction == "Longitudinal") ? "Transverse" : "Longitudinal";

                if (layer.StartsWith("B"))
                {
                    // 1. Đồng bộ các thanh cùng layer
                    foreach (var same in _rebarItems.Where(x => x.Layer == changedItem.Layer && x != changedItem))
                    {
                        same.Direction = changedItem.Direction;
                    }

                    // 2. Tự động đảo phương vuông góc các lớp tiếp giáp trong nhóm B
                    if (layer == "B1")
                    {
                        foreach (var b2 in _rebarItems.Where(x => x.Layer == "B2")) b2.Direction = oppositeDir;
                        foreach (var b3 in _rebarItems.Where(x => x.Layer == "B3")) b3.Direction = changedItem.Direction;
                    }
                    else if (layer == "B2")
                    {
                        foreach (var b1 in _rebarItems.Where(x => x.Layer == "B1")) b1.Direction = oppositeDir;
                        foreach (var b3 in _rebarItems.Where(x => x.Layer == "B3")) b3.Direction = oppositeDir;
                    }
                    else if (layer == "B3")
                    {
                        foreach (var b2 in _rebarItems.Where(x => x.Layer == "B2")) b2.Direction = oppositeDir;
                        foreach (var b1 in _rebarItems.Where(x => x.Layer == "B1")) b1.Direction = changedItem.Direction;
                    }
                }
                else if (layer.StartsWith("T"))
                {
                    // 1. Đồng bộ các thanh cùng layer
                    foreach (var same in _rebarItems.Where(x => x.Layer == changedItem.Layer && x != changedItem))
                    {
                        same.Direction = changedItem.Direction;
                    }

                    // 2. Tự động đảo phương vuông góc các lớp tiếp giáp trong nhóm T
                    if (layer == "T1")
                    {
                        foreach (var t2 in _rebarItems.Where(x => x.Layer == "T2")) t2.Direction = oppositeDir;
                        foreach (var t3 in _rebarItems.Where(x => x.Layer == "T3")) t3.Direction = changedItem.Direction;
                    }
                    else if (layer == "T2")
                    {
                        foreach (var t1 in _rebarItems.Where(x => x.Layer == "T1")) t1.Direction = oppositeDir;
                        foreach (var t3 in _rebarItems.Where(x => x.Layer == "T3")) t3.Direction = oppositeDir;
                    }
                    else if (layer == "T3")
                    {
                        foreach (var t2 in _rebarItems.Where(x => x.Layer == "T2")) t2.Direction = oppositeDir;
                        foreach (var t1 in _rebarItems.Where(x => x.Layer == "T1")) t1.Direction = changedItem.Direction;
                    }
                }
            }
            finally
            {
                _isSyncingDirection = false;
            }
        }

        private void InitializeRebarData()
        {
            _rebarItems.Clear();

            void AddItem(PlankRebarConfigItem item)
            {
                AttachItemEvents(item);
                _rebarItems.Add(item);
            }

            var lastSettings = PlankLastRebarSettings.Load();
            if (lastSettings != null && lastSettings.Items != null && lastSettings.Items.Count > 0)
            {
                _coverBottom = Math.Max(0, lastSettings.CoverBottom);
                _coverTop = Math.Max(0, lastSettings.CoverTop);
                _coverSide = Math.Max(0, lastSettings.CoverSide);
                double clearanceMm = Math.Max(0, lastSettings.StirrupClearanceMm);

                if (TxtCoverBottom != null) TxtCoverBottom.Text = _coverBottom.ToString("0.#", CultureInfo.InvariantCulture);
                if (TxtCoverTop != null) TxtCoverTop.Text = _coverTop.ToString("0.#", CultureInfo.InvariantCulture);
                if (TxtCoverSide != null) TxtCoverSide.Text = _coverSide.ToString("0.#", CultureInfo.InvariantCulture);
                if (TxtStirrupClearance != null) TxtStirrupClearance.Text = clearanceMm.ToString("0.#", CultureInfo.InvariantCulture);

                _interleavePatternB1 = string.IsNullOrWhiteSpace(lastSettings.InterleavePatternB1) ? "User" : lastSettings.InterleavePatternB1;
                _interleavePatternB2 = string.IsNullOrWhiteSpace(lastSettings.InterleavePatternB2) ? "User" : lastSettings.InterleavePatternB2;

                _isSyncingInterleave = true;
                try
                {
                    SelectComboByContentOrTag(CboInterleaveB1, _interleavePatternB1);
                    SelectComboByContentOrTag(CboInterleaveB2, _interleavePatternB2);
                }
                finally
                {
                    _isSyncingInterleave = false;
                }

                foreach (var savedItem in lastSettings.Items)
                {
                    AddItem(savedItem);
                }

                DgRebarItems.ItemsSource = _rebarItems;
                if (_rebarItems.Count > 0)
                {
                    DgRebarItems.SelectedIndex = 0;
                }
                return;
            }

            // Lớp B1 (Chạy ngang, uốn móc 2 đầu 90° lên, thụt vào mép bê tông 50mm)
            AddItem(new PlankRebarConfigItem
            {
                Layer = "B1",
                RebarTypeName = "B20",
                DiameterMm = 20,
                Direction = "Transverse",
                LayoutRule = "Maximum Spacing",
                SpacingMm = 150,
                StartOffsetMm = 50,
                EndOffsetMm = 50,
                EndOffsetLeftMm = -50,
                EndOffsetRightMm = -50,
                HookTypeLeft = "Hook 90° Up",
                HookLengthLeftMm = 180,
                HookTypeRight = "Hook 90° Up",
                HookLengthRightMm = 180
            });

            // Lớp B2 (Chạy dọc vuông góc với B1, thò 700mm ra dầm 2 đầu, không móc)
            AddItem(new PlankRebarConfigItem
            {
                Layer = "B2",
                RebarTypeName = "B20",
                DiameterMm = 20,
                Direction = "Longitudinal",
                LayoutRule = "Maximum Spacing",
                SpacingMm = 150,
                StartOffsetMm = 65,
                EndOffsetMm = 65,
                EndOffsetLeftMm = 700,
                EndOffsetRightMm = 700,
                HookTypeLeft = "None",
                HookLengthLeftMm = 0,
                HookTypeRight = "None",
                HookLengthRightMm = 0
            });

            // Thép đai Links (Mặc định ở Mặt cắt ngang Transverse, rải dọc chiều dài L)
            AddItem(new PlankRebarConfigItem
            {
                Layer = "Links",
                RebarTypeName = "B12",
                DiameterMm = 12,
                Direction = "Transverse",
                LayoutRule = "Maximum Spacing",
                SpacingMm = 300,
                StartOffsetMm = 300,
                EndOffsetMm = 300,
                EndOffsetLeftMm = -40,
                EndOffsetRightMm = -40,
                LinkType = "Open U-Top",
                LinkWidthMm = 450,
                LinkHeightMm = 200,
                LinkHookLengthMm = 60,
                StirrupPositionsMm = new List<double> { -740.0, 740.0 },
                HookTypeLeft = "None",
                HookLengthLeftMm = 0,
                HookTypeRight = "None",
                HookLengthRightMm = 0
            });

            // Lớp T1 (Thép dọc đỉnh gần mặt đỉnh bê tông nhất, thụt vào mép 50mm)
            AddItem(new PlankRebarConfigItem
            {
                Layer = "T1",
                RebarTypeName = "B12",
                DiameterMm = 12,
                Direction = "Longitudinal",
                LayoutRule = "Maximum Spacing",
                SpacingMm = 200,
                StartOffsetMm = _coverSide + 12 / 2.0, // Lớp T: mặc định = cover + đường kính / 2 (đo từ góc vát / mặt đứng)
                EndOffsetMm = _coverSide + 12 / 2.0,
                EndOffsetLeftMm = -50,
                EndOffsetRightMm = -50,
                HookTypeLeft = "None",
                HookLengthLeftMm = 0,
                HookTypeRight = "None",
                HookLengthRightMm = 0
            });

            // Lớp T2 (Thép ngang đỉnh nằm ngay dưới T1, ôm sườn vát)
            AddItem(new PlankRebarConfigItem
            {
                Layer = "T2",
                RebarTypeName = "B12",
                DiameterMm = 12,
                Direction = "Transverse",
                LayoutRule = "Maximum Spacing",
                SpacingMm = 200,
                StartOffsetMm = _coverSide + 12 / 2.0, // Lớp T: mặc định = cover + đường kính / 2
                EndOffsetMm = _coverSide + 12 / 2.0,
                EndOffsetLeftMm = -50,
                EndOffsetRightMm = -50,
                HookTypeLeft = "None",
                HookLengthLeftMm = 0,
                HookTypeRight = "None",
                HookLengthRightMm = 0
            });

            DgRebarItems.ItemsSource = _rebarItems;
            if (_rebarItems.Count > 0)
            {
                DgRebarItems.SelectedIndex = 0; // Chọn Cây B1 làm mặc định
            }
        }

        /// <summary>
        /// Tự động quét toàn bộ cốt thép 3D đang có trong Host Element (dù tạo từ Add-in hay vẽ tay thủ công)
        /// và đưa ngược vào khung Preview 2D cùng bảng dữ liệu Rebar Panel.
        /// </summary>
        private void TryLoadFromExistingHostRebars()
        {
            // Đã vô hiệu hóa chức năng tự động nạp thép 3D từ mô hình theo yêu cầu
            return;
        }

        private void TryLoadFromExistingHostRebarsDisabled()
        {
            if (_doc == null || _hostElement == null || _model == null) return;

            try
            {
                var existingRebars = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.Structure.Rebar))
                    .Cast<Autodesk.Revit.DB.Structure.Rebar>()
                    .Where(r => r.GetHostId() == _hostElement.Id)
                    .ToList();

                if (existingRebars.Count == 0) return;

                const double FeetToMm = 304.8;
                const double MmToFeet = 1.0 / 304.8;

                var extractedItems = new List<(PlankRebarConfigItem Item, double ElevationZ, bool HasComment)>();
                var linkCandidates = new List<(double CenterX, double WidthMm, double HeightMm, double DiamMm, string TypeName, string LayoutRule, int Quantity, double SpacingMm, double StartOffsetMm, double EndOffsetMm)>();

                foreach (var r in existingRebars)
                {
                    try
                    {
                        var curves = r.GetCenterlineCurves(false, false, false, Autodesk.Revit.DB.Structure.MultiplanarOption.IncludeOnlyPlanarCurves, 0);
                        if (curves == null || curves.Count == 0) continue;

                        var barType = _doc.GetElement(r.GetTypeId()) as Autodesk.Revit.DB.Structure.RebarBarType;
                        string typeName = barType?.Name ?? "D16";
                        double diamMm = 16.0;
                        if (barType != null && barType.BarNominalDiameter > 0)
                        {
                            diamMm = Math.Round(barType.BarNominalDiameter * FeetToMm);
                        }

                        // Tìm curve chính dài nhất để xác định phương (Direction)
                        var mainCurve = curves.OrderByDescending(c => c.Length).First();
                        Autodesk.Revit.DB.XYZ p0 = mainCurve.GetEndPoint(0);
                        Autodesk.Revit.DB.XYZ p1 = mainCurve.GetEndPoint(1);
                        Autodesk.Revit.DB.XYZ tangent = (p1 - p0).Normalize();

                        double dotL = Math.Abs(tangent.DotProduct(_model.LengthDirection.Normalize()));
                        double dotW = Math.Abs(tangent.DotProduct(_model.WidthDirection.Normalize()));
                        string direction = (dotL >= dotW) ? "Longitudinal" : "Transverse";

                        // Cao độ Z tính từ đáy tấm bê tông
                        Autodesk.Revit.DB.XYZ midPt = mainCurve.Evaluate(0.5, true);
                        double zFt = (midPt - _model.Origin).DotProduct(_model.HeightDirection.Normalize());
                        double elevZFromBottomMm = (zFt + (_model.HeightMm * MmToFeet / 2.0)) * FeetToMm;

                        // Trục đo đạc dọc theo chiều thanh thép và mép biên bê tông
                        Autodesk.Revit.DB.XYZ axisMeasure = (direction == "Longitudinal") 
                            ? _model.LengthDirection.Normalize() 
                            : _model.WidthDirection.Normalize();
                        double halfSpanMm = (direction == "Longitudinal") 
                            ? _model.LengthMm / 2.0 
                            : _model.WidthMm / 2.0;

                        // Toạ độ các đỉnh của curves dọc theo trục đo
                        var allPts = curves.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
                        double minCoordMm = allPts.Min(pt => (pt - _model.Origin).DotProduct(axisMeasure)) * FeetToMm;
                        double maxCoordMm = allPts.Max(pt => (pt - _model.Origin).DotProduct(axisMeasure)) * FeetToMm;
                        double barSpanMm = maxCoordMm - minCoordMm;

                        // TIÊU CHÍ PHÂN LOẠI THÉP CHỦ VS THÉP ĐAI (LINKS):
                        // So sánh nhịp phủ thanh thép với kích thước bê tông lớn nhất theo phương tương ứng (Wmax cho Transverse, Lmax cho Longitudinal)
                        double maxDimMm = (direction == "Longitudinal") ? _model.LengthMm : _model.WidthMm;
                        double spanRatio = barSpanMm / maxDimMm;

                        // Trục rải thép (vuông góc với phương thanh thép)
                        Autodesk.Revit.DB.XYZ axisDistribute = (direction == "Longitudinal") 
                            ? _model.WidthDirection.Normalize() 
                            : _model.LengthDirection.Normalize();
                        double distSpanMm = (direction == "Longitudinal") ? _model.WidthMm : _model.LengthMm;

                        int numPositions = r.NumberOfBarPositions;
                        string layoutRule = "Maximum Spacing";
                        int quantity = Math.Max(1, numPositions);
                        double spacingMm = 150.0;
                        double startOffsetMm = 50.0;
                        double endOffsetMm = 50.0;

                        if (numPositions <= 1 || r.LayoutRule == Autodesk.Revit.DB.Structure.RebarLayoutRule.Single)
                        {
                            layoutRule = "Single";
                            quantity = 1;
                            Autodesk.Revit.DB.XYZ ptSingle = curves[0].Evaluate(0.5, true);
                            double cSingle = (ptSingle - _model.Origin).DotProduct(axisDistribute) * FeetToMm;
                            startOffsetMm = Math.Max(0.0, Math.Round((distSpanMm / 2.0) + cSingle));
                            endOffsetMm = Math.Max(0.0, Math.Round((distSpanMm / 2.0) - cSingle));
                        }
                        else
                        {
                            if (r.LayoutRule == Autodesk.Revit.DB.Structure.RebarLayoutRule.FixedNumber)
                                layoutRule = "Fixed Number";
                            else
                                layoutRule = "Maximum Spacing";

                            try
                            {
                                Autodesk.Revit.DB.XYZ ptFirst, ptLast;
                                if (r.IsRebarShapeDriven())
                                {
                                    var accessor = r.GetShapeDrivenAccessor();
                                    var trFirst = accessor.GetBarPositionTransform(0);
                                    var trLast = accessor.GetBarPositionTransform(numPositions - 1);
                                    ptFirst = trFirst.OfPoint(curves[0].Evaluate(0.5, true));
                                    ptLast = trLast.OfPoint(curves[0].Evaluate(0.5, true));
                                }
                                else
                                {
                                    var firstCurves = r.GetCenterlineCurves(false, false, false, Autodesk.Revit.DB.Structure.MultiplanarOption.IncludeOnlyPlanarCurves, 0);
                                    var lastCurves = r.GetCenterlineCurves(false, false, false, Autodesk.Revit.DB.Structure.MultiplanarOption.IncludeOnlyPlanarCurves, numPositions - 1);
                                    ptFirst = (firstCurves != null && firstCurves.Count > 0) ? firstCurves[0].Evaluate(0.5, true) : curves[0].Evaluate(0.5, true);
                                    ptLast = (lastCurves != null && lastCurves.Count > 0) ? lastCurves[0].Evaluate(0.5, true) : curves[0].Evaluate(0.5, true);
                                }

                                double cFirst = (ptFirst - _model.Origin).DotProduct(axisDistribute) * FeetToMm;
                                double cLast = (ptLast - _model.Origin).DotProduct(axisDistribute) * FeetToMm;

                                double cMin = Math.Min(cFirst, cLast);
                                double cMax = Math.Max(cFirst, cLast);

                                // Dự phòng an toàn: nếu cMin == cMax nhưng numPositions > 1 (Set thép có bề rộng rải thực tế)
                                if (Math.Abs(cMax - cMin) < 1.0 && numPositions > 1)
                                {
                                    double arrayLenMm = 0.0;
                                    try
                                    {
                                        if (r.IsRebarShapeDriven())
                                        {
                                            var accessor = r.GetShapeDrivenAccessor();
                                            arrayLenMm = accessor.ArrayLength * FeetToMm;
                                        }
                                    }
                                    catch { }

                                    if (arrayLenMm <= 1.0 && r.MaxSpacing > 1e-4)
                                    {
                                        arrayLenMm = (numPositions - 1) * (r.MaxSpacing * FeetToMm);
                                    }

                                    if (arrayLenMm > 1.0)
                                    {
                                        double centerDist = (cMin + cMax) / 2.0;
                                        cMin = centerDist - arrayLenMm / 2.0;
                                        cMax = centerDist + arrayLenMm / 2.0;
                                    }
                                }

                                startOffsetMm = Math.Max(0.0, Math.Round((distSpanMm / 2.0) + cMin));
                                endOffsetMm = Math.Max(0.0, Math.Round((distSpanMm / 2.0) - cMax));

                                if (r.MaxSpacing > 1e-4)
                                    spacingMm = Math.Round(r.MaxSpacing * FeetToMm);
                                else if (numPositions > 1)
                                    spacingMm = Math.Round((cMax - cMin) / (numPositions - 1));
                            }
                            catch
                            {
                                // Giữ giá trị mặc định nếu đọc đường tim gặp lỗi
                            }
                        }

                        // Nhận diện layer name từ Comments (nếu có)
                        string layerName = "";
                        bool hasComment = false;
                        string? comment = r.get_Parameter(Autodesk.Revit.DB.BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                        if (!string.IsNullOrWhiteSpace(comment))
                        {
                            var matchLayer = new[] { "B1", "B2", "B3", "T1", "T2", "T3", "Links" }
                                .FirstOrDefault(l => comment.IndexOf(l, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (matchLayer != null)
                            {
                                layerName = matchLayer;
                                hasComment = true;
                            }
                        }

                        // KIỂM TRA THÉP ĐAI (LINKS / STIRRUPS):
                        // Nếu spanRatio < 0.45 hoặc comment chỉ định Links -> Gom vào nhóm Link Candidates
                        if (spanRatio < 0.45 || layerName == "Links")
                        {
                            double minZMm = allPts.Min(pt => (pt - _model.Origin).DotProduct(_model.HeightDirection.Normalize())) * FeetToMm;
                            double maxZMm = allPts.Max(pt => (pt - _model.Origin).DotProduct(_model.HeightDirection.Normalize())) * FeetToMm;
                            double stirrupHeightMm = Math.Max(60.0, maxZMm - minZMm);
                            double stirrupWidthMm = Math.Max(100.0, barSpanMm);
                            double stirrupCenterX = (minCoordMm + maxCoordMm) / 2.0;

                            linkCandidates.Add((stirrupCenterX, stirrupWidthMm, stirrupHeightMm, diamMm, typeName, layoutRule, quantity, spacingMm, startOffsetMm, endOffsetMm));
                            continue;
                        }

                        // ĐỐI VỚI CỐT THÉP CHỦ:
                        // Đoạn thò / khoảng thụt ở 2 đầu thanh thép so với mép bê tông (-halfSpanMm và +halfSpanMm)
                        double offsetLeftMm;
                        if (minCoordMm < -halfSpanMm)
                            offsetLeftMm = Math.Round(-halfSpanMm - minCoordMm); // Thò ra > 0
                        else
                            offsetLeftMm = -Math.Round(minCoordMm - (-halfSpanMm)); // Thụt vào < 0

                        double offsetRightMm;
                        if (maxCoordMm > halfSpanMm)
                            offsetRightMm = Math.Round(maxCoordMm - halfSpanMm); // Thò ra > 0
                        else
                            offsetRightMm = -Math.Round(halfSpanMm - maxCoordMm); // Thụt vào < 0

                        // Nhận diện Móc (Hooks) từ các đoạn bẻ đứng / móc cong ở 2 đầu
                        string hookLeftType = "None";
                        double hookLeftLen = 0.0;
                        double hookLeftHeight = 120.0;
                        string hookRightType = "None";
                        double hookRightLen = 0.0;
                        double hookRightHeight = 120.0;

                        // Với thanh thép ngang đỉnh (T2): 2 đầu bẻ chéo vát ôm theo sườn bê tông là hình dạng thanh (chamfer), KHÔNG PHẢI MÓC!
                        bool isTopTransverseBar = (direction == "Transverse" && elevZFromBottomMm >= (_model.HeightMm / 2.0));

                        if (curves.Count > 1 && !isTopTransverseBar)
                        {
                            var leftCurves = new List<Autodesk.Revit.DB.Curve>();
                            var rightCurves = new List<Autodesk.Revit.DB.Curve>();

                            foreach (var c in curves)
                            {
                                if (c == mainCurve) continue;
                                double segMidCoord = (c.Evaluate(0.5, true) - _model.Origin).DotProduct(axisMeasure) * FeetToMm;
                                if (Math.Abs(segMidCoord - minCoordMm) < Math.Abs(segMidCoord - maxCoordMm))
                                    leftCurves.Add(c);
                                else
                                    rightCurves.Add(c);
                            }

                            // Phân tích móc bên Trái
                            if (leftCurves.Count > 0)
                            {
                                bool hasVert = false;
                                bool hasReturn = false;
                                double vLen = 0.0, hLen = 0.0;
                                double dotHSign = 1.0;

                                foreach (var c in leftCurves)
                                {
                                    var segVec = (c.GetEndPoint(1) - c.GetEndPoint(0)).Normalize();
                                    double dotH = segVec.DotProduct(_model.HeightDirection.Normalize());
                                    double lenMm = Math.Round(c.Length * FeetToMm);

                                    if (Math.Abs(dotH) > 0.4)
                                    {
                                        hasVert = true;
                                        vLen = Math.Max(vLen, lenMm);
                                        dotHSign = Math.Sign(dotH);
                                    }
                                    else
                                    {
                                        hasReturn = true;
                                        hLen = Math.Max(hLen, lenMm);
                                    }
                                }

                                if (hasVert && hasReturn)
                                {
                                    hookLeftType = "U-Hook";
                                    hookLeftHeight = vLen > 0 ? vLen : 120.0;
                                    hookLeftLen = hLen > 0 ? hLen : 180.0;
                                }
                                else if (hasVert)
                                {
                                    hookLeftType = dotHSign >= 0 ? "Hook 90° Up" : "Hook 90° Down";
                                    hookLeftLen = vLen;
                                    hookLeftHeight = vLen;
                                }
                            }

                            // Phân tích móc bên Phải
                            if (rightCurves.Count > 0)
                            {
                                bool hasVert = false;
                                bool hasReturn = false;
                                double vLen = 0.0, hLen = 0.0;
                                double dotHSign = 1.0;

                                foreach (var c in rightCurves)
                                {
                                    var segVec = (c.GetEndPoint(1) - c.GetEndPoint(0)).Normalize();
                                    double dotH = segVec.DotProduct(_model.HeightDirection.Normalize());
                                    double lenMm = Math.Round(c.Length * FeetToMm);

                                    if (Math.Abs(dotH) > 0.4)
                                    {
                                        hasVert = true;
                                        vLen = Math.Max(vLen, lenMm);
                                        dotHSign = Math.Sign(dotH);
                                    }
                                    else
                                    {
                                        hasReturn = true;
                                        hLen = Math.Max(hLen, lenMm);
                                    }
                                }

                                if (hasVert && hasReturn)
                                {
                                    hookRightType = "U-Hook";
                                    hookRightHeight = vLen > 0 ? vLen : 120.0;
                                    hookRightLen = hLen > 0 ? hLen : 180.0;
                                }
                                else if (hasVert)
                                {
                                    hookRightType = dotHSign >= 0 ? "Hook 90° Up" : "Hook 90° Down";
                                    hookRightLen = vLen;
                                    hookRightHeight = vLen;
                                }
                            }
                        }

                        var item = new PlankRebarConfigItem
                        {
                            Layer = layerName,
                            RebarTypeName = typeName,
                            DiameterMm = diamMm,
                            Direction = direction,
                            LayoutRule = layoutRule,
                            Quantity = quantity,
                            SpacingMm = spacingMm,
                            StartOffsetMm = startOffsetMm,
                            EndOffsetMm = endOffsetMm,
                            EndOffsetLeftMm = offsetLeftMm,
                            EndOffsetRightMm = offsetRightMm,
                            HookTypeLeft = hookLeftType,
                            HookLengthLeftMm = hookLeftLen,
                            HookHeightLeftMm = hookLeftHeight,
                            HookTypeRight = hookRightType,
                            HookLengthRightMm = hookRightLen,
                            HookHeightRightMm = hookRightHeight
                        };

                        extractedItems.Add((item, elevZFromBottomMm, hasComment));
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TryLoadFromExistingHostRebars] Error reading rebar: {ex.Message}");
                    }
                }

                // GOM TẤT CẢ CÁC CỤM THÉP ĐAI (LINKS) THÀNH 1 ĐỐI TƯỢNG LINKS DUY NHẤT
                if (linkCandidates.Count > 0)
                {
                    var firstLink = linkCandidates[0];
                    var linkItem = new PlankRebarConfigItem
                    {
                        Layer = "Links",
                        RebarTypeName = firstLink.TypeName,
                        DiameterMm = firstLink.DiamMm,
                        Direction = "Transverse",
                        LayoutRule = firstLink.LayoutRule,
                        Quantity = firstLink.Quantity,
                        SpacingMm = firstLink.SpacingMm,
                        StartOffsetMm = firstLink.StartOffsetMm,
                        EndOffsetMm = firstLink.EndOffsetMm,
                        LinkWidthMm = Math.Round(linkCandidates.Average(l => l.WidthMm)),
                        LinkHeightMm = Math.Round(linkCandidates.Average(l => l.HeightMm)),
                        LinkType = "Open U-Top",
                        StirrupPositionsMm = linkCandidates.Select(l => Math.Round(l.CenterX)).Distinct().OrderBy(x => x).ToList()
                    };

                    extractedItems.Add((linkItem, _model.HeightMm / 2.0, true));
                }

                if (extractedItems.Count == 0) return;

                // ==============================================================
                // PHÂN CHIA VÙNG ĐÁY VÀ VÙNG ĐỈNH CHUẨN XÁC THEO LOGIC KẾT CẤU:
                // ==============================================================
                // PHÂN CHIA VÙNG ĐÁY VÀ VÙNG ĐỈNH CHUẨN XÁC THEO NGUYÊN LÝ CAO ĐỘ VẬT LÝ:
                // - Lớp trên: T1 là lớp gần mặt đỉnh nhất, càng xa đỉnh là T2, T3...
                // - Lớp đáy:  B1 là lớp gần mặt đáy nhất,  càng xa đáy  là B2, B3...
                // - Phương thép do kỹ sư quyết định, add-in nhận diện 100% từ mô hình!
                // ==============================================================
                double midH = _model.HeightMm / 2.0;
                var bottomList = extractedItems.Where(x => x.Item.Layer != "Links" && x.ElevationZ < midH).ToList();
                var topList = extractedItems.Where(x => x.Item.Layer != "Links" && x.ElevationZ >= midH).ToList();

                // 1. VÙNG ĐỈNH (TOP ZONE):
                if (topList.Count > 0)
                {
                    var topLong = topList.Where(x => x.Item.Direction == "Longitudinal").ToList();
                    var topTrans = topList.Where(x => x.Item.Direction == "Transverse").ToList();

                    double maxLongTop = topLong.Count > 0 ? topLong.Max(x => x.ElevationZ + x.Item.DiameterMm / 2.0) : 0.0;
                    double maxTransTop = topTrans.Count > 0 ? topTrans.Max(x => x.ElevationZ + x.Item.DiameterMm / 2.0) : 0.0;

                    if (maxLongTop >= maxTransTop)
                    {
                        // Thép dọc gần mặt đỉnh hơn -> T1 là Longitudinal, T2 là Transverse
                        double zBarrierTop = topTrans.Count > 0 ? topTrans.Min(x => x.ElevationZ - x.Item.DiameterMm / 2.0) : midH;

                        foreach (var tl in topLong)
                        {
                            double tlBot = tl.ElevationZ - tl.Item.DiameterMm / 2.0;
                            tl.Item.Layer = (tlBot >= zBarrierTop - 10.0) ? "T1" : "T3";
                        }
                        foreach (var tt in topTrans)
                        {
                            tt.Item.Layer = "T2";
                        }
                    }
                    else
                    {
                        // Thép ngang gần mặt đỉnh hơn -> T1 là Transverse, T2 là Longitudinal
                        double zBarrierTop = topLong.Count > 0 ? topLong.Min(x => x.ElevationZ - x.Item.DiameterMm / 2.0) : midH;

                        foreach (var tt in topTrans)
                        {
                            double ttBot = tt.ElevationZ - tt.Item.DiameterMm / 2.0;
                            tt.Item.Layer = (ttBot >= zBarrierTop - 10.0) ? "T1" : "T3";
                        }
                        foreach (var tl in topLong)
                        {
                            tl.Item.Layer = "T2";
                        }
                    }
                }

                // 2. VÙNG ĐÁY (BOTTOM ZONE):
                if (bottomList.Count > 0)
                {
                    var botLong = bottomList.Where(x => x.Item.Direction == "Longitudinal").ToList();
                    var botTrans = bottomList.Where(x => x.Item.Direction == "Transverse").ToList();

                    double minLongBot = botLong.Count > 0 ? botLong.Min(x => x.ElevationZ - x.Item.DiameterMm / 2.0) : double.MaxValue;
                    double minTransBot = botTrans.Count > 0 ? botTrans.Min(x => x.ElevationZ - x.Item.DiameterMm / 2.0) : double.MaxValue;

                    if (minLongBot <= minTransBot)
                    {
                        // Thép dọc gần mặt đáy hơn -> B1 là Longitudinal, B2 là Transverse
                        double zBarrierBot = botTrans.Count > 0 ? botTrans.Max(x => x.ElevationZ + x.Item.DiameterMm / 2.0) : 100.0;

                        foreach (var bl in botLong)
                        {
                            double blBot = bl.ElevationZ - bl.Item.DiameterMm / 2.0;
                            bl.Item.Layer = (blBot < zBarrierBot + 10.0) ? "B1" : "B3";
                        }
                        foreach (var bt in botTrans)
                        {
                            bt.Item.Layer = "B2";
                        }
                    }
                    else
                    {
                        // Thép ngang gần mặt đáy hơn -> B1 là Transverse, B2 là Longitudinal
                        double zBarrierBot = botLong.Count > 0 ? botLong.Max(x => x.ElevationZ + x.Item.DiameterMm / 2.0) : 100.0;

                        foreach (var bt in botTrans)
                        {
                            double btBot = bt.ElevationZ - bt.Item.DiameterMm / 2.0;
                            bt.Item.Layer = (btBot < zBarrierBot + 10.0) ? "B1" : "B3";
                        }
                        foreach (var bl in botLong)
                        {
                            bl.Item.Layer = "B2";
                        }
                    }
                }

                // Sắp xếp thứ tự hiển thị chuẩn: B1 -> B2 -> B3 -> Links -> T1 -> T2 -> T3
                var sortedItems = extractedItems
                    .OrderBy(x => PlankRebarConfigItem.GetLayerOrderIndex(x.Item.Layer))
                    .Select(x => x.Item)
                    .ToList();

                // Đổ dữ liệu vào _rebarItems
                _rebarItems.Clear();
                foreach (var it in sortedItems)
                {
                    AttachItemEvents(it);
                    _rebarItems.Add(it);
                }

                SyncRebarItemSpecs();

                // Cập nhật thông báo lên header
                if (TxtElementCategory != null)
                {
                    TxtElementCategory.Text = $"{TxtElementCategory.Text} | Đã nạp {existingRebars.Count} cốt thép 3D từ mô hình";
                }

                if (_isUiInitialized)
                {
                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[TryLoadFromExistingHostRebars] Exception: {ex}");
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            ResetZoomAndFit();
        }

        private void CanvasContainer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_autoFitNeeded)
            {
                ResetZoomAndFit();
            }
            else
            {
                RenderCurrentView();
            }
        }

        #region Chuyển Đổi Khung Nhìn (View Modes)

        private void ViewMode_Changed(object sender, RoutedEventArgs e)
        {
            if (_model == null || TxtViewTitle == null || TxtViewSubTitle == null) return;

            if (RbCrossSection?.IsChecked == true)
            {
                _currentViewMode = PlankViewMode.CrossSection;
                TxtViewTitle.Text = "Section 1";
                TxtViewSubTitle.Visibility = Visibility.Collapsed;
            }
            else if (RbLongitudinal?.IsChecked == true)
            {
                _currentViewMode = PlankViewMode.LongitudinalSection;
                TxtViewTitle.Text = "Section 2";
                TxtViewSubTitle.Visibility = Visibility.Collapsed;
            }
            else if (RbPlanView?.IsChecked == true)
            {
                _currentViewMode = PlankViewMode.PlanView;
                TxtViewTitle.Text = "Plan View";
                TxtViewSubTitle.Visibility = Visibility.Collapsed;
            }

            if (PlanLayerFilterPanel != null)
            {
                PlanLayerFilterPanel.Visibility = _currentViewMode == PlankViewMode.PlanView
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            ResetZoomAndFit();
        }

        private void PlanLayerFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (IsLoaded)
            {
                RenderCurrentView();
            }
        }

        private bool IsPlanLayerVisible(string layer)
        {
            if (string.IsNullOrEmpty(layer)) return true;
            if (layer.Equals("B1", StringComparison.OrdinalIgnoreCase)) return ChkPlanShowB1?.IsChecked != false;
            if (layer.Equals("B2", StringComparison.OrdinalIgnoreCase)) return ChkPlanShowB2?.IsChecked != false;
            if (layer.Equals("T1", StringComparison.OrdinalIgnoreCase)) return ChkPlanShowT1?.IsChecked != false;
            if (layer.Equals("T2", StringComparison.OrdinalIgnoreCase)) return ChkPlanShowT2?.IsChecked != false;
            if (layer.Equals("Links", StringComparison.OrdinalIgnoreCase)) return ChkPlanShowLinks?.IsChecked != false;
            return true;
        }

        #endregion


        #region Vẽ Đồ Họa 2D Trên Canvas (Rendering Engine)

        private List<PlankPoint2D> GetCurrentPolygon(out double widthMm, out double heightMm)
        {
            switch (_currentViewMode)
            {
                case PlankViewMode.CrossSection:
                    widthMm = _model.WidthMm;
                    heightMm = _model.HeightMm;
                    return _model.CrossSectionPolygon;

                case PlankViewMode.LongitudinalSection:
                    widthMm = _model.LengthMm;
                    heightMm = _model.HeightMm;
                    return _model.LongitudinalPolygon;

                case PlankViewMode.PlanView:
                default:
                    widthMm = _model.LengthMm;
                    heightMm = _model.WidthMm;
                    return _model.PlanPolygon;
            }
        }

        private void ResetZoomAndFit()
        {
            if (CanvasContainer.ActualWidth < 10 || CanvasContainer.ActualHeight < 10) return;

            GetCurrentPolygon(out double polyW, out double polyH);

            double marginX = 220;
            double marginY = 180;

            double availW = Math.Max(50, CanvasContainer.ActualWidth - marginX);
            double availH = Math.Max(50, CanvasContainer.ActualHeight - marginY);

            double scaleX = availW / Math.Max(100, polyW);
            double scaleY = availH / Math.Max(100, polyH);

            _zoom = Math.Min(scaleX, scaleY);
            if (_zoom < 0.01) _zoom = 0.01;

            _panOffset = new Point(CanvasContainer.ActualWidth / 2.0, CanvasContainer.ActualHeight / 2.0);
            _autoFitNeeded = false;

            RenderCurrentView();
        }

        private void RenderCurrentView()
        {
            if (!_isUiInitialized || DrawingCanvas == null) return;

            DrawingCanvas.Children.Clear();

            var polygon = GetCurrentPolygon(out double dimW, out double dimH);
            if (polygon == null || polygon.Count < 3) return;

            // 1. Không vẽ lưới nền (user yêu cầu ẩn grid line)

            // 2. Chuyển đổi tọa độ mm -> Canvas WPF Pixels
            double yCenterOffset = (_currentViewMode == PlankViewMode.PlanView) ? 0.0 : dimH / 2.0;
            Point ToCanvas(PlankPoint2D pt)
            {
                double cx = _panOffset.X + pt.X * _zoom;
                double cy = _panOffset.Y - (pt.Y - yCenterOffset) * _zoom;
                return new Point(cx, cy);
            }

            Point ToCanvasXY(double xMm, double yMm)
            {
                double cx = _panOffset.X + xMm * _zoom;
                double cy = _panOffset.Y - (yMm - yCenterOffset) * _zoom;
                return new Point(cx, cy);
            }

            // 3. Vẽ hình bao bê tông (Concrete Section Polygon)
            var pathGeom = new PathGeometry();
            var figure = new PathFigure
            {
                StartPoint = ToCanvas(polygon[0]),
                IsClosed = true,
                IsFilled = true
            };

            var lineSegs = new PolyLineSegment();
            for (int i = 1; i < polygon.Count; i++)
            {
                lineSegs.Points.Add(ToCanvas(polygon[i]));
            }
            figure.Segments.Add(lineSegs);
            pathGeom.Figures.Add(figure);

            var concretePath = new Path
            {
                Data = pathGeom,
                Fill = new SolidColorBrush(Color.FromRgb(240, 242, 245)),
                Stroke = new SolidColorBrush(Color.FromRgb(36, 41, 46)),
                StrokeThickness = 1.6
            };
            DrawingCanvas.Children.Add(concretePath);

            // 3b. Vẽ vùng mặt trên cao nhất (khi bị giật cấp) & các đường gờ vát cạnh nội bộ trên Mặt Bằng
            if (_currentViewMode == PlankViewMode.PlanView && _model.HasSteppedTop && _model.TopHighPlanPolygon?.Count >= 3)
            {
                var topGeom = new PathGeometry();
                var topFig = new PathFigure
                {
                    StartPoint = ToCanvas(_model.TopHighPlanPolygon[0]),
                    IsClosed = true,
                    IsFilled = true
                };
                var topSegs = new PolyLineSegment();
                for (int i = 1; i < _model.TopHighPlanPolygon.Count; i++)
                {
                    topSegs.Points.Add(ToCanvas(_model.TopHighPlanPolygon[i]));
                }
                topFig.Segments.Add(topSegs);
                topGeom.Figures.Add(topFig);

                var topPath = new Path
                {
                    Data = topGeom,
                    Fill = new SolidColorBrush(Color.FromArgb(32, 37, 99, 235)),
                    Stroke = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    StrokeThickness = 1.4,
                    StrokeDashArray = new DoubleCollection { 5, 3 }
                };
                DrawingCanvas.Children.Add(topPath);
            }

            if (_currentViewMode == PlankViewMode.PlanView && _model.PlanInternalLines?.Count > 0)
            {
                var creaseBrush = new SolidColorBrush(Color.FromRgb(80, 95, 121));
                creaseBrush.Freeze();

                foreach (var line in _model.PlanInternalLines)
                {
                    var p0 = ToCanvas(line.Start);
                    var p1 = ToCanvas(line.End);
                    var wpfLine = new Line
                    {
                        X1 = p0.X, Y1 = p0.Y,
                        X2 = p1.X, Y2 = p1.Y,
                        Stroke = creaseBrush,
                        StrokeThickness = 1.2
                    };
                    DrawingCanvas.Children.Add(wpfLine);
                }
            }

            // 4. VẼ MINH HỌA CỐT THÉP (REBAR VISUALIZATION & HIGHLIGHTING)
            RenderRebarElements(ToCanvasXY, polygon, dimW, dimH);

            // 5. Đường tim đối xứng (Centerlines)
            DrawCenterLines(dimW, dimH);

            // 6. Đường kích thước kỹ thuật tổng thể (Dimension Lines)
            DrawDimensions(polygon, dimW, dimH);
        }

        private void RenderRebarElements(Func<double, double, Point> toCanvas, List<PlankPoint2D> polygon, double dimW, double dimH)
        {
            var selectedItem = DgRebarItems?.SelectedItem as PlankRebarConfigItem;
            double coverBot = _coverBottom > 0 ? _coverBottom : 50.0;
            double coverTop = _coverTop > 0 ? _coverTop : 50.0;

            // Tính toán cao độ động cho tất cả các lớp thép theo Dynamic Stacking Engine
            var layerElevations = PlankRebarElevationHelper.ComputeLayerElevations(_rebarItems, _model.HeightMm, coverBot, coverTop);

            double GetElevationZ(string layer, double diam)
            {
                if (layerElevations.TryGetValue(layer, out var info))
                {
                    if (layer.StartsWith("B", StringComparison.OrdinalIgnoreCase))
                    {
                        return info.BottomZ + diam / 2.0;
                    }
                    if (layer == "T1")
                    {
                        return info.TopZ - diam / 2.0;
                    }
                    return info.CenterZ;
                }
                return coverBot + diam / 2.0;
            }

            double GetTopCoverOffset(string layer, double diam)
            {
                if (layerElevations.TryGetValue(layer, out var info))
                {
                    if (layer == "T1")
                    {
                        return (_model.HeightMm - info.TopZ) + diam / 2.0;
                    }
                    return info.CoverOffset;
                }
                return coverTop + diam / 2.0;
            }

            foreach (var item in _rebarItems)
            {
                bool isSelected = (item == selectedItem);
                double diam = Math.Max(8.0, item.DiameterMm);
                double elevZ = GetElevationZ(item.Layer, diam);

                Brush barBrush = isSelected 
                    ? new SolidColorBrush(Color.FromRgb(255, 86, 48)) // Vivid Orange/Red
                    : (item.Layer == "Links" 
                        ? new SolidColorBrush(Color.FromRgb(0, 135, 90))  // Green
                        : (item.Layer.StartsWith("T") 
                            ? new SolidColorBrush(Color.FromRgb(101, 84, 192)) // Purple
                            : new SolidColorBrush(Color.FromRgb(0, 82, 204)))); // Blue
                barBrush.Freeze();

                if (_currentViewMode == PlankViewMode.CrossSection)
                {
                    // ===== TRƯỜNG HỢP: MẶT CẮT NGANG (W × H) =====
                    if (item.Direction == "Longitudinal")
                    {
                        if (item.Layer == "Links")
                        {
                            // Khung đai ở Mặt cắt dọc -> Trên mặt cắt ngang rải qua bề rộng W
                            DrawDistributedStirrups(toCanvas, item, _model.WidthMm, elevZ, isSelected, barBrush);
                        }
                        else
                        {
                            // Thanh chạy dọc: Hiển thị dạng CÁC CHẤM TRÒN rải theo bề rộng thực tế của mặt cắt
                            double polyLeftX = (polygon != null && polygon.Count >= 3) ? polygon.Min(p => p.X) : -_model.WidthMm / 2.0;
                            double polyRightX = (polygon != null && polygon.Count >= 3) ? polygon.Max(p => p.X) : _model.WidthMm / 2.0;

                            // Mốc đo lùi đầu/cuối rải: lớp T đo từ góc giao mặt trên - mặt vát (không vát thì mặt đứng),
                            // các lớp khác đo từ mép ngoài bê tông như cũ.
                            bool isTopLayerDots = item.Layer.StartsWith("T");
                            double refLeftX = polyLeftX, refRightX = polyRightX;
                            bool refLeftChamfer = false, refRightChamfer = false;
                            if (isTopLayerDots)
                            {
                                (refLeftX, refRightX, refLeftChamfer, refRightChamfer) = GetTopLayerReferenceEdges(polygon);
                            }
                            double polySpanW = Math.Max(50.0, refRightX - refLeftX);
                            var (effStartW, effEndW) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, polySpanW);
                            double minBarX = refLeftX + effStartW;
                            double maxBarX = refRightX - effEndW;
                            // Gốc toạ độ cho Single / Number with Spacing (lớp T theo mốc mới, lớp khác giữ nguyên)
                            double layoutBaseLeft = isTopLayerDots ? refLeftX : -_model.WidthMm / 2.0;
                            double layoutSpan = isTopLayerDots ? Math.Max(0.0, refRightX - refLeftX) : _model.WidthMm;
                            double topClearance = isTopLayerDots ? GetTopLayerChamferClearance(item) : 0.0;

                            double rangeWidth = Math.Max(0.0, maxBarX - minBarX);
                            var xPositions = new List<double>();
                            if (item.LayoutRule == "Single")
                            {
                                double singlePos;
                                if (item.StartOffsetMm > 0 && item.EndOffsetMm > 0 && Math.Abs((item.StartOffsetMm + item.EndOffsetMm) - layoutSpan) < 1.0)
                                {
                                    singlePos = layoutBaseLeft + item.StartOffsetMm;
                                }
                                else if (item.StartOffsetMm > 0)
                                {
                                    singlePos = layoutBaseLeft + item.StartOffsetMm;
                                    item.EndOffsetMm = Math.Max(0.0, layoutSpan - item.StartOffsetMm);
                                }
                                else if (item.EndOffsetMm > 0)
                                {
                                    singlePos = layoutBaseLeft + layoutSpan - item.EndOffsetMm;
                                    item.StartOffsetMm = Math.Max(0.0, layoutSpan - item.EndOffsetMm);
                                }
                                else
                                {
                                    singlePos = layoutBaseLeft + layoutSpan / 2.0;
                                    item.StartOffsetMm = layoutSpan / 2.0;
                                    item.EndOffsetMm = layoutSpan / 2.0;
                                }
                                xPositions.Add(singlePos);
                                item.Quantity = 1;
                                item.RangeLengthMm = layoutSpan;
                            }
                            else if (item.LayoutRule == "Number with Spacing")
                            {
                                int n = Math.Max(1, item.Quantity);
                                double step = Math.Max(20.0, item.SpacingMm);
                                double concLeft = layoutBaseLeft;
                                double startX = concLeft + item.StartOffsetMm;
                                for (int i = 0; i < n; i++)
                                {
                                    xPositions.Add(startX + i * step);
                                }
                                double totalSpan = (n - 1) * step;
                                item.RangeLengthMm = totalSpan;
                                item.EndOffsetMm = Math.Max(0.0, layoutSpan - (item.StartOffsetMm + totalSpan));
                                // Không ghi đè item.Quantity để giữ nguyên số thanh người dùng nhập
                            }
                            else if (rangeWidth > 1.0)
                            {
                                if (item.LayoutRule == "Fixed Number")
                                {
                                    int qty = Math.Max(2, item.Quantity);
                                    double step = rangeWidth / (qty - 1);
                                    for (int i = 0; i < qty; i++) xPositions.Add(minBarX + i * step);
                                    item.RangeLengthMm = rangeWidth;
                                }
                                else // Maximum Spacing
                                {
                                    double sp = Math.Max(50.0, item.SpacingMm);
                                    int numSpaces = Math.Max(1, (int)Math.Ceiling(rangeWidth / sp));
                                    double step = rangeWidth / numSpaces;
                                    for (int i = 0; i <= numSpaces; i++) xPositions.Add(minBarX + i * step);
                                    item.Quantity = xPositions.Count;
                                    item.RangeLengthMm = rangeWidth;
                                }
                            }
                            else
                            {
                                xPositions.Add((minBarX + maxBarX) / 2.0);
                                item.Quantity = 1;
                                item.RangeLengthMm = rangeWidth;
                            }

                            double r = Math.Max(2.5, (diam / 2.0) * _zoom);
                            foreach (double xMm in xPositions)
                            {
                                double currentElevZ = elevZ;
                                if (item.Layer.StartsWith("T"))
                                {
                                    double coverOffset = GetTopCoverOffset(item.Layer, diam);
                                    currentElevZ = GetEffectiveTopElevationAt(polygon, xMm) - coverOffset;
                                }
                                var pt = toCanvas(xMm, currentElevZ);

                                bool isFirstPicked = _isPickStirrupBarsMode && _pickedFirstBar.HasValue &&
                                    Math.Abs(_pickedFirstBar.Value.xMm - xMm) < 0.5 &&
                                    Math.Abs(_pickedFirstBar.Value.zMm - currentElevZ) < 0.5;

                                if (isFirstPicked)
                                {
                                    var pickRing = new Ellipse
                                    {
                                        Width = r * 2 + 10, Height = r * 2 + 10,
                                        Stroke = Brushes.OrangeRed,
                                        StrokeThickness = 2.5,
                                        Fill = new SolidColorBrush(Color.FromArgb(60, 255, 86, 48))
                                    };
                                    Canvas.SetLeft(pickRing, pt.X - (r + 5));
                                    Canvas.SetTop(pickRing, pt.Y - (r + 5));
                                    DrawingCanvas.Children.Add(pickRing);
                                }

                                var circle = new Ellipse
                                {
                                    Width = r * 2, Height = r * 2,
                                    Fill = isFirstPicked ? Brushes.OrangeRed : barBrush,
                                    Stroke = isSelected ? Brushes.Yellow : Brushes.White,
                                    StrokeThickness = isSelected ? 1.5 : 0.8,
                                    Cursor = _isPickStirrupBarsMode ? Cursors.Cross : Cursors.Hand,
                                    ToolTip = $"{item.Layer} - {item.RebarTypeName} ({item.Direction})"
                                };
                                double capX = xMm;
                                double capZ = currentElevZ;
                                double capD = diam;
                                circle.MouseDown += (s, e) =>
                                {
                                    if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                                    e.Handled = true;
                                    OnRebarDotClicked(capX, capZ, capD, item);
                                };
                                Canvas.SetLeft(circle, pt.X - r);
                                Canvas.SetTop(circle, pt.Y - r);
                                DrawingCanvas.Children.Add(circle);
                            }

                            // Nếu đang chọn: Vẽ đường kích thước Dải Rải (Distribution Range) & Dim tương tác lùi đầu/cuối rải
                            if (isSelected && xPositions.Count >= 1)
                            {
                                double concLeftX = refLeftX;
                                double concRightX = refRightX;
                                double firstX = xPositions.First();
                                double lastX = xPositions.Last();
                                double dimYOffset = item.Layer.StartsWith("T") ? -35.0 : 35.0;
                                string? warnStartText = (refLeftChamfer && firstX - refLeftX < topClearance - 0.5)
                                    ? $"Thanh đầu cách góc vát {firstX - refLeftX:F0}mm < {topClearance:F0}mm: có thể chạm đoạn uốn của thanh ngang lớp trên / lấn vào vùng vát."
                                    : null;
                                string? warnEndText = (refRightChamfer && refRightX - lastX < topClearance - 0.5)
                                    ? $"Thanh cuối cách góc vát {refRightX - lastX:F0}mm < {topClearance:F0}mm: có thể chạm đoạn uốn của thanh ngang lớp trên / lấn vào vùng vát."
                                    : null;

                                if (item.LayoutRule == "Single")
                                {
                                    // Dim lùi đầu rải cho thanh Single (Enter đổi StartOffset, EndOffset tự nhảy theo)
                                    DrawInteractiveDimension(
                                        toCanvas(concLeftX, elevZ), toCanvas(firstX, elevZ),
                                        item.StartOffsetMm, false,
                                        val => { item.StartOffsetMm = Math.Max(0.0, val); item.EndOffsetMm = Math.Max(0.0, layoutSpan - val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnStartText);

                                    // Dim lùi cuối rải cho thanh Single (Enter đổi EndOffset, StartOffset tự nhảy theo)
                                    DrawInteractiveDimension(
                                        toCanvas(lastX, elevZ), toCanvas(concRightX, elevZ),
                                        item.EndOffsetMm, false,
                                        val => { item.EndOffsetMm = Math.Max(0.0, val); item.StartOffsetMm = Math.Max(0.0, layoutSpan - val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnEndText);

                                    DrawRangeIndicator(toCanvas, firstX - 50.0, firstX + 50.0, Math.Max(15.0, elevZ - 35.0),
                                        $"1 thanh {item.RebarTypeName} (Single)");
                                }
                                else if (item.LayoutRule == "Number with Spacing")
                                {
                                    int n = Math.Max(1, item.Quantity);
                                    double step = Math.Max(20.0, item.SpacingMm);
                                    double totalSpan = (n - 1) * step;

                                    // Dim tương tác lùi đầu rải (người dùng tự chỉnh lùi đầu, lùi cuối tự tính)
                                    DrawInteractiveDimension(
                                        toCanvas(concLeftX, elevZ), toCanvas(firstX, elevZ),
                                        item.StartOffsetMm, false,
                                        val => {
                                            item.StartOffsetMm = Math.Max(0.0, val);
                                            item.EndOffsetMm = Math.Max(0.0, layoutSpan - (item.StartOffsetMm + totalSpan));
                                            RenderCurrentView();
                                            DgRebarItems?.Items?.Refresh();
                                        },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnStartText);

                                    // Dim tương tác lùi cuối rải (người dùng tự chỉnh lùi cuối, lùi đầu tự tính)
                                    DrawInteractiveDimension(
                                        toCanvas(lastX, elevZ), toCanvas(concRightX, elevZ),
                                        item.EndOffsetMm, false,
                                        val => {
                                            item.EndOffsetMm = Math.Max(0.0, val);
                                            item.StartOffsetMm = Math.Max(0.0, layoutSpan - (item.EndOffsetMm + totalSpan));
                                            RenderCurrentView();
                                            DgRebarItems?.Items?.Refresh();
                                        },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnEndText);

                                    DrawRangeIndicator(toCanvas, firstX, lastX, Math.Max(15.0, elevZ - 35.0), 
                                        $"{xPositions.Count} thanh {item.RebarTypeName} (Khoảng rải: {item.RangeLengthMm:F0}mm)");
                                }
                                else if (xPositions.Count >= 2)
                                {
                                    // Dim tương tác lùi đầu rải (từ mép bê tông concLeftX tới tim thanh thép đầu tiên firstX)
                                    DrawInteractiveDimension(
                                        toCanvas(concLeftX, elevZ), toCanvas(firstX, elevZ),
                                        item.StartOffsetMm, false,
                                        val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnStartText);

                                    // Dim tương tác lùi cuối rải (từ tim thanh thép cuối cùng lastX tới mép bê tông concRightX)
                                    DrawInteractiveDimension(
                                        toCanvas(lastX, elevZ), toCanvas(concRightX, elevZ),
                                        item.EndOffsetMm, false,
                                        val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnEndText);

                                    DrawRangeIndicator(toCanvas, minBarX, maxBarX, Math.Max(15.0, elevZ - 35.0), 
                                        $"{xPositions.Count} thanh {item.RebarTypeName} (Khoảng rải: {rangeWidth:F0}mm)");
                                }
                            }
                        }
                    }
                    else // Transverse (Thanh chạy ngang hoặc Đai)
                    {
                        if (item.Layer == "Links")
                        {
                            // Khung đai ở Mặt cắt ngang -> Vẽ hình dạng khung đai đầy đủ trên mặt cắt ngang!
                            DrawStirrupLinkShape(toCanvas, item, _model.WidthMm, elevZ, isSelected, barBrush);
                        }
                        else
                        {
                            // Thanh chạy ngang: tính toán số lượng rải dọc chiều dài L
                            var (effStartL, effEndL) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, _model.LengthMm);
                            item.ComputeBarOffsets(_model.LengthMm, effStartL, effEndL);

                            // Thanh chạy ngang: Vẽ thanh liên tục qua bề rộng W với uốn 2 đầu trực quan!
                            DrawContinuousBar(toCanvas, polygon, item, _model.WidthMm, elevZ, isSelected, barBrush, GetTopCoverOffset(item.Layer, diam));
                        }
                    }
                }
                else if (_currentViewMode == PlankViewMode.LongitudinalSection)
                {
                    // ===== TRƯỜNG HỢP: MẶT CẮT DỌC (L × H) =====
                    if (item.Direction == "Longitudinal")
                    {
                        if (item.Layer == "Links")
                        {
                            // Khung đai ở Mặt cắt dọc -> Vẽ hình dạng khung đai đầy đủ trên mặt cắt dọc!
                            DrawStirrupLinkShape(toCanvas, item, _model.LengthMm, elevZ, isSelected, barBrush);
                        }
                        else
                        {
                            // Thanh chạy dọc: tính toán số lượng rải qua bề rộng W
                            var (effStartW, effEndW) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, _model.WidthMm);
                            item.ComputeBarOffsets(_model.WidthMm, effStartW, effEndW);

                            // Thanh chạy dọc: Vẽ thanh liên tục dọc theo chiều dài L với uốn 2 đầu trực quan!
                            DrawContinuousBar(toCanvas, polygon, item, _model.LengthMm, elevZ, isSelected, barBrush, GetTopCoverOffset(item.Layer, diam));
                        }
                    }
                    else // Transverse
                    {
                        double secLeftL = (polygon != null && polygon.Count >= 3) ? polygon.Min(p => p.X) : -_model.LengthMm / 2.0;
                        double secRightL = (polygon != null && polygon.Count >= 3) ? polygon.Max(p => p.X) : _model.LengthMm / 2.0;
                        double secSpanL = Math.Max(50.0, secRightL - secLeftL);

                        if (item.Layer == "Links")
                        {
                            // Khung đai ở Mặt cắt ngang -> Trên mặt cắt dọc rải dọc theo chiều dài thực tế của mặt cắt!
                            DrawDistributedStirrups(toCanvas, item, secSpanL, elevZ, isSelected, barBrush);
                        }
                        else
                        {
                            // Thanh chạy ngang: Hiển thị dạng CÁC CHẤM TRÒN rải theo chiều dài thực tế của mặt cắt
                            double effLeftBound = secLeftL;
                            double effRightBound = secRightL;
                            bool isTopLayerL = item.Layer.StartsWith("T");
                            bool refLeftChamferL = false, refRightChamferL = false;

                            if (isTopLayerL && polygon != null && polygon.Count >= 3)
                            {
                                // Mốc đo lớp T theo chiều dài: góc giao mặt trên - mặt vát mũi (không vát thì mặt đứng)
                                var (refL, refR, chL, chR) = GetTopLayerReferenceEdges(polygon, _model.LengthMm / 2.0);
                                effLeftBound = refL; effRightBound = refR;
                                refLeftChamferL = chL; refRightChamferL = chR;

                                GetSteppedTopBounds(polygon, out double? leftStepX, out double? rightStepX);
                                if (leftStepX.HasValue && leftStepX.Value > effLeftBound) { effLeftBound = leftStepX.Value; refLeftChamferL = false; }
                                if (rightStepX.HasValue && rightStepX.Value < effRightBound) { effRightBound = rightStepX.Value; refRightChamferL = false; }
                            }
                            double topClearanceL = isTopLayerL ? GetTopLayerChamferClearance(item) : 0.0;

                            double effSpanL = Math.Max(50.0, effRightBound - effLeftBound);
                            var (effStartL, effEndL) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, effSpanL);
                            var lOffsets = item.ComputeBarOffsets(effSpanL, effStartL, effEndL);
                            double r = Math.Max(2.5, (diam / 2.0) * _zoom);

                            foreach (double lOff in lOffsets)
                            {
                                double xMm = effLeftBound + lOff;
                                double currentElevZ = elevZ;
                                if (item.Layer.StartsWith("T"))
                                {
                                    double coverOffset = GetTopCoverOffset(item.Layer, diam);
                                    currentElevZ = GetEffectiveTopElevationAt(polygon, xMm) - coverOffset;
                                }
                                var pt = toCanvas(xMm, currentElevZ);

                                bool isFirstPicked = _isPickStirrupBarsMode && _pickedFirstBar.HasValue &&
                                    Math.Abs(_pickedFirstBar.Value.xMm - xMm) < 0.5 &&
                                    Math.Abs(_pickedFirstBar.Value.zMm - currentElevZ) < 0.5;

                                if (isFirstPicked)
                                {
                                    var pickRing = new Ellipse
                                    {
                                        Width = r * 2 + 10, Height = r * 2 + 10,
                                        Stroke = Brushes.OrangeRed,
                                        StrokeThickness = 2.5,
                                        Fill = new SolidColorBrush(Color.FromArgb(60, 255, 86, 48))
                                    };
                                    Canvas.SetLeft(pickRing, pt.X - (r + 5));
                                    Canvas.SetTop(pickRing, pt.Y - (r + 5));
                                    DrawingCanvas.Children.Add(pickRing);
                                }

                                var circle = new Ellipse
                                {
                                    Width = r * 2, Height = r * 2,
                                    Fill = isFirstPicked ? Brushes.OrangeRed : barBrush,
                                    Stroke = isSelected ? Brushes.Yellow : Brushes.White,
                                    StrokeThickness = isSelected ? 1.5 : 0.8,
                                    Cursor = _isPickStirrupBarsMode ? Cursors.Cross : Cursors.Hand,
                                    ToolTip = $"{item.Layer} - {item.RebarTypeName} ({item.Direction})"
                                };
                                double capX = xMm;
                                double capZ = currentElevZ;
                                double capD = diam;
                                circle.MouseDown += (s, e) =>
                                {
                                    if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                                    e.Handled = true;
                                    OnRebarDotClicked(capX, capZ, capD, item);
                                };
                                Canvas.SetLeft(circle, pt.X - r);
                                Canvas.SetTop(circle, pt.Y - r);
                                DrawingCanvas.Children.Add(circle);
                            }

                            if (isSelected && lOffsets.Count >= 1)
                            {
                                double concLeftL = isTopLayerL ? effLeftBound : secLeftL;
                                double concRightL = isTopLayerL ? effRightBound : secRightL;
                                double firstX = effLeftBound + lOffsets.First();
                                double lastX = effLeftBound + lOffsets.Last();
                                double dimYOffset = item.Layer.StartsWith("T") ? -35.0 : 35.0;
                                double syncSpanL = isTopLayerL ? Math.Max(0.0, effRightBound - effLeftBound) : _model.LengthMm;
                                string? warnStartL = (refLeftChamferL && firstX - effLeftBound < topClearanceL - 0.5)
                                    ? $"Thanh đầu cách góc vát {firstX - effLeftBound:F0}mm < {topClearanceL:F0}mm: có thể chạm đoạn uốn của thanh lớp trên / lấn vào vùng vát."
                                    : null;
                                string? warnEndL = (refRightChamferL && effRightBound - lastX < topClearanceL - 0.5)
                                    ? $"Thanh cuối cách góc vát {effRightBound - lastX:F0}mm < {topClearanceL:F0}mm: có thể chạm đoạn uốn của thanh lớp trên / lấn vào vùng vát."
                                    : null;

                                if (item.LayoutRule == "Single")
                                {
                                    // Dim lùi đầu rải cho thanh Single (Enter đổi StartOffset, EndOffset tự nhảy theo)
                                    DrawInteractiveDimension(
                                        toCanvas(concLeftL, elevZ), toCanvas(firstX, elevZ),
                                        item.StartOffsetMm, false,
                                        val => { item.StartOffsetMm = Math.Max(0.0, val); item.EndOffsetMm = Math.Max(0.0, syncSpanL - val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnStartL);

                                    // Dim lùi cuối rải cho thanh Single (Enter đổi EndOffset, StartOffset tự nhảy theo)
                                    DrawInteractiveDimension(
                                        toCanvas(lastX, elevZ), toCanvas(concRightL, elevZ),
                                        item.EndOffsetMm, false,
                                        val => { item.EndOffsetMm = Math.Max(0.0, val); item.StartOffsetMm = Math.Max(0.0, syncSpanL - val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnEndL);

                                    DrawRangeIndicator(toCanvas, firstX - 50.0, firstX + 50.0, Math.Max(15.0, elevZ - 35.0),
                                        $"1 thanh {item.RebarTypeName} (Single)");
                                }
                                else if (item.LayoutRule == "Number with Spacing")
                                {
                                    int n = Math.Max(1, item.Quantity);
                                    double step = Math.Max(20.0, item.SpacingMm);
                                    double totalSpan = (n - 1) * step;

                                    // Dim tương tác lùi đầu rải (người dùng tự chỉnh lùi đầu, lùi cuối tự tính)
                                    DrawInteractiveDimension(
                                        toCanvas(concLeftL, elevZ), toCanvas(firstX, elevZ),
                                        item.StartOffsetMm, false,
                                        val => {
                                            item.StartOffsetMm = Math.Max(0.0, val);
                                            item.EndOffsetMm = Math.Max(0.0, syncSpanL - (item.StartOffsetMm + totalSpan));
                                            RenderCurrentView();
                                            DgRebarItems?.Items?.Refresh();
                                        },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnStartL);

                                    // Dim tương tác lùi cuối rải (người dùng tự chỉnh lùi cuối, lùi đầu tự tính)
                                    DrawInteractiveDimension(
                                        toCanvas(lastX, elevZ), toCanvas(concRightL, elevZ),
                                        item.EndOffsetMm, false,
                                        val => {
                                            item.EndOffsetMm = Math.Max(0.0, val);
                                            item.StartOffsetMm = Math.Max(0.0, syncSpanL - (item.EndOffsetMm + totalSpan));
                                            RenderCurrentView();
                                            DgRebarItems?.Items?.Refresh();
                                        },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnEndL);

                                    DrawRangeIndicator(toCanvas, firstX, lastX, Math.Max(15.0, elevZ - 35.0),
                                        $"{item.Quantity} thanh {item.RebarTypeName} (Khoảng rải: {item.RangeLengthMm:F0}mm)");
                                }
                                else if (lOffsets.Count >= 2)
                                {
                                    // Dim tương tác lùi đầu rải (từ mép bê tông concLeftL tới tim thanh thép đầu tiên firstX)
                                    DrawInteractiveDimension(
                                        toCanvas(concLeftL, elevZ), toCanvas(firstX, elevZ),
                                        item.StartOffsetMm, false,
                                        val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnStartL);

                                    // Dim tương tác lùi cuối rải (từ tim thanh thép cuối cùng lastX tới mép bê tông concRightL)
                                    DrawInteractiveDimension(
                                        toCanvas(lastX, elevZ), toCanvas(concRightL, elevZ),
                                        item.EndOffsetMm, false,
                                        val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                                        leaderOffset: dimYOffset, isVertical: false, warningText: warnEndL);

                                    DrawRangeIndicator(toCanvas, firstX, lastX, Math.Max(15.0, elevZ - 35.0),
                                        $"{item.Quantity} thanh {item.RebarTypeName} (Khoảng rải: {item.RangeLengthMm:F0}mm)");
                                }
                            }
                        }
                    }
                }
                else // PlanView
                {
                    if (!IsPlanLayerVisible(item.Layer)) continue;
                    // ===== TRƯỜNG HỢP: MẶT BẰNG (HIỂN THỊ CÂY ĐẠI DIỆN GIỮA DẢI RẢI + VẠCH RẢI THỰC TẾ + CHỌN CẠNH BÊ TÔNG) =====
                    DrawPlanViewLayer(toCanvas, item, barBrush, isSelected);
                }
            }

            if (_currentViewMode == PlankViewMode.PlanView)
            {
                var visibleSelected = (selectedItem != null && IsPlanLayerVisible(selectedItem.Layer)) ? selectedItem : null;
                DrawPlanInteractiveEdges(toCanvas, visibleSelected);
            }
        }

        private double GetTopElevationAt(List<PlankPoint2D> polygon, double xMm)
        {
            if (polygon == null || polygon.Count < 3) return _model.HeightMm;

            double minPolyX = polygon.Min(p => p.X);
            double maxPolyX = polygon.Max(p => p.X);
            double clampedX = Math.Max(minPolyX, Math.Min(maxPolyX, xMm));

            double maxY = double.MinValue;
            int n = polygon.Count;
            for (int i = 0; i < n; i++)
            {
                var p1 = polygon[i];
                var p2 = polygon[(i + 1) % n];

                double segMinX = Math.Min(p1.X, p2.X);
                double segMaxX = Math.Max(p1.X, p2.X);

                if (clampedX >= segMinX - 0.5 && clampedX <= segMaxX + 0.5)
                {
                    if (Math.Abs(p2.X - p1.X) > 0.01)
                    {
                        double t = (clampedX - p1.X) / (p2.X - p1.X);
                        t = Math.Max(0.0, Math.Min(1.0, t));
                        double y = p1.Y + t * (p2.Y - p1.Y);
                        if (y > maxY) maxY = y;
                    }
                    else
                    {
                        double y = Math.Max(p1.Y, p2.Y);
                        if (y > maxY) maxY = y;
                    }
                }
            }

            return maxY > double.MinValue ? maxY : _model.HeightMm;
        }

        /// <summary>
        /// Mốc đo lùi đầu / lùi cuối rải cho lớp thép trên (T) trên mặt cắt ngang (toạ độ X = bề rộng):
        /// - Có mặt vát (hoặc bậc đứng) ở mặt trên: góc giao giữa mặt trên và mặt vát.
        /// - Không có: mặt đứng (mép ngoài bê tông).
        /// </summary>
        /// <summary>
        /// Như GetTopLayerReferenceEdges nhưng theo CHIỀU DÀI (plank vát mũi 2 cạnh ngắn), từ đường bao mặt cắt dọc,
        /// toạ độ lấy tâm chiều dài làm gốc (khớp hệ -L/2..L/2 của mặt bằng và code tạo thép).
        /// </summary>
        private (double LeftRef, double RightRef) GetTopLayerReferenceEdgesAlongLength()
        {
            var poly = _model.LongitudinalPolygon;
            if (poly == null || poly.Count < 3) return (-_model.LengthMm / 2.0, _model.LengthMm / 2.0);
            double center = (poly.Min(p => p.X) + poly.Max(p => p.X)) / 2.0;
            var (l, r, _, _) = GetTopLayerReferenceEdges(poly, _model.LengthMm / 2.0);
            return (l - center, r - center);
        }

        private (double LeftRef, double RightRef, bool LeftChamfer, bool RightChamfer) GetTopLayerReferenceEdges(List<PlankPoint2D>? polygon, double? fallbackHalfSpan = null)
        {
            bool hasPoly = polygon != null && polygon.Count >= 3;
            double half = fallbackHalfSpan ?? _model.WidthMm / 2.0;
            double left = hasPoly ? polygon!.Min(p => p.X) : -half;
            double right = hasPoly ? polygon!.Max(p => p.X) : half;
            bool leftCh = false, rightCh = false;
            if (!hasPoly) return (left, right, false, false);

            var contour = GetTopContourVertices(polygon!);
            for (int ci = 0; ci < contour.Count - 1; ci++)
            {
                double segDx = contour[ci + 1].X - contour[ci].X;
                double segDy = contour[ci + 1].Y - contour[ci].Y;
                if ((segDx > 10.0 && (segDy / segDx) < -0.05) || (segDx >= -1.0 && segDy < -15.0))
                {
                    if (contour[ci].X < right - 1.0) { right = contour[ci].X; rightCh = true; }
                    break;
                }
            }
            for (int ci = 0; ci < contour.Count - 1; ci++)
            {
                double segDx = contour[ci + 1].X - contour[ci].X;
                double segDy = contour[ci + 1].Y - contour[ci].Y;
                if ((segDx > 10.0 && (segDy / segDx) > 0.05) || (segDx >= -1.0 && segDy > 15.0))
                {
                    if (contour[ci + 1].X > left + 1.0) { left = contour[ci + 1].X; leftCh = true; }
                }
            }
            if (right - left < 50.0)
            {
                // Hình học bất thường: quay về mép ngoài
                left = polygon!.Min(p => p.X);
                right = polygon!.Max(p => p.X);
                leftCh = rightCh = false;
            }
            return (left, right, leftCh, rightCh);
        }

        /// <summary>Khoảng an toàn tối thiểu từ góc vát tới tim thanh lớp trên (né đoạn uốn của thanh ngang lớp trên).</summary>
        private double GetTopLayerChamferClearance(PlankRebarConfigItem item)
        {
            var transTopItem = _rebarItems.FirstOrDefault(x => x.Layer.StartsWith("T") && x.Direction == "Transverse");
            double diamTransTop = transTopItem?.DiameterMm ?? 12.0;
            return (diamTransTop + Math.Max(8.0, item.DiameterMm)) / 2.0 + 5.0;
        }

        private List<PlankPoint2D> GetTopContourVertices(List<PlankPoint2D> polygon)
        {
            var result = new List<PlankPoint2D>();
            if (polygon == null || polygon.Count < 3)
            {
                result.Add(new PlankPoint2D(-_model.WidthMm / 2.0, _model.HeightMm));
                result.Add(new PlankPoint2D(_model.WidthMm / 2.0, _model.HeightMm));
                return result;
            }

            double minX = polygon.Min(p => p.X);
            double maxX = polygon.Max(p => p.X);
            double h = _model.HeightMm;

            // 1. Tìm tất cả các cạnh thuộc bề mặt trên hợp lệ của polygon
            // Điều kiện cạnh mặt trên:
            // - Nằm ở nửa trên cấu kiện (Y > 0.25 * h)
            // - Chiều rộng theo phương X đủ lớn (dx >= 5 mm) để loại bỏ hoàn toàn cạnh đứng
            // - Độ dốc không dốc đứng (|dy / dx| <= 1.25)
            // - Trung điểm cạnh phải nằm sát bề mặt đỉnh thực tế (chênh lệch <= 3.0 mm so với GetTopElevationAt)
            var topSegments = new List<(PlankPoint2D P1, PlankPoint2D P2)>();
            int n = polygon.Count;

            for (int i = 0; i < n; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % n];

                var pLeft = a.X <= b.X ? a : b;
                var pRight = a.X <= b.X ? b : a;

                double dx = pRight.X - pLeft.X;
                double dy = pRight.Y - pLeft.Y;

                if (dx < 5.0) continue; // Cạnh đứng hoặc gần đứng -> Bỏ qua
                if (Math.Max(pLeft.Y, pRight.Y) < 0.25 * h) continue; // Ở đáy -> Bỏ qua
                if (Math.Abs(dy / dx) > 1.25) continue; // Cạnh dốc đứng -> Bỏ qua

                double midX = (pLeft.X + pRight.X) / 2.0;
                double midY = (pLeft.Y + pRight.Y) / 2.0;
                double topElev = GetTopElevationAt(polygon, midX);

                if (Math.Abs(midY - topElev) <= 3.0)
                {
                    topSegments.Add((pLeft, pRight));
                }
            }

            // 2. Nếu không tìm thấy phân đoạn hợp lệ nào, fallback về đường ngang đỉnh
            if (topSegments.Count == 0)
            {
                result.Add(new PlankPoint2D(minX, GetTopElevationAt(polygon, minX)));
                result.Add(new PlankPoint2D(maxX, GetTopElevationAt(polygon, maxX)));
                return result;
            }

            // 3. Sắp xếp các phân đoạn theo thứ tự X tăng dần (từ trái qua phải)
            topSegments = topSegments.OrderBy(s => s.P1.X).ToList();

            // 4. Thu thập các đỉnh nối tiếp nhau
            result.Add(topSegments[0].P1);
            for (int i = 0; i < topSegments.Count; i++)
            {
                var curr = topSegments[i];
                if (result.Count > 0 && Math.Abs(curr.P1.X - result.Last().X) > 2.0)
                {
                    result.Add(curr.P1);
                }
                result.Add(curr.P2);
            }

            // 5. Khử các điểm trùng hoặc gần nhau (trong phạm vi 2mm)
            var merged = new List<PlankPoint2D>();
            foreach (var p in result)
            {
                if (merged.Count == 0 || Math.Abs(p.X - merged.Last().X) > 2.0)
                {
                    merged.Add(p);
                }
                else if (p.Y > merged.Last().Y)
                {
                    merged[merged.Count - 1] = p;
                }
            }

            // 6. Khử các điểm thẳng hàng ở giữa (Collinear simplification)
            for (int i = 1; i < merged.Count - 1; i++)
            {
                var prev = merged[i - 1];
                var curr = merged[i];
                var next = merged[i + 1];

                double dx1 = curr.X - prev.X;
                double dy1 = curr.Y - prev.Y;
                double dx2 = next.X - curr.X;
                double dy2 = next.Y - curr.Y;

                double cross = dx1 * dy2 - dy1 * dx2;
                double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);

                if (len1 > 1e-3 && len2 > 1e-3 && Math.Abs(cross) / (len1 * len2) < 0.02)
                {
                    merged.RemoveAt(i);
                    i--;
                }
            }

            // Đảm bảo tối thiểu 2 điểm
            if (merged.Count < 2)
            {
                merged.Clear();
                merged.Add(new PlankPoint2D(minX, GetTopElevationAt(polygon, minX)));
                merged.Add(new PlankPoint2D(maxX, GetTopElevationAt(polygon, maxX)));
            }

            return merged;
        }

        private List<PlankPoint2D> FlattenTopContour(List<PlankPoint2D> contour, out double minFlatY, out double flatMinX, out double flatMaxX, out bool hasFlat)
        {
            minFlatY = double.MaxValue;
            flatMinX = double.MaxValue;
            flatMaxX = double.MinValue;
            hasFlat = false;

            if (contour == null || contour.Count < 2)
                return contour ?? new List<PlankPoint2D>();

            double maxFlatY = double.MinValue;
            for (int i = 0; i < contour.Count - 1; i++)
            {
                double dx = contour[i + 1].X - contour[i].X;
                double dy = contour[i + 1].Y - contour[i].Y;
                if (dx > 1e-4 && Math.Abs(dy / dx) < 0.12)
                {
                    maxFlatY = Math.Max(maxFlatY, Math.Max(contour[i].Y, contour[i + 1].Y));
                }
            }

            if (maxFlatY <= double.MinValue + 1.0)
                return contour;

            var isFlatSeg = new bool[contour.Count - 1];
            for (int i = 0; i < contour.Count - 1; i++)
            {
                double dx = contour[i + 1].X - contour[i].X;
                double dy = contour[i + 1].Y - contour[i].Y;
                if (dx > 1e-4 && Math.Abs(dy / dx) < 0.12 &&
                    Math.Max(contour[i].Y, contour[i + 1].Y) >= maxFlatY - 25.0)
                {
                    isFlatSeg[i] = true;
                    hasFlat = true;
                    minFlatY = Math.Min(minFlatY, Math.Min(contour[i].Y, contour[i + 1].Y));
                    flatMinX = Math.Min(flatMinX, contour[i].X);
                    flatMaxX = Math.Max(flatMaxX, contour[i + 1].X);
                }
            }

            if (_model.HasSteppedTop && _model.TopHighMinZMm > 1.0)
            {
                minFlatY = _model.TopHighMinZMm;
            }

            if (!hasFlat)
                return contour;

            var flattened = new List<PlankPoint2D>(contour.Count);
            for (int i = 0; i < contour.Count; i++)
            {
                bool touchesFlat = (i > 0 && isFlatSeg[i - 1]) || (i < contour.Count - 1 && isFlatSeg[i]);
                flattened.Add(touchesFlat
                    ? new PlankPoint2D(contour[i].X, minFlatY)
                    : contour[i]);
            }
            return flattened;
        }

        private double GetEffectiveTopElevationAt(List<PlankPoint2D> polygon, double xMm)
        {
            if (_model.HasSteppedTop && _model.TopHighMinZMm > 1.0)
            {
                double topE = GetTopElevationAt(polygon, xMm);
                // Nếu điểm xMm nằm trên vùng mặt cao (hoặc mặt trên gần TopHighMinZMm), dùng đúng TopHighMinZMm
                if (topE >= _model.TopHighMinZMm - 25.0)
                    return _model.TopHighMinZMm;
                return topE;
            }
            var contour = GetTopContourVertices(polygon);
            FlattenTopContour(contour, out double minFlatY, out double flatMinX, out double flatMaxX, out bool hasFlat);
            if (hasFlat && xMm >= flatMinX - 1e-3 && xMm <= flatMaxX + 1e-3)
            {
                return minFlatY;
            }
            return GetTopElevationAt(polygon, xMm);
        }

        private double GetFlatTopReferenceY(List<PlankPoint2D> polygon)
        {
            var contour = GetTopContourVertices(polygon);
            FlattenTopContour(contour, out double minFlatY, out _, out _, out bool hasFlat);
            return hasFlat ? minFlatY : _model.HeightMm;
        }

        private void GetSteppedTopBounds(List<PlankPoint2D> polygon, out double? leftStepX, out double? rightStepX)
        {
            leftStepX = null;
            rightStepX = null;
            if (polygon == null || polygon.Count < 3) return;

            double maxTopY = polygon.Max(p => p.Y);
            double minX = polygon.Min(p => p.X);
            double maxX = polygon.Max(p => p.X);
            double midX = (minX + maxX) * 0.5;

            for (int ci = 0; ci < polygon.Count; ci++)
            {
                var pa = polygon[ci];
                var pb = polygon[(ci + 1) % polygon.Count];
                double segDx = Math.Abs(pb.X - pa.X);
                double segDy = Math.Abs(pb.Y - pa.Y);

                // Bậc giật cấp đứng ở mặt trên (không phải sườn vát nghiêng và không phải mép ngoài cùng của tấm)
                if (segDy >= 15.0 && segDx <= 25.0 &&
                    Math.Max(pa.Y, pb.Y) >= maxTopY - 12.0 &&
                    Math.Min(pa.Y, pb.Y) > 0.25 * _model.HeightMm)
                {
                    double xStep = (pa.X + pb.X) * 0.5;
                    if (xStep <= minX + 10.0 || xStep >= maxX - 10.0) continue;

                    if (xStep < midX)
                        leftStepX = leftStepX.HasValue ? Math.Max(leftStepX.Value, xStep) : xStep;
                    else
                        rightStepX = rightStepX.HasValue ? Math.Min(rightStepX.Value, xStep) : xStep;
                }
            }
        }

        private List<PlankPoint2D> ComputeTopRebarPath(
            List<PlankPoint2D> polygon, double barLeftX, double barRightX, double coverOffset)
        {
            var contour = FlattenTopContour(GetTopContourVertices(polygon), out _, out _, out _, out _);
            var path = new List<PlankPoint2D>();

            if (contour.Count < 2)
            {
                path.Add(new PlankPoint2D(barLeftX, _model.HeightMm - coverOffset));
                path.Add(new PlankPoint2D(barRightX, _model.HeightMm - coverOffset));
                return path;
            }

            int segCount = contour.Count - 1;
            var linePoints = new List<PlankPoint2D>();
            var lineDirs = new List<PlankPoint2D>();

            for (int i = 0; i < segCount; i++)
            {
                var A = contour[i];
                var B = contour[i + 1];

                double dx = B.X - A.X;
                double dy = B.Y - A.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-4) len = 1.0;

                double ux = dx / len;
                double uy = dy / len;

                // Inward downward normal
                double nx = dy / len;
                double ny = -dx / len;

                lineDirs.Add(new PlankPoint2D(ux, uy));
                linePoints.Add(new PlankPoint2D(A.X + coverOffset * nx, A.Y + coverOffset * ny));
            }

            // Giao điểm giữa các đường offset liền kề
            var corners = new List<PlankPoint2D>();
            for (int i = 0; i < segCount - 1; i++)
            {
                var P1 = linePoints[i];
                var u1 = lineDirs[i];
                var P2 = linePoints[i + 1];
                var u2 = lineDirs[i + 1];

                double det = u1.X * u2.Y - u1.Y * u2.X;
                if (Math.Abs(det) > 1e-4)
                {
                    double s = ((P2.X - P1.X) * u2.Y - (P2.Y - P1.Y) * u2.X) / det;
                    corners.Add(new PlankPoint2D(P1.X + s * u1.X, P1.Y + s * u1.Y));
                }
                else
                {
                    corners.Add(new PlankPoint2D(contour[i + 1].X, contour[i + 1].Y - coverOffset));
                }
            }

            double GetOffsetY(double x)
            {
                int segIdx = 0;
                for (int i = 0; i < corners.Count; i++)
                {
                    if (x > corners[i].X)
                    {
                        segIdx = i + 1;
                    }
                }
                if (segIdx >= segCount) segIdx = segCount - 1;

                var P = linePoints[segIdx];
                var u = lineDirs[segIdx];
                if (Math.Abs(u.X) > 1e-4)
                {
                    double t = (x - P.X) / u.X;
                    return P.Y + t * u.Y;
                }
                return P.Y;
            }

            path.Add(new PlankPoint2D(barLeftX, GetOffsetY(barLeftX)));

            foreach (var corner in corners)
            {
                if (corner.X > barLeftX + 2.0 && corner.X < barRightX - 2.0)
                {
                    path.Add(corner);
                }
            }

            path.Add(new PlankPoint2D(barRightX, GetOffsetY(barRightX)));

            return path;
        }

        private static Geometry CreateFilletedGeometry(IList<Point> pts, double radius)
        {
            var pathGeom = new PathGeometry();
            if (pts == null || pts.Count == 0) return pathGeom;
            if (pts.Count <= 2 || radius <= 1.0)
            {
                var fig = new PathFigure { StartPoint = pts[0], IsClosed = false };
                for (int i = 1; i < pts.Count; i++)
                    fig.Segments.Add(new LineSegment(pts[i], true));
                pathGeom.Figures.Add(fig);
                return pathGeom;
            }

            var figure = new PathFigure { StartPoint = pts[0], IsClosed = false };

            for (int i = 1; i < pts.Count - 1; i++)
            {
                Point pPrev = pts[i - 1];
                Point pCurr = pts[i];
                Point pNext = pts[i + 1];

                Vector v1 = pPrev - pCurr;
                Vector v2 = pNext - pCurr;
                double len1 = v1.Length;
                double len2 = v2.Length;

                if (len1 < 1.0 || len2 < 1.0)
                {
                    figure.Segments.Add(new LineSegment(pCurr, true));
                    continue;
                }

                v1.Normalize();
                v2.Normalize();

                double dot = v1.X * v2.X + v1.Y * v2.Y;
                dot = Math.Max(-1.0, Math.Min(1.0, dot));
                double angle = Math.Acos(dot); // radian

                if (angle < 0.1 || Math.PI - angle < 0.1)
                {
                    figure.Segments.Add(new LineSegment(pCurr, true));
                    continue;
                }

                double tangentDist = radius / Math.Tan(angle / 2.0);
                double maxDist = Math.Min(len1 * 0.48, len2 * 0.48);
                tangentDist = Math.Min(tangentDist, maxDist);

                Point startFillet = pCurr + v1 * tangentDist;
                Point endFillet = pCurr + v2 * tangentDist;

                figure.Segments.Add(new LineSegment(startFillet, true));

                double cross = v1.X * v2.Y - v1.Y * v2.X;
                SweepDirection sweep = cross < 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise;

                figure.Segments.Add(new ArcSegment(endFillet, new Size(radius, radius), 0, false, sweep, true));
            }

            figure.Segments.Add(new LineSegment(pts[pts.Count - 1], true));
            pathGeom.Figures.Add(figure);
            return pathGeom;
        }

        private void DrawContinuousBar(Func<double, double, Point> toCanvas, List<PlankPoint2D> polygon,
            PlankRebarConfigItem item, double spanMm, double elevZ, bool isSelected, Brush brush, double coverOffset = 0.0)
        {
            double concLeftX = (polygon != null && polygon.Count >= 3) ? polygon.Min(p => p.X) : -spanMm / 2.0;
            double concRightX = (polygon != null && polygon.Count >= 3) ? polygon.Max(p => p.X) : spanMm / 2.0;
            double diam = item.DiameterMm > 0 ? item.DiameterMm : 16.0;

            bool hasHookLeft = item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "Hook 90° Down" || item.HookTypeLeft == "U-Hook";
            bool hasHookRight = item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "Hook 90° Down" || item.HookTypeRight == "U-Hook";

            // Bù bán kính thân thép cho móc đứng để khoảng cách từ mép bê tông đến mép ngoài của móc đạt chuẩn xác đúng cover (hoặc độ thò phủ bì)
            double effEndOffsetLeft = hasHookLeft ? item.EndOffsetLeftMm - diam / 2.0 : item.EndOffsetLeftMm;
            double effEndOffsetRight = hasHookRight ? item.EndOffsetRightMm - diam / 2.0 : item.EndOffsetRightMm;

            double barLeftX = concLeftX - effEndOffsetLeft;
            double barRightX = concRightX + effEndOffsetRight;

            double hookLenLeft = item.HookLengthLeftMm > 0 ? item.HookLengthLeftMm : 180.0;
            double effHookLenLeft = (item.HookTypeLeft == "Hook 90° Up" || item.HookTypeLeft == "Hook 90° Down") ? Math.Max(20.0, hookLenLeft - diam / 2.0) : hookLenLeft;
            double hookHeightLeft = item.HookHeightLeftMm > 0 ? item.HookHeightLeftMm : (item.HookTypeLeft == "Z-Crank" ? 90.0 : 120.0);

            double hookLenRight = item.HookLengthRightMm > 0 ? item.HookLengthRightMm : 180.0;
            double effHookLenRight = (item.HookTypeRight == "Hook 90° Up" || item.HookTypeRight == "Hook 90° Down") ? Math.Max(20.0, hookLenRight - diam / 2.0) : hookLenRight;
            double hookHeightRight = item.HookHeightRightMm > 0 ? item.HookHeightRightMm : (item.HookTypeRight == "Z-Crank" ? 90.0 : 120.0);

            bool isTopLayer = item.Layer.StartsWith("T");
            List<PlankPoint2D> barBody;
            if (isTopLayer)
            {
                double effCoverOffset = coverOffset > 0.0 ? coverOffset : Math.Max(20.0, _model.HeightMm - elevZ);
                double clippedLeft = barLeftX;
                double clippedRight = barRightX;
                if (polygon != null && polygon.Count >= 3)
                {
                    GetSteppedTopBounds(polygon, out double? leftStepX, out double? rightStepX);
                    if (leftStepX.HasValue)
                        clippedLeft = Math.Max(barLeftX, leftStepX.Value + _coverSide);
                    if (rightStepX.HasValue)
                        clippedRight = Math.Min(barRightX, rightStepX.Value - _coverSide);
                    if (clippedRight <= clippedLeft + 20.0)
                    {
                        clippedLeft = barLeftX;
                        clippedRight = barRightX;
                    }
                }
                barBody = ComputeTopRebarPath(polygon, clippedLeft, clippedRight, effCoverOffset);
            }
            else
            {
                barBody = new List<PlankPoint2D>
                {
                    new PlankPoint2D(barLeftX, elevZ),
                    new PlankPoint2D(barRightX, elevZ)
                };
            }

            double xL = barBody.First().X;
            double yL = barBody.First().Y;
            double xR = barBody.Last().X;
            double yR = barBody.Last().Y;

            var points = new List<Point>();

            // Hướng uốn đứng của U-Hook / Z-Crank: nếu lớp top thì quặp xuống (-), nếu lớp bottom thì ngửa lên (+)
            double vSign = isTopLayer ? -1.0 : 1.0;

            // 1. Dựng các điểm từ đầu trái
            Point leftTipCanvas;
            switch (item.HookTypeLeft)
            {
                case "Hook 90° Up":
                    leftTipCanvas = toCanvas(xL, yL + effHookLenLeft);
                    points.Add(leftTipCanvas);
                    points.Add(toCanvas(xL, yL));
                    break;
                case "Hook 90° Down":
                    leftTipCanvas = toCanvas(xL, yL - effHookLenLeft);
                    points.Add(leftTipCanvas);
                    points.Add(toCanvas(xL, yL));
                    break;
                case "U-Hook":
                    leftTipCanvas = toCanvas(xL + hookLenLeft, yL + vSign * hookHeightLeft);
                    points.Add(leftTipCanvas);
                    points.Add(toCanvas(xL, yL + vSign * hookHeightLeft));
                    points.Add(toCanvas(xL, yL));
                    break;
                case "Z-Crank":
                    leftTipCanvas = toCanvas(xL - hookLenLeft, yL + vSign * hookHeightLeft);
                    points.Add(leftTipCanvas);
                    points.Add(toCanvas(xL, yL + vSign * hookHeightLeft));
                    points.Add(toCanvas(xL, yL));
                    break;
                default: // None
                    leftTipCanvas = toCanvas(xL, yL);
                    points.Add(leftTipCanvas);
                    break;
            }

            // Thêm các điểm uốn thân giữa của thanh thép (nếu có các góc vát dốc)
            for (int i = 1; i < barBody.Count - 1; i++)
            {
                points.Add(toCanvas(barBody[i].X, barBody[i].Y));
            }

            // Điểm góc cuối thân phải
            points.Add(toCanvas(xR, yR));

            // 2. Dựng các điểm cho đầu phải
            Point rightTipCanvas;
            switch (item.HookTypeRight)
            {
                case "Hook 90° Up":
                    rightTipCanvas = toCanvas(xR, yR + effHookLenRight);
                    points.Add(rightTipCanvas);
                    break;
                case "Hook 90° Down":
                    rightTipCanvas = toCanvas(xR, yR - effHookLenRight);
                    points.Add(rightTipCanvas);
                    break;
                case "U-Hook":
                    points.Add(toCanvas(xR, yR + vSign * hookHeightRight));
                    rightTipCanvas = toCanvas(xR - hookLenRight, yR + vSign * hookHeightRight);
                    points.Add(rightTipCanvas);
                    break;
                case "Z-Crank":
                    points.Add(toCanvas(xR, yR + vSign * hookHeightRight));
                    rightTipCanvas = toCanvas(xR + hookLenRight, yR + vSign * hookHeightRight);
                    points.Add(rightTipCanvas);
                    break;
                default: // None
                    rightTipCanvas = toCanvas(xR, yR);
                    break;
            }

            double strokeThick = Math.Max(2.0, diam * _zoom);
            double hookBendDiam = item.HookBendDiameterMm > 0 ? item.HookBendDiameterMm : diam * 4.0;
            double bendRadiusCanvas = (hookBendDiam / 2.0) * _zoom;

            var barGeometry = CreateFilletedGeometry(points, bendRadiusCanvas);

            if (isSelected)
            {
                var glowPath = new System.Windows.Shapes.Path
                {
                    Data = barGeometry,
                    Stroke = Brushes.Yellow,
                    StrokeThickness = strokeThick + 2.5,
                    Opacity = 0.5,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                DrawingCanvas.Children.Add(glowPath);
            }

            var barPath = new System.Windows.Shapes.Path
            {
                Data = barGeometry,
                Stroke = brush,
                StrokeThickness = strokeThick,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Cursor = Cursors.Hand,
                ToolTip = $"{item.Layer} - {item.RebarTypeName} ({item.Direction})"
            };
            barPath.MouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                e.Handled = true;
                DgRebarItems.SelectedItem = item;
                RenderCurrentView();
            };
            DrawingCanvas.Children.Add(barPath);

            // 3. Nếu đang được chọn: Vẽ kích thước tương tác và nút Grip điều khiển
            if (isSelected)
            {
                double dimYOffset = isTopLayer ? -34.0 : 34.0;
                double rDiam = diam / 2.0;

                // Kích thước Mép Trái (từ mép bê tông concLeftX tới mép ngoài của móc / đầu thanh outLeftX)
                double outLeftX = hasHookLeft ? (xL - rDiam) : xL;
                Point pConcLeft = toCanvas(concLeftX, yL);
                Point pBarLeft = toCanvas(outLeftX, yL);
                DrawInteractiveDimension(pConcLeft, pBarLeft, item.EndOffsetLeftMm, true,
                    val => { item.EndOffsetLeftMm = val; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: dimYOffset, isVertical: false);

                // Kích thước Mép Phải (từ mép bê tông concRightX tới mép ngoài của móc / đầu thanh outRightX)
                double outRightX = hasHookRight ? (xR + rDiam) : xR;
                Point pConcRight = toCanvas(concRightX, yR);
                Point pBarRight = toCanvas(outRightX, yR);
                DrawInteractiveDimension(pConcRight, pBarRight, item.EndOffsetRightMm, true,
                    val => { item.EndOffsetRightMm = val; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: dimYOffset, isVertical: false);

                double concreteTopRefY = GetFlatTopReferenceY(polygon);

                // Kích thước các đoạn của Hook Trái (Kích thước phủ bì Out-to-Out)
                if (item.HookTypeLeft == "Hook 90° Up")
                {
                    DrawInteractiveDimension(toCanvas(xL, yL - rDiam), toCanvas(xL, yL + effHookLenLeft),
                        item.HookLengthLeftMm, false, val => item.HookLengthLeftMm = Math.Max(20.0, val), leaderOffset: -28.0, isVertical: true);

                    double hookTopY = yL + effHookLenLeft;
                    double topToHook = Math.Round(hookTopY - concreteTopRefY, 1);
                    DrawInteractiveDimension(toCanvas(xL, concreteTopRefY), toCanvas(xL, hookTopY),
                        topToHook, false,
                        val =>
                        {
                            double targetTopY = concreteTopRefY + val;
                            item.HookLengthLeftMm = Math.Max(20.0, Math.Round(targetTopY - yL + rDiam, 1));
                            RenderCurrentView();
                            DgRebarItems?.Items?.Refresh();
                        },
                        leaderOffset: -64.0, isVertical: true);
                }
                else if (item.HookTypeLeft == "Hook 90° Down")
                {
                    DrawInteractiveDimension(toCanvas(xL, yL + rDiam), toCanvas(xL, yL - effHookLenLeft),
                        item.HookLengthLeftMm, false, val => item.HookLengthLeftMm = Math.Max(20.0, val), leaderOffset: -28.0, isVertical: true);
                }
                else if (item.HookTypeLeft == "U-Hook")
                {
                    double outH = item.HookHeightLeftMm + diam;
                    DrawInteractiveDimension(toCanvas(xL, yL - vSign * rDiam), toCanvas(xL, yL + vSign * hookHeightLeft + vSign * rDiam),
                        outH, false, val => item.HookHeightLeftMm = Math.Max(20.0, val - diam), leaderOffset: -28.0, isVertical: true);

                    if (!isTopLayer)
                    {
                        double hookTopY = yL + hookHeightLeft + rDiam;
                        double topToHook = Math.Round(hookTopY - concreteTopRefY, 1);
                        DrawInteractiveDimension(toCanvas(xL, concreteTopRefY), toCanvas(xL, hookTopY),
                            topToHook, false,
                            val =>
                            {
                                double targetTopY = concreteTopRefY + val;
                                item.HookHeightLeftMm = Math.Max(20.0, Math.Round(targetTopY - yL - rDiam, 1));
                                RenderCurrentView();
                                DgRebarItems?.Items?.Refresh();
                            },
                            leaderOffset: -64.0, isVertical: true);
                    }

                    double outL = item.HookLengthLeftMm + rDiam;
                    DrawInteractiveDimension(toCanvas(xL - rDiam, yL + vSign * hookHeightLeft), toCanvas(xL + hookLenLeft, yL + vSign * hookHeightLeft),
                        outL, false, val => item.HookLengthLeftMm = Math.Max(20.0, val - rDiam), leaderOffset: isTopLayer ? 20.0 : -20.0, isVertical: false);
                }
                else if (item.HookTypeLeft == "Z-Crank")
                {
                    double outH = item.HookHeightLeftMm + diam;
                    DrawInteractiveDimension(toCanvas(xL, yL - vSign * rDiam), toCanvas(xL, yL + vSign * hookHeightLeft + vSign * rDiam),
                        outH, false, val => item.HookHeightLeftMm = Math.Max(20.0, val - diam), leaderOffset: 24.0, isVertical: true);
                    double outL = item.HookLengthLeftMm + rDiam;
                    DrawInteractiveDimension(toCanvas(xL - hookLenLeft, yL + vSign * hookHeightLeft), toCanvas(xL + rDiam, yL + vSign * hookHeightLeft),
                        outL, false, val => item.HookLengthLeftMm = Math.Max(20.0, val - rDiam), leaderOffset: isTopLayer ? 20.0 : -20.0, isVertical: false);
                }

                // Kích thước các đoạn của Hook Phải (Kích thước phủ bì Out-to-Out)
                if (item.HookTypeRight == "Hook 90° Up")
                {
                    DrawInteractiveDimension(toCanvas(xR, yR - rDiam), toCanvas(xR, yR + effHookLenRight),
                        item.HookLengthRightMm, false, val => item.HookLengthRightMm = Math.Max(20.0, val), leaderOffset: 28.0, isVertical: true);

                    double hookTopY = yR + effHookLenRight;
                    double topToHook = Math.Round(hookTopY - concreteTopRefY, 1);
                    DrawInteractiveDimension(toCanvas(xR, concreteTopRefY), toCanvas(xR, hookTopY),
                        topToHook, false,
                        val =>
                        {
                            double targetTopY = concreteTopRefY + val;
                            item.HookLengthRightMm = Math.Max(20.0, Math.Round(targetTopY - yR + rDiam, 1));
                            RenderCurrentView();
                            DgRebarItems?.Items?.Refresh();
                        },
                        leaderOffset: 64.0, isVertical: true);
                }
                else if (item.HookTypeRight == "Hook 90° Down")
                {
                    DrawInteractiveDimension(toCanvas(xR, yR + rDiam), toCanvas(xR, yR - effHookLenRight),
                        item.HookLengthRightMm, false, val => item.HookLengthRightMm = Math.Max(20.0, val), leaderOffset: 28.0, isVertical: true);
                }
                else if (item.HookTypeRight == "U-Hook")
                {
                    double outH = item.HookHeightRightMm + diam;
                    DrawInteractiveDimension(toCanvas(xR, yR - vSign * rDiam), toCanvas(xR, yR + vSign * hookHeightRight + vSign * rDiam),
                        outH, false, val => item.HookHeightRightMm = Math.Max(20.0, val - diam), leaderOffset: 28.0, isVertical: true);

                    if (!isTopLayer)
                    {
                        double hookTopY = yR + hookHeightRight + rDiam;
                        double topToHook = Math.Round(hookTopY - concreteTopRefY, 1);
                        DrawInteractiveDimension(toCanvas(xR, concreteTopRefY), toCanvas(xR, hookTopY),
                            topToHook, false,
                            val =>
                            {
                                double targetTopY = concreteTopRefY + val;
                                item.HookHeightRightMm = Math.Max(20.0, Math.Round(targetTopY - yR - rDiam, 1));
                                RenderCurrentView();
                                DgRebarItems?.Items?.Refresh();
                            },
                            leaderOffset: 64.0, isVertical: true);
                    }

                    double outL = item.HookLengthRightMm + rDiam;
                    DrawInteractiveDimension(toCanvas(xR - hookLenRight, yR + vSign * hookHeightRight), toCanvas(xR + rDiam, yR + vSign * hookHeightRight),
                        outL, false, val => item.HookLengthRightMm = Math.Max(20.0, val - rDiam), leaderOffset: isTopLayer ? 20.0 : -20.0, isVertical: false);
                }
                else if (item.HookTypeRight == "Z-Crank")
                {
                    double outH = item.HookHeightRightMm + diam;
                    DrawInteractiveDimension(toCanvas(xR, yR - vSign * rDiam), toCanvas(xR, yR + vSign * hookHeightRight + vSign * rDiam),
                        outH, false, val => item.HookHeightRightMm = Math.Max(20.0, val - diam), leaderOffset: -24.0, isVertical: true);
                    double outL = item.HookLengthRightMm + rDiam;
                    DrawInteractiveDimension(toCanvas(xR - rDiam, yR + vSign * hookHeightRight), toCanvas(xR + hookLenRight, yR + vSign * hookHeightRight),
                        outL, false, val => item.HookLengthRightMm = Math.Max(20.0, val - rDiam), leaderOffset: isTopLayer ? 20.0 : -20.0, isVertical: false);
                }

                // Nút Grip chọn kiểu uốn tại 2 đầu mút (không còn chữ badge HOOK T/HOOK P)
                DrawEndGrip(leftTipCanvas, item, true);
                DrawEndGrip(rightTipCanvas, item, false);
            }
        }

        private void DrawInteractiveDimension(
            Point p1, Point p2, double valMm, bool showPlusSign,
            Action<double> onValueCommitted,
            double leaderOffset = 0,
            bool isVertical = false,
            string? warningText = null)
        {
            bool isWarning = !string.IsNullOrEmpty(warningText);
            var dimBrush = new SolidColorBrush(isWarning ? Color.FromRgb(222, 53, 11) : Color.FromRgb(0, 82, 204)); // Đỏ cảnh báo / Revit Blue
            dimBrush.Freeze();

            Point d1 = isVertical ? new Point(p1.X + leaderOffset, p1.Y) : new Point(p1.X, p1.Y + leaderOffset);
            Point d2 = isVertical ? new Point(p2.X + leaderOffset, p2.Y) : new Point(p2.X, p2.Y + leaderOffset);

            // Đường dóng
            if (Math.Abs(leaderOffset) > 1.0)
            {
                DrawLine(p1.X, p1.Y, d1.X, d1.Y, Brushes.Gray, 0.8, new DoubleCollection { 2, 2 });
                DrawLine(p2.X, p2.Y, d2.X, d2.Y, Brushes.Gray, 0.8, new DoubleCollection { 2, 2 });
            }

            // Đường ghi kích thước chính
            DrawLine(d1.X, d1.Y, d2.X, d2.Y, dimBrush, 1.2);

            // Tick marks
            double tick = 4.0;
            DrawLine(d1.X - tick, d1.Y + tick, d1.X + tick, d1.Y - tick, dimBrush, 1.5);
            DrawLine(d2.X - tick, d2.Y + tick, d2.X + tick, d2.Y - tick, dimBrush, 1.5);

            // Điểm đặt Badge hiển thị số thuần túy (bỏ chữ mm theo yêu cầu)
            Point midPt = new Point((d1.X + d2.X) / 2.0, (d1.Y + d2.Y) / 2.0);
            string displayStr = showPlusSign && valMm > 0 ? $"+{valMm:F0}" : $"{valMm:F0}";

            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 23, 43, 77)),
                BorderBrush = dimBrush,
                BorderThickness = new Thickness(isWarning ? 2 : 1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 2, 5, 2),
                Cursor = Cursors.Hand,
                ToolTip = isWarning
                    ? $"{warningText}\nBấm chuột vào đây để nhập kích thước (Enter để xác nhận)"
                    : "Bấm chuột vào đây để nhập kích thước (Enter để xác nhận)"
            };

            var tb = new TextBlock
            {
                Text = displayStr,
                Foreground = Brushes.White,
                FontSize = 10,
                FontWeight = FontWeights.Bold
            };
            badge.Child = tb;

            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = badge.DesiredSize.Width;
            double bh = badge.DesiredSize.Height;
            Canvas.SetLeft(badge, midPt.X - bw / 2.0);
            Canvas.SetTop(badge, midPt.Y - bh / 2.0);

            badge.MouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                e.Handled = true;

                var editBox = new TextBox
                {
                    Text = valMm.ToString("F0"),
                    Width = Math.Max(52, bw + 10),
                    Height = 22,
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    TextAlignment = TextAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Background = Brushes.White,
                    Foreground = new SolidColorBrush(Color.FromRgb(0, 82, 204)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0, 82, 204)),
                    BorderThickness = new Thickness(1.5)
                };

                Canvas.SetLeft(editBox, midPt.X - editBox.Width / 2.0);
                Canvas.SetTop(editBox, midPt.Y - editBox.Height / 2.0);

                bool committed = false;
                void CommitEdit()
                {
                    if (committed) return;
                    committed = true;
                    if (double.TryParse(editBox.Text, out double newVal))
                    {
                        onValueCommitted(newVal);
                        RenderCurrentView();
                        DgRebarItems?.Items?.Refresh();
                    }
                    else
                    {
                        DrawingCanvas.Children.Remove(editBox);
                    }
                }

                editBox.KeyDown += (kbSender, kbArgs) =>
                {
                    if (kbArgs.Key == Key.Enter)
                    {
                        CommitEdit();
                    }
                    else if (kbArgs.Key == Key.Escape)
                    {
                        committed = true;
                        DrawingCanvas.Children.Remove(editBox);
                    }
                };

                editBox.LostFocus += (lfSender, lfArgs) => CommitEdit();

                DrawingCanvas.Children.Add(editBox);
                editBox.Focus();
                editBox.SelectAll();
            };

            DrawingCanvas.Children.Add(badge);
        }

        private void DrawEndGrip(Point canvasPt, PlankRebarConfigItem item, bool isLeft)
        {
            double r = 7.0;

            // Vòng phát sáng ngoài
            var glowRing = new Ellipse
            {
                Width = r * 2 + 12,
                Height = r * 2 + 12,
                Fill = new SolidColorBrush(Color.FromArgb(70, 255, 86, 48)),
                Stroke = new SolidColorBrush(Color.FromRgb(255, 86, 48)),
                StrokeThickness = 1.5,
                Cursor = Cursors.Hand,
                ToolTip = $"Click để chọn kiểu móc {(isLeft ? "Đầu Trái" : "Đầu Phải")}"
            };
            Canvas.SetLeft(glowRing, canvasPt.X - r - 6);
            Canvas.SetTop(glowRing, canvasPt.Y - r - 6);

            // Chấm tròn tâm
            var gripDot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = new SolidColorBrush(Color.FromRgb(255, 86, 48)),
                Stroke = Brushes.White,
                StrokeThickness = 2.0,
                Cursor = Cursors.Hand,
                ToolTip = $"Click để chọn kiểu móc {(isLeft ? "Đầu Trái" : "Đầu Phải")}"
            };
            Canvas.SetLeft(gripDot, canvasPt.X - r);
            Canvas.SetTop(gripDot, canvasPt.Y - r);

            void OnGripClick(object sender, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                e.Handled = true;
                ShowVisualHookSelector(gripDot, item, isLeft);
            }

            glowRing.MouseDown += OnGripClick;
            gripDot.MouseDown += OnGripClick;

            DrawingCanvas.Children.Add(glowRing);
            DrawingCanvas.Children.Add(gripDot);
            // Đã loại bỏ hoàn toàn khối nhãn Badge chữ HOOK T / HOOK P để khung nhìn thoáng sạch!
        }

        private static FrameworkElement CreateHookVectorIcon(string hookType)
        {
            var border = new Border
            {
                Width = 46,
                Height = 30,
                Background = new SolidColorBrush(Color.FromRgb(244, 245, 247)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(223, 225, 230)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center
            };

            var canvas = new Canvas { Width = 44, Height = 28 };
            var poly = new Polyline
            {
                Stroke = new SolidColorBrush(Color.FromRgb(0, 82, 204)),
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };

            switch (hookType)
            {
                case "None":
                    poly.Points = new PointCollection { new Point(6, 14), new Point(38, 14) };
                    break;
                case "Hook 90° Up":
                    poly.Points = new PointCollection { new Point(8, 6), new Point(8, 22), new Point(38, 22) };
                    break;
                case "Hook 90° Down":
                    poly.Points = new PointCollection { new Point(8, 22), new Point(8, 6), new Point(38, 6) };
                    break;
                case "U-Hook":
                    poly.Points = new PointCollection { new Point(26, 6), new Point(8, 6), new Point(8, 22), new Point(38, 22) };
                    break;
                case "Z-Crank":
                    poly.Points = new PointCollection { new Point(6, 6), new Point(16, 6), new Point(22, 22), new Point(38, 22) };
                    break;
                default:
                    poly.Points = new PointCollection { new Point(6, 14), new Point(38, 14) };
                    break;
            }
            canvas.Children.Add(poly);
            border.Child = canvas;
            return border;
        }

        private void ShowVisualHookSelector(FrameworkElement anchor, PlankRebarConfigItem item, bool isLeft)
        {
            var menu = new ContextMenu();
            string sideName = isLeft ? "ĐẦU TRÁI" : "ĐẦU PHẢI";
            string current = isLeft ? item.HookTypeLeft : item.HookTypeRight;

            var header = new MenuItem
            {
                Header = $"⚙ CHỌN KIỂU MÓC {sideName} (LỚP {item.Layer})",
                FontWeight = FontWeights.Bold,
                IsEnabled = false
            };
            menu.Items.Add(header);
            menu.Items.Add(new Separator());

            void AddOption(string hookType, string title, string desc)
            {
                bool isSelected = string.Equals(current, hookType, StringComparison.OrdinalIgnoreCase);

                var dock = new DockPanel { Width = 310, Margin = new Thickness(2) };

                // 1. Cột icon CAD bên trái (rộng 46px độc lập)
                var iconEl = CreateHookVectorIcon(hookType);
                if (!isLeft)
                {
                    iconEl.RenderTransformOrigin = new Point(0.5, 0.5);
                    iconEl.RenderTransform = new ScaleTransform(-1, 1);
                }
                DockPanel.SetDock(iconEl, Dock.Left);
                dock.Children.Add(iconEl);

                // 2. Dấu tích chọn ở góc phải
                if (isSelected)
                {
                    var checkMark = new TextBlock
                    {
                        Text = "✔",
                        Foreground = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                        FontWeight = FontWeights.Bold,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(8, 0, 4, 0)
                    };
                    DockPanel.SetDock(checkMark, Dock.Right);
                    dock.Children.Add(checkMark);
                }

                // 3. Khối chữ ở giữa
                var textStack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0)
                };
                var titleBlock = new TextBlock
                {
                    Text = title,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromRgb(23, 43, 77))
                };
                var descBlock = new TextBlock
                {
                    Text = desc,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(107, 119, 140))
                };
                textStack.Children.Add(titleBlock);
                textStack.Children.Add(descBlock);
                dock.Children.Add(textStack);

                var mi = new MenuItem
                {
                    Header = dock,
                    Cursor = Cursors.Hand
                };
                mi.Click += (s, e) =>
                {
                    if (isLeft)
                    {
                        item.HookTypeLeft = hookType;
                        if (hookType != "None")
                        {
                            if (item.HookLengthLeftMm <= 0) item.HookLengthLeftMm = 180.0;
                            if (item.HookHeightLeftMm <= 0) item.HookHeightLeftMm = (hookType == "Z-Crank" ? 90.0 : 120.0);
                        }
                    }
                    else
                    {
                        item.HookTypeRight = hookType;
                        if (hookType != "None")
                        {
                            if (item.HookLengthRightMm <= 0) item.HookLengthRightMm = 180.0;
                            if (item.HookHeightRightMm <= 0) item.HookHeightRightMm = (hookType == "Z-Crank" ? 90.0 : 120.0);
                        }
                    }
                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                };
                menu.Items.Add(mi);
            }

            AddOption("None", "Thẳng", "Không uốn móc");
            AddOption("Hook 90° Up", "Móc 90° Lên", "Bẻ đứng lên 90°");
            AddOption("Hook 90° Down", "Móc 90° Xuống", "Bẻ cắm xuống 90°");
            AddOption("U-Hook", "Chữ U (U-Hook)", "Quặp chữ U ôm mép");
            AddOption("Z-Crank", "Z-Crank", "Bẻ bậc giật cấp");

            anchor.ContextMenu = menu;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.PlacementTarget = anchor;
            menu.IsOpen = true;
        }

        private void DrawStirrupLinkShape(Func<double, double, Point> toCanvas, PlankRebarConfigItem item, 
            double spanMm, double elevZ, bool isSelected, Brush brush)
        {
            double linkW = Math.Max(100.0, item.LinkWidthMm);
            double linkH = Math.Max(60.0, item.LinkHeightMm);
            double linkHook = Math.Max(30.0, item.LinkHookLengthMm <= 0 ? 60.0 : item.LinkHookLengthMm);

            // Căn chỉnh đáy đai: lấy từ elevZ (tính toán động theo Dynamic Stacking Engine)
            double diamLink = Math.Max(6.0, item.DiameterMm);
            double bottomY = elevZ;
            double topY = bottomY + linkH;

            // Lấy danh sách tọa độ tim các khung đai (chỉ đọc, tuyệt đối không gán lại thuộc tính trong hàm vẽ)
            var rawPositions = item.StirrupPositionsMm;
            var centers = (rawPositions != null && rawPositions.Count > 0)
                ? rawPositions.OrderBy(x => x).ToList()
                : new List<double> { -spanMm * 0.25, spanMm * 0.25 };

            // 1. Vẽ từng khung đai trên mặt cắt
            for (int i = 0; i < centers.Count; i++)
            {
                double cx = centers[i];
                double x1 = cx - linkW / 2.0;
                double x2 = cx + linkW / 2.0;
                string effLinkType = item.GetEffectiveLinkType(i);

                var points = new List<Point>();

                double stirrupBendDiam = item.StirrupBendDiameterMm > 0 ? item.StirrupBendDiameterMm : diamLink * 3.0;
                double bendRadiusCanvas = (stirrupBendDiam / 2.0) * _zoom;

                switch (effLinkType)
                {
                    case "Open U-Top":
                        // Chữ U ngửa lên trên (chống cắt / topping)
                        points.Add(toCanvas(x1 + linkHook, topY));
                        points.Add(toCanvas(x1, topY));
                        points.Add(toCanvas(x1, bottomY));
                        points.Add(toCanvas(x2, bottomY));
                        points.Add(toCanvas(x2, topY));
                        points.Add(toCanvas(x2 - linkHook, topY));
                        break;

                    case "Square U-Right":
                    case "Curved C-Right":
                    case "C-Link Right":
                    case "C-Link":
                        // Đai chữ U vuông mở sang phải: nhánh đứng bên trái (x1), 2 chân ngang sang phải (x2)
                        points.Add(toCanvas(x2, topY));
                        points.Add(toCanvas(x1, topY));
                        points.Add(toCanvas(x1, bottomY));
                        points.Add(toCanvas(x2, bottomY));
                        break;

                    case "Square U-Left":
                    case "Curved C-Left":
                    case "C-Link Left":
                        // Đai chữ U vuông mở sang trái: nhánh đứng bên phải (x2), 2 chân ngang sang trái (x1)
                        points.Add(toCanvas(x1, topY));
                        points.Add(toCanvas(x2, topY));
                        points.Add(toCanvas(x2, bottomY));
                        points.Add(toCanvas(x1, bottomY));
                        break;

                    case "Hooked U-Left":
                        {
                            double botW = Math.Max(40.0, item.LinkBottomWidthMm > 0 ? item.LinkBottomWidthMm : 120.0);
                            double subH = Math.Max(40.0, item.LinkSubHeightMm > 0 ? item.LinkSubHeightMm : Math.Min(150.0, linkH * 0.65));
                            double xBotLeft = x2 - botW;
                            points.Add(toCanvas(x1, topY));
                            points.Add(toCanvas(x2, topY));
                            points.Add(toCanvas(x2, bottomY));
                            points.Add(toCanvas(xBotLeft, bottomY));
                            points.Add(toCanvas(xBotLeft, bottomY + subH));
                            points.Add(toCanvas(xBotLeft + linkHook, bottomY + subH));
                        }
                        break;

                    case "Hooked U-Right":
                        {
                            double botW = Math.Max(40.0, item.LinkBottomWidthMm > 0 ? item.LinkBottomWidthMm : 120.0);
                            double subH = Math.Max(40.0, item.LinkSubHeightMm > 0 ? item.LinkSubHeightMm : Math.Min(150.0, linkH * 0.65));
                            double xBotRight = x1 + botW;
                            points.Add(toCanvas(x2, topY));
                            points.Add(toCanvas(x1, topY));
                            points.Add(toCanvas(x1, bottomY));
                            points.Add(toCanvas(xBotRight, bottomY));
                            points.Add(toCanvas(xBotRight, bottomY + subH));
                            points.Add(toCanvas(xBotRight - linkHook, bottomY + subH));
                        }
                        break;

                    case "Closed Stirrup":
                    default:
                        // Mặc định hoặc Closed Stirrup cũ
                        points.Add(toCanvas(x1, bottomY));
                        points.Add(toCanvas(x1, topY));
                        points.Add(toCanvas(x2, topY));
                        points.Add(toCanvas(x2, bottomY));
                        points.Add(toCanvas(x1, bottomY));
                        points.Add(toCanvas(x1 + linkHook, bottomY + linkHook));
                        break;
                }

                double strokeThick = Math.Max(2.0, diamLink * _zoom);

                var stirrupGeometry = CreateFilletedGeometry(points, bendRadiusCanvas);

                if (isSelected)
                {
                    bool isTargetStirrup = (i == _selectedStirrupIndex);
                    var glowPath = new System.Windows.Shapes.Path
                    {
                        Data = stirrupGeometry,
                        Stroke = (isTargetStirrup && _isPickStirrupBarsMode) ? Brushes.DeepSkyBlue : Brushes.Yellow,
                        StrokeThickness = strokeThick + (isTargetStirrup ? 4.5 : 2.5),
                        Opacity = isTargetStirrup ? 0.85 : 0.45,
                        StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    };
                    DrawingCanvas.Children.Add(glowPath);
                }

                var stirrupPath = new System.Windows.Shapes.Path
                {
                    Data = stirrupGeometry,
                    Stroke = brush,
                    StrokeThickness = strokeThick,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Cursor = Cursors.Hand,
                    ToolTip = $"{item.Layer} - {item.RebarTypeName} ({item.Direction}) [Khung #{i + 1}]"
                };
                int stirrupClickIdx = i;
                stirrupPath.MouseDown += (s, e) =>
                {
                    if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                    e.Handled = true;
                    _selectedStirrupIndex = stirrupClickIdx;
                    if (_isPickStirrupBarsMode)
                    {
                        _pickedFirstBar = null;
                    }
                    DgRebarItems.SelectedItem = item;
                    RenderCurrentView();
                };
                DrawingCanvas.Children.Add(stirrupPath);

                if (isSelected)
                {
                    // Nút Grip chọn kiểu đai ở đỉnh nhánh đứng của khung đai
                    bool isLeftFacing = effLinkType == "Square U-Left" || effLinkType == "Curved C-Left" || effLinkType == "C-Link Left" ||
                                        effLinkType == "Hooked U-Left";
                    double gripX = isLeftFacing ? x2 : x1;
                    DrawStirrupGrip(toCanvas(gripX, topY), item);

                    // Nút xóa khung đai [✕] ở đỉnh giữa khung (khi có nhiều hơn 1 khung đai)
                    if (centers.Count > 1)
                    {
                        int stirrupIdx = i;
                        var topMidPt = toCanvas(cx, topY);
                        DrawDeleteStirrupButton(topMidPt, () =>
                        {
                            var updated = new List<double>(centers);
                            if (stirrupIdx >= 0 && stirrupIdx < updated.Count)
                            {
                                updated.RemoveAt(stirrupIdx);
                                if (item.StirrupFlippedFlags != null && stirrupIdx < item.StirrupFlippedFlags.Count)
                                    item.StirrupFlippedFlags.RemoveAt(stirrupIdx);
                                item.StirrupPositionsMm = updated;
                                if (_selectedStirrupIndex >= updated.Count) _selectedStirrupIndex = Math.Max(0, updated.Count - 1);
                                RenderCurrentView();
                                DgRebarItems?.Items?.Refresh();
                            }
                        });
                    }
                }
            }

            // 2. Kích thước hình học của từng đoạn đai (W_link, H_link, L_hook) - phủ bì (Out-to-Out)
            if (isSelected && centers.Count > 0)
            {
                int activeIdx = Math.Max(0, Math.Min(_selectedStirrupIndex, centers.Count - 1));
                double firstCx = centers[activeIdx];
                double firstX1 = firstCx - linkW / 2.0;
                double firstX2 = firstCx + linkW / 2.0;
                string activeLinkType = item.GetEffectiveLinkType(activeIdx);

                // Dim bề rộng / độ rộng móc đai W_link (đo ngang giữa 2 nhánh đai)
                double outLinkW = item.LinkWidthMm;
                DrawInteractiveDimension(
                    toCanvas(firstX1, topY), toCanvas(firstX2, topY),
                    outLinkW, false,
                    val => { item.LinkWidthMm = Math.Max(30.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: -24.0, isVertical: false);

                // Dim chiều cao Link lòi lên từ mặt trên bê tông (mặt trên bê tông -> mép trên cùng của Link)
                double lastCx = centers[centers.Count - 1];
                double lastX2 = lastCx + linkW / 2.0;
                double concreteTopY = _model.HeightMm;
                double linkTopEdgeY = topY + diamLink / 2.0;
                double outLinkProtrudeH = Math.Round(linkTopEdgeY - concreteTopY, 1);
                DrawInteractiveDimension(
                    toCanvas(lastX2, concreteTopY), toCanvas(lastX2, linkTopEdgeY),
                    outLinkProtrudeH, false,
                    val =>
                    {
                        double newTopCenterY = concreteTopY + val - diamLink / 2.0;
                        item.LinkHeightMm = Math.Max(50.0, newTopCenterY - bottomY);
                        RenderCurrentView();
                        DgRebarItems?.Items?.Refresh();
                    },
                    leaderOffset: 25.0, isVertical: true);

                // Dim chiều dài đoạn uốn móc đai L_hook (cho tất cả các kiểu đai có đoạn uốn móc)
                double outLinkHook = item.LinkHookLengthMm <= 0 ? 60.0 : item.LinkHookLengthMm;
                if (activeLinkType == "Open U-Top")
                {
                    DrawInteractiveDimension(
                        toCanvas(firstX1, topY), toCanvas(firstX1 + linkHook, topY),
                        outLinkHook, false,
                        val => { item.LinkHookLengthMm = Math.Max(20.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -20.0, isVertical: false);
                }
                else if (activeLinkType == "Curved C-Right" || activeLinkType == "C-Link Right" || activeLinkType == "C-Link")
                {
                    DrawInteractiveDimension(
                        toCanvas(firstX2, topY), toCanvas(firstX2, topY - linkHook),
                        outLinkHook, false,
                        val => { item.LinkHookLengthMm = Math.Max(20.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 22.0, isVertical: true);
                }
                else if (activeLinkType == "Curved C-Left" || activeLinkType == "C-Link Left")
                {
                    DrawInteractiveDimension(
                        toCanvas(firstX1, topY), toCanvas(firstX1, topY - linkHook),
                        outLinkHook, false,
                        val => { item.LinkHookLengthMm = Math.Max(20.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -22.0, isVertical: true);
                }
                else if (activeLinkType == "Hooked U-Left" || activeLinkType == "Hooked U-Right")
                {
                    double botW = Math.Max(40.0, item.LinkBottomWidthMm > 0 ? item.LinkBottomWidthMm : 120.0);
                    double subH = Math.Max(40.0, item.LinkSubHeightMm > 0 ? item.LinkSubHeightMm : Math.Min(150.0, linkH * 0.65));
                    bool isHookLeft = activeLinkType == "Hooked U-Left";
                    double xSub = isHookLeft ? (firstX2 - botW) : (firstX1 + botW);
                    double xMain = isHookLeft ? firstX2 : firstX1;

                    // Bề rộng đáy dưới (độc lập)
                    DrawInteractiveDimension(
                        toCanvas(Math.Min(xMain, xSub), bottomY), toCanvas(Math.Max(xMain, xSub), bottomY),
                        botW, false,
                        val => { item.LinkBottomWidthMm = Math.Max(40.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 24.0, isVertical: false);

                    // Chiều cao nhánh phụ đo từ mặt trên bê tông lên mép trên nhánh phụ (âm nếu thụt dưới mặt bê tông)
                    double subTopEdgeY = bottomY + subH + diamLink / 2.0;
                    double subProtrudeH = Math.Round(subTopEdgeY - concreteTopY, 1);
                    DrawInteractiveDimension(
                        toCanvas(xSub, concreteTopY), toCanvas(xSub, subTopEdgeY),
                        subProtrudeH, false,
                        val =>
                        {
                            double newSubTopCenterY = concreteTopY + val - diamLink / 2.0;
                            item.LinkSubHeightMm = Math.Max(40.0, newSubTopCenterY - bottomY);
                            RenderCurrentView();
                            DgRebarItems?.Items?.Refresh();
                        },
                        leaderOffset: isHookLeft ? -26.0 : 26.0, isVertical: true);

                    // Chiều dài móc ngang nhỏ (độc lập)
                    double xHookEnd = isHookLeft ? (xSub + linkHook) : (xSub - linkHook);
                    DrawInteractiveDimension(
                        toCanvas(Math.Min(xSub, xHookEnd), bottomY + subH), toCanvas(Math.Max(xSub, xHookEnd), bottomY + subH),
                        outLinkHook, false,
                        val => { item.LinkHookLengthMm = Math.Max(20.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -20.0, isVertical: false);
                }

                // 3. Chuỗi kích thước liên tục (Chain Dimension) định vị các nhánh đai trên mặt cắt
                DrawStirrupChainDimensions(toCanvas, item, spanMm, centers, topY, linkW);
            }
        }

        private static double GetStirrupLegX(double cx, string linkType, double linkW)
        {
            if (linkType == "Square U-Left" || linkType == "Curved C-Left" || linkType == "C-Link Left" || linkType == "Hooked U-Left")
            {
                return cx + linkW / 2.0;
            }
            return cx - linkW / 2.0;
        }

        private void DrawStirrupChainDimensions(Func<double, double, Point> toCanvas, PlankRebarConfigItem item,
            double spanMm, List<double> centers, double topY, double linkW)
        {
            var currPoly = GetCurrentPolygon(out _, out _);
            double concLeftX = (currPoly != null && currPoly.Count >= 3) ? currPoly.Min(p => p.X) : -spanMm / 2.0;
            double concRightX = (currPoly != null && currPoly.Count >= 3) ? currPoly.Max(p => p.X) : spanMm / 2.0;

            // Xác định cao độ chuỗi dim (nằm phía trên đỉnh khung đai khoảng 45px)
            double baseCanvasY = toCanvas(0, topY).Y;
            double chainY = Math.Max(30.0, baseCanvasY - 45.0);

            // Danh sách các điểm mốc: Mép trái BT -> Nhánh đứng từng khung đai -> Mép phải BT
            var markers = new List<(double xMm, bool isLeg, int stirrupIdx)>();
            markers.Add((concLeftX, false, -1));
            for (int i = 0; i < centers.Count; i++)
            {
                double legX = GetStirrupLegX(centers[i], item.GetEffectiveLinkType(i), linkW);
                markers.Add((legX, true, i));
            }
            markers.Add((concRightX, false, -1));

            var dimBrush = new SolidColorBrush(Color.FromRgb(0, 82, 204)); // Revit Blue
            dimBrush.Freeze();

            double startCanvasX = toCanvas(concLeftX, 0).X;
            double endCanvasX = toCanvas(concRightX, 0).X;

            // Vẽ đường dóng mờ từ nhánh đứng đối tượng lên vị trí chuỗi dim
            for (int m = 0; m < markers.Count; m++)
            {
                double markerMm = markers[m].xMm;
                double objTopY = markers[m].isLeg ? topY : _model.HeightMm;
                var ptTop = toCanvas(markerMm, objTopY);

                DrawLine(ptTop.X, ptTop.Y, ptTop.X, chainY - 6, Brushes.Gray, 0.8, new DoubleCollection { 2, 2 });
            }

            // Vẽ các Badge kích thước tương tác giữa từng cặp mốc liên tiếp
            for (int s = 0; s < markers.Count - 1; s++)
            {
                double xA = markers[s].xMm;
                double xB = markers[s + 1].xMm;
                double segDist = xB - xA;

                double canvasXA = toCanvas(xA, 0).X;
                double canvasXB = toCanvas(xB, 0).X;
                Point p1 = new Point(canvasXA, chainY);
                Point p2 = new Point(canvasXB, chainY);

                int segIndex = s;
                Action<double> onEditDist = newDist =>
                {
                    var updated = new List<double>(centers);
                    double halfW = linkW / 2.0;

                    if (segIndex == 0)
                    {
                        // Sửa khoảng cách từ mép trái bê tông đến nhánh đai đầu tiên
                        string lt0 = item.GetEffectiveLinkType(0);
                        bool isLeft0 = lt0 == "Square U-Left" || lt0 == "Curved C-Left" || lt0 == "C-Link Left" || lt0 == "Hooked U-Left";
                        double targetLegX = concLeftX + newDist;
                        updated[0] = isLeft0 ? targetLegX - halfW : targetLegX + halfW;
                    }
                    else if (segIndex == markers.Count - 2)
                    {
                        // Sửa khoảng cách từ nhánh đai cuối cùng đến mép phải bê tông
                        double targetLegX = concRightX - newDist;
                        int lastIdx = updated.Count - 1;
                        string ltLast = item.GetEffectiveLinkType(lastIdx);
                        bool isLeftLast = ltLast == "Square U-Left" || ltLast == "Curved C-Left" || ltLast == "C-Link Left" || ltLast == "Hooked U-Left";
                        updated[lastIdx] = isLeftLast ? targetLegX - halfW : targetLegX + halfW;
                    }
                    else
                    {
                        // Sửa khoảng cách giữa 2 nhánh đai liên tiếp
                        int prevStirrup = segIndex - 1;
                        int nextStirrup = segIndex;
                        double legA = GetStirrupLegX(updated[prevStirrup], item.GetEffectiveLinkType(prevStirrup), linkW);
                        double legB = GetStirrupLegX(updated[nextStirrup], item.GetEffectiveLinkType(nextStirrup), linkW);
                        double oldDist = legB - legA;
                        double delta = newDist - oldDist;
                        for (int k = nextStirrup; k < updated.Count; k++)
                        {
                            updated[k] += delta;
                        }
                    }

                    item.StirrupPositionsMm = updated.OrderBy(c => c).ToList();
                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                };

                DrawInteractiveDimension(p1, p2, segDist, false, onEditDist, leaderOffset: 0, isVertical: false);
            }

            // Nút bấm "[✚ Thêm Khung Đai]" nằm chính giữa phía trên chuỗi dim
            DrawAddStirrupButton(new Point((startCanvasX + endCanvasX) / 2.0, Math.Max(14.0, chainY - 26.0)), () =>
            {
                AddNewStirrup(item, spanMm);
            });
        }

        private void AddNewStirrup(PlankRebarConfigItem item, double spanMm)
        {
            var centers = item.StirrupPositionsMm != null && item.StirrupPositionsMm.Count > 0
                ? item.StirrupPositionsMm.OrderBy(x => x).ToList()
                : new List<double> { -spanMm * 0.25, spanMm * 0.25 };

            if (centers.Count == 0)
            {
                centers.Add(0.0);
            }
            else if (centers.Count == 1)
            {
                double c0 = centers[0];
                if (Math.Abs(c0) < 50.0)
                {
                    centers.Add(c0 + 400.0);
                }
                else
                {
                    centers.Add(-c0);
                }
            }
            else
            {
                // Tìm khoảng cách lớn nhất giữa 2 khung đai liên tiếp để chèn vào chính giữa
                int bestGapIdx = 0;
                double maxGap = 0;
                for (int i = 0; i < centers.Count - 1; i++)
                {
                    double gap = centers[i + 1] - centers[i];
                    if (gap > maxGap)
                    {
                        maxGap = gap;
                        bestGapIdx = i;
                    }
                }

                if (maxGap > 200.0)
                {
                    double newCenter = (centers[bestGapIdx] + centers[bestGapIdx + 1]) / 2.0;
                    centers.Insert(bestGapIdx + 1, newCenter);
                }
                else
                {
                    double last = centers.Last();
                    if (last + 300.0 < spanMm / 2.0 - 100.0)
                    {
                        centers.Add(last + 300.0);
                    }
                    else
                    {
                        centers.Insert(0, centers.First() - 300.0);
                    }
                }
            }

            item.StirrupPositionsMm = centers.OrderBy(x => x).ToList();
            RenderCurrentView();
            DgRebarItems?.Items?.Refresh();
        }

        private void DrawAddStirrupButton(Point centerPt, Action onClick)
        {
            var addBtn = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0, 82, 204)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0, 101, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 3, 10, 3),
                Cursor = Cursors.Hand,
                ToolTip = "Bấm để thêm một khung đai mới vào mặt cắt (Tùy chỉnh khoảng cách trực tiếp)"
            };

            var btnStack = new StackPanel { Orientation = Orientation.Horizontal };
            var plusIcon = new TextBlock
            {
                Text = "✚ ",
                Foreground = Brushes.White,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var btnText = new TextBlock
            {
                Text = "Add Link",
                Foreground = Brushes.White,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            btnStack.Children.Add(plusIcon);
            btnStack.Children.Add(btnText);
            addBtn.Child = btnStack;

            addBtn.MouseEnter += (s, e) => addBtn.Background = new SolidColorBrush(Color.FromRgb(0, 101, 255));
            addBtn.MouseLeave += (s, e) => addBtn.Background = new SolidColorBrush(Color.FromRgb(0, 82, 204));
            addBtn.MouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                e.Handled = true;
                onClick?.Invoke();
            };

            addBtn.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = addBtn.DesiredSize.Width;
            double bh = addBtn.DesiredSize.Height;
            Canvas.SetLeft(addBtn, centerPt.X - bw / 2.0);
            Canvas.SetTop(addBtn, centerPt.Y - bh / 2.0);

            DrawingCanvas.Children.Add(addBtn);
        }

        private void DrawDeleteStirrupButton(Point ptTop, Action onClick)
        {
            var delBtn = new Border
            {
                Width = 16,
                Height = 16,
                Background = new SolidColorBrush(Color.FromRgb(255, 235, 230)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(255, 86, 48)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Cursor = Cursors.Hand,
                ToolTip = "Xóa khung đai này khỏi mặt cắt"
            };

            var delText = new TextBlock
            {
                Text = "✕",
                Foreground = new SolidColorBrush(Color.FromRgb(222, 53, 11)),
                FontSize = 9,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            };
            delBtn.Child = delText;

            delBtn.MouseEnter += (s, e) =>
            {
                delBtn.Background = new SolidColorBrush(Color.FromRgb(255, 86, 48));
                delText.Foreground = Brushes.White;
            };
            delBtn.MouseLeave += (s, e) =>
            {
                delBtn.Background = new SolidColorBrush(Color.FromRgb(255, 235, 230));
                delText.Foreground = new SolidColorBrush(Color.FromRgb(222, 53, 11));
            };
            delBtn.MouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                e.Handled = true;
                onClick?.Invoke();
            };

            Canvas.SetLeft(delBtn, ptTop.X - 8.0);
            Canvas.SetTop(delBtn, ptTop.Y - 22.0);

            DrawingCanvas.Children.Add(delBtn);
        }

        private void DrawDistributedStirrups(Func<double, double, Point> toCanvas, PlankRebarConfigItem item,
            double totalDimension, double elevZ, bool isSelected, Brush brush)
        {
            var offsets = item.ComputeBarOffsets(totalDimension);
            double h = Math.Max(80.0, item.LinkHeightMm);

            foreach (double off in offsets)
            {
                double xMm = off - totalDimension / 2.0;

                var pBot = toCanvas(xMm, elevZ);
                var pTop = toCanvas(xMm, elevZ + h);

                // Mỗi khung đai trên mặt cắt dọc hiển thị đúng 1 nét đứng duy nhất
                var stirrupLine = new Line
                {
                    X1 = pBot.X, Y1 = pBot.Y, X2 = pTop.X, Y2 = pTop.Y,
                    Stroke = brush, StrokeThickness = isSelected ? 2.4 : 1.5,
                    Cursor = Cursors.Hand,
                    ToolTip = $"{item.Layer} - {item.RebarTypeName} ({item.Direction})"
                };
                stirrupLine.MouseDown += (s, e) =>
                {
                    if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                    e.Handled = true;
                    DgRebarItems.SelectedItem = item;
                    RenderCurrentView();
                };
                DrawingCanvas.Children.Add(stirrupLine);
            }

            if (isSelected && offsets.Count >= 1)
            {
                double concLeftL = -totalDimension / 2.0;
                double concRightL = totalDimension / 2.0;
                double firstX = offsets.First() - totalDimension / 2.0;
                double lastX = offsets.Last() - totalDimension / 2.0;

                int stirrupCount = item.StirrupPositionsMm?.Count > 0 ? item.StirrupPositionsMm.Count : 2;

                if (item.LayoutRule == "Single" || offsets.Count == 1)
                {
                    // Dim tương tác lùi đầu rải cho thanh Single
                    DrawInteractiveDimension(
                        toCanvas(concLeftL, elevZ), toCanvas(firstX, elevZ),
                        item.StartOffsetMm, false,
                        val => { item.StartOffsetMm = Math.Max(0.0, val); item.EndOffsetMm = Math.Max(0.0, totalDimension - val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 28.0, isVertical: false);

                    // Dim tương tác lùi cuối rải cho thanh Single
                    DrawInteractiveDimension(
                        toCanvas(lastX, elevZ), toCanvas(concRightL, elevZ),
                        item.EndOffsetMm, false,
                        val => { item.EndOffsetMm = Math.Max(0.0, val); item.StartOffsetMm = Math.Max(0.0, totalDimension - val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 28.0, isVertical: false);

                    DrawRangeIndicator(toCanvas, firstX - 50.0, firstX + 50.0, Math.Max(15.0, elevZ - 35.0),
                        $"1 × {stirrupCount} đai {item.RebarTypeName} (Single)");
                }
                else if (item.LayoutRule == "Number with Spacing")
                {
                    int n = Math.Max(1, item.Quantity);
                    double step = Math.Max(20.0, item.SpacingMm);
                    double totalSpan = (n - 1) * step;

                    // Dim tương tác lùi đầu rải (người dùng tự chỉnh lùi đầu, lùi cuối tự tính)
                    DrawInteractiveDimension(
                        toCanvas(concLeftL, elevZ), toCanvas(firstX, elevZ),
                        item.StartOffsetMm, false,
                        val => {
                            item.StartOffsetMm = Math.Max(0.0, val);
                            item.EndOffsetMm = Math.Max(0.0, totalDimension - (item.StartOffsetMm + totalSpan));
                            RenderCurrentView();
                            DgRebarItems?.Items?.Refresh();
                        },
                        leaderOffset: 28.0, isVertical: false);

                    // Dim tương tác lùi cuối rải (người dùng tự chỉnh lùi cuối, lùi đầu tự tính)
                    DrawInteractiveDimension(
                        toCanvas(lastX, elevZ), toCanvas(concRightL, elevZ),
                        item.EndOffsetMm, false,
                        val => {
                            item.EndOffsetMm = Math.Max(0.0, val);
                            item.StartOffsetMm = Math.Max(0.0, totalDimension - (item.EndOffsetMm + totalSpan));
                            RenderCurrentView();
                            DgRebarItems?.Items?.Refresh();
                        },
                        leaderOffset: 28.0, isVertical: false);

                    DrawRangeIndicator(toCanvas, firstX, lastX, Math.Max(15.0, elevZ - 35.0),
                        $"{item.Quantity} × {stirrupCount} đai {item.RebarTypeName} (Khoảng rải: {item.RangeLengthMm:F0}mm)");
                }
                else
                {
                    // Dim tương tác lùi đầu rải (từ mép bê tông concLeftL tới tim đai đầu tiên firstX)
                    DrawInteractiveDimension(
                        toCanvas(concLeftL, elevZ), toCanvas(firstX, elevZ),
                        item.StartOffsetMm, false,
                        val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 28.0, isVertical: false);

                    // Dim tương tác lùi cuối rải (từ tim đai cuối cùng lastX tới mép bê tông concRightL)
                    DrawInteractiveDimension(
                        toCanvas(lastX, elevZ), toCanvas(concRightL, elevZ),
                        item.EndOffsetMm, false,
                        val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 28.0, isVertical: false);

                    DrawRangeIndicator(toCanvas, firstX, lastX, Math.Max(15.0, elevZ - 35.0),
                        $"{item.Quantity} × {stirrupCount} đai {item.RebarTypeName} (Khoảng rải: {item.RangeLengthMm:F0}mm)");
                }
            }
        }

        private void DrawStirrupGrip(Point canvasPt, PlankRebarConfigItem item)
        {
            double r = 7.0;

            var glowRing = new Ellipse
            {
                Width = r * 2 + 12,
                Height = r * 2 + 12,
                Fill = new SolidColorBrush(Color.FromArgb(70, 0, 135, 90)),
                Stroke = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                StrokeThickness = 1.5,
                Cursor = Cursors.Hand,
                ToolTip = "Click để chọn kiểu đai Link"
            };
            Canvas.SetLeft(glowRing, canvasPt.X - r - 6);
            Canvas.SetTop(glowRing, canvasPt.Y - r - 6);

            var gripDot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                Stroke = Brushes.White,
                StrokeThickness = 2.0,
                Cursor = Cursors.Hand,
                ToolTip = "Click để chọn kiểu đai Link"
            };
            Canvas.SetLeft(gripDot, canvasPt.X - r);
            Canvas.SetTop(gripDot, canvasPt.Y - r);

            void OnGripClick(object sender, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return; // chuột giữa chỉ để pan
                e.Handled = true;
                ShowVisualStirrupSelector(gripDot, item);
            }

            glowRing.MouseDown += OnGripClick;
            gripDot.MouseDown += OnGripClick;

            DrawingCanvas.Children.Add(glowRing);
            DrawingCanvas.Children.Add(gripDot);
        }

        private static FrameworkElement CreateStirrupVectorIcon(string stirrupType)
        {
            var border = new Border
            {
                Width = 46,
                Height = 30,
                Background = new SolidColorBrush(Color.FromRgb(244, 245, 247)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(223, 225, 230)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center
            };

            var canvas = new Canvas { Width = 44, Height = 28 };

            if (stirrupType == "Curved C-Right")
            {
                var fig = new PathFigure { StartPoint = new Point(26, 12), IsClosed = false };
                fig.Segments.Add(new LineSegment(new Point(26, 8), true));
                fig.Segments.Add(new ArcSegment(new Point(14, 8), new Size(6, 6), 0, false, SweepDirection.Counterclockwise, true));
                fig.Segments.Add(new LineSegment(new Point(14, 20), true));
                fig.Segments.Add(new ArcSegment(new Point(26, 20), new Size(6, 6), 0, false, SweepDirection.Counterclockwise, true));
                fig.Segments.Add(new LineSegment(new Point(26, 16), true));
                var geom = new PathGeometry();
                geom.Figures.Add(fig);

                var path = new System.Windows.Shapes.Path
                {
                    Data = geom,
                    Stroke = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                canvas.Children.Add(path);
            }
            else if (stirrupType == "Curved C-Left")
            {
                var fig = new PathFigure { StartPoint = new Point(18, 12), IsClosed = false };
                fig.Segments.Add(new LineSegment(new Point(18, 8), true));
                fig.Segments.Add(new ArcSegment(new Point(30, 8), new Size(6, 6), 0, false, SweepDirection.Clockwise, true));
                fig.Segments.Add(new LineSegment(new Point(30, 20), true));
                fig.Segments.Add(new ArcSegment(new Point(18, 20), new Size(6, 6), 0, false, SweepDirection.Clockwise, true));
                fig.Segments.Add(new LineSegment(new Point(18, 16), true));
                var geom = new PathGeometry();
                geom.Figures.Add(fig);

                var path = new System.Windows.Shapes.Path
                {
                    Data = geom,
                    Stroke = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                canvas.Children.Add(path);
            }
            else
            {
                var poly = new Polyline
                {
                    Stroke = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };

                switch (stirrupType)
                {
                    case "Open U-Top":
                        poly.Points = new PointCollection
                        {
                            new Point(14, 6), new Point(10, 6), new Point(10, 22),
                            new Point(34, 22), new Point(34, 6), new Point(30, 6)
                        };
                        break;

                    case "Square U-Right":
                    case "C-Link Right":
                    case "C-Link":
                        poly.Points = new PointCollection
                        {
                            new Point(34, 6), new Point(10, 6), new Point(10, 22), new Point(34, 22)
                        };
                        break;

                    case "Square U-Left":
                    case "C-Link Left":
                        poly.Points = new PointCollection
                        {
                            new Point(10, 6), new Point(34, 6), new Point(34, 22), new Point(10, 22)
                        };
                        break;

                    case "Hooked U-Left":
                        poly.Points = new PointCollection
                        {
                            new Point(10, 5), new Point(32, 5), new Point(32, 24),
                            new Point(20, 24), new Point(20, 14), new Point(26, 14)
                        };
                        break;

                    case "Hooked U-Right":
                        poly.Points = new PointCollection
                        {
                            new Point(34, 5), new Point(12, 5), new Point(12, 24),
                            new Point(24, 24), new Point(24, 14), new Point(18, 14)
                        };
                        break;

                    default:
                        poly.Points = new PointCollection
                        {
                            new Point(14, 6), new Point(10, 6), new Point(10, 22),
                            new Point(34, 22), new Point(34, 6), new Point(30, 6)
                        };
                        break;
                }

                canvas.Children.Add(poly);
            }

            border.Child = canvas;
            return border;
        }

        private void ShowVisualStirrupSelector(FrameworkElement anchor, PlankRebarConfigItem item)
        {
            var menu = new ContextMenu();

            var header = new MenuItem
            {
                Header = "⚙ CHỌN KIỂU ĐAI LINK",
                FontWeight = FontWeights.Bold,
                IsEnabled = false
            };
            menu.Items.Add(header);
            menu.Items.Add(new Separator());

            void AddOption(string stirrupType)
            {
                bool isSelected = string.Equals(item.LinkType, stirrupType, StringComparison.OrdinalIgnoreCase)
                    || (stirrupType == "Square U-Right" && (string.Equals(item.LinkType, "Square U-Left", StringComparison.OrdinalIgnoreCase) || string.Equals(item.LinkType, "Curved C-Right", StringComparison.OrdinalIgnoreCase) || string.Equals(item.LinkType, "Curved C-Left", StringComparison.OrdinalIgnoreCase) || string.Equals(item.LinkType, "C-Link", StringComparison.OrdinalIgnoreCase) || string.Equals(item.LinkType, "C-Link Right", StringComparison.OrdinalIgnoreCase) || string.Equals(item.LinkType, "C-Link Left", StringComparison.OrdinalIgnoreCase)))
                    || (stirrupType == "Hooked U-Left" && string.Equals(item.LinkType, "Hooked U-Right", StringComparison.OrdinalIgnoreCase));

                var dock = new DockPanel { Width = 84, Margin = new Thickness(2) };

                var iconEl = CreateStirrupVectorIcon(stirrupType);
                DockPanel.SetDock(iconEl, Dock.Left);
                dock.Children.Add(iconEl);

                if (isSelected)
                {
                    var checkMark = new TextBlock
                    {
                        Text = "✔",
                        Foreground = new SolidColorBrush(Color.FromRgb(0, 135, 90)),
                        FontWeight = FontWeights.Bold,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(8, 0, 4, 0)
                    };
                    DockPanel.SetDock(checkMark, Dock.Right);
                    dock.Children.Add(checkMark);
                }

                var mi = new MenuItem
                {
                    Header = dock,
                    Cursor = Cursors.Hand
                };
                mi.Click += (s, e) =>
                {
                    item.LinkType = stirrupType;
                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                };
                menu.Items.Add(mi);
            }

            AddOption("Open U-Top");
            AddOption("Square U-Right");
            AddOption("Hooked U-Left");

            anchor.ContextMenu = menu;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.PlacementTarget = anchor;
            menu.IsOpen = true;
        }

        private void DrawRangeIndicator(Func<double, double, Point> toCanvas, double x1Mm, double x2Mm, double yMm, string label)
        {
            var p1 = toCanvas(x1Mm, yMm);
            var p2 = toCanvas(x2Mm, yMm);

            var rangeBrush = new SolidColorBrush(Color.FromRgb(255, 86, 48));
            rangeBrush.Freeze();

            // Đường kích thước dải rải
            DrawLine(p1.X, p1.Y, p2.X, p2.Y, rangeBrush, 1.4);
            // 2 vạch chặn đầu mút
            DrawLine(p1.X, p1.Y - 5, p1.X, p1.Y + 5, rangeBrush, 1.4);
            DrawLine(p2.X, p2.Y - 5, p2.X, p2.Y + 5, rangeBrush, 1.4);

            // Chữ thông tin dải rải đặt phía dưới đường kích thước để không đè lên hàng thép chấm
            DrawText(label, (p1.X + p2.X) / 2.0, p1.Y + 4, rangeBrush, 10, true);
        }

        private static bool IntersectScanlinePlan2D(List<PlankPoint2D>? poly, bool fixX_scanY, double fixedCoord,
            out double minVal, out double maxVal)
        {
            minVal = double.MaxValue;
            maxVal = double.MinValue;
            if (poly == null || poly.Count < 3) return false;

            var hits = new List<double>();
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % n];
                double ax = fixX_scanY ? a.X : a.Y;
                double ay = fixX_scanY ? a.Y : a.X;
                double bx = fixX_scanY ? b.X : b.Y;
                double by = fixX_scanY ? b.Y : b.X;

                if (Math.Abs(ax - bx) < 1e-6)
                {
                    if (Math.Abs(ax - fixedCoord) < 0.5)
                    {
                        hits.Add(ay);
                        hits.Add(by);
                    }
                    continue;
                }

                double minX = Math.Min(ax, bx) - 1e-6;
                double maxX = Math.Max(ax, bx) + 1e-6;
                if (fixedCoord >= minX && fixedCoord <= maxX)
                {
                    double t = Math.Max(0.0, Math.Min(1.0, (fixedCoord - ax) / (bx - ax)));
                    hits.Add(ay + t * (by - ay));
                }
            }
            if (hits.Count < 2) return false;
            minVal = hits.Min();
            maxVal = hits.Max();
            return (maxVal - minVal) > 5.0;
        }

        private static double GetPolygonSignedArea2D(List<PlankPoint2D> poly)
        {
            if (poly == null || poly.Count < 3) return 0;
            double sum = 0;
            for (int i = 0; i < poly.Count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum * 0.5;
        }

        private static PlankPoint2D GetEdgeOutwardNormal2D(List<PlankPoint2D> poly, int edgeIdx)
        {
            int n = poly.Count;
            var a = poly[edgeIdx % n];
            var b = poly[(edgeIdx + 1) % n];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return new PlankPoint2D(0, 1);
            // For CCW (signedArea > 0), right-hand normal (dy, -dx) points outward. For CW (signedArea < 0), (-dy, dx) points outward.
            double sign = GetPolygonSignedArea2D(poly) >= 0 ? 1.0 : -1.0;
            return new PlankPoint2D(sign * dy / len, -sign * dx / len);
        }

        private static bool TryComputePerpOffsetEdgeBarEnd(
            List<PlankPoint2D> poly,
            int edgeIdx,
            double offsetMm,
            bool isTransverseBar,
            double barFixedCoord,
            out double barEndCoord,
            out PlankPoint2D edgeFootPt,
            out bool isSkewedEdge)
        {
            barEndCoord = 0;
            edgeFootPt = new PlankPoint2D(0, 0);
            isSkewedEdge = false;
            if (poly == null || poly.Count < 3 || edgeIdx < 0 || edgeIdx >= poly.Count) return false;

            int n = poly.Count;
            var a = poly[edgeIdx];
            var b = poly[(edgeIdx + 1) % n];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return false;

            var nOut = GetEdgeOutwardNormal2D(poly, edgeIdx);
            double ax = a.X + offsetMm * nOut.X;
            double ay = a.Y + offsetMm * nOut.Y;
            double bx = b.X + offsetMm * nOut.X;
            double by = b.Y + offsetMm * nOut.Y;

            // Bar axis: Transverse => X = barFixedCoord (scan Y); Longitudinal => Y = barFixedCoord (scan X)
            if (isTransverseBar)
            {
                if (Math.Abs(bx - ax) < 1e-4) return false;
                double t = (barFixedCoord - ax) / (bx - ax);
                barEndCoord = ay + t * (by - ay);
                edgeFootPt = new PlankPoint2D(barFixedCoord - offsetMm * nOut.X, barEndCoord - offsetMm * nOut.Y);
                isSkewedEdge = Math.Abs(dy / len) > 0.03;
            }
            else
            {
                if (Math.Abs(by - ay) < 1e-4) return false;
                double t = (barFixedCoord - ay) / (by - ay);
                barEndCoord = ax + t * (bx - ax);
                edgeFootPt = new PlankPoint2D(barEndCoord - offsetMm * nOut.X, barFixedCoord - offsetMm * nOut.Y);
                isSkewedEdge = Math.Abs(dx / len) > 0.03;
            }
            return true;
        }

        private void AddClickablePlanBar(Point p1, Point p2, PlankRebarConfigItem item, Brush brush, double thickness)
        {
            DrawLine(p1.X, p1.Y, p2.X, p2.Y, brush, thickness);

            var hitLine = new Line
            {
                X1 = p1.X, Y1 = p1.Y,
                X2 = p2.X, Y2 = p2.Y,
                Stroke = Brushes.Transparent,
                StrokeThickness = 14,
                Cursor = Cursors.Hand,
                ToolTip = $"{item.Layer} ({item.RebarTypeName}) - Click to select"
            };
            hitLine.MouseLeftButtonDown += (s, e) =>
            {
                if (DgRebarItems != null)
                {
                    DgRebarItems.SelectedItem = item;
                    DgRebarItems.ScrollIntoView(item);
                }
                RenderCurrentView();
                e.Handled = true;
            };
            DrawingCanvas.Children.Add(hitLine);
        }

        private double GetStaggerFractionForPlan(PlankRebarConfigItem item)
        {
            var sameDirItems = _rebarItems
                .Where(x => x.Layer != "Links" && x.Direction == item.Direction)
                .ToList();
            int idx = sameDirItems.IndexOf(item);
            if (idx < 0 || sameDirItems.Count <= 1) return 0.5;
            // Spread representative bars evenly between 28% and 72% so they never overlap
            return 0.28 + 0.44 * ((double)idx / (sameDirItems.Count - 1));
        }

        private void DrawPlanInteractiveEdges(Func<double, double, Point> toCanvas, PlankRebarConfigItem? selectedItem)
        {
            if (selectedItem == null || selectedItem.Layer == "Links") return;

            var bottomPoly = (_model.PlanPolygon != null && _model.PlanPolygon.Count >= 3)
                ? _model.PlanPolygon
                : new List<PlankPoint2D>
                {
                    new PlankPoint2D(-_model.LengthMm / 2.0, -_model.WidthMm / 2.0),
                    new PlankPoint2D(_model.LengthMm / 2.0, -_model.WidthMm / 2.0),
                    new PlankPoint2D(_model.LengthMm / 2.0, _model.WidthMm / 2.0),
                    new PlankPoint2D(-_model.LengthMm / 2.0, _model.WidthMm / 2.0)
                };
            bool isTopLayer = selectedItem.Layer.StartsWith("T");
            var targetPoly = (isTopLayer && _model.HasSteppedTop && _model.TopHighPlanPolygon != null && _model.TopHighPlanPolygon.Count >= 3)
                ? _model.TopHighPlanPolygon
                : bottomPoly;

            double centerX = (targetPoly.Min(p => p.X) + targetPoly.Max(p => p.X)) * 0.5;
            double centerY = (targetPoly.Min(p => p.Y) + targetPoly.Max(p => p.Y)) * 0.5;

            int n = targetPoly.Count;
            for (int i = 0; i < n; i++)
            {
                int edgeIdx = i;
                var a = targetPoly[i];
                var b = targetPoly[(i + 1) % n];
                var pA = toCanvas(a.X, a.Y);
                var pB = toCanvas(b.X, b.Y);

                bool isLeftEdge = selectedItem.AssignedEdgeLeftIndex == edgeIdx;
                bool isRightEdge = selectedItem.AssignedEdgeRightIndex == edgeIdx;

                if (isLeftEdge || isRightEdge)
                {
                    var edgeBrush = isLeftEdge
                        ? new SolidColorBrush(Color.FromRgb(0, 140, 255))
                        : new SolidColorBrush(Color.FromRgb(155, 81, 224));
                    edgeBrush.Freeze();
                    DrawLine(pA.X, pA.Y, pB.X, pB.Y, edgeBrush, 3.0);

                    var nOut = GetEdgeOutwardNormal2D(targetPoly, edgeIdx);
                    var midPt = toCanvas((a.X + b.X) * 0.5 + nOut.X * 18.0, (a.Y + b.Y) * 0.5 + nOut.Y * 18.0);
                    DrawText(isLeftEdge ? "End 1" : "End 2", midPt.X, midPt.Y, edgeBrush, 10, true);
                }

                var hitEdge = new Line
                {
                    X1 = pA.X, Y1 = pA.Y,
                    X2 = pB.X, Y2 = pB.Y,
                    Stroke = Brushes.Transparent,
                    StrokeThickness = 14,
                    Cursor = Cursors.Hand,
                    ToolTip = $"Click to assign edge #{edgeIdx + 1} for {selectedItem.Layer} perpendicular offset"
                };
                hitEdge.MouseLeftButtonDown += (s, e) =>
                {
                    double midX = (a.X + b.X) * 0.5;
                    double midY = (a.Y + b.Y) * 0.5;
                    bool assignLeft = selectedItem.Direction == "Transverse"
                        ? (midY < centerY)
                        : (midX < centerX);

                    if (assignLeft)
                        selectedItem.AssignedEdgeLeftIndex = (selectedItem.AssignedEdgeLeftIndex == edgeIdx) ? -1 : edgeIdx;
                    else
                        selectedItem.AssignedEdgeRightIndex = (selectedItem.AssignedEdgeRightIndex == edgeIdx) ? -1 : edgeIdx;

                    RenderCurrentView();
                    DgRebarItems?.Items?.Refresh();
                    e.Handled = true;
                };
                DrawingCanvas.Children.Add(hitEdge);
            }
        }

        private static List<double> GetPlanDistributionCoords(PlankRebarConfigItem item, double distStart, double distEnd)
        {
            var coords = new List<double>();
            double len = Math.Max(0.0, distEnd - distStart);
            if (item.LayoutRule == "Single")
            {
                coords.Add((distStart + distEnd) * 0.5);
            }
            else if (item.LayoutRule == "Fixed Number")
            {
                int n = Math.Max(1, item.Quantity);
                if (n == 1 || len < 1.0)
                {
                    coords.Add((distStart + distEnd) * 0.5);
                }
                else
                {
                    double step = len / (n - 1);
                    for (int i = 0; i < n; i++) coords.Add(distStart + i * step);
                }
            }
            else if (item.LayoutRule == "Number with Spacing")
            {
                int n = Math.Max(1, item.Quantity);
                double sp = Math.Max(20.0, item.SpacingMm);
                for (int i = 0; i < n; i++) coords.Add(distStart + i * sp);
            }
            else
            {
                double sp = Math.Max(50.0, item.SpacingMm);
                int intervals = Math.Max(1, (int)Math.Ceiling(len / sp));
                double step = len / intervals;
                for (int i = 0; i <= intervals; i++) coords.Add(distStart + i * step);
            }
            return coords;
        }

        private void DrawPlanViewLayer(Func<double, double, Point> toCanvas, PlankRebarConfigItem item, Brush brush, bool isSelected)
        {
            var bottomPoly = (_model.PlanPolygon != null && _model.PlanPolygon.Count >= 3)
                ? _model.PlanPolygon
                : new List<PlankPoint2D>
                {
                    new PlankPoint2D(-_model.LengthMm / 2.0, -_model.WidthMm / 2.0),
                    new PlankPoint2D(_model.LengthMm / 2.0, -_model.WidthMm / 2.0),
                    new PlankPoint2D(_model.LengthMm / 2.0, _model.WidthMm / 2.0),
                    new PlankPoint2D(-_model.LengthMm / 2.0, _model.WidthMm / 2.0)
                };

            bool isTopLayer = item.Layer.StartsWith("T");
            bool useTopSteppedPoly = isTopLayer && _model.HasSteppedTop && _model.TopHighPlanPolygon != null && _model.TopHighPlanPolygon.Count >= 3;
            var targetPoly = useTopSteppedPoly
                ? _model.TopHighPlanPolygon!
                : bottomPoly;

            double thickness = isSelected ? 3.2 : 2.2;

            if (item.Layer == "Links")
            {
                bool isLongLink = item.Direction == "Longitudinal";
                double spanForDefault = isLongLink ? _model.LengthMm : _model.WidthMm;
                double rangeTotalMm = isLongLink ? _model.WidthMm : _model.LengthMm;

                var centers = (item.StirrupPositionsMm != null && item.StirrupPositionsMm.Count > 0)
                    ? item.StirrupPositionsMm
                    : new List<double> { -spanForDefault * 0.25, spanForDefault * 0.25 };
                double linkW = Math.Max(100.0, item.LinkWidthMm);
                var (safeStart, safeEnd) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, rangeTotalMm);

                var frames = new List<(double cx, double x1, double x2, double fStart, double fEnd)>();
                foreach (double cx in centers)
                {
                    double x1 = cx - linkW / 2.0;
                    double x2 = cx + linkW / 2.0;
                    double fStart = (isLongLink ? bottomPoly.Min(p => p.Y) : bottomPoly.Min(p => p.X)) + safeStart;
                    double fEnd = (isLongLink ? bottomPoly.Max(p => p.Y) : bottomPoly.Max(p => p.X)) - safeEnd;
                    if (IntersectScanlinePlan2D(bottomPoly, isLongLink, x1, out double r1A, out double r1B) &&
                        IntersectScanlinePlan2D(bottomPoly, isLongLink, x2, out double r2A, out double r2B))
                    {
                        fStart = Math.Max(r1A, r2A) + safeStart;
                        fEnd = Math.Min(r1B, r2B) - safeEnd;
                    }
                    if (fEnd - fStart < 30.0) continue;
                    frames.Add((cx, x1, x2, fStart, fEnd));
                }

                if (frames.Count > 0)
                {
                    double globalGridStart = frames.Min(f => f.fStart);
                    double spMm = Math.Max(50.0, item.SpacingMm);
                    var ghostColor = (brush is SolidColorBrush scb)
                        ? Color.FromArgb(isSelected ? (byte)95 : (byte)45, scb.Color.R, scb.Color.G, scb.Color.B)
                        : Color.FromArgb(55, 100, 110, 125);
                    var ghostBrush = new SolidColorBrush(ghostColor);
                    ghostBrush.Freeze();

                    foreach (var (cx, x1, x2, fStart, fEnd) in frames)
                    {
                        int kFirst = (int)Math.Ceiling((fStart - globalGridStart - 1e-3) / spMm);
                        double alignedStart = globalGridStart + Math.Max(0, kFirst) * spMm;
                        if (alignedStart > fEnd + 1e-3) alignedStart = fStart;
                        int barCount = (alignedStart <= fEnd + 1e-3)
                            ? Math.Max(1, (int)Math.Floor((fEnd - alignedStart + 1e-3) / spMm) + 1)
                            : 1;

                        for (int bi = 0; bi < barCount; bi++)
                        {
                            double pos = alignedStart + bi * spMm;
                            var gA = isLongLink ? toCanvas(x1, pos) : toCanvas(pos, x1);
                            var gB = isLongLink ? toCanvas(x2, pos) : toCanvas(pos, x2);
                            DrawLine(gA.X, gA.Y, gB.X, gB.Y, ghostBrush, 0.9);
                        }

                        double midPos = (fStart + fEnd) * 0.5;
                        var repA = isLongLink ? toCanvas(x1, midPos) : toCanvas(midPos, x1);
                        var repB = isLongLink ? toCanvas(x2, midPos) : toCanvas(midPos, x2);
                        AddClickablePlanBar(repA, repB, item, brush, thickness);

                        if (isSelected)
                        {
                            var dimA = isLongLink ? toCanvas(cx, fStart) : toCanvas(fStart, cx);
                            var dimB = isLongLink ? toCanvas(cx, fEnd) : toCanvas(fEnd, cx);
                            DrawInteractiveDimension(dimA, dimB,
                                fEnd - fStart, false,
                                val => { RenderCurrentView(); },
                                leaderOffset: 22.0, isVertical: isLongLink);
                        }
                    }
                }
                return;
            }

            double frac = GetStaggerFractionForPlan(item);

            if (item.Direction == "Transverse")
            {
                double uMin = useTopSteppedPoly ? targetPoly.Min(p => p.X) : Math.Min(targetPoly.Min(p => p.X), -_model.LengthMm / 2.0);
                double uMax = useTopSteppedPoly ? targetPoly.Max(p => p.X) : Math.Max(targetPoly.Max(p => p.X), _model.LengthMm / 2.0);
                if (isTopLayer && !useTopSteppedPoly && !_model.IsSkewedPlan)
                {
                    // Lớp T rải theo chiều dài: mốc đo là góc giao mặt trên - mặt vát mũi ở 2 đầu (không vát thì mặt đứng)
                    (uMin, uMax) = GetTopLayerReferenceEdgesAlongLength();
                }
                var (safeStartL, safeEndL) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, Math.Max(50.0, uMax - uMin));
                double distStart = uMin + safeStartL;
                double distEnd = uMax - safeEndL;
                double uRep = (distStart + distEnd) * 0.5;

                // Vẽ các thanh rải thực tế mờ để nhìn rõ vùng phủ
                var ghostColor = (brush is SolidColorBrush scb)
                    ? Color.FromArgb(isSelected ? (byte)95 : (byte)45, scb.Color.R, scb.Color.G, scb.Color.B)
                    : Color.FromArgb(55, 100, 110, 125);
                var ghostBrush = new SolidColorBrush(ghostColor);
                ghostBrush.Freeze();
                foreach (double uCoord in GetPlanDistributionCoords(item, distStart, distEnd))
                {
                    if (!IntersectScanlinePlan2D(targetPoly, true, uCoord, out double gVMin, out double gVMax)) continue;
                    double gY1 = gVMin - item.EndOffsetLeftMm;
                    double gY2 = gVMax + item.EndOffsetRightMm;
                    if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeLeftIndex, item.EndOffsetLeftMm, true, uCoord, out double gp1, out _, out _))
                        gY1 = gp1;
                    if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeRightIndex, item.EndOffsetRightMm, true, uCoord, out double gp2, out _, out _))
                        gY2 = gp2;
                    if (gY2 - gY1 > 20.0)
                    {
                        var gpA = toCanvas(uCoord, gY1);
                        var gpB = toCanvas(uCoord, gY2);
                        DrawLine(gpA.X, gpA.Y, gpB.X, gpB.Y, ghostBrush, 0.9);
                    }
                }

                // Cảnh báo vùng trống nếu là dải cuối của lớp và chưa phủ hết về biên phải
                var sameGroupLast = _rebarItems?.LastOrDefault(x => x.Layer == item.Layer && x.Direction == item.Direction);
                double expectedEndBound = uMax - item.EndOffsetMm;
                if (sameGroupLast == item && expectedEndBound - distEnd > 100.0)
                {
                    double midYGap = targetPoly.Average(p => p.Y);
                    var gapA = toCanvas(distEnd, midYGap);
                    var gapB = toCanvas(expectedEndBound, midYGap);
                    var warnBrush = new SolidColorBrush(Color.FromRgb(222, 53, 11));
                    warnBrush.Freeze();
                    DrawLine(gapA.X, gapA.Y, gapB.X, gapB.Y, warnBrush, 1.8, new DoubleCollection { 4, 3 });
                    DrawText($"Thiếu ~{expectedEndBound - distEnd:F0}mm", (gapA.X + gapB.X) * 0.5, gapA.Y - 14, warnBrush, 10, true);
                }

                if (!IntersectScanlinePlan2D(targetPoly, true, uRep, out double vMin, out double vMax))
                {
                    vMin = targetPoly.Min(p => p.Y);
                    vMax = targetPoly.Max(p => p.Y);
                }

                double barY1 = vMin - item.EndOffsetLeftMm;
                double barY2 = vMax + item.EndOffsetRightMm;
                PlankPoint2D foot1 = new PlankPoint2D(uRep, vMin);
                PlankPoint2D foot2 = new PlankPoint2D(uRep, vMax);
                bool vary1 = false, vary2 = false;

                if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeLeftIndex, item.EndOffsetLeftMm, true, uRep,
                    out double perpY1, out var f1, out vary1))
                {
                    barY1 = perpY1;
                    foot1 = f1;
                }
                if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeRightIndex, item.EndOffsetRightMm, true, uRep,
                    out double perpY2, out var f2, out vary2))
                {
                    barY2 = perpY2;
                    foot2 = f2;
                }

                var p1 = toCanvas(uRep, barY1);
                var p2 = toCanvas(uRep, barY2);
                AddClickablePlanBar(p1, p2, item, brush, thickness);

                // Label layer name next to representative bar
                DrawText(item.Layer + ((vary1 || vary2) ? " (Vary)" : ""), p1.X + 8, (p1.Y + p2.Y) * 0.5, brush, 10, true);

                if (isSelected)
                {
                    var pRange1 = toCanvas(distStart, (barY1 + barY2) * 0.5);
                    var pRange2 = toCanvas(distEnd, (barY1 + barY2) * 0.5);
                    DrawLine(pRange1.X, pRange1.Y, pRange2.X, pRange2.Y, new SolidColorBrush(Color.FromArgb(140, 255, 86, 48)), 1.4, new DoubleCollection { 4, 2 });

                    DrawInteractiveDimension(toCanvas(uMin, 0), toCanvas(distStart, 0),
                        item.StartOffsetMm, false,
                        val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -30.0, isVertical: false);

                    DrawInteractiveDimension(toCanvas(distEnd, 0), toCanvas(uMax, 0),
                        item.EndOffsetMm, false,
                        val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -30.0, isVertical: false);

                    DrawInteractiveDimension(toCanvas(foot1.X, foot1.Y), p1,
                        item.EndOffsetLeftMm, true,
                        val => { item.EndOffsetLeftMm = val; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -30.0, isVertical: true);

                    if (vary1 && TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeLeftIndex, 0.0, true, uRep, out double edgeY1, out _, out _))
                    {
                        double axial1 = edgeY1 - barY1;
                        double cosA1 = Math.Max(0.05, Math.Abs(GetEdgeOutwardNormal2D(targetPoly, item.AssignedEdgeLeftIndex).Y));
                        DrawInteractiveDimension(toCanvas(uRep, edgeY1), p1,
                            axial1, true,
                            val => { item.EndOffsetLeftMm = val * cosA1; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                            leaderOffset: 35.0, isVertical: true);
                    }

                    DrawInteractiveDimension(toCanvas(foot2.X, foot2.Y), p2,
                        item.EndOffsetRightMm, true,
                        val => { item.EndOffsetRightMm = val; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 30.0, isVertical: true);

                    if (vary2 && TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeRightIndex, 0.0, true, uRep, out double edgeY2, out _, out _))
                    {
                        double axial2 = barY2 - edgeY2;
                        double cosA2 = Math.Max(0.05, Math.Abs(GetEdgeOutwardNormal2D(targetPoly, item.AssignedEdgeRightIndex).Y));
                        DrawInteractiveDimension(toCanvas(uRep, edgeY2), p2,
                            axial2, true,
                            val => { item.EndOffsetRightMm = val * cosA2; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                            leaderOffset: -35.0, isVertical: true);
                    }
                }
            }
            else
            {
                double vMin = useTopSteppedPoly ? targetPoly.Min(p => p.Y) : Math.Min(targetPoly.Min(p => p.Y), -_model.WidthMm / 2.0);
                double vMax = useTopSteppedPoly ? targetPoly.Max(p => p.Y) : Math.Max(targetPoly.Max(p => p.Y), _model.WidthMm / 2.0);
                if (isTopLayer && !useTopSteppedPoly && !_model.IsSkewedPlan)
                {
                    // Lớp T: lùi đầu/cuối rải đo từ góc giao mặt trên - mặt vát của mặt cắt ngang (không vát thì mặt đứng)
                    var (refL, refR, _, _) = GetTopLayerReferenceEdges(_model.CrossSectionPolygon);
                    vMin = refL;
                    vMax = refR;
                }
                var (safeStartW, safeEndW) = PlankRebarConfigItem.GetEffectiveOffsets(item, _rebarItems, Math.Max(50.0, vMax - vMin));
                double distStart = vMin + safeStartW;
                double distEnd = vMax - safeEndW;
                double vRep = (distStart + distEnd) * 0.5;

                // Vẽ các thanh rải thực tế mờ để nhìn rõ vùng phủ
                var ghostColor = (brush is SolidColorBrush scb)
                    ? Color.FromArgb(isSelected ? (byte)95 : (byte)45, scb.Color.R, scb.Color.G, scb.Color.B)
                    : Color.FromArgb(55, 100, 110, 125);
                var ghostBrush = new SolidColorBrush(ghostColor);
                ghostBrush.Freeze();
                foreach (double vCoord in GetPlanDistributionCoords(item, distStart, distEnd))
                {
                    if (!IntersectScanlinePlan2D(targetPoly, false, vCoord, out double gUMin, out double gUMax)) continue;
                    double gX1 = gUMin - item.EndOffsetLeftMm;
                    double gX2 = gUMax + item.EndOffsetRightMm;
                    if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeLeftIndex, item.EndOffsetLeftMm, false, vCoord, out double gp1, out _, out _))
                        gX1 = gp1;
                    if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeRightIndex, item.EndOffsetRightMm, false, vCoord, out double gp2, out _, out _))
                        gX2 = gp2;
                    if (gX2 - gX1 > 20.0)
                    {
                        var gpA = toCanvas(gX1, vCoord);
                        var gpB = toCanvas(gX2, vCoord);
                        DrawLine(gpA.X, gpA.Y, gpB.X, gpB.Y, ghostBrush, 0.9);
                    }
                }

                // Cảnh báo vùng trống nếu là dải cuối của lớp và chưa phủ hết về biên trên
                var sameGroupLast = _rebarItems?.LastOrDefault(x => x.Layer == item.Layer && x.Direction == item.Direction);
                double expectedEndBound = vMax - item.EndOffsetMm;
                if (sameGroupLast == item && expectedEndBound - distEnd > 100.0)
                {
                    double midXGap = targetPoly.Average(p => p.X);
                    var gapA = toCanvas(midXGap, distEnd);
                    var gapB = toCanvas(midXGap, expectedEndBound);
                    var warnBrush = new SolidColorBrush(Color.FromRgb(222, 53, 11));
                    warnBrush.Freeze();
                    DrawLine(gapA.X, gapA.Y, gapB.X, gapB.Y, warnBrush, 1.8, new DoubleCollection { 4, 3 });
                    DrawText($"Thiếu ~{expectedEndBound - distEnd:F0}mm", gapA.X + 8, (gapA.Y + gapB.Y) * 0.5, warnBrush, 10, true);
                }

                if (!IntersectScanlinePlan2D(targetPoly, false, vRep, out double uMin, out double uMax))
                {
                    uMin = targetPoly.Min(p => p.X);
                    uMax = targetPoly.Max(p => p.X);
                }

                double barX1 = uMin - item.EndOffsetLeftMm;
                double barX2 = uMax + item.EndOffsetRightMm;
                PlankPoint2D foot1 = new PlankPoint2D(uMin, vRep);
                PlankPoint2D foot2 = new PlankPoint2D(uMax, vRep);
                bool vary1 = false, vary2 = false;

                if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeLeftIndex, item.EndOffsetLeftMm, false, vRep,
                    out double perpX1, out var f1, out vary1))
                {
                    barX1 = perpX1;
                    foot1 = f1;
                }
                if (TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeRightIndex, item.EndOffsetRightMm, false, vRep,
                    out double perpX2, out var f2, out vary2))
                {
                    barX2 = perpX2;
                    foot2 = f2;
                }

                var p1 = toCanvas(barX1, vRep);
                var p2 = toCanvas(barX2, vRep);
                AddClickablePlanBar(p1, p2, item, brush, thickness);

                DrawText(item.Layer + ((vary1 || vary2) ? " (Vary)" : ""), (p1.X + p2.X) * 0.5, p1.Y - 12, brush, 10, true);

                if (isSelected)
                {
                    var pRange1 = toCanvas((barX1 + barX2) * 0.5, distStart);
                    var pRange2 = toCanvas((barX1 + barX2) * 0.5, distEnd);
                    DrawLine(pRange1.X, pRange1.Y, pRange2.X, pRange2.Y, new SolidColorBrush(Color.FromArgb(140, 255, 86, 48)), 1.4, new DoubleCollection { 4, 2 });

                    DrawInteractiveDimension(toCanvas(0, vMin), toCanvas(0, distStart),
                        item.StartOffsetMm, false,
                        val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -30.0, isVertical: true);

                    DrawInteractiveDimension(toCanvas(0, distEnd), toCanvas(0, vMax),
                        item.EndOffsetMm, false,
                        val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: -30.0, isVertical: true);

                    DrawInteractiveDimension(toCanvas(foot1.X, foot1.Y), p1,
                        item.EndOffsetLeftMm, true,
                        val => { item.EndOffsetLeftMm = val; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 25.0, isVertical: false);

                    if (vary1 && TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeLeftIndex, 0.0, false, vRep, out double edgeX1, out _, out _))
                    {
                        double axial1 = edgeX1 - barX1;
                        double cosA1 = Math.Max(0.05, Math.Abs(GetEdgeOutwardNormal2D(targetPoly, item.AssignedEdgeLeftIndex).X));
                        DrawInteractiveDimension(toCanvas(edgeX1, vRep), p1,
                            axial1, true,
                            val => { item.EndOffsetLeftMm = val * cosA1; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                            leaderOffset: -30.0, isVertical: false);
                    }

                    DrawInteractiveDimension(toCanvas(foot2.X, foot2.Y), p2,
                        item.EndOffsetRightMm, true,
                        val => { item.EndOffsetRightMm = val; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                        leaderOffset: 25.0, isVertical: false);

                    if (vary2 && TryComputePerpOffsetEdgeBarEnd(targetPoly, item.AssignedEdgeRightIndex, 0.0, false, vRep, out double edgeX2, out _, out _))
                    {
                        double axial2 = barX2 - edgeX2;
                        double cosA2 = Math.Max(0.05, Math.Abs(GetEdgeOutwardNormal2D(targetPoly, item.AssignedEdgeRightIndex).X));
                        DrawInteractiveDimension(toCanvas(edgeX2, vRep), p2,
                            axial2, true,
                            val => { item.EndOffsetRightMm = val * cosA2; RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                            leaderOffset: -30.0, isVertical: false);
                    }
                }
            }
        }

        private void DrawPlanRangeHighlight(Func<double, double, Point> toCanvas, PlankRebarConfigItem item)
        {
            double hl = _model.LengthMm / 2.0;
            double hw = _model.WidthMm / 2.0;

            double x1 = item.Direction == "Longitudinal" ? -hl + item.StartOffsetMm : -hl;
            double x2 = item.Direction == "Longitudinal" ? hl - item.EndOffsetMm : hl;
            double y1 = item.Direction == "Transverse" ? -hw + item.StartOffsetMm : -hw;
            double y2 = item.Direction == "Transverse" ? hw - item.EndOffsetMm : hw;

            var pt1 = toCanvas(x1, y1);
            var pt2 = toCanvas(x2, y2);

            var rect = new Rectangle
            {
                Width = Math.Abs(pt2.X - pt1.X),
                Height = Math.Abs(pt1.Y - pt2.Y),
                Fill = new SolidColorBrush(Color.FromArgb(40, 255, 86, 48)),
                Stroke = new SolidColorBrush(Color.FromRgb(255, 86, 48)),
                StrokeThickness = 1.2,
                StrokeDashArray = new DoubleCollection { 4, 2 }
            };
            Canvas.SetLeft(rect, Math.Min(pt1.X, pt2.X));
            Canvas.SetTop(rect, Math.Min(pt1.Y, pt2.Y));
            DrawingCanvas.Children.Add(rect);

            // Dim tương tác StartOffsetMm & EndOffsetMm trên mặt bằng
            if (item.Direction == "Longitudinal")
            {
                DrawInteractiveDimension(toCanvas(-hl, (y1 + y2) / 2.0), toCanvas(x1, (y1 + y2) / 2.0),
                    item.StartOffsetMm, false,
                    val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: -25.0, isVertical: false);

                DrawInteractiveDimension(toCanvas(x2, (y1 + y2) / 2.0), toCanvas(hl, (y1 + y2) / 2.0),
                    item.EndOffsetMm, false,
                    val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: -25.0, isVertical: false);
            }
            else
            {
                DrawInteractiveDimension(toCanvas((x1 + x2) / 2.0, -hw), toCanvas((x1 + x2) / 2.0, y1),
                    item.StartOffsetMm, false,
                    val => { item.StartOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: -25.0, isVertical: true);

                DrawInteractiveDimension(toCanvas((x1 + x2) / 2.0, y2), toCanvas((x1 + x2) / 2.0, hw),
                    item.EndOffsetMm, false,
                    val => { item.EndOffsetMm = Math.Max(0.0, val); RenderCurrentView(); DgRebarItems?.Items?.Refresh(); },
                    leaderOffset: -25.0, isVertical: true);
            }
        }

        private void DrawBackgroundGrid()
        {
            double w = CanvasContainer.ActualWidth;
            double h = CanvasContainer.ActualHeight;
            if (w < 10 || h < 10) return;

            var gridBrush = new SolidColorBrush(Color.FromArgb(30, 9, 30, 66));
            gridBrush.Freeze();

            double step = 50 * _zoom;
            if (step < 20) step *= 5;
            if (step > 200) step /= 2;

            double startX = _panOffset.X % step;
            for (double x = startX; x < w; x += step)
            {
                var line = new Line
                {
                    X1 = x, Y1 = 0, X2 = x, Y2 = h,
                    Stroke = gridBrush, StrokeThickness = 0.5
                };
                DrawingCanvas.Children.Add(line);
            }

            double startY = _panOffset.Y % step;
            for (double y = startY; y < h; y += step)
            {
                var line = new Line
                {
                    X1 = 0, Y1 = y, X2 = w, Y2 = y,
                    Stroke = gridBrush, StrokeThickness = 0.5
                };
                DrawingCanvas.Children.Add(line);
            }
        }

        private void DrawCenterLines(double dimW, double dimH)
        {
            var dashBrush = new SolidColorBrush(Color.FromArgb(140, 107, 119, 140));
            dashBrush.Freeze();

            double cx = _panOffset.X;
            double topY = _panOffset.Y - (dimH / 2.0 + 30) * _zoom;
            double botY = _panOffset.Y + (dimH / 2.0 + 30) * _zoom;

            var vCenterLine = new Line
            {
                X1 = cx, Y1 = topY, X2 = cx, Y2 = botY,
                Stroke = dashBrush, StrokeThickness = 1.0,
                StrokeDashArray = new DoubleCollection { 10, 4, 2, 4 }
            };
            DrawingCanvas.Children.Add(vCenterLine);
        }

        private void DrawDimensions(List<PlankPoint2D> polygon, double dimW, double dimH)
        {
            var dimBrush = new SolidColorBrush(Color.FromRgb(23, 43, 77));
            dimBrush.Freeze();

            double leftX = _panOffset.X - (dimW / 2.0) * _zoom;
            double rightX = _panOffset.X + (dimW / 2.0) * _zoom;
            double bottomY = _panOffset.Y + (dimH / 2.0) * _zoom;
            double topY = _panOffset.Y - (dimH / 2.0) * _zoom;

            double dimLineY = bottomY + 35;
            DrawLine(leftX, bottomY + 5, leftX, dimLineY + 8, dimBrush, 0.8);
            DrawLine(rightX, bottomY + 5, rightX, dimLineY + 8, dimBrush, 0.8);
            DrawLine(leftX, dimLineY, rightX, dimLineY, dimBrush, 1.0);
            DrawTick(leftX, dimLineY, dimBrush);
            DrawTick(rightX, dimLineY, dimBrush);
            DrawText($"{dimW:F0}", (leftX + rightX) / 2.0, dimLineY + 5, dimBrush, 11, true);

            double dimLineX = rightX + 35;
            DrawLine(rightX + 5, topY, dimLineX + 8, topY, dimBrush, 0.8);
            DrawLine(rightX + 5, bottomY, dimLineX + 8, bottomY, dimBrush, 0.8);
            DrawLine(dimLineX, topY, dimLineX, bottomY, dimBrush, 1.0);
            DrawTick(dimLineX, topY, dimBrush);
            DrawTick(dimLineX, bottomY, dimBrush);
            DrawText($"{dimH:F0}", dimLineX + 8, (topY + bottomY) / 2.0 - 8, dimBrush, 11, false);
        }

        private void DrawLine(double x1, double y1, double x2, double y2, Brush brush, double thickness, DoubleCollection? dashArray = null)
        {
            var line = new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = brush, StrokeThickness = thickness
            };
            if (dashArray != null)
            {
                line.StrokeDashArray = dashArray;
            }
            DrawingCanvas.Children.Add(line);
        }

        private void DrawTick(double x, double y, Brush brush)
        {
            double s = 4.0;
            var tick = new Line
            {
                X1 = x - s, Y1 = y + s, X2 = x + s, Y2 = y - s,
                Stroke = brush, StrokeThickness = 1.4
            };
            DrawingCanvas.Children.Add(tick);
        }

        private void DrawText(string text, double x, double y, Brush brush, double fontSize, bool centerH)
        {
            var tb = new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Segoe UI")
            };

            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double renderX = centerH ? x - tb.DesiredSize.Width / 2.0 : x;

            Canvas.SetLeft(tb, renderX);
            Canvas.SetTop(tb, y);
            DrawingCanvas.Children.Add(tb);
        }

        #endregion


        #region Tương Tác Chuột (Pan & Zoom)

        private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled) return;
            if (_isPickStirrupBarsMode && e.ChangedButton == MouseButton.Right)
            {
                ExitPickStirrupBarsMode();
                e.Handled = true;
                return;
            }
            // Chỉ chuột giữa mới pan view; chuột trái dành cho chọn thép
            if (e.ChangedButton == MouseButton.Middle)
            {
                _isPanning = true;
                _lastMousePosition = e.GetPosition(CanvasContainer);
                CanvasContainer.CaptureMouse();
                Cursor = Cursors.SizeAll;
            }
        }

        private void Canvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isPanning)
            {
                var currentPos = e.GetPosition(CanvasContainer);
                var delta = currentPos - _lastMousePosition;
                _panOffset.X += delta.X;
                _panOffset.Y += delta.Y;
                _lastMousePosition = currentPos;

                RenderCurrentView();
            }
        }

        private void Canvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isPanning)
            {
                _isPanning = false;
                CanvasContainer.ReleaseMouseCapture();
                Cursor = Cursors.Arrow;
            }
        }

        private void Canvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            double factor = e.Delta > 0 ? 1.15 : 0.87;
            var mousePos = e.GetPosition(CanvasContainer);

            _panOffset.X = mousePos.X + (_panOffset.X - mousePos.X) * factor;
            _panOffset.Y = mousePos.Y + (_panOffset.Y - mousePos.Y) * factor;
            _zoom *= factor;

            RenderCurrentView();
        }

        private void BtnResetZoom_Click(object sender, RoutedEventArgs e)
        {
            ResetZoomAndFit();
        }

        #endregion


        #region Bảng Rebar Panel - Quản Lý Thêm/Xóa/Chọn

        private void DgRebarItems_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RenderCurrentView();
        }

        private void DgRebarItems_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (_interleavePatternB1 != "User") SyncInterleavePattern("B1");
                if (_interleavePatternB2 != "User") SyncInterleavePattern("B2");
                RenderCurrentView();
                DgRebarItems?.Items?.Refresh();
            }));
        }

        private void BtnAddRebarItem_Click(object sender, RoutedEventArgs e)
        {
            var selectedItem = DgRebarItems.SelectedItem as PlankRebarConfigItem;
            string targetLayer = selectedItem?.Layer ?? "B2";

            var newItem = new PlankRebarConfigItem
            {
                Layer = targetLayer,
                RebarTypeName = selectedItem?.RebarTypeName ?? "B20",
                DiameterMm = selectedItem?.DiameterMm ?? 20,
                Direction = selectedItem?.Direction ?? "Longitudinal",
                LayoutRule = "Maximum Spacing",
                SpacingMm = selectedItem?.SpacingMm ?? 150,
                // Lớp T: mặc định lùi đầu/cuối rải = cover + đường kính / 2 (đo từ góc vát / mặt đứng)
                StartOffsetMm = targetLayer.StartsWith("T") ? _coverSide + (selectedItem?.DiameterMm ?? 20) / 2.0 : 50,
                EndOffsetMm = targetLayer.StartsWith("T") ? _coverSide + (selectedItem?.DiameterMm ?? 20) / 2.0 : 50,
                EndOffsetLeftMm = -50,
                EndOffsetRightMm = -50,
                HookTypeLeft = "None",
                HookLengthLeftMm = 0,
                HookTypeRight = "None",
                HookLengthRightMm = 0
            };

            AttachItemEvents(newItem);

            // Tìm vị trí chèn để các dòng luôn được gom nhóm và sắp xếp theo Layer (B1 -> B2 -> B3 -> Links -> T1 -> T2 -> T3)
            int targetOrder = PlankRebarConfigItem.GetLayerOrderIndex(newItem.Layer);
            int insertIdx = -1;
            for (int i = _rebarItems.Count - 1; i >= 0; i--)
            {
                if (PlankRebarConfigItem.GetLayerOrderIndex(_rebarItems[i].Layer) <= targetOrder)
                {
                    insertIdx = i + 1;
                    break;
                }
            }

            if (insertIdx < 0) insertIdx = 0;
            if (insertIdx >= _rebarItems.Count)
                _rebarItems.Add(newItem);
            else
                _rebarItems.Insert(insertIdx, newItem);

            DgRebarItems.SelectedItem = newItem;
            RenderCurrentView();
        }

        private void BtnDeleteRebarItem_Click(object sender, RoutedEventArgs e)
        {
            if (DgRebarItems.SelectedItem is PlankRebarConfigItem selected)
            {
                _rebarItems.Remove(selected);
                RenderCurrentView();
            }
        }

        private PlankDrawingSettings _drawingSettings = PlankDrawingSettings.Load();
        private List<string> _allSectionViewTemplates = new() { "Not applied" };
        private bool _isUpdatingTemplateFilter = false;

        private void PopulateDrawingSettingsOptions()
        {
            if (_doc == null) return;
            try
            {
                // 1. Section & Detail View Family Types
                var sectionTypes = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.ViewFamilyType))
                    .Cast<Autodesk.Revit.DB.ViewFamilyType>()
                    .Where(vft => vft.ViewFamily == Autodesk.Revit.DB.ViewFamily.Section ||
                                  vft.ViewFamily == Autodesk.Revit.DB.ViewFamily.Detail)
                    .Select(vft => $"{vft.Name} [{(vft.ViewFamily == Autodesk.Revit.DB.ViewFamily.Detail ? "Detail" : "Section")}]")
                    .OrderBy(n => n)
                    .ToList();

                CboSectionViewType.ItemsSource = sectionTypes;
                if (!string.IsNullOrEmpty(_drawingSettings.SectionTypeName))
                {
                    var matchedType = sectionTypes.FirstOrDefault(t =>
                        t == _drawingSettings.SectionTypeName ||
                        t.StartsWith(_drawingSettings.SectionTypeName + " [", StringComparison.Ordinal));
                    if (matchedType != null)
                        CboSectionViewType.SelectedItem = matchedType;
                    else if (sectionTypes.Count > 0)
                        CboSectionViewType.SelectedIndex = 0;
                }
                else if (sectionTypes.Count > 0)
                {
                    CboSectionViewType.SelectedIndex = 0;
                }

                // 2. View Scale (mặc định 1:25)
                int defaultScale = _drawingSettings.Scale > 0 ? _drawingSettings.Scale : 25;
                SelectOrAddScaleItem(defaultScale);

                // 3. Far Clip Depth (mặc định 500mm)
                TxtFarClipOffset.Text = _drawingSettings.FarClipDepthMm > 0
                    ? _drawingSettings.FarClipDepthMm.ToString("F0")
                    : "500";

                // 4. Section View Template (gom chung 1 ô + Not applied + Live Search)
                var viewTemplates = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.View))
                    .Cast<Autodesk.Revit.DB.View>()
                    .Where(v => v.IsTemplate)
                    .Select(v => v.Name)
                    .Distinct()
                    .OrderBy(n => n)
                    .ToList();

                _allSectionViewTemplates = new List<string> { "Not applied" };
                _allSectionViewTemplates.AddRange(viewTemplates);

                _isUpdatingTemplateFilter = true;
                CboSectionViewTemplate.ItemsSource = _allSectionViewTemplates.ToList();
                string? savedTpl = _drawingSettings.SectionViewTemplateName
                    ?? _drawingSettings.ViewTemplateLongName
                    ?? _drawingSettings.ViewTemplateCrossName;
                if (!string.IsNullOrEmpty(savedTpl) && _allSectionViewTemplates.Contains(savedTpl))
                {
                    CboSectionViewTemplate.SelectedItem = savedTpl;
                    CboSectionViewTemplate.Text = savedTpl;
                }
                else
                {
                    CboSectionViewTemplate.SelectedIndex = 0;
                    CboSectionViewTemplate.Text = "Not applied";
                }
                _isUpdatingTemplateFilter = false;
                ApplySectionViewTemplateState(CboSectionViewTemplate.SelectedItem as string);

                // 4b. Plan View Template (mặt bằng thép)
                CboPlanViewTemplate.ItemsSource = _allSectionViewTemplates.ToList();
                string? savedPlanTpl = _drawingSettings.PlanViewTemplateName;
                CboPlanViewTemplate.SelectedItem = !string.IsNullOrEmpty(savedPlanTpl) && _allSectionViewTemplates.Contains(savedPlanTpl)
                    ? savedPlanTpl : "Not applied";

                // 5. Dimension Types
                var dimTypes = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.DimensionType))
                    .Cast<Autodesk.Revit.DB.DimensionType>()
                    .Where(dt => dt.StyleType == Autodesk.Revit.DB.DimensionStyleType.Linear)
                    .Select(dt => dt.Name)
                    .OrderBy(n => n)
                    .ToList();

                CboDimensionType.ItemsSource = dimTypes;
                if (!string.IsNullOrEmpty(_drawingSettings.DimTypeName) && dimTypes.Contains(_drawingSettings.DimTypeName))
                {
                    CboDimensionType.SelectedItem = _drawingSettings.DimTypeName;
                }
                else if (dimTypes.Count > 0)
                {
                    CboDimensionType.SelectedIndex = 0;
                }

                // 6. Checkboxes
                ChkDimEndOffsets.IsChecked = _drawingSettings.DimEndOffsets;
                ChkDimHooks.IsChecked = _drawingSettings.DimHooks;

                // 7. Rebar Tags
                var tagNames = PlankRebarTagService.GetRebarTagSymbols(_doc)
                    .Select(PlankRebarTagService.GetTagDisplayName)
                    .ToList();
                SetupTagCombo(CboDotTagType, tagNames, _drawingSettings.DotTagTypeName);
                SetupTagCombo(CboBarTagType, tagNames, _drawingSettings.BarTagTypeName);
                SetupTagCombo(CboLinkTagType, tagNames, _drawingSettings.LinkTagTypeName ?? _drawingSettings.BarTagTypeName);
                SetupTagCombo(CboMraType, PlankPlanViewService.GetRebarMraTypeNames(_doc), _drawingSettings.MraTypeName);
                SetupTagCombo(CboPlanSingleTagType, tagNames, _drawingSettings.PlanSingleTagTypeName);
                SetupTagCombo(CboPlanLinkMraType, PlankPlanViewService.GetRebarMraTypeNames(_doc), _drawingSettings.PlanLinkMraTypeName);
                SetupTagCombo(CboPlanLinkTagType, tagNames, _drawingSettings.PlanLinkTagTypeName);
                var lineStyleNames = new List<string> { NoExtLineItem };
                lineStyleNames.AddRange(PlankPlanViewService.GetLineStyleNames(_doc));
                SetupTagCombo(CboPlanExtLineStyle, lineStyleNames, _drawingSettings.PlanExtLineStyleName); // không lưu -> Not applied
                SelectComboByContentOrTag(CboDotTagMode, _drawingSettings.DotTagMode ?? "Cycle");
                ChkCreateRebarTags.IsChecked = _drawingSettings.CreateRebarTags;

                // 8. Rebar Info (Layer / Shape parameters)
                var paramNames = new List<string> { RebarInfoNone };
                paramNames.AddRange(PlankRebarCreationService.GetRebarTextParameterNames(_doc));
                SetupParamCombo(CboLayerParam, paramNames, _drawingSettings.LayerParamName);
                SetupParamCombo(CboShapeParam, paramNames, _drawingSettings.ShapeParamName);
                SetupParamCombo(CboCombinedParam, paramNames, _drawingSettings.CombinedParamName);
                SelectComboByContentOrTag(CboRebarInfoMode, _drawingSettings.RebarInfoMode ?? "Separate");
                ApplyRebarInfoModeVisibility();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PopulateDrawingSettingsOptions] Error: {ex}");
            }
        }

        private const string RebarInfoNone = "<None>";

        private static void SetupParamCombo(ComboBox? combo, List<string> names, string? saved)
        {
            if (combo == null) return;
            combo.ItemsSource = names;
            combo.SelectedItem = (!string.IsNullOrEmpty(saved) && names.Contains(saved)) ? saved : RebarInfoNone;
        }

        private static string? ParamFromCombo(ComboBox? combo)
        {
            string? v = combo?.SelectedItem as string;
            return string.IsNullOrEmpty(v) || v == RebarInfoNone ? null : v;
        }

        private void ApplyRebarInfoModeVisibility()
        {
            if (GridRebarInfoSeparate == null || PanelRebarInfoCombined == null) return;
            bool combined = string.Equals((CboRebarInfoMode?.SelectedItem as ComboBoxItem)?.Tag?.ToString(), "Combined", StringComparison.Ordinal);
            GridRebarInfoSeparate.Visibility = combined ? Visibility.Collapsed : Visibility.Visible;
            PanelRebarInfoCombined.Visibility = combined ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CboRebarInfoMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ApplyRebarInfoModeVisibility();
        }

        private const string NoExtLineItem = "Not applied";

        private static void SetupTagCombo(ComboBox? combo, List<string> names, string? saved)
        {
            if (combo == null) return;
            combo.ItemsSource = names;
            if (!string.IsNullOrEmpty(saved) && names.Contains(saved))
                combo.SelectedItem = saved;
            else if (names.Count > 0)
                combo.SelectedIndex = 0;
        }

        private void SelectOrAddScaleItem(int scaleValue)
        {
            if (CboViewScale == null) return;
            string targetScale = $"1:{scaleValue}";
            foreach (ComboBoxItem item in CboViewScale.Items)
            {
                if (item.Content?.ToString() == targetScale)
                {
                    CboViewScale.SelectedItem = item;
                    return;
                }
            }
            var customItem = new ComboBoxItem { Content = targetScale };
            CboViewScale.Items.Add(customItem);
            CboViewScale.SelectedItem = customItem;
        }

        private void ApplySectionViewTemplateState(string? templateName)
        {
            if (CboViewScale == null || TxtFarClipOffset == null) return;

            bool hasTemplate = !string.IsNullOrWhiteSpace(templateName)
                && !string.Equals(templateName, "Not applied", StringComparison.OrdinalIgnoreCase)
                && _doc != null;

            if (!hasTemplate)
            {
                CboViewScale.IsEnabled = true;
                TxtFarClipOffset.IsEnabled = true;
                SelectOrAddScaleItem(_drawingSettings.Scale > 0 ? _drawingSettings.Scale : 25);
                TxtFarClipOffset.Text = _drawingSettings.FarClipDepthMm > 0
                    ? _drawingSettings.FarClipDepthMm.ToString("F0")
                    : "500";
                return;
            }

            CboViewScale.IsEnabled = false;
            TxtFarClipOffset.IsEnabled = false;

            try
            {
                var vt = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.View))
                    .Cast<Autodesk.Revit.DB.View>()
                    .FirstOrDefault(v => v.IsTemplate && string.Equals(v.Name, templateName, StringComparison.Ordinal));
                if (vt != null)
                {
                    if (vt.Scale > 0)
                        SelectOrAddScaleItem(vt.Scale);

                    var fcParam = vt.get_Parameter(Autodesk.Revit.DB.BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                    if (fcParam != null && fcParam.HasValue)
                    {
                        double mm = Math.Round(fcParam.AsDouble() * 304.8);
                        if (mm > 0) TxtFarClipOffset.Text = mm.ToString("F0");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ApplySectionViewTemplateState] Error: {ex}");
            }
        }

        private void CboSectionViewTemplate_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingTemplateFilter) return;
            string? selected = CboSectionViewTemplate?.SelectedItem as string;
            if (!string.IsNullOrEmpty(selected))
            {
                ApplySectionViewTemplateState(selected);
            }
        }

        private void CboSectionViewTemplate_PreviewKeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Enter || e.Key == Key.Escape || e.Key == Key.Tab)
                return;
            if (_isUpdatingTemplateFilter || CboSectionViewTemplate == null) return;

            string query = CboSectionViewTemplate.Text ?? string.Empty;
            var filtered = string.IsNullOrWhiteSpace(query)
                ? _allSectionViewTemplates.ToList()
                : _allSectionViewTemplates
                    .Where(t => t.IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();

            _isUpdatingTemplateFilter = true;
            var tb = CboSectionViewTemplate.Template?.FindName("PART_EditableTextBox", CboSectionViewTemplate) as TextBox;
            int caret = tb?.CaretIndex ?? query.Length;
            CboSectionViewTemplate.ItemsSource = filtered;
            CboSectionViewTemplate.Text = query;
            if (tb != null) tb.CaretIndex = Math.Min(caret, query.Length);
            CboSectionViewTemplate.IsDropDownOpen = filtered.Count > 0;
            _isUpdatingTemplateFilter = false;

            if (string.IsNullOrWhiteSpace(query) || string.Equals(query.Trim(), "Not applied", StringComparison.OrdinalIgnoreCase))
            {
                ApplySectionViewTemplateState("Not applied");
            }
            else
            {
                var exact = _allSectionViewTemplates.FirstOrDefault(t => string.Equals(t, query.Trim(), StringComparison.OrdinalIgnoreCase));
                if (exact != null) ApplySectionViewTemplateState(exact);
            }
        }

        private void CboSectionViewTemplate_LostFocus(object sender, RoutedEventArgs e)
        {
            if (CboSectionViewTemplate == null || _isUpdatingTemplateFilter) return;
            string text = (CboSectionViewTemplate.Text ?? string.Empty).Trim();
            string matched = _allSectionViewTemplates.FirstOrDefault(t => string.Equals(t, text, StringComparison.OrdinalIgnoreCase))
                ?? "Not applied";

            _isUpdatingTemplateFilter = true;
            CboSectionViewTemplate.ItemsSource = _allSectionViewTemplates.ToList();
            CboSectionViewTemplate.SelectedItem = matched;
            CboSectionViewTemplate.Text = matched;
            _isUpdatingTemplateFilter = false;
            ApplySectionViewTemplateState(matched);
        }

        private PlankDrawingSettings GetDrawingSettingsFromUi()
        {
            var settings = new PlankDrawingSettings();
            if (CboSectionViewType?.SelectedItem is string secType)
                settings.SectionTypeName = secType;

            if (CboDimensionType?.SelectedItem is string dimType)
                settings.DimTypeName = dimType;

            string? tplText = (CboSectionViewTemplate?.SelectedItem as string) ?? CboSectionViewTemplate?.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(tplText) && !string.Equals(tplText, "Not applied", StringComparison.OrdinalIgnoreCase))
            {
                settings.SectionViewTemplateName = tplText;
                settings.ViewTemplateLongName = tplText;
                settings.ViewTemplateCrossName = tplText;
            }

            if (CboPlanViewTemplate?.SelectedItem is string planTpl &&
                !string.Equals(planTpl, "Not applied", StringComparison.OrdinalIgnoreCase))
                settings.PlanViewTemplateName = planTpl;

            if (CboViewScale?.SelectedItem is ComboBoxItem scaleItem && scaleItem.Content is string scaleStr)
            {
                var parts = scaleStr.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[1].Trim(), out int scale))
                    settings.Scale = scale;
            }

            if (double.TryParse(TxtFarClipOffset?.Text, out double fcd) && fcd > 0)
                settings.FarClipDepthMm = fcd;

            settings.DimEndOffsets = ChkDimEndOffsets?.IsChecked == true;
            settings.DimHooks = ChkDimHooks?.IsChecked == true;

            settings.CreateRebarTags = ChkCreateRebarTags?.IsChecked == true;
            settings.DotTagTypeName = CboDotTagType?.SelectedItem as string;
            settings.BarTagTypeName = CboBarTagType?.SelectedItem as string;
            settings.LinkTagTypeName = CboLinkTagType?.SelectedItem as string;
            settings.MraTypeName = CboMraType?.SelectedItem as string;
            settings.PlanSingleTagTypeName = CboPlanSingleTagType?.SelectedItem as string;
            settings.PlanLinkMraTypeName = CboPlanLinkMraType?.SelectedItem as string;
            settings.PlanLinkTagTypeName = CboPlanLinkTagType?.SelectedItem as string;
            string? extStyle = CboPlanExtLineStyle?.SelectedItem as string;
            settings.PlanExtLineStyleName = extStyle == NoExtLineItem ? null : extStyle;
            settings.DotTagMode = (CboDotTagMode?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Cycle";

            settings.RebarInfoMode = (CboRebarInfoMode?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Separate";
            settings.LayerParamName = ParamFromCombo(CboLayerParam);
            settings.ShapeParamName = ParamFromCombo(CboShapeParam);
            settings.CombinedParamName = ParamFromCombo(CboCombinedParam);

            return settings;
        }

        private static void SelectComboByContentOrTag(ComboBox? combo, string value)
        {
            if (combo == null || string.IsNullOrWhiteSpace(value)) return;
            foreach (var obj in combo.Items)
            {
                if (obj is ComboBoxItem cbi)
                {
                    string? tag = cbi.Tag?.ToString();
                    string? content = cbi.Content?.ToString();
                    if (string.Equals(tag, value, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(content, value, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = cbi;
                        return;
                    }
                }
            }
        }

        private void SaveLastRebarSettings()
        {
            try
            {
                double clearanceMm = 10.0;
                if (TxtStirrupClearance != null &&
                    double.TryParse(TxtStirrupClearance.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedClearance) &&
                    parsedClearance >= 0)
                {
                    clearanceMm = parsedClearance;
                }

                var last = new PlankLastRebarSettings
                {
                    CoverBottom = _coverBottom,
                    CoverTop = _coverTop,
                    CoverSide = _coverSide,
                    StirrupClearanceMm = clearanceMm,
                    InterleavePatternB1 = _interleavePatternB1,
                    InterleavePatternB2 = _interleavePatternB2,
                    Items = _rebarItems.ToList()
                };
                last.Save();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SaveLastRebarSettings] Error: {ex}");
            }
        }

        private void SaveCurrentDrawingSettings()
        {
            try
            {
                _drawingSettings = GetDrawingSettingsFromUi();
                _drawingSettings.Save();
                SaveLastRebarSettings();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SaveCurrentDrawingSettings] Error: {ex}");
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            SaveCurrentDrawingSettings();
            base.OnClosed(e);
        }

        private void BtnCreateSectionViews_Click(object sender, RoutedEventArgs e)
        {
            if (_doc == null || _hostElement == null)
            {
                Autodesk.Revit.UI.TaskDialog.Show("Thông Báo", "Không tìm thấy Document hoặc đối tượng Host Element trong Revit.");
                return;
            }

            try
            {
                SaveCurrentDrawingSettings();

                // Kiểm tra xem cấu kiện đã có cốt thép chưa
                var hostRebars = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.Structure.Rebar))
                    .Cast<Autodesk.Revit.DB.Structure.Rebar>()
                    .Where(r => r.GetHostId() == _hostElement.Id)
                    .ToList();

                if (hostRebars.Count == 0)
                {
                    var ask = Autodesk.Revit.UI.TaskDialog.Show(
                        "Chưa có Cốt Thép 3D",
                        "Cấu kiện chưa được dựng cốt thép 3D trong mô hình Revit.\n\nBạn có muốn tự động dựng cốt thép 3D trước khi tạo mặt cắt và gắn dim không?",
                        Autodesk.Revit.UI.TaskDialogCommonButtons.Yes | Autodesk.Revit.UI.TaskDialogCommonButtons.No);

                    if (ask == Autodesk.Revit.UI.TaskDialogResult.Yes)
                    {
                        var rebarResult = PlankRebarCreationService.CreateRebars(
                            _doc, _hostElement, _model, _rebarItems, _coverBottom, _coverTop, _coverSide, _drawingSettings);

                        if (!rebarResult.Success)
                        {
                            Autodesk.Revit.UI.TaskDialog.Show("Lỗi Dựng Thép", $"Không thể dựng cốt thép:\n{rebarResult.Message}");
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }

                // Thực hiện tạo mặt cắt và gắn Dim tự động với cấu hình hiện tại
                var drawResult = PlankDrawingService.CreateSectionViewsAndDimensions(
                    _doc, _hostElement, _model, _rebarItems, _coverBottom, _coverTop, _coverSide, _drawingSettings);

                if (drawResult.Success)
                {
                    string details = string.Join("\n", drawResult.Details);
                    Autodesk.Revit.UI.TaskDialog.Show(
                        "Tạo Mặt Cắt & Gắn Dim Thành Công",
                        $"{drawResult.Message}\n\nChi tiết thực hiện:\n{details}");
                }
                else
                {
                    Autodesk.Revit.UI.TaskDialog.Show(
                        "Lỗi Tạo Mặt Cắt / Dim",
                        $"Không thể tạo mặt cắt hoặc gắn dim:\n{drawResult.Message}");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BtnCreateSectionViews_Click] Error: {ex}");
                Autodesk.Revit.UI.TaskDialog.Show("Lỗi Ngoại Lệ", $"Đã xảy ra lỗi khi tạo mặt cắt & gắn dim:\n{ex.Message}\n\nChi tiết:\n{ex}");
            }
        }

        private void BtnCreateRebarAndDrawings_Click(object sender, RoutedEventArgs e)
        {
            if (_doc == null || _hostElement == null)
            {
                Autodesk.Revit.UI.TaskDialog.Show("Thông Báo", "Không tìm thấy Document hoặc đối tượng Host Element trong Revit.");
                return;
            }

            try
            {
                SaveCurrentDrawingSettings();

                // 0. Cấu kiện đã có thép: tạm thời không làm gì, chỉ cảnh báo người dùng chỉnh sửa thủ công
                bool hasExistingRebar = new Autodesk.Revit.DB.FilteredElementCollector(_doc)
                    .OfClass(typeof(Autodesk.Revit.DB.Structure.Rebar))
                    .Cast<Autodesk.Revit.DB.Structure.Rebar>()
                    .Any(r => r.GetHostId() == _hostElement.Id);
                if (hasExistingRebar)
                {
                    Autodesk.Revit.UI.TaskDialog.Show(
                        "Rebar Already Exists",
                        "This element already contains rebar.\nPlease modify the existing rebar manually.");
                    return;
                }

                // 1. Dựng cốt thép 3D
                var rebarResult = PlankRebarCreationService.CreateRebars(
                    _doc, _hostElement, _model, _rebarItems, _coverBottom, _coverTop, _coverSide, _drawingSettings);

                if (!rebarResult.Success)
                {
                    Autodesk.Revit.UI.TaskDialog.Show("Lỗi Bố Trí Cốt Thép", $"Không thể tạo cốt thép:\n{rebarResult.Message}");
                    return;
                }

                // 2. Tạo mặt cắt và gắn Dim tự động
                var drawResult = PlankDrawingService.CreateSectionViewsAndDimensions(
                    _doc, _hostElement, _model, _rebarItems, _coverBottom, _coverTop, _coverSide, _drawingSettings);

                RenderCurrentView();

                // 3. Báo cáo kết quả tổng hợp (ghi chú dựng thép, vd. Partition, đứng trước chi tiết bản vẽ)
                string drawSummary = string.Join("\n", rebarResult.Notes.Concat(drawResult.Details));

                if (drawResult.Success)
                {
                    Autodesk.Revit.UI.TaskDialog.Show(
                        "Bố Trí Thép & Tạo Bản Vẽ Thành Công",
                        $"✔ Đã bố trí {rebarResult.CreatedCount} đối tượng cốt thép 3D vào mô hình!\n" +
                        $"✔ {drawResult.Message}\n\n" +
                        $"Chi tiết thực hiện:\n{drawSummary}");
                }
                else
                {
                    Autodesk.Revit.UI.TaskDialog.Show(
                        "Hoàn Thành Bố Trí Thép (Có cảnh báo Mặt Cắt / Dim)",
                        $"✔ Đã dựng {rebarResult.CreatedCount} đối tượng cốt thép 3D.\n" +
                        $"⚠ Cảnh báo mặt cắt / dim: {drawResult.Message}\n\n" +
                        $"Chi tiết:\n{drawSummary}");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BtnCreateRebarAndDrawings_Click] Error: {ex}");
                Autodesk.Revit.UI.TaskDialog.Show("Lỗi Ngoại Lệ", $"Đã xảy ra lỗi khi bố trí thép & tạo bản vẽ:\n{ex.Message}\n\nChi tiết:\n{ex}");
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentDrawingSettings();
            Close();
        }

        #endregion

    }
}
