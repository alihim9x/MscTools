using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;
using ElementCoordinateExtractor.Views;

namespace ElementCoordinateExtractor
{
    public class PlankSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            if (elem == null || elem.Category == null) return false;

            // Chấp nhận các đối tượng sàn kết cấu, dầm kết cấu hoặc cấu kiện đúc sẵn
            var cat = elem.Category;
            var catId = cat.Id.Value;

            return catId == (long)BuiltInCategory.OST_Floors ||
                   catId == (long)BuiltInCategory.OST_StructuralFraming ||
                   catId == (long)BuiltInCategory.OST_GenericModel ||
                   catId == (long)BuiltInCategory.OST_Parts ||
                   catId == (long)BuiltInCategory.OST_StructuralFoundation;
        }

        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class PlankRebarCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var uiapp = commandData?.Application;
            var uidoc = uiapp?.ActiveUIDocument;
            var doc = uidoc?.Document;

            if (uidoc == null || doc == null)
            {
                TaskDialog.Show("Thông Báo", "Vui lòng mở một mô hình dự án Revit trước khi chạy lệnh.");
                return Result.Cancelled;
            }

            try
            {
                Element? targetElement = null;

                // 1. Kiểm tra đối tượng đang được chọn trước trong mô hình
                var selectedIds = uidoc.Selection.GetElementIds();
                if (selectedIds != null && selectedIds.Count > 0)
                {
                    foreach (var id in selectedIds)
                    {
                        var elem = doc.GetElement(id);
                        if (elem != null && elem.Category != null)
                        {
                            targetElement = elem;
                            break;
                        }
                    }
                }

                // 2. Nếu chưa chọn đối tượng -> Cho phép người dùng click chọn trực tiếp trên View
                if (targetElement == null)
                {
                    try
                    {
                        var filter = new PlankSelectionFilter();
                        var pickedRef = uidoc.Selection.PickObject(
                            ObjectType.Element, 
                            filter, 
                            "Chọn một cấu kiện Precast Plank (Floor hoặc Structural Framing) trong mô hình:");

                        if (pickedRef != null)
                        {
                            targetElement = doc.GetElement(pickedRef);
                        }
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    {
                        // Người dùng nhấn ESC để hủy bỏ
                        return Result.Cancelled;
                    }
                }

                if (targetElement == null)
                {
                    TaskDialog.Show("Precast Plank", "Chưa chọn được cấu kiện phù hợp để trích xuất mặt cắt.");
                    return Result.Cancelled;
                }

                // 3. Trích xuất hình học 3D và các đa giác mặt cắt 2D của Plank
                var geometryModel = PlankGeometryService.ExtractPlankGeometry(targetElement);

                // Thu thập danh sách các chủng loại thép RebarBarType trong dự án Revit
                try
                {
                    PlankRebarWindow.PopulateRebarTypes(doc);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlankRebarCommand] Lỗi nạp RebarBarType: {ex.Message}");
                }

                // 4. Mở cửa sổ giao diện tương tác PlankRebarWindow
                var window = new PlankRebarWindow(doc, targetElement, geometryModel);
                var helper = new WindowInteropHelper(window)
                {
                    Owner = uiapp?.MainWindowHandle ?? IntPtr.Zero
                };

                window.ShowDialog();
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlankRebarCommand.Execute] Error: {ex}");
                TaskDialog.Show("Lỗi Precast Plank", $"Đã xảy ra lỗi khi trích xuất hình học:\n{ex.Message}\n\nChi tiết:\n{ex}");
                return Result.Failed;
            }
        }
    }
}
