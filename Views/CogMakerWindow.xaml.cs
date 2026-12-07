using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;
using MediaColor = System.Windows.Media.Color;

namespace ElementCoordinateExtractor.Views
{
    public partial class CogMakerWindow : Window
    {
        private readonly UIApplication _uiApp;
        private readonly RevitExternalEventHandler _handler;
        private readonly CogMakerService _service;

        private List<ElementId> _currentIds = new();
        private List<CogElementItem> _elementItems = new();
        private List<DetailItemSymbolItem> _detailItemSymbols = new();
        private List<DetailItemSymbolItem> _filteredSymbols = new();
        private bool _hasPromptedForDefaultFamily = false;

        public CogMakerWindow(UIApplication uiApp, RevitExternalEventHandler handler, ICollection<ElementId> initialIds)
        {
            InitializeComponent();
            _uiApp = uiApp ?? throw new ArgumentNullException(nameof(uiApp));
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));

            var doc = _uiApp.ActiveUIDocument?.Document 
                      ?? throw new InvalidOperationException("Không tìm thấy Document Revit hợp lệ.");
            _service = new CogMakerService(doc);

            _currentIds = initialIds?.ToList() ?? new List<ElementId>();

            Loaded += (s, e) =>
            {
                RefreshAllData();
                CheckAndPromptLoadDefaultFamily();
            };
        }

        private Document? CurrentDocument => _uiApp.ActiveUIDocument?.Document;
        private View? ActiveView => _uiApp.ActiveUIDocument?.ActiveView;

        public void RefreshAllData()
        {
            LoadViewInfo();
            LoadDetailItemSymbols();
            LoadElements(_currentIds);
        }

        private void LoadViewInfo()
        {
            var view = ActiveView;
            if (view == null)
            {
                TxtActiveViewInfo.Text = "Không tìm thấy View đang mở.";
                BtnExecute.IsEnabled = false;
                return;
            }

            TxtActiveViewInfo.Text = $"{view.Name} ({view.ViewType})";

            // Kiểm tra loại View: Detail Item chỉ đặt được trên các View 2D (Mặt bằng, Mặt cắt, Mặt đứng, Drafting)
            if (view.ViewType == ViewType.ThreeD)
            {
                TxtStatus.Text = "⚠️ Chú ý: Detail Item không thể đặt trực tiếp trên View 3D. Vui lòng chuyển sang Mặt bằng hoặc Mặt cắt.";
                BtnExecute.IsEnabled = false;
            }
            else
            {
                BtnExecute.IsEnabled = true;
            }
        }

        private void LoadDetailItemSymbols()
        {
            _detailItemSymbols = _service.GetAvailableDetailItemSymbols();
            ApplyFamilySearchFilter();

            if (_detailItemSymbols.Count == 0)
            {
                TxtDetailItemHint.Text = "⚠️ Dự án chưa có Family nào thuộc Category Detail Item. Vui lòng Load Family Detail Item vào dự án.";
                TxtDetailItemHint.Foreground = new SolidColorBrush(MediaColor.FromRgb(222, 53, 11));
                BtnExecute.IsEnabled = false;
                return;
            }

            // Cơ chế tự động chọn thông minh (Smart Pre-select):
            DetailItemSymbolItem? targetSelection = null;

            // 1. Ưu tiên loại đã từng sử dụng gần nhất trong phiên
            if (!string.IsNullOrEmpty(CogMakerService.LastUsedSymbolName))
            {
                targetSelection = _detailItemSymbols.FirstOrDefault(s => 
                    string.Equals(s.DisplayName, CogMakerService.LastUsedSymbolName, StringComparison.OrdinalIgnoreCase));
            }

            // 2. Nếu chưa có loại đã nhớ: Quét các loại chứa COG/CG/Center of Gravity,
            // lấy loại có số lần sử dụng nhiều nhất trong dự án. Nếu bằng nhau, lấy loại đầu tiên.
            if (targetSelection == null)
            {
                targetSelection = CogMakerService.GetBestCandidateCogSymbol(_detailItemSymbols);
            }

            // 3. Fallback: Chọn loại đầu tiên trong danh sách
            targetSelection ??= _detailItemSymbols[0];

            CboDetailItem.SelectedItem = targetSelection;

            if (targetSelection.IsLikelyCog)
            {
                TxtDetailItemHint.Text = $"💡 Tự động chọn: '{targetSelection.FamilyName} : {targetSelection.TypeName}' (Được sử dụng {targetSelection.UsageCount} lần trong dự án).";
                TxtDetailItemHint.Foreground = new SolidColorBrush(MediaColor.FromRgb(0, 135, 90));
            }
            else
            {
                TxtDetailItemHint.Text = "💡 Mẹo: Nhập tên vào ô tìm kiếm hoặc chọn từ danh sách để chỉ định ký hiệu COG.";
                TxtDetailItemHint.Foreground = new SolidColorBrush(MediaColor.FromRgb(107, 119, 140));
            }
        }

        private void TxtSearchFamily_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFamilySearchFilter();
        }

        private void BtnClearSearch_Click(object sender, RoutedEventArgs e)
        {
            TxtSearchFamily.Text = string.Empty;
        }

        private void CheckAndPromptLoadDefaultFamily()
        {
            if (_hasPromptedForDefaultFamily) return;

            bool hasCogSymbol = _detailItemSymbols.Any(s => s.IsLikelyCog);
            if (!hasCogSymbol)
            {
                _hasPromptedForDefaultFamily = true;

                var result = MessageBox.Show(
                    this,
                    "Dự án hiện chưa có ký hiệu Detail Item COG nào.\n\n" +
                    "Bạn có muốn tự động nạp Family ký hiệu COG chuẩn (MSC_DI_COG) vào dự án ngay bây giờ không?",
                    "CoG Maker - Nạp Ký Hiệu Chuẩn",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result == MessageBoxResult.Yes)
                {
                    ExecuteLoadDefaultFamily();
                }
            }
        }

        private void BtnLoadDefaultFamily_Click(object sender, RoutedEventArgs e)
        {
            ExecuteLoadDefaultFamily();
        }

        private void ExecuteLoadDefaultFamily()
        {
            TxtStatus.Text = "Đang nạp Family ký hiệu COG chuẩn (MSC_DI_COG) vào dự án...";
            _handler.Run(app =>
            {
                var (success, loadedFam, message) = _service.LoadDefaultCogFamily();

                Dispatcher.Invoke(() =>
                {
                    if (success && loadedFam != null)
                    {
                        LoadDetailItemSymbols();
                        // Tự động tìm và chọn symbol vừa nạp
                        var loadedItem = _detailItemSymbols.FirstOrDefault(s => 
                            string.Equals(s.FamilyName, loadedFam.Name, StringComparison.OrdinalIgnoreCase));
                        if (loadedItem != null)
                        {
                            CboDetailItem.SelectedItem = loadedItem;
                            CogMakerService.LastUsedSymbolName = loadedItem.DisplayName;
                        }
                        TxtStatus.Text = message;
                        MessageBox.Show(this, message, "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        TxtStatus.Text = message;
                        MessageBox.Show(this, message, "Không thể nạp Family", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                });
            });
        }

        private void ApplyFamilySearchFilter()
        {
            string keyword = TxtSearchFamily?.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(keyword))
            {
                _filteredSymbols = new List<DetailItemSymbolItem>(_detailItemSymbols);
            }
            else
            {
                _filteredSymbols = _detailItemSymbols
                    .Where(s => s.DisplayName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                s.FamilyName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                s.TypeName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
            }

            var previousSelection = CboDetailItem.SelectedItem as DetailItemSymbolItem;

            CboDetailItem.ItemsSource = null;
            CboDetailItem.ItemsSource = _filteredSymbols;

            if (_filteredSymbols.Count > 0)
            {
                // Giữ lại item đang chọn nếu nó vẫn nằm trong danh sách lọc
                if (previousSelection != null && _filteredSymbols.Any(s => s.SymbolId == previousSelection.SymbolId))
                {
                    CboDetailItem.SelectedItem = _filteredSymbols.First(s => s.SymbolId == previousSelection.SymbolId);
                }
                else
                {
                    CboDetailItem.SelectedIndex = 0;
                }

                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    TxtDetailItemHint.Text = $"🔍 Tìm thấy {_filteredSymbols.Count} / {_detailItemSymbols.Count} loại phù hợp với từ khóa '{keyword}'.";
                    TxtDetailItemHint.Foreground = new SolidColorBrush(MediaColor.FromRgb(0, 82, 204));
                }
            }
            else
            {
                TxtDetailItemHint.Text = $"⚠️ Không tìm thấy loại Detail Item nào khớp với '{keyword}'.";
                TxtDetailItemHint.Foreground = new SolidColorBrush(MediaColor.FromRgb(222, 53, 11));
            }
        }

        public void LoadElements(ICollection<ElementId> ids)
        {
            var doc = CurrentDocument;
            var view = ActiveView;
            if (doc == null || view == null) return;

            _currentIds = ids?.ToList() ?? new List<ElementId>();
            _elementItems.Clear();

            DetailItemSymbolItem? recognizedSymbolFromView = null;
            var claimedDetailItemIds = new HashSet<ElementId>();

            foreach (var id in _currentIds)
            {
                var elem = doc.GetElement(id);
                if (elem == null || elem is FamilySymbol || elem is View) continue;

                // Lọc bỏ các đối tượng không phải cấu kiện mô hình 3D hợp lệ (phòng thủ cả trường hợp quét chọn trước - pre-selection)
                if (!Model3DSelectionFilter.IsValid3DModelElement(elem)) continue;

                // Tính toán trọng tâm 3D thực tế
                var (cog3d, volM3) = _service.ComputeVolumetricCog(elem);

                // Chiếu vuông góc lên mặt phẳng làm việc của Active View (Mặt bằng hoặc Mặt cắt)
                XYZ projected = CogMakerService.ProjectPointToViewPlane(view, cog3d);

                // Quét tìm xem đã có Detail Item COG nào trong View cho đối tượng này chưa (loại trừ các ký hiệu đã được đối tượng khác nhận)
                var existingFi = _service.FindExistingCogDetailItem(view, elem, projected, claimedDetailItemIds);

                bool hasExisting = (existingFi != null);
                ElementId? existingId = existingFi?.Id;

                if (hasExisting && existingId != null)
                {
                    claimedDetailItemIds.Add(existingId);
                }

                // Nếu phát hiện ký hiệu COG có sẵn trong View, ghi nhận lại loại Symbol này
                if (hasExisting && existingFi?.Symbol != null && recognizedSymbolFromView == null)
                {
                    string existingName = $"{existingFi.Symbol.Family?.Name} : {existingFi.Symbol.Name}";
                    recognizedSymbolFromView = _detailItemSymbols.FirstOrDefault(s => 
                        s.SymbolId == existingFi.Symbol.Id ||
                        string.Equals(s.DisplayName, existingName, StringComparison.OrdinalIgnoreCase));
                }

                string familyName = (elem as FamilyInstance)?.Symbol?.Family?.Name ?? elem.GetType().Name;
                string typeName = (elem as FamilyInstance)?.Symbol?.Name ?? elem.Name;

                _elementItems.Add(new CogElementItem
                {
                    ElementId = elem.Id.Value,
                    ElementName = elem.Name,
                    FamilyName = familyName,
                    TypeName = typeName,
                    CategoryName = elem.Category?.Name ?? "General",
                    Cog3D = cog3d,
                    ProjectedPoint = projected,
                    VolumeM3 = volM3,
                    HasExistingCogInView = hasExisting,
                    ExistingDetailItemId = existingId,
                    Status = hasExisting ? "Đã có ký hiệu trong View" : "Chưa có ký hiệu"
                });
            }

            DgElements.ItemsSource = null;
            DgElements.ItemsSource = _elementItems;

            // Nếu tìm thấy ký hiệu COG đang có sẵn trong View, tự động đồng bộ ComboBox
            if (recognizedSymbolFromView != null)
            {
                CboDetailItem.SelectedItem = recognizedSymbolFromView;
                CogMakerService.LastUsedSymbolName = recognizedSymbolFromView.DisplayName;
                TxtDetailItemHint.Text = $"💡 Nhận diện từ ký hiệu đang có trong View: '{recognizedSymbolFromView.FamilyName} : {recognizedSymbolFromView.TypeName}'.";
                TxtDetailItemHint.Foreground = new SolidColorBrush(MediaColor.FromRgb(0, 135, 90));
            }

            int existingCount = _elementItems.Count(i => i.HasExistingCogInView);
            int newCount = _elementItems.Count - existingCount;

            TxtStatus.Text = $"Đã tải {_elementItems.Count} đối tượng. (Trong đó: {existingCount} đã có ký hiệu sẽ Dời, {newCount} sẽ Tạo mới).";
        }

        private void BtnPickElements_Click(object sender, RoutedEventArgs e)
        {
            _handler.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    if (uidoc == null) return;

                    var filter3D = new Model3DSelectionFilter();
                    var refs = uidoc.Selection.PickObjects(
                        ObjectType.Element,
                        filter3D,
                        "Quét chọn các đối tượng 3D cần xác định trọng tâm CoG, sau đó nhấn Finish trên thanh Options Bar:");

                    if (refs != null && refs.Count > 0)
                    {
                        var pickedIds = refs.Select(r => r.ElementId).ToList();
                        uidoc.Selection.SetElementIds(pickedIds);
                        Dispatcher.Invoke(() => LoadElements(pickedIds));
                    }
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    // Người dùng bấm ESC
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => MessageBox.Show(this, $"Lỗi khi quét chọn: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error));
                }
            });
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshAllData();
        }

        private void CboDetailItem_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CboDetailItem.SelectedItem is DetailItemSymbolItem selected)
            {
                CogMakerService.LastUsedSymbolName = selected.DisplayName;
            }
        }

        private void BtnExecute_Click(object sender, RoutedEventArgs e)
        {
            if (_elementItems.Count == 0)
            {
                MessageBox.Show(this, "Vui lòng chọn ít nhất 1 đối tượng trong Revit.", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (CboDetailItem.SelectedItem is not DetailItemSymbolItem selectedSymbol)
            {
                MessageBox.Show(this, "Vui lòng chọn loại Detail Item trước khi thực hiện.", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnExecute.IsEnabled = false;
            TxtStatus.Text = "Đang xử lý đặt / dời ký hiệu CoG trong Revit...";

            _handler.Run(app =>
            {
                try
                {
                    var doc = app.ActiveUIDocument?.Document;
                    var view = app.ActiveUIDocument?.ActiveView;

                    if (doc == null || view == null) return;

                    var (placed, moved, correct, message) = _service.ExecutePlacement(view, _elementItems, selectedSymbol.SymbolId);

                    // Chọn (Highlight) các Detail Item vừa xử lý trên Revit để người dùng kiểm tra ngay
                    var targetDetailItemIds = _elementItems
                        .Where(i => i.ExistingDetailItemId != null)
                        .Select(i => i.ExistingDetailItemId!)
                        .ToList();

                    if (targetDetailItemIds.Count > 0)
                    {
                        app.ActiveUIDocument?.Selection.SetElementIds(targetDetailItemIds);
                    }

                    Dispatcher.Invoke(() =>
                    {
                        DgElements.Items.Refresh();
                        TxtStatus.Text = message;
                        BtnExecute.IsEnabled = true;
                        MessageBox.Show(this, message, "Hoàn tất CoG Maker", MessageBoxButton.OK, MessageBoxImage.Information);
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        TxtStatus.Text = $"Lỗi: {ex.Message}";
                        BtnExecute.IsEnabled = true;
                        MessageBox.Show(this, $"Đã xảy ra lỗi:\n{ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
                    });
                }
            });
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
