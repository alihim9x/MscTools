using System;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ElementCoordinateExtractor.Services;
using ElementCoordinateExtractor.Views;

namespace ElementCoordinateExtractor
{
    /// <summary>Exports sheets to DWG, then eTransmits them (AutoCAD 2025+) – one zip per sheet.</summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class EtransmitExportCommand : IExternalCommand
    {
        // Only one window open at a time
        private static EtransmitExportWindow? _currentWindow;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var uiapp = commandData.Application;
            var uidoc = uiapp.ActiveUIDocument;

            if (uidoc?.Document == null || uidoc.Document.IsFamilyDocument)
            {
                TaskDialog.Show("Export DWG + eTransmit", "Please open a Revit project (not a family) before running this command.");
                return Result.Cancelled;
            }

            if (_currentWindow != null && _currentWindow.IsLoaded)
            {
                _currentWindow.Activate();
                return Result.Succeeded;
            }

            try
            {
                var handler = RevitExternalEventHandler.Create(out _);
                _currentWindow = new EtransmitExportWindow(uiapp, handler);
                _ = new WindowInteropHelper(_currentWindow) { Owner = uiapp.MainWindowHandle };
                _currentWindow.Closed += (s, e) => _currentWindow = null;
                _currentWindow.Show();
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                EtransmitExportService.AppendLog(
                    System.IO.Path.Combine(EtransmitExportService.LogFolder, "ui_errors.log"),
                    $"Could not open the Export DWG + eTransmit window:{Environment.NewLine}{ex}");
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
