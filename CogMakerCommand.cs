using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Services;
using ElementCoordinateExtractor.Views;

namespace ElementCoordinateExtractor
{
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class CogMakerCommand : IExternalCommand
    {
        // Quản lý cửa sổ Modeless để không mở trùng lặp
        private static CogMakerWindow? _currentWindow;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var uiapp = commandData.Application;
            var uidoc = uiapp.ActiveUIDocument;

            if (uidoc == null || uidoc.Document == null)
            {
                TaskDialog.Show("Thông báo", "Vui lòng mở một dự án Revit trước khi chạy Add-in.");
                return Result.Cancelled;
            }

            // 1. Kiểm tra loại View: CoG Maker cần View 2D (Mặt bằng, Mặt cắt, Mặt đứng)
            var activeView = uidoc.ActiveView;
            if (activeView != null && activeView.ViewType == ViewType.ThreeD)
            {
                TaskDialog.Show("CoG Maker", 
                    "Ký hiệu Detail Item chỉ hiển thị và đặt được trên các View 2D (Mặt bằng, Mặt cắt, Mặt đứng).\n\n" +
                    "Vui lòng mở một View 2D phù hợp trước khi sử dụng CoG Maker.");
                return Result.Cancelled;
            }

            // 2. Yêu cầu người dùng chọn đối tượng hoặc quét nhiều đối tượng rồi nhấn Finish trên Options Bar (Chỉ cho phép chọn đối tượng mô hình 3D)
            IList<Reference> pickedRefs;
            try
            {
                var filter3D = new Model3DSelectionFilter();
                pickedRefs = uidoc.Selection.PickObjects(
                    ObjectType.Element,
                    filter3D,
                    "Quét chọn các đối tượng 3D cần xác định trọng tâm CoG, sau đó nhấn Finish trên thanh Options Bar:");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                // Người dùng nhấn ESC để hủy bỏ
                return Result.Cancelled;
            }

            if (pickedRefs == null || pickedRefs.Count == 0)
            {
                return Result.Cancelled;
            }

            var selectedIds = pickedRefs.Select(r => r.ElementId).ToList();

            // 3. Nếu cửa sổ đang mở, chỉ cần nạp dữ liệu các đối tượng mới chọn và đưa lên phía trước
            if (_currentWindow != null && _currentWindow.IsLoaded)
            {
                _currentWindow.LoadElements(selectedIds);
                _currentWindow.Activate();
                return Result.Succeeded;
            }

            // 4. Mở giao diện CoG Maker
            try
            {
                var handler = RevitExternalEventHandler.Create(out _);
                _currentWindow = new CogMakerWindow(uiapp, handler, selectedIds);

                var helper = new WindowInteropHelper(_currentWindow)
                {
                    Owner = uiapp.MainWindowHandle
                };

                _currentWindow.Closed += (s, e) => _currentWindow = null;

                // Mở dạng Modeless (Show thay vì ShowDialog)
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
