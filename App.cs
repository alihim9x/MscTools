using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using ElementCoordinateExtractor.Services;
using ElementCoordinateExtractor.Views;

namespace ElementCoordinateExtractor
{
    public class App : IExternalApplication
    {
        private static UIControlledApplication? _controlledApp;

        public Result OnStartup(UIControlledApplication application)
        {
            _controlledApp = application;

            try
            {
                // 1. Đăng ký sự kiện theo dõi quá trình Synchronize With Central
                application.ControlledApplication.DocumentSynchronizingWithCentral += OnDocumentSynchronizingWithCentral;
                application.ControlledApplication.DocumentChanged += OnDocumentChanged;
                application.ControlledApplication.DocumentSynchronizedWithCentral += OnDocumentSynchronizedWithCentral;

                // 2. Thiết lập thanh Ribbon
                string tabName = "MscTools";

                try
                {
                    application.CreateRibbonTab(tabName);
                }
                catch
                {
                    // Tab đã tồn tại
                }

                string thisAssemblyPath = Assembly.GetExecutingAssembly().Location;

                // ===== PANEL 1: COORDINATES =====
                var coordPanel = GetOrCreateRibbonPanel(application, tabName, "Coordinates");

                // Nút 1: Element Coordinate
                var button1Data = new PushButtonData(
                    "Btn_ElementCoordinates",
                    "Element\nCoordinate",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.Command")
                {
                    ToolTip = "Extract element coordinates (Family / Instance) and write to parameters.",
                    LongDescription = "Batch extract coordinates (X, Y, Z, Rotation) of family instances based on Project Base Point, Survey Point, or Internal Origin, and write directly into selected parameters.",
                    LargeImage = LoadRibbonIcon("ElementCoordinate", 32),
                    Image = LoadRibbonIcon("ElementCoordinate", 16)
                };

                // Nút 2: Relocate Elements
                var button2Data = new PushButtonData(
                    "Btn_RelocateElements",
                    "Relocate\nElements",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.RelocateCommand")
                {
                    ToolTip = "Inspect coordinates and relocate or copy elements to new positions.",
                    LongDescription = "Select elements to view current coordinates and move or copy them to new absolute coordinates or delta displacement (X, Y, Z).",
                    LargeImage = LoadRibbonIcon("RelocateElements", 32),
                    Image = LoadRibbonIcon("RelocateElements", 16)
                };

                // Nút 3: CoG Maker (Xác định trọng tâm và Đặt/Dời Detail Item)
                var buttonCogData = new PushButtonData(
                    "Btn_CogMaker",
                    "CoG\nMaker",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.CogMakerCommand")
                {
                    ToolTip = "Compute volumetric Center of Gravity (CoG) and place/relocate Detail Item symbols.",
                    LongDescription = "Calculates true geometric volumetric centroid from 3D solids of elements, projects it onto the Active View plane (Plan or Section), and places or moves CoG symbols automatically.",
                    LargeImage = LoadRibbonIcon("CogMaker", 32),
                    Image = LoadRibbonIcon("CogMaker", 16)
                };

                coordPanel.AddItem(button1Data);
                coordPanel.AddItem(button2Data);
                coordPanel.AddItem(buttonCogData);

                // ===== PANEL 2: REBAR =====
                var rebarPanel = GetOrCreateRibbonPanel(application, tabName, "Rebar");

                // Nút 4: Rebar Shape Image
                var buttonRebarData = new PushButtonData(
                    "Btn_RebarShapeImage",
                    "Rebar\nShape Image",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.RebarShapeImageCommand")
                {
                    ToolTip = "Automatically generate bending shape diagrams for schedule tables.",
                    LongDescription = "Extracts 3D geometry of selected rebars (including custom shapes and freeform rebars), generates dimensioned bending diagrams, and sets them directly into the Shape Image parameter.",
                    LargeImage = LoadRibbonIcon("RebarShapeImage", 32),
                    Image = LoadRibbonIcon("RebarShapeImage", 16)
                };

                // Nút 4b: Precast Plank Detailing
                var buttonPlankData = new PushButtonData(
                    "Btn_PlankRebar",
                    "Plank\nDetailing",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.PlankRebarCommand")
                {
                    ToolTip = "Precast plank section extractor & rebar detailing preview.",
                    LongDescription = "Trích xuất hình học 2D mặt cắt ngang, mặt cắt dọc và mặt bằng của cấu kiện Precast Plank, xem trước tương tác và cấu hình lồng cốt thép.",
                    LargeImage = LoadRibbonIcon("PlankDetailing", 32),
                    Image = LoadRibbonIcon("PlankDetailing", 16)
                };

                // Nút 4c: Precast Fender Downstand (B0: preview hình học; tạm dùng icon Plank)
                var buttonFenderData = new PushButtonData(
                    "Btn_FenderDownstand",
                    "Fender\nDownstand",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.FenderDownstandCommand")
                {
                    ToolTip = "Precast fender downstand: geometry preview (sections + 3D) before rebar detailing.",
                    LongDescription = "Đọc hình khối thật của khối Fender Downstand (PF1/PF2, FB01...), tự tìm mặt cắt tại mọi chỗ tiết diện đổi và hiện 3D. Bước B0: chỉ xem, không tạo thép.",
                    LargeImage = LoadRibbonIcon("PlankDetailing", 32),
                    Image = LoadRibbonIcon("PlankDetailing", 16)
                };

                rebarPanel.AddItem(buttonRebarData);
                rebarPanel.AddItem(buttonPlankData);
                rebarPanel.AddItem(buttonFenderData);

                // ===== PANEL 3: TRACKER =====
                var trackerPanel = GetOrCreateRibbonPanel(application, tabName, "Tracker");

                // Nút 5: Sync Tracker
                var button3Data = new PushButtonData(
                    "Btn_SyncHistory",
                    "Sync\nTracker",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.SyncHistoryCommand")
                {
                    ToolTip = "Monitor and track model changes during Synchronize with Central.",
                    LongDescription = "Tracks elements added, modified, or deleted during sync sessions, categorizes by user, highlights changes in 3D, and logs history to CSV.",
                    LargeImage = LoadRibbonIcon("SyncTracker", 32),
                    Image = LoadRibbonIcon("SyncTracker", 16)
                };

                trackerPanel.AddItem(button3Data);

                // ===== PANEL 4: SELECTION =====
                var selectionPanel = GetOrCreateRibbonPanel(application, tabName, "Selection");

                // Nút 6: Smart Select (Quét chọn & Lọc đối tượng nâng cao)
                var buttonSmartSelectData = new PushButtonData(
                    "Btn_SmartSelect",
                    "Smart\nSelect",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.SmartSelectCommand")
                {
                    ToolTip = "Advanced object selection and filtering by parameters, exemplar, or deep breakdown.",
                    LongDescription = "Intelligently select, isolate, and filter elements in Revit model: pick similar elements based on an exemplar's parameters, drag-box select with custom parameter rules, or deeply break down current selection by Category and Type.",
                    LargeImage = LoadRibbonIcon("SmartSelect", 32),
                    Image = LoadRibbonIcon("SmartSelect", 16)
                };

                selectionPanel.AddItem(buttonSmartSelectData);

                // ===== PANEL 5: EXPORT =====
                var exportPanel = GetOrCreateRibbonPanel(application, tabName, "Export");

                // Button 7: Export DWG + eTransmit
                var buttonEtransmitData = new PushButtonData(
                    "Btn_EtransmitExport",
                    "DWG +\neTransmit",
                    thisAssemblyPath,
                    "ElementCoordinateExtractor.EtransmitExportCommand")
                {
                    ToolTip = "Export sheets to DWG, then eTransmit each sheet into its own zip (AutoCAD 2025+).",
                    LongDescription = "Exports sheets to DWG with a DWG export setup of the project, then uses AutoCAD (2025 or later, in the background) to eTransmit: bind xrefs, purge, include fonts and images. One zip per sheet, named by a sheet/project parameter template saved per project.",
                    LargeImage = LoadRibbonIcon("EtransmitExport", 32),
                    Image = LoadRibbonIcon("EtransmitExport", 16)
                };

                exportPanel.AddItem(buttonEtransmitData);

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[App.OnStartup] Error: {ex}");
                return Result.Failed;
            }
        }

        private static RibbonPanel GetOrCreateRibbonPanel(UIControlledApplication app, string tabName, string panelName)
        {
            var panels = app.GetRibbonPanels(tabName);
            foreach (var p in panels)
            {
                if (string.Equals(p.Name, panelName, StringComparison.OrdinalIgnoreCase))
                {
                    return p;
                }
            }
            return app.CreateRibbonPanel(tabName, panelName);
        }

        /// <summary>
        /// Nạp biểu tượng Ribbon ImageSource an toàn: Ưu tiên Pack URI, fallback đọc tệp đĩa cạnh Assembly.
        /// </summary>
        private static BitmapImage? LoadRibbonIcon(string iconName, int size)
        {
            try
            {
                // 1. Tải qua Pack URI WPF Resource
                string packUri = $"pack://application:,,,/MscTool;component/Resources/Icons/{iconName}_{size}.png";
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(packUri, UriKind.Absolute);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                try
                {
                    // 2. Fallback tải từ file Resources/Icons/ cạnh DLL
                    string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                    string filePath = Path.Combine(dir, "Resources", "Icons", $"{iconName}_{size}.png");
                    if (File.Exists(filePath))
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        return bitmap;
                    }
                }
                catch
                {
                    // Không crash nếu không load được icon
                }
                return null;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try
            {
                application.ControlledApplication.DocumentSynchronizingWithCentral -= OnDocumentSynchronizingWithCentral;
                application.ControlledApplication.DocumentChanged -= OnDocumentChanged;
                application.ControlledApplication.DocumentSynchronizedWithCentral -= OnDocumentSynchronizedWithCentral;
            }
            catch { }

            return Result.Succeeded;
        }

        private void OnDocumentSynchronizingWithCentral(object? sender, DocumentSynchronizingWithCentralEventArgs e)
        {
            // Bắt đầu đợt Sync -> Khởi tạo bộ đếm
            SyncTrackerService.Instance.StartSyncSession();
        }

        private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
        {
            // Ghi nhận các element ID thay đổi liên tục trong suốt phiên làm việc (cả trước và trong lúc Sync)
            SyncTrackerService.Instance.RecordChanges(
                e.GetAddedElementIds(),
                e.GetModifiedElementIds(),
                e.GetDeletedElementIds());
        }

        private void OnDocumentSynchronizedWithCentral(object? sender, DocumentSynchronizedWithCentralEventArgs e)
        {
            var doc = e.Document;
            if (doc == null) return;

            try
            {
                // Tổng hợp dữ liệu ngầm và lưu file log CSV
                SyncTrackerService.Instance.ProcessSyncCompletion(doc);

                // Tạm thời tắt tính năng tự động hiện popup sau mỗi lần Sync (theo yêu cầu).
                // Addin chỉ hiển thị bảng khi người dùng chủ động nhấn nút "Lịch Sử Đồng Bộ" trên thanh Ribbon.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[App] Lỗi sau khi Sync: {ex.Message}");
            }
        }
    }
}
