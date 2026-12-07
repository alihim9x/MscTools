using System;
using System.Collections.Generic;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;
using ElementCoordinateExtractor.Views;

namespace ElementCoordinateExtractor
{
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SyncHistoryCommand : IExternalCommand
    {
        private static SyncTrackerWindow? _currentWindow;
        private static bool _isUnlockedInSession = false;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var uiapp = commandData.Application;
            var uidoc = uiapp.ActiveUIDocument;

            if (uidoc == null || uidoc.Document == null)
            {
                TaskDialog.Show("Thông báo", "Vui lòng mở một dự án Revit trước khi xem báo cáo đồng bộ.");
                return Result.Cancelled;
            }

            // Kiểm tra mật khẩu mở khóa (Phương án B: Nhớ cho cả phiên làm việc hiện tại)
            if (!_isUnlockedInSession)
            {
                var prompt = new PasswordPromptWindow();
                var helper = new WindowInteropHelper(prompt)
                {
                    Owner = uiapp.MainWindowHandle
                };

                bool? dialogResult = prompt.ShowDialog();
                if (dialogResult != true)
                {
                    return Result.Cancelled;
                }

                _isUnlockedInSession = true;
            }

            var tracker = SyncTrackerService.Instance;

            // Nếu trong phiên này chưa từng diễn ra sự kiện Synchronize nào
            if (!tracker.HasSyncedAtLeastOnce && (tracker.LastSyncItems == null || tracker.LastSyncItems.Count == 0))
            {
                // Thử đọc lượt đồng bộ gần nhất từ file log CSV đã lưu trước đó của dự án
                var (cachedItems, logTime, logUser) = SyncLogService.LoadLatestSyncFromLog(uidoc.Document);
                if (cachedItems != null && cachedItems.Count > 0)
                {
                    tracker.SetCachedSyncItems(cachedItems, logTime, logUser);
                }
                else
                {
                    var td = new TaskDialog("Chưa có lượt Đồng bộ nào")
                    {
                        MainInstruction = "Chưa có lượt Đồng bộ (Synchronize with Central) nào được ghi nhận trong phiên này hoặc trong file log.",
                        MainContent = "Add-in sẽ tự động ghi nhận ngầm các thay đổi khi bạn nhấn Synchronize with Central.\nKhi cần xem lại báo cáo chi tiết, bạn chỉ cần bấm nút 'Lịch Sử Đồng Bộ' này bất kỳ lúc nào.\n\nBạn có muốn mở thư mục chứa các file log CSV đã lưu không?",
                        CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No
                    };

                    if (td.Show() == TaskDialogResult.Yes)
                    {
                        SyncLogService.OpenLogFolder(uidoc.Document);
                    }

                    return Result.Succeeded;
                }
            }

            var itemsToShow = tracker.LastSyncItems ?? new List<SyncChangeItem>();

            if (_currentWindow != null && _currentWindow.IsLoaded)
            {
                _currentWindow.LoadData(itemsToShow);
                _currentWindow.Activate();
                return Result.Succeeded;
            }

            try
            {
                var handler = RevitExternalEventHandler.Create(out _);
                _currentWindow = new SyncTrackerWindow(
                    uiapp, 
                    handler, 
                    itemsToShow, 
                    uidoc.Document.Title, 
                    tracker.LastSyncTime == DateTime.MinValue ? DateTime.Now : tracker.LastSyncTime);

                var helper = new WindowInteropHelper(_currentWindow)
                {
                    Owner = uiapp.MainWindowHandle
                };

                _currentWindow.Closed += (s, e) => _currentWindow = null;
                _currentWindow.Show();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
