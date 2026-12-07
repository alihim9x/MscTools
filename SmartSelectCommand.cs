using System;
using System.Diagnostics;
using System.Linq;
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
    public class SmartSelectCommand : IExternalCommand
    {
        // Quản lý cửa sổ Modeless để không mở trùng lặp
        private static SmartSelectWindow? _currentWindow;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var uiapp = commandData.Application;
            var uidoc = uiapp.ActiveUIDocument;

            if (uidoc == null || uidoc.Document == null)
            {
                TaskDialog.Show("Notice", "Please open a Revit project before running this add-in.");
                return Result.Cancelled;
            }

            try
            {
                var doc = uidoc.Document;
                var currentSelection = uidoc.Selection.GetElementIds();

                // Xác định ngữ cảnh khởi tạo (Context-aware)
                SmartSelectMode initialMode = currentSelection.Count > 0 ? SmartSelectMode.DeepFilter : SmartSelectMode.RulePick;

                // Nếu cửa sổ đã mở, kích hoạt và cập nhật ngữ cảnh
                if (_currentWindow != null && _currentWindow.IsLoaded)
                {
                    if (currentSelection.Count > 0)
                    {
                        _currentWindow.LoadDeepFilter(currentSelection);
                    }

                    _currentWindow.Activate();
                    return Result.Succeeded;
                }

                // Mở cửa sổ mới
                var handler = RevitExternalEventHandler.Create(out _);
                _currentWindow = new SmartSelectWindow(uiapp, handler, initialMode, currentSelection);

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
                Debug.WriteLine($"[SmartSelectCommand.Execute] Exception: {ex}");
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
