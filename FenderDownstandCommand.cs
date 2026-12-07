using System;
using System.Runtime.CompilerServices;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Services;
using ElementCoordinateExtractor.Views;

namespace ElementCoordinateExtractor
{
    public class FenderSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            if (elem?.Category == null) return false;
            long catId = elem.Category.Id.Value;
            return catId == (long)BuiltInCategory.OST_StructuralFraming ||
                   catId == (long)BuiltInCategory.OST_GenericModel ||
                   catId == (long)BuiltInCategory.OST_StructuralFoundation ||
                   catId == (long)BuiltInCategory.OST_StructuralColumns ||
                   catId == (long)BuiltInCategory.OST_Walls ||
                   catId == (long)BuiltInCategory.OST_Floors;
        }

        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    /// <summary>
    /// Fender Downstand Rebar – bước B0: preview hình học (không tạo thép, không sửa model).
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class FenderDownstandCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var uiapp = commandData?.Application;
            var uidoc = uiapp?.ActiveUIDocument;
            var doc = uidoc?.Document;
            if (uiapp == null || uidoc == null || doc == null)
            {
                TaskDialog.Show("Fender Downstand", "Vui lòng mở một mô hình dự án Revit trước khi chạy lệnh.");
                return Result.Cancelled;
            }

            try
            {
                Element? host = null;
                var filter = new FenderSelectionFilter();
                foreach (var id in uidoc.Selection.GetElementIds())
                {
                    var e = doc.GetElement(id);
                    if (e != null && filter.AllowElement(e))
                    {
                        host = e;
                        break;
                    }
                }

                if (host == null)
                {
                    try
                    {
                        var r = uidoc.Selection.PickObject(ObjectType.Element, filter,
                            "Chọn một khối Fender Downstand (PF1/PF2, FB01...)");
                        host = r != null ? doc.GetElement(r) : null;
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    {
                        return Result.Cancelled;
                    }
                }

                if (host == null)
                {
                    TaskDialog.Show("Fender Downstand", "Chưa chọn được cấu kiện phù hợp.");
                    return Result.Cancelled;
                }

                // HelixToolkit.Wpf được nhúng trong MscTool.dll: phải đăng ký trước khi chạm tới cửa sổ.
                EmbeddedAssemblyLoader.Register();
                ShowPreview(uiapp, host);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                FenderLog.Write("FenderDownstandCommand.Execute", ex);
                TaskDialog.Show("Fender Downstand – lỗi",
                    $"{ex.Message}\n\nChi tiết đã ghi vào:\n{FenderLog.LogPath}\n\n{ex}");
                return Result.Failed;
            }
        }

        /// <summary>Tách riêng để kiểu HelixToolkit chỉ được nạp sau khi đã đăng ký bộ nạp DLL nhúng.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ShowPreview(UIApplication uiapp, Element host)
        {
            var service = FenderGeometryService.Create(host, flipFront: false);
            var window = new FenderPreviewWindow(host, service, flip: false);
            _ = new WindowInteropHelper(window) { Owner = uiapp.MainWindowHandle };
            window.ShowDialog();
        }
    }
}
