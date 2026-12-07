using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;
using Point = System.Windows.Point;

namespace ElementCoordinateExtractor.Views
{
    public partial class RebarShapePreviewWindow : Window
    {
        private readonly Document _doc;
        private readonly ObservableCollection<RebarShapePreviewItem> _items;
        private readonly List<DimHitInfo> _currentHitInfos = new();
        private bool _isUpdatingUi = false;

        public RebarShapePreviewItem? CurrentItem => LstShapes.SelectedItem as RebarShapePreviewItem;

        public RebarShapePreviewWindow(Document doc, List<RebarShapePreviewItem> items)
        {
            InitializeComponent();

            _doc = doc;
            _items = new ObservableCollection<RebarShapePreviewItem>(items);

            TxtTotalShapesCount.Text = $"{_items.Count} Shape";
            LstShapes.ItemsSource = _items;

            // Đăng ký sự kiện làm mới ảnh xem trước khi người dùng kéo thanh trượt
            foreach (var item in _items)
            {
                var capturedItem = item;
                capturedItem.PreviewNeedsRefresh += (s, e) => RefreshPreviewImage(capturedItem);

                // Tạo ảnh xem trước ban đầu
                RefreshPreviewImage(capturedItem);
            }

            if (_items.Count > 0)
            {
                LstShapes.SelectedIndex = 0;
            }
            else
            {
                TxtNoPreviewPlaceholder.Visibility = System.Windows.Visibility.Visible;
                BtnAssignCurrent.IsEnabled = false;
                BtnAssignAll.IsEnabled = false;
            }
        }

        private void RefreshPreviewImage(RebarShapePreviewItem item)
        {
            try
            {
                List<DimHitInfo>? hitList = (CurrentItem == item) ? _currentHitInfos : null;
                if (CurrentItem == item)
                {
                    _currentHitInfos.Clear();
                }

                var rtb = RebarImageRenderer.RenderShapeBitmap(
                    item.Shape2D, 
                    item.GetLegFactors(),
                    globalStretch: 1.0,
                    flipX: item.IsFlippedX,
                    flipY: item.IsFlippedY,
                    dimOffset: item.DimOffset,
                    horizontalLegIndex: item.HorizontalLegIndex,
                    bendRadius: item.BendRadius,
                    customDimOffsets: item.CustomDimOffsets,
                    selectedDimLabel: item.SelectedDimLabel,
                    outHitInfos: hitList,
                    fontSize: item.FontSize);
                item.PreviewImage = rtb;

                if (CurrentItem == item)
                {
                    ImgPreview.Source = rtb;
                    TxtNoPreviewPlaceholder.Visibility = System.Windows.Visibility.Collapsed;
                    UpdateSelectedDimUi(item);
                }
            }
            catch (Exception ex)
            {
                TxtStatusMessage.Text = $"⚠️ Lỗi kết xuất xem trước: {ex.Message}";
            }
        }

        private void UpdateSelectedDimUi(RebarShapePreviewItem? item)
        {
            if (item == null || string.IsNullOrEmpty(item.SelectedDimLabel))
            {
                TxtSelectedDimBadge.Text = "🎯 Chọn Dim: (Click ảnh / phím mũi tên)";
                TxtSelectedDimOffsetValue.Text = "-- px";
                BtnSelectedDimDec.IsEnabled = false;
                BtnSelectedDimInc.IsEnabled = false;
                BtnResetSelectedDim.IsEnabled = false;
                return;
            }

            double curOffset = item.GetDimOffsetForLeg(item.SelectedDimLabel);
            TxtSelectedDimBadge.Text = $"🎯 Dim [{item.SelectedDimLabel}]:";
            TxtSelectedDimOffsetValue.Text = $"{curOffset:0} px";
            BtnSelectedDimDec.IsEnabled = true;
            BtnSelectedDimInc.IsEnabled = true;
            BtnResetSelectedDim.IsEnabled = item.CustomDimOffsets.ContainsKey(item.SelectedDimLabel);
        }

        private void LstShapes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null)
            {
                ImgPreview.Source = null;
                TxtNoPreviewPlaceholder.Visibility = System.Windows.Visibility.Visible;
                ItemsLegs.ItemsSource = null;
                TxtActiveShapeBadge.Text = "Chưa chọn Shape";
                BtnAssignCurrent.IsEnabled = false;
                UpdateSelectedDimUi(null);
                return;
            }

            BtnAssignCurrent.IsEnabled = true;
            TxtActiveShapeBadge.Text = $"Shape: {item.ShapeName}";
            ItemsLegs.ItemsSource = item.Legs;

            RefreshPreviewImage(item);

            if (item.IsAssigned)
            {
                TxtStatusMessage.Text = $"✅ Shape '{item.ShapeName}' đã được gán vào Rebar Shape thành công.";
            }
            else if (item.HasExistingImage)
            {
                TxtStatusMessage.Text = $"🟡 Shape '{item.ShapeName}' đã có ảnh cũ trong mô hình (sẽ ghi đè khi bấm Gán).";
            }
            else
            {
                TxtStatusMessage.Text = $"💡 Đang xem trước '{item.ShapeName}'. Bạn có thể lật hình, đổi cạnh ngang, chỉnh offset dim và bấm 'Gán vào Shape Image này'.";
            }
        }

        private void BtnFlipX_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentItem != null)
            {
                CurrentItem.ToggleFlipX();
                TxtStatusMessage.Text = $"↔ Đã lật ngang Shape '{CurrentItem.ShapeName}'.";
            }
        }

        private void BtnFlipY_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentItem != null)
            {
                CurrentItem.ToggleFlipY();
                TxtStatusMessage.Text = $"↕ Đã lật đứng Shape '{CurrentItem.ShapeName}'.";
            }
        }

        private void BtnCycleHorizontal_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentItem != null)
            {
                CurrentItem.CycleHorizontalLeg();
                int nextIdx = CurrentItem.HorizontalLegIndex;
                string legLabel = nextIdx < CurrentItem.Legs.Count ? CurrentItem.Legs[nextIdx].Label : $"#{nextIdx + 1}";
                TxtStatusMessage.Text = $"🔄 Đã đổi cạnh nằm ngang thành đoạn '{legLabel}'.";
            }
        }

        private void BtnResetOrientation_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentItem != null)
            {
                CurrentItem.ResetOrientation();
                CurrentItem.FontSize = 28.0;
                UpdateSelectedDimUi(CurrentItem);
                TxtStatusMessage.Text = $"↺ Đã khôi phục hướng và khoảng cách offset của '{CurrentItem.ShapeName}'.";
            }
        }

        private void BtnFontSizeDec_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null) return;
            item.FontSize = Math.Max(12.0, item.FontSize - 2.0);
            RefreshPreviewImage(item);
            TxtStatusMessage.Text = $"🔤 Cỡ chữ nhãn = {item.FontSize:0} px";
        }

        private void BtnFontSizeInc_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null) return;
            item.FontSize = Math.Min(60.0, item.FontSize + 2.0);
            RefreshPreviewImage(item);
            TxtStatusMessage.Text = $"🔤 Cỡ chữ nhãn = {item.FontSize:0} px";
        }

        private void BtnDecreaseFactor_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is RebarLegItem leg)
            {
                leg.Factor = Math.Round(leg.Factor - 0.1, 2);
            }
        }

        private void BtnIncreaseFactor_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is RebarLegItem leg)
            {
                leg.Factor = Math.Round(leg.Factor + 0.1, 2);
            }
        }

        private void BtnResetFactors_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentItem != null)
            {
                CurrentItem.ResetFactors();
                TxtStatusMessage.Text = $"🔄 Đã đặt lại toàn bộ hệ số của '{CurrentItem.ShapeName}' về 1.0.";
            }
        }

        private void BtnAssignCurrent_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null) return;

            try
            {
                TxtStatusMessage.Text = $"⏳ Đang gán ảnh cho '{item.ShapeName}'...";

                bool deleteImage = ChkDeleteImagesAfterAssign?.IsChecked == true;

                var (status, msg, imgPath) = RebarShapeImageService.GenerateAndAssignImage(
                    _doc,
                    item.RebarElement,
                    item.Shape2D,
                    item.GetLegFactors(),
                    overwriteExisting: true,
                    flipX: item.IsFlippedX,
                    flipY: item.IsFlippedY,
                    dimOffset: item.DimOffset,
                    horizontalLegIndex: item.HorizontalLegIndex,
                    bendRadius: item.BendRadius,
                    customDimOffsets: item.CustomDimOffsets,
                    fontSize: item.FontSize,
                    deleteImageAfterAssign: deleteImage);

                if (status == ShapeImageAssignResult.SuccessCreated || status == ShapeImageAssignResult.SuccessOverwritten)
                {
                    item.MarkAssigned(imgPath);

                    // Kiểm tra nếu tất cả shapes đã được gán hoặc danh sách chỉ có 1 shape -> Tắt luôn cửa sổ addin
                    var unassigned = _items.Where(x => !x.IsAssigned).ToList();
                    if (unassigned.Count == 0 || _items.Count == 1)
                    {
                        TaskDialog.Show("Thành công", $"✅ Đã gán Shape Image cho '{item.ShapeName}' thành công!");
                        Close();
                        return;
                    }

                    // Nếu còn shape khác trong danh sách, thông báo và tự động chuyển đến shape tiếp theo
                    TxtStatusMessage.Text = $"✅ Đã gán '{item.ShapeName}'. Đang chuyển đến Shape tiếp theo...";
                    LstShapes.SelectedItem = unassigned[0];
                }
                else
                {
                    string title = status == ShapeImageAssignResult.FailedNoShape ? "Nhắc nhở nạp lại Family Rebar Shape" : "Lỗi gán Shape Image";
                    TaskDialog.Show(title, msg);
                    TxtStatusMessage.Text = msg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? msg;
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Lỗi ngoại lệ", $"❌ Lỗi ngoại lệ: {ex.Message}");
                TxtStatusMessage.Text = $"❌ Lỗi ngoại lệ: {ex.Message}";
            }
        }

        private void BtnAssignAll_Click(object sender, RoutedEventArgs e)
        {
            if (_items.Count == 0) return;

            int countSuccess = 0;
            int countFailed = 0;

            foreach (var item in _items)
            {
                try
                {
                    bool deleteImage = ChkDeleteImagesAfterAssign?.IsChecked == true;

                    var (status, _, imgPath) = RebarShapeImageService.GenerateAndAssignImage(
                        _doc,
                        item.RebarElement,
                        item.Shape2D,
                        item.GetLegFactors(),
                        overwriteExisting: true,
                        flipX: item.IsFlippedX,
                        flipY: item.IsFlippedY,
                        dimOffset: item.DimOffset,
                        horizontalLegIndex: item.HorizontalLegIndex,
                        bendRadius: item.BendRadius,
                        customDimOffsets: item.CustomDimOffsets,
                        fontSize: item.FontSize,
                        deleteImageAfterAssign: deleteImage);

                    if (status == ShapeImageAssignResult.SuccessCreated || status == ShapeImageAssignResult.SuccessOverwritten)
                    {
                        item.MarkAssigned(imgPath);
                        countSuccess++;
                    }
                    else
                    {
                        countFailed++;
                    }
                }
                catch (Exception ex)
                {
                    countFailed++;
                    Debug.WriteLine($"[AssignAll Error] Shape '{item.ShapeName}': {ex}");
                }
            }

            if (countFailed == 0)
            {
                TaskDialog.Show("Thành công", $"🎉 Đã gán thành công Shape Image cho tất cả {countSuccess} loại Shape!");
                Close();
            }
            else
            {
                TaskDialog.Show("Thông báo", $"⚠️ Đã gán thành công {countSuccess}/{_items.Count} Shape. Thất bại: {countFailed}.");
                Close();
            }
        }

        #region Direct Dim Manipulation (Mouse Click & Keyboard Arrow Keys)

        private void ImgPreview_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var item = CurrentItem;
            if (item == null || _currentHitInfos.Count == 0) return;

            Point mousePos = e.GetPosition(ImgPreview);
            double actualW = ImgPreview.ActualWidth;
            double actualH = ImgPreview.ActualHeight;
            if (actualW < 1.0 || actualH < 1.0) return;

            // Chuyển đổi tọa độ trên ảnh Uniform sang Canvas 934x570 px
            double scale = Math.Min(actualW / 934.0, actualH / 570.0);
            double renderedW = 934.0 * scale;
            double renderedH = 570.0 * scale;
            double originX = (actualW - renderedW) / 2.0;
            double originY = (actualH - renderedH) / 2.0;

            Point canvasPos = new Point((mousePos.X - originX) / scale, (mousePos.Y - originY) / scale);

            DimHitInfo? closestHit = null;
            double minDist = 50.0; // Bán kính nhận diện 50px

            foreach (var hit in _currentHitInfos)
            {
                double d = hit.DistanceTo(canvasPos);
                if (d < minDist)
                {
                    minDist = d;
                    closestHit = hit;
                }
            }

            if (closestHit != null)
            {
                item.SelectedDimLabel = closestHit.Label;
                TxtStatusMessage.Text = $"🎯 Đã chọn đường dim [{closestHit.Label}]. Dùng phím mũi tên (← ↑ → ↓) hoặc nút +/- để dịch chuyển.";
            }
            else
            {
                item.SelectedDimLabel = null;
            }

            RefreshPreviewImage(item);
            Focus();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            var item = CurrentItem;
            if (item == null) return;

            if (string.IsNullOrEmpty(item.SelectedDimLabel))
            {
                if ((e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Left || e.Key == Key.Right) && _currentHitInfos.Count > 0)
                {
                    item.SelectedDimLabel = _currentHitInfos[0].Label;
                    RefreshPreviewImage(item);
                    e.Handled = true;
                }
                return;
            }

            var hit = _currentHitInfos.FirstOrDefault(h => string.Equals(h.Label, item.SelectedDimLabel, StringComparison.OrdinalIgnoreCase));
            if (hit == null) return;

            double step = (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ? 6.0 : 2.0;
            double delta = 0;

            Vector? keyDir = null;
            switch (e.Key)
            {
                case Key.Up:
                    keyDir = new Vector(0, -1);
                    break;
                case Key.Down:
                    keyDir = new Vector(0, 1);
                    break;
                case Key.Left:
                    keyDir = new Vector(-1, 0);
                    break;
                case Key.Right:
                    keyDir = new Vector(1, 0);
                    break;
                case Key.Add:
                case Key.OemPlus:
                    delta = step;
                    break;
                case Key.Subtract:
                case Key.OemMinus:
                    delta = -step;
                    break;
                case Key.Tab:
                    CycleSelectedDim(1);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    item.SelectedDimLabel = null;
                    RefreshPreviewImage(item);
                    e.Handled = true;
                    return;
                default:
                    return;
            }

            if (keyDir.HasValue)
            {
                double dot = Vector.Multiply(keyDir.Value, hit.Normal);
                if (dot > 0.15)
                {
                    delta = step;
                }
                else if (dot < -0.15)
                {
                    delta = -step;
                }
                else
                {
                    delta = (e.Key == Key.Up || e.Key == Key.Right) ? step : -step;
                }
            }

            if (Math.Abs(delta) > 1e-4)
            {
                double cur = item.GetDimOffsetForLeg(item.SelectedDimLabel);
                double nextOffset = Math.Max(-300.0, Math.Min(300.0, cur + delta));
                item.SetDimOffsetForLeg(item.SelectedDimLabel, nextOffset);
                RefreshPreviewImage(item);
                TxtStatusMessage.Text = $"📏 Đường dim [{item.SelectedDimLabel}] = {nextOffset:0} px (Phím mũi tên / Shift để chỉnh nhanh)";
                e.Handled = true;
            }
        }

        private void CycleSelectedDim(int step)
        {
            var item = CurrentItem;
            if (item == null || _currentHitInfos.Count == 0) return;

            int curIdx = _currentHitInfos.FindIndex(h => string.Equals(h.Label, item.SelectedDimLabel, StringComparison.OrdinalIgnoreCase));
            if (curIdx < 0) curIdx = 0;
            else curIdx = (curIdx + step + _currentHitInfos.Count) % _currentHitInfos.Count;

            item.SelectedDimLabel = _currentHitInfos[curIdx].Label;
            RefreshPreviewImage(item);
            TxtStatusMessage.Text = $"🎯 Đã chọn đường dim [{item.SelectedDimLabel}].";
        }

        private void BtnSelectedDimDec_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null || string.IsNullOrEmpty(item.SelectedDimLabel)) return;
            double currentOffset = item.GetDimOffsetForLeg(item.SelectedDimLabel);
            double newOffset = Math.Max(-300.0, currentOffset - 3.0);
            item.SetDimOffsetForLeg(item.SelectedDimLabel, newOffset);
            RefreshPreviewImage(item);
            TxtStatusMessage.Text = $"📏 Đường dim [{item.SelectedDimLabel}] = {newOffset:0} px";
        }

        private void BtnSelectedDimInc_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null || string.IsNullOrEmpty(item.SelectedDimLabel)) return;
            double currentOffset = item.GetDimOffsetForLeg(item.SelectedDimLabel);
            double newOffset = Math.Min(300.0, currentOffset + 3.0);
            item.SetDimOffsetForLeg(item.SelectedDimLabel, newOffset);
            RefreshPreviewImage(item);
            TxtStatusMessage.Text = $"📏 Đường dim [{item.SelectedDimLabel}] = {newOffset:0} px";
        }

        private void BtnResetSelectedDim_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentItem;
            if (item == null || string.IsNullOrEmpty(item.SelectedDimLabel)) return;
            item.ResetDimOffsetForLeg(item.SelectedDimLabel);
            RefreshPreviewImage(item);
            TxtStatusMessage.Text = $"↺ Đã khôi phục khoảng cách mặc định cho đường dim [{item.SelectedDimLabel}].";
        }

        #endregion

        private void BtnOpenImageDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RebarShapeImageService.OpenImageOutputDirectory(_doc);
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Lỗi", $"Không thể mở thư mục ảnh: {ex.Message}");
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
