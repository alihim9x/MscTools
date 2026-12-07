using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;
using HelixToolkit.Wpf;
using RevitElement = Autodesk.Revit.DB.Element;

namespace ElementCoordinateExtractor.Views
{
    /// <summary>
    /// B0 – Preview hình học Fender Downstand: mặt cắt tại mọi chỗ tiết diện đổi (có dim), 3D,
    /// cover chung + cover riêng từng mặt (pick trên 3D). Chỉ đọc model, không tạo hay sửa gì trong Revit;
    /// cover chỉ giữ trong phiên làm việc.
    /// </summary>
    public partial class FenderPreviewWindow : Window
    {
        private static readonly Brush ConcreteFill = Freeze(new SolidColorBrush(Color.FromRgb(0xDD, 0xE1, 0xE6)));
        private static readonly Brush EdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x8A, 0x94, 0x9E)));
        private static readonly Brush CutBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x46, 0x82, 0xB4)));
        private static readonly Brush SelectedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0x5D, 0x0C)));
        private static readonly Brush CoverBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x6F, 0xD1)));
        private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)));

        // Vật liệu mặt bê tông trong 3D
        private static readonly Material FaceNormalMat = FreezeMat(Color.FromArgb(70, 0x8C, 0xAA, 0xC8));
        private static readonly Material FaceLockedMat = FreezeMat(Color.FromArgb(55, 0x9A, 0x9A, 0x9A));
        private static readonly Material FaceOverrideMat = FreezeMat(Color.FromArgb(130, 0xF2, 0x8C, 0x28));
        private static readonly Material FaceHoverMat = FreezeMat(Color.FromArgb(130, 0x7F, 0xC8, 0xF8));
        private static readonly Material FaceSelectedMat = FreezeMat(Color.FromArgb(180, 0x1F, 0x6F, 0xD1));

        /// <summary>Cover chung mặc định (mm). Cover Revit của host sẽ đưa về 0 khi đặt thép.</summary>
        private const double DefaultCoverMm = 50.0;

        private readonly RevitElement _host;
        private FenderGeometryService _service;
        private FenderGeometryModel _model = new();
        private bool _flip;
        private int _userSectionCounter;
        private readonly ObservableCollection<FenderSection> _sections = new();
        private readonly HelixViewport3D _viewport;
        private readonly ModelVisual3D _planeLayer = new();
        private readonly ModelVisual3D _faceLayer = new();
        private readonly ModelVisual3D _coverLabelLayer = new();

        // Cover: chỉ giữ trong phiên làm việc, không ghi vào model.
        private double _defaultCover = DefaultCoverMm;
        private readonly Dictionary<int, double> _overrides = new();
        private readonly ObservableCollection<CoverOverrideItem> _overrideItems = new();
        private readonly Dictionary<GeometryModel3D, int> _faceByModel = new();
        private readonly Dictionary<int, GeometryModel3D> _modelByFace = new();
        private GeometryModel3D? _lockedModel;
        private int _selectedFace = -1;
        private int _hoverFace = -1;
        private bool _syncingOverrideList;

        private sealed class CoverOverrideItem
        {
            public CoverOverrideItem(int faceIndex, string display) { FaceIndex = faceIndex; Display = display; }
            public int FaceIndex { get; }
            public string Display { get; }
        }

        public FenderPreviewWindow(RevitElement host, FenderGeometryService service, bool flip)
        {
            InitializeComponent();
            _host = host;
            _service = service;
            _flip = flip;

            _viewport = CreateViewport();
            _viewport.PreviewMouseLeftButtonDown += Viewport_PreviewMouseLeftButtonDown;
            _viewport.MouseMove += Viewport_MouseMove;
            _viewport.MouseLeave += (_, _) => Guard("Bỏ sáng mặt", () => SetHover(-1));
            Viewport3DHost.Child = _viewport;
            SectionList.ItemsSource = _sections;
            OverrideList.ItemsSource = _overrideItems;
            DefaultCoverBox.Text = _defaultCover.ToString("0", CultureInfo.InvariantCulture);

            LoadModel(_service.Build());
        }

        // ------------------------------------------------------------------
        // Nạp dữ liệu
        // ------------------------------------------------------------------

        private void LoadModel(FenderGeometryModel model)
        {
            _model = model;
            HostTitle.Text = model.Title;

            // Mặt của khối đổi theo hệ trục: bỏ hết cover riêng cũ, giữ cover chung.
            _overrides.Clear();
            _selectedFace = -1;
            _hoverFace = -1;
            RefreshOverrideList();
            UpdateSelectedFacePanel();

            _sections.Clear();
            foreach (var s in model.Sections) _sections.Add(s);
            _userSectionCounter = 0;
            UpdateSectionCount();

            Build3D();
            SetDefaultCamera();
            if (_sections.Count > 0) SectionList.SelectedIndex = 0;
            RedrawAll2D();

            // Thanh trạng thái chỉ hiện cảnh báo, không có thì để trống.
            var warnings = model.Warnings.Distinct().ToList();
            StatusText.Text = warnings.Count == 0 ? "" : "⚠ " + string.Join("  ·  ", warnings) + $"  (log: {FenderLog.LogPath})";
            StatusText.Foreground = Brushes.DarkOrange;
        }

        private void UpdateSectionCount()
        {
            int auto = _sections.Count(s => !s.IsUserDefined);
            int user = _sections.Count - auto;
            int removed = _model.Sections.Count - auto;
            SectionCountText.Text = (user > 0 ? $"{auto} tự động + {user} thêm tay" : $"{auto} tự động")
                                    + (removed > 0 ? $"  (đã xoá {removed} tự động)" : "");
            RestoreSectionsButton.IsEnabled = removed > 0;
        }

        private FenderSection? SelectedSection => SectionList.SelectedItem as FenderSection;

        // ------------------------------------------------------------------
        // 3D
        // ------------------------------------------------------------------

        private static HelixViewport3D CreateViewport()
        {
            return new HelixViewport3D
            {
                Background = Brushes.White,
                ShowViewCube = true,
                ShowCoordinateSystem = true,
                ZoomExtentsWhenLoaded = false,
                IsHeadLightEnabled = false,
                CameraRotationMode = CameraRotationMode.Turntable,
                ModelUpDirection = new Vector3D(0, 0, 1),
                RotateGesture = new MouseGesture(MouseAction.RightClick),
                RotateGesture2 = new MouseGesture(MouseAction.MiddleClick, ModifierKeys.Shift),
                PanGesture = new MouseGesture(MouseAction.MiddleClick)
            };
        }

        private void Build3D()
        {
            _viewport.Children.Clear();
            _viewport.Children.Add(new DefaultLights());

            // Vật thể đục trước, trong suốt sau để WPF hoà màu đúng hơn.
            if (_model.EmbeddedTriangles.Count > 0)
            {
                _viewport.Children.Add(MakeMesh(_model.EmbeddedTriangles, Color.FromRgb(0x5A, 0x5F, 0x6B)));
            }

            _viewport.Children.Add(new LinesVisual3D
            {
                Color = Color.FromRgb(0x4A, 0x55, 0x60),
                Thickness = 1.0,
                Points = ToPoints(_model.Edges.Concat(_model.EmbeddedEdges))
            });

            AddAxes();

            BuildFaceModels();
            _viewport.Children.Add(_faceLayer);

            _coverLabelLayer.Children.Clear();
            _viewport.Children.Add(_coverLabelLayer);
            UpdateCoverLabels();

            _planeLayer.Children.Clear();
            _viewport.Children.Add(_planeLayer);
            UpdatePlanes();
        }

        // ------------------------------------------------------------------
        // Mặt bê tông: pick và cover
        // ------------------------------------------------------------------

        private void BuildFaceModels()
        {
            _faceByModel.Clear();
            _modelByFace.Clear();
            var group = new Model3DGroup();

            // Mặt vát và mặt cong gộp chung một mảng, không pick được (nhưng vẫn chắn tia pick).
            var locked = _model.Faces.Where(f => !f.Pickable).SelectMany(f => f.Triangles).ToList();
            _lockedModel = null;
            if (locked.Count > 0)
            {
                _lockedModel = new GeometryModel3D(MakeMeshGeometry(locked), FaceLockedMat) { BackMaterial = FaceLockedMat };
                group.Children.Add(_lockedModel);
            }

            foreach (var f in _model.Faces.Where(f => f.Pickable && f.Triangles.Count > 0))
            {
                var mat = MaterialFor(f.Index);
                var gm = new GeometryModel3D(MakeMeshGeometry(f.Triangles), mat) { BackMaterial = mat };
                _faceByModel[gm] = f.Index;
                _modelByFace[f.Index] = gm;
                group.Children.Add(gm);
            }
            _faceLayer.Content = group;
        }

        private Material MaterialFor(int faceIndex)
        {
            if (faceIndex == _selectedFace) return FaceSelectedMat;
            if (faceIndex == _hoverFace) return FaceHoverMat;
            return _overrides.ContainsKey(faceIndex) ? FaceOverrideMat : FaceNormalMat;
        }

        private void RefreshFaceMaterial(int faceIndex)
        {
            if (faceIndex < 0 || !_modelByFace.TryGetValue(faceIndex, out var gm)) return;
            var mat = MaterialFor(faceIndex);
            gm.Material = mat;
            gm.BackMaterial = mat;
        }

        private void UpdateCoverLabels()
        {
            _coverLabelLayer.Children.Clear();
            foreach (var kv in _overrides)
            {
                var f = _model.Faces[kv.Key];
                _coverLabelLayer.Children.Add(new BillboardTextVisual3D
                {
                    Text = $"{kv.Value:0}",
                    Position = new Point3D(f.Centroid.X, f.Centroid.Y, f.Centroid.Z),
                    Foreground = SelectedBrush,
                    Background = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
                    FontSize = 13,
                    FontWeight = FontWeights.Bold
                });
            }
        }

        /// <summary>Cover (mm) của một mặt: cover riêng nếu có, không thì cover chung.</summary>
        private double CoverFor(int faceIndex) =>
            faceIndex >= 0 && _overrides.TryGetValue(faceIndex, out double v) ? v : _defaultCover;

        /// <summary>Mặt pick được gần mắt nhất tại điểm chuột; -1 nếu trúng mặt vát/cong hoặc khoảng trống.</summary>
        private int HitFace(Point p)
        {
            var hits = new List<(double Dist, GeometryModel3D Model)>();
            VisualTreeHelper.HitTest(_viewport.Viewport, null, r =>
            {
                if (r is RayMeshGeometry3DHitTestResult rm && rm.ModelHit is GeometryModel3D gm)
                {
                    hits.Add((rm.DistanceToRayOrigin, gm));
                }
                return HitTestResultBehavior.Continue;
            }, new PointHitTestParameters(p));

            foreach (var h in hits.OrderBy(h => h.Dist))
            {
                if (_faceByModel.TryGetValue(h.Model, out int idx)) return idx;
                if (ReferenceEquals(h.Model, _lockedModel)) return -1;
                // Các vật khác (mặt phẳng cắt, mũi tên, bản thép...) cho tia đi xuyên qua.
            }
            return -1;
        }

        /// <summary>Bỏ qua chuột trên view cube / hệ trục góc màn hình (chúng là Viewport3D riêng của Helix).</summary>
        private bool IsOnMainScene(object originalSource)
        {
            var d = originalSource as DependencyObject;
            while (d != null)
            {
                if (d is Viewport3D vp) return ReferenceEquals(vp, _viewport.Viewport);
                if (ReferenceEquals(d, _viewport)) return true;
                d = d is Visual || d is Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return true;
        }

        private void Viewport_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed
                || e.MiddleButton == MouseButtonState.Pressed) return;
            Guard("Sáng mặt dưới chuột", () =>
            {
                int idx = IsOnMainScene(e.OriginalSource) ? HitFace(e.GetPosition(_viewport.Viewport)) : -1;
                SetHover(idx);
            });
        }

        private void Viewport_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsOnMainScene(e.OriginalSource)) return;
            Guard("Chọn mặt", () => SelectFace(HitFace(e.GetPosition(_viewport.Viewport))));
        }

        private void SetHover(int idx)
        {
            if (idx == _hoverFace) return;
            int old = _hoverFace;
            _hoverFace = idx;
            RefreshFaceMaterial(old);
            RefreshFaceMaterial(idx);
            _viewport.Cursor = idx >= 0 ? Cursors.Hand : null;
        }

        private void SelectFace(int idx)
        {
            if (idx == _selectedFace) return;
            int old = _selectedFace;
            _selectedFace = idx;
            RefreshFaceMaterial(old);
            RefreshFaceMaterial(idx);
            UpdateSelectedFacePanel();

            _syncingOverrideList = true;
            OverrideList.SelectedItem = _overrideItems.FirstOrDefault(i => i.FaceIndex == idx);
            _syncingOverrideList = false;
        }

        private void UpdateSelectedFacePanel()
        {
            if (_selectedFace < 0 || _selectedFace >= _model.Faces.Count)
            {
                SelectedFaceText.Text = "Mặt đang chọn: (bấm chuột trái vào một mặt trên 3D)";
                FaceCoverRow.IsEnabled = false;
                FaceCoverBox.Text = "";
                return;
            }
            var f = _model.Faces[_selectedFace];
            bool own = _overrides.TryGetValue(f.Index, out double v);
            SelectedFaceText.Text = own
                ? $"Mặt đang chọn: {f.Name} – cover riêng {v:0} mm"
                : $"Mặt đang chọn: {f.Name} – dùng cover chung {_defaultCover:0} mm";
            FaceCoverRow.IsEnabled = true;
            FaceCoverBox.Text = (own ? v : _defaultCover).ToString("0", CultureInfo.InvariantCulture);
        }

        private void RefreshOverrideList()
        {
            _syncingOverrideList = true;
            _overrideItems.Clear();
            foreach (var kv in _overrides.OrderBy(k => _model.Faces[k.Key].Name, StringComparer.CurrentCulture))
            {
                _overrideItems.Add(new CoverOverrideItem(kv.Key, $"{_model.Faces[kv.Key].Name} = {kv.Value:0} mm"));
            }
            OverrideList.SelectedItem = _overrideItems.FirstOrDefault(i => i.FaceIndex == _selectedFace);
            _syncingOverrideList = false;
        }

        private void CoverChanged()
        {
            RefreshOverrideList();
            UpdateSelectedFacePanel();
            UpdateCoverLabels();
            DrawSection();
        }

        private void ApplyDefaultCover_Click(object sender, RoutedEventArgs e)
        {
            Guard("Đổi cover chung", () =>
            {
                if (!TryReadCover(DefaultCoverBox.Text, out double v)) return;
                _defaultCover = v;
                CoverChanged();
            });
        }

        private void ApplyFaceCover_Click(object sender, RoutedEventArgs e)
        {
            Guard("Đổi cover riêng", () =>
            {
                if (_selectedFace < 0) return;
                if (!TryReadCover(FaceCoverBox.Text, out double v)) return;
                _overrides[_selectedFace] = v;
                RefreshFaceMaterial(_selectedFace);
                CoverChanged();
            });
        }

        private void ResetFaceCover_Click(object sender, RoutedEventArgs e)
        {
            Guard("Về cover chung", () =>
            {
                if (_selectedFace < 0 || !_overrides.Remove(_selectedFace)) return;
                RefreshFaceMaterial(_selectedFace);
                CoverChanged();
            });
        }

        private void OverrideList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingOverrideList) return;
            Guard("Chọn mặt từ danh sách", () =>
            {
                if (OverrideList.SelectedItem is CoverOverrideItem item) SelectFace(item.FaceIndex);
            });
        }

        private bool TryReadCover(string? text, out double v)
        {
            if (TryParseMm(text, out v) && v >= 0 && v <= 300) return true;
            MessageBox.Show(this, "Nhập cover từ 0 đến 300 mm.", "Cover", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        private static Material FreezeMat(Color c)
        {
            var m = new DiffuseMaterial(new SolidColorBrush(c));
            m.Freeze();
            return m;
        }

        private static MeshGeometry3D MakeMeshGeometry(IEnumerable<FPoint3[]> triangles)
        {
            var mesh = new MeshGeometry3D();
            int idx = 0;
            foreach (var t in triangles)
            {
                foreach (var v in t)
                {
                    mesh.Positions.Add(new Point3D(v.X, v.Y, v.Z));
                    mesh.TriangleIndices.Add(idx++);
                }
            }
            return mesh;
        }

        private void AddAxes()
        {
            double l = _model.LengthMm, d = _model.DepthMm, h = _model.HeightMm;
            double size = Math.Max(l, Math.Max(d, h));
            double dia = Math.Max(15, size * 0.012);
            var o = new Point3D(0, 0, 0);

            AddArrow(o, new Point3D(Math.Max(300, l * 0.3), 0, 0), Brushes.Red, dia, "Dài (L)");
            // Mặt trước nằm ở Y = 0, phía ngoài là -Y.
            AddArrow(o, new Point3D(0, -Math.Max(400, d * 0.45), 0), Brushes.ForestGreen, dia, "MẶT TRƯỚC (fender)");
            AddArrow(o, new Point3D(0, 0, Math.Max(300, h * 0.3)), Brushes.RoyalBlue, dia, "Lên");
        }

        private void AddArrow(Point3D from, Point3D to, Brush fill, double dia, string label)
        {
            _viewport.Children.Add(new ArrowVisual3D { Point1 = from, Point2 = to, Diameter = dia, Fill = fill });
            _viewport.Children.Add(new BillboardTextVisual3D
            {
                Text = label,
                Position = to,
                Foreground = fill,
                Background = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                FontSize = 12
            });
        }

        private void UpdatePlanes()
        {
            _planeLayer.Children.Clear();
            var selected = SelectedSection;
            bool showAll = ShowAllPlanesCheck.IsChecked == true;

            foreach (var s in _sections)
            {
                bool isSel = ReferenceEquals(s, selected);
                if (!isSel && !showAll) continue;
                var color = isSel ? Color.FromArgb(110, 0xE8, 0x5D, 0x0C) : Color.FromArgb(35, 0x46, 0x82, 0xB4);
                _planeLayer.Children.Add(MakePlane(s, color, out Point3D labelPos));
                if (isSel)
                {
                    _planeLayer.Children.Add(new BillboardTextVisual3D
                    {
                        Text = s.Name,
                        Position = labelPos,
                        Foreground = SelectedBrush,
                        Background = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
                        FontSize = 14,
                        FontWeight = FontWeights.Bold
                    });
                }
            }
        }

        private ModelVisual3D MakePlane(FenderSection s, Color color, out Point3D labelPos)
        {
            double l = _model.LengthMm, d = _model.DepthMm, h = _model.HeightMm;
            double pad = Math.Max(l, Math.Max(d, h)) * 0.06;
            double p = s.PositionMm;
            Point3D[] c = s.Axis switch
            {
                FenderCutAxis.Length => new[]
                {
                    new Point3D(p, -pad, -pad), new Point3D(p, d + pad, -pad),
                    new Point3D(p, d + pad, h + pad), new Point3D(p, -pad, h + pad)
                },
                FenderCutAxis.Depth => new[]
                {
                    new Point3D(-pad, p, -pad), new Point3D(l + pad, p, -pad),
                    new Point3D(l + pad, p, h + pad), new Point3D(-pad, p, h + pad)
                },
                _ => new[]
                {
                    new Point3D(-pad, -pad, p), new Point3D(l + pad, -pad, p),
                    new Point3D(l + pad, d + pad, p), new Point3D(-pad, d + pad, p)
                }
            };
            labelPos = c[3];

            var mesh = new MeshGeometry3D();
            foreach (var pt in c) mesh.Positions.Add(pt);
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) mesh.TriangleIndices.Add(i);
            var mat = new DiffuseMaterial(new SolidColorBrush(color));
            return new ModelVisual3D { Content = new GeometryModel3D(mesh, mat) { BackMaterial = mat } };
        }

        private static ModelVisual3D MakeMesh(List<FPoint3[]> triangles, Color color)
        {
            var mesh = new MeshGeometry3D();
            int idx = 0;
            foreach (var t in triangles)
            {
                foreach (var v in t)
                {
                    mesh.Positions.Add(new Point3D(v.X, v.Y, v.Z));
                    mesh.TriangleIndices.Add(idx++);
                }
            }
            var mat = new DiffuseMaterial(new SolidColorBrush(color));
            return new ModelVisual3D { Content = new GeometryModel3D(mesh, mat) { BackMaterial = mat } };
        }

        private static Point3DCollection ToPoints(IEnumerable<FSegment3> segs)
        {
            var pts = new Point3DCollection();
            foreach (var s in segs)
            {
                pts.Add(new Point3D(s.A.X, s.A.Y, s.A.Z));
                pts.Add(new Point3D(s.B.X, s.B.Y, s.B.Z));
            }
            return pts;
        }

        private void SetDefaultCamera()
        {
            double l = _model.LengthMm, d = _model.DepthMm, h = _model.HeightMm;
            double size = Math.Max(l, Math.Max(d, h));
            var center = new Point3D(l / 2, d / 2, h / 2);
            // Nhìn từ phía trước – bên trái – trên xuống.
            var dir = new Vector3D(0.55, 1.0, -0.6);
            dir.Normalize();
            dir *= size * 2.8;
            if (_viewport.Camera is ProjectionCamera cam)
            {
                cam.Position = center - dir;
                cam.LookDirection = dir;
                cam.UpDirection = new Vector3D(0, 0, 1);
            }
            Dispatcher.BeginInvoke(new Action(() => _viewport.ZoomExtents(0)), DispatcherPriority.Loaded);
        }

        // ------------------------------------------------------------------
        // 2D
        // ------------------------------------------------------------------

        private sealed class Frame2D
        {
            public double MinX, MinY, Scale, OffX, OffY, CanvasH;
            public Point Map(double x, double y) => new(OffX + (x - MinX) * Scale, CanvasH - (OffY + (y - MinY) * Scale));
        }

        private static Frame2D? Fit(Canvas c, double minX, double maxX, double minY, double maxY, double margin)
        {
            double w = c.ActualWidth, h = c.ActualHeight;
            if (w < 20 || h < 20) return null;
            double dx = Math.Max(1, maxX - minX), dy = Math.Max(1, maxY - minY);
            double s = Math.Min((w - 2 * margin) / dx, (h - 2 * margin) / dy);
            if (s <= 0) s = 0.01;
            return new Frame2D
            {
                MinX = minX, MinY = minY, Scale = s, CanvasH = h,
                OffX = (w - dx * s) / 2, OffY = (h - dy * s) / 2
            };
        }

        private void RedrawAll2D()
        {
            DrawElevation();
            DrawPlan();
            DrawSection();
        }

        private void DrawElevation()
        {
            var c = ElevationCanvas;
            c.Children.Clear();
            double l = _model.LengthMm, h = _model.HeightMm;
            double pad = Math.Max(l, h) * 0.08;
            var f = Fit(c, -pad, l + pad, -pad, h + pad, 18);
            if (f == null) return;

            c.Children.Add(SegmentsPath(f, _model.Edges.Concat(_model.EmbeddedEdges), s => (s.A.X, s.A.Z, s.B.X, s.B.Z), EdgeBrush, 0.8));

            foreach (var s in _sections)
            {
                if (s.Axis == FenderCutAxis.Length) DrawCutLine(c, f, s, s.PositionMm, -pad * 0.7, s.PositionMm, h + pad * 0.7);
                else if (s.Axis == FenderCutAxis.Height) DrawCutLine(c, f, s, -pad * 0.7, s.PositionMm, l + pad * 0.7, s.PositionMm);
            }
        }

        private void DrawPlan()
        {
            var c = PlanCanvas;
            c.Children.Clear();
            double l = _model.LengthMm, d = _model.DepthMm;
            double pad = Math.Max(l, d) * 0.08;
            var f = Fit(c, -pad, l + pad, -pad, d + pad, 18);
            if (f == null) return;

            c.Children.Add(SegmentsPath(f, _model.Edges.Concat(_model.EmbeddedEdges), s => (s.A.X, s.A.Y, s.B.X, s.B.Y), EdgeBrush, 0.8));

            foreach (var s in _sections)
            {
                if (s.Axis == FenderCutAxis.Length) DrawCutLine(c, f, s, s.PositionMm, -pad * 0.7, s.PositionMm, d + pad * 0.7);
                else if (s.Axis == FenderCutAxis.Depth) DrawCutLine(c, f, s, -pad * 0.7, s.PositionMm, l + pad * 0.7, s.PositionMm);
            }

            var front = f.Map(l / 2, -pad * 0.45);
            AddText(c, "MẶT TRƯỚC", front.X, front.Y, Brushes.ForestGreen, 11, true, centered: true);
        }

        private void DrawCutLine(Canvas c, Frame2D f, FenderSection s, double x0, double y0, double x1, double y1)
        {
            bool sel = ReferenceEquals(s, SelectedSection);
            var a = f.Map(x0, y0);
            var b = f.Map(x1, y1);
            var line = new Line
            {
                X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
                Stroke = sel ? SelectedBrush : CutBrush,
                StrokeThickness = sel ? 2.2 : 1.0,
                StrokeDashArray = sel ? null : new DoubleCollection { 6, 3 },
                Cursor = Cursors.Hand,
                ToolTip = s.DisplayText,
                Tag = s
            };
            line.MouseLeftButtonDown += CutLine_MouseLeftButtonDown;
            c.Children.Add(line);
            string letter = s.Name.Split('-')[0];
            AddText(c, letter, b.X, b.Y - 8, sel ? SelectedBrush : CutBrush, 11, true, centered: true);
            AddText(c, letter, a.X, a.Y + 8, sel ? SelectedBrush : CutBrush, 11, true, centered: true);
        }

        private void CutLine_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Line { Tag: FenderSection s })
            {
                SectionList.SelectedItem = s;
                SectionList.ScrollIntoView(s);
                e.Handled = true;
            }
        }

        private void DrawSection()
        {
            var c = SectionCanvas;
            c.Children.Clear();
            var s = SelectedSection;
            if (s == null)
            {
                SectionHeader.Text = "Mặt cắt – chọn một mặt cắt ở danh sách bên trái";
                return;
            }
            SectionHeader.Text = $"Mặt cắt {s.DisplayText}";
            if (s.Loops.Count == 0)
            {
                AddText(c, "Mặt phẳng này không cắt qua khối.", 12, 12, LabelBrush, 12, false);
                return;
            }

            var all = s.Loops.SelectMany(l => l.Points).ToList();
            double minX = all.Min(p => p.X), maxX = all.Max(p => p.X);
            double minY = all.Min(p => p.Y), maxY = all.Max(p => p.Y);
            bool showDims = DimCheck.IsChecked == true;
            // Chừa chỗ cho 2 lớp dim mỗi phía + hàng chữ hướng nhìn ở trên.
            var f = Fit(c, minX, maxX, minY, maxY, showDims ? 72 : 30);
            if (f == null) return;

            // Bê tông (EvenOdd để lỗ rỗng không tô màu)
            var geo = new PathGeometry { FillRule = FillRule.EvenOdd };
            foreach (var loop in s.Loops)
            {
                geo.Figures.Add(MakeFigure(f, loop.Points, closed: true));
            }
            c.Children.Add(new Path { Data = geo, Fill = ConcreteFill, Stroke = Brushes.Black, StrokeThickness = 1.3 });

            // Đường lớp bảo vệ: mỗi cạnh dời theo cover của mặt chứa nó; vát mép được kéo về góc nhọn trước.
            foreach (var loop in s.Loops)
            {
                var (sharp, faces) = SharpenChamfers(loop.Points, loop.EdgeFaces);
                var covers = faces.Select(CoverFor).ToList();
                if (covers.All(cv => cv <= 0)) continue;
                var off = OffsetLoop(sharp, covers, loop.IsOuter);
                if (off.Count < 3) continue;
                var cg = new PathGeometry();
                cg.Figures.Add(MakeFigure(f, off, closed: true));
                c.Children.Add(new Path
                {
                    Data = cg, Stroke = CoverBrush, StrokeThickness = 1.0,
                    StrokeDashArray = new DoubleCollection { 4, 3 }
                });
            }

            if (showDims) DrawSectionDims(c, f, s);

            // Ghi chú hướng nhìn: đặt ở hai góc trên của khung để không bao giờ đè nhau.
            double rightEdge = c.ActualWidth - 8;
            switch (s.Axis)
            {
                case FenderCutAxis.Length:
                    AddText(c, "← SAU", 8, 4, LabelBrush, 11, true);
                    AddText(c, "TRƯỚC →", rightEdge, 4, Brushes.ForestGreen, 11, true, alignRight: true);
                    break;
                case FenderCutAxis.Depth:
                    AddText(c, "Nhìn từ mặt trước", 8, 4, LabelBrush, 11, true);
                    break;
                default:
                    AddText(c, "↑ SAU", 8, 4, LabelBrush, 11, true);
                    AddText(c, "↓ MẶT TRƯỚC", rightEdge, 4, Brushes.ForestGreen, 11, true, alignRight: true);
                    break;
            }
            string coverNote = _overrides.Count == 0
                ? $"Đường đứt nét xanh: cover {_defaultCover:0} mm"
                : $"Đường đứt nét xanh: cover chung {_defaultCover:0} mm, có {_overrides.Count} mặt cover riêng";
            AddText(c, coverNote, 10, c.ActualHeight - 20, CoverBrush, 10, false);
        }

        // ------------------------------------------------------------------
        // Dim chuỗi kiểu bản vẽ cho mặt cắt
        // ------------------------------------------------------------------

        /// <summary>Cạnh xiên ngắn hơn giá trị này được coi là vát mép: không dim, không chia chuỗi.</summary>
        private const double ChamferMaxMm = 100.0;
        private const double DimGap1 = 24;   // px từ mép khối tới chuỗi dim
        private const double DimGap2 = 46;   // px từ mép khối tới dim tổng

        private static void DrawSectionDims(Canvas c, Frame2D f, FenderSection s)
        {
            var pts = new List<FPoint2>();
            foreach (var loop in s.Loops.Where(l => l.IsOuter))
            {
                pts.AddRange(DimVertices(SharpenChamfers(loop.Points, loop.EdgeFaces).Points));
            }
            if (pts.Count < 2) return;

            double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
            double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
            double midX = (minX + maxX) / 2, midY = (minY + maxY) / 2;

            var bottom = Breaks(pts.Where(p => p.Y <= midY).Select(p => p.X));
            var top = Breaks(pts.Where(p => p.Y > midY).Select(p => p.X));
            var left = Breaks(pts.Where(p => p.X <= midX).Select(p => p.Y));
            var right = Breaks(pts.Where(p => p.X > midX).Select(p => p.Y));

            var bl = f.Map(minX, minY);   // góc dưới-trái trên màn hình
            var tr = f.Map(maxX, maxY);   // góc trên-phải trên màn hình

            // Chuỗi nào chỉ có một đoạn bằng đúng kích thước tổng thì bỏ, để dim tổng thể hiện.
            bool drawBottom = !IsTotalOnly(bottom, minX, maxX);
            bool drawTop = !IsTotalOnly(top, minX, maxX);
            bool drawLeft = !IsTotalOnly(left, minY, maxY);
            bool drawRight = !IsTotalOnly(right, minY, maxY);

            if (drawBottom) DrawChainH(c, f, bottom, bl.Y, +1, DimGap1);
            if (drawTop) DrawChainH(c, f, top, tr.Y, -1, DimGap1);
            DrawChainH(c, f, new List<double> { minX, maxX }, bl.Y, +1, drawBottom ? DimGap2 : DimGap1);

            if (drawLeft) DrawChainV(c, f, left, bl.X, -1, DimGap1);
            if (drawRight) DrawChainV(c, f, right, tr.X, +1, DimGap1);
            DrawChainV(c, f, new List<double> { minY, maxY }, bl.X, -1, drawLeft ? DimGap2 : DimGap1);
        }

        private static bool IsTotalOnly(List<double> v, double min, double max) =>
            v.Count < 2 || (v.Count == 2 && Math.Abs(v[0] - min) < 1 && Math.Abs(v[1] - max) < 1);

        private static List<double> Breaks(IEnumerable<double> values)
        {
            var result = new List<double>();
            foreach (var v in values.OrderBy(v => v))
            {
                if (result.Count == 0 || v - result[^1] > 1.0) result.Add(v);
            }
            return result;
        }

        private static bool IsSlanted(FPoint2 a, FPoint2 b) => Math.Abs(b.X - a.X) >= 0.5 && Math.Abs(b.Y - a.Y) >= 0.5;

        private static double Dist(FPoint2 a, FPoint2 b) => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

        /// <summary>
        /// Thay mỗi vát mép (cạnh xiên ngắn) bằng góc nhọn giao của hai cạnh kề.
        /// faces[i] = mặt của cạnh pts[i] → pts[i+1]; kết quả giữ đúng mặt cho các cạnh còn lại.
        /// </summary>
        private static (List<FPoint2> Points, List<int> Faces) SharpenChamfers(List<FPoint2> pts, List<int> faces)
        {
            int n = pts.Count;
            int FaceAt(int i) => i < faces.Count ? faces[i] : -1;
            if (n < 4) return (new List<FPoint2>(pts), Enumerable.Range(0, n).Select(FaceAt).ToList());
            var isChamfer = new bool[n];
            for (int i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % n];
                isChamfer[i] = IsSlanted(a, b) && Dist(a, b) < ChamferMaxMm;
            }

            var res = new List<FPoint2>();
            var resFaces = new List<int>();
            for (int i = 0; i < n; i++)
            {
                bool before = isChamfer[(i - 1 + n) % n];
                bool after = isChamfer[i];
                if (after && !before)
                {
                    var corner = Intersect(pts[(i - 1 + n) % n], pts[i], pts[(i + 1) % n], pts[(i + 2) % n]);
                    res.Add(corner ?? pts[i]);
                    // Từ góc nhọn, cạnh tiếp theo là cạnh sau vát mép.
                    resFaces.Add(FaceAt((i + 1) % n));
                }
                else if (!before)
                {
                    res.Add(pts[i]);
                    resFaces.Add(FaceAt(i));
                }
            }
            return (res, resFaces);
        }

        private static FPoint2? Intersect(FPoint2 a0, FPoint2 a1, FPoint2 b0, FPoint2 b1)
        {
            double r1x = a1.X - a0.X, r1y = a1.Y - a0.Y, r2x = b1.X - b0.X, r2y = b1.Y - b0.Y;
            double den = r1x * r2y - r1y * r2x;
            if (Math.Abs(den) < 1e-9) return null;
            double t = ((b0.X - a0.X) * r2y - (b0.Y - a0.Y) * r2x) / den;
            return new FPoint2(a0.X + r1x * t, a0.Y + r1y * t);
        }

        /// <summary>Đỉnh dùng để chia chuỗi dim: đỉnh kề một cạnh đứng/ngang, hoặc kề một cạnh xiên dài.</summary>
        private static IEnumerable<FPoint2> DimVertices(List<FPoint2> pts)
        {
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                var p = pts[i];
                var prev = pts[(i - 1 + n) % n];
                var next = pts[(i + 1) % n];
                if (Significant(prev, p) || Significant(p, next)) yield return p;
            }
        }

        private static bool Significant(FPoint2 a, FPoint2 b)
        {
            double len = Dist(a, b);
            return IsSlanted(a, b) ? len >= ChamferMaxMm : len >= 5.0;
        }

        /// <summary>Chuỗi dim ngang. side = +1: phía dưới khối, -1: phía trên.</summary>
        private static void DrawChainH(Canvas c, Frame2D f, List<double> xs, double edgeY, int side, double gap)
        {
            double lineY = edgeY + side * gap;
            double x0 = f.Map(xs[0], 0).X, x1 = f.Map(xs[^1], 0).X;
            AddLine(c, x0, lineY, x1, lineY, LabelBrush, 0.8);
            for (int i = 0; i < xs.Count; i++)
            {
                double sx = f.Map(xs[i], 0).X;
                AddLine(c, sx, edgeY + side * 4, sx, lineY + side * 4, LabelBrush, 0.6);
                AddLine(c, sx - 3.5, lineY + 3.5, sx + 3.5, lineY - 3.5, LabelBrush, 1.2);
                if (i == 0) continue;
                double prevX = f.Map(xs[i - 1], 0).X;
                string text = $"{xs[i] - xs[i - 1]:0}";
                double width = MeasureText(text, 10.5).Width;
                // Đoạn hẹp không đủ chỗ: so le chữ lên/xuống để khỏi đè nhau.
                double dy = (sx - prevX) < width + 4 && i % 2 == 0 ? 9 : -9;
                AddText(c, text, (prevX + sx) / 2, lineY + dy, LabelBrush, 10.5, false, centered: true);
            }
        }

        /// <summary>Chuỗi dim đứng. side = -1: phía trái khối, +1: phía phải.</summary>
        private static void DrawChainV(Canvas c, Frame2D f, List<double> ys, double edgeX, int side, double gap)
        {
            double lineX = edgeX + side * gap;
            double y0 = f.Map(0, ys[0]).Y, y1 = f.Map(0, ys[^1]).Y;
            AddLine(c, lineX, y0, lineX, y1, LabelBrush, 0.8);
            for (int i = 0; i < ys.Count; i++)
            {
                double sy = f.Map(0, ys[i]).Y;
                AddLine(c, edgeX + side * 4, sy, lineX + side * 4, sy, LabelBrush, 0.6);
                AddLine(c, lineX - 3.5, sy + 3.5, lineX + 3.5, sy - 3.5, LabelBrush, 1.2);
                if (i == 0) continue;
                double prevY = f.Map(0, ys[i - 1]).Y;
                string text = $"{ys[i] - ys[i - 1]:0}";
                double width = MeasureText(text, 10.5).Width;
                double dx = Math.Abs(prevY - sy) < width + 4 && i % 2 == 0 ? 9 : -9;
                AddText(c, text, lineX + dx, (prevY + sy) / 2, LabelBrush, 10.5, false, centered: true, rotate: true);
            }
        }

        private static void AddLine(Canvas c, double x1, double y1, double x2, double y2, Brush brush, double thickness)
        {
            c.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = thickness });
        }

        private static Size MeasureText(string text, double size)
        {
            var tb = new TextBlock { Text = text, FontSize = size };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return tb.DesiredSize;
        }

        private static PathFigure MakeFigure(Frame2D f, IReadOnlyList<FPoint2> pts, bool closed)
        {
            var fig = new PathFigure { StartPoint = f.Map(pts[0].X, pts[0].Y), IsClosed = closed, IsFilled = true };
            for (int i = 1; i < pts.Count; i++)
            {
                fig.Segments.Add(new System.Windows.Media.LineSegment(f.Map(pts[i].X, pts[i].Y), true));
            }
            return fig;
        }

        private static Path SegmentsPath(Frame2D f, IEnumerable<FSegment3> segs,
            Func<FSegment3, (double x0, double y0, double x1, double y1)> proj, Brush stroke, double thickness)
        {
            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                foreach (var s in segs)
                {
                    var (x0, y0, x1, y1) = proj(s);
                    ctx.BeginFigure(f.Map(x0, y0), false, false);
                    ctx.LineTo(f.Map(x1, y1), true, false);
                }
            }
            sg.Freeze();
            return new Path { Data = sg, Stroke = stroke, StrokeThickness = thickness };
        }

        private static void AddText(Canvas c, string text, double x, double y, Brush brush, double size, bool bold,
            bool centered = false, bool alignRight = false, bool rotate = false)
        {
            var tb = new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontSize = size,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
            };
            if (rotate)
            {
                // Xoay quanh tâm chữ nên tâm vẫn nằm đúng điểm (x, y) khi căn giữa.
                tb.RenderTransformOrigin = new Point(0.5, 0.5);
                tb.RenderTransform = new RotateTransform(-90);
            }
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double left = centered ? x - tb.DesiredSize.Width / 2 : alignRight ? x - tb.DesiredSize.Width : x;
            double top = centered ? y - tb.DesiredSize.Height / 2 : y;
            Canvas.SetLeft(tb, left);
            Canvas.SetTop(tb, top);
            c.Children.Add(tb);
        }

        /// <summary>
        /// Dời đa giác vào phía trong bê tông, mỗi cạnh một khoảng riêng (covers[i] cho cạnh src[i] → src[i+1]).
        /// Vòng ngoài: dời vào trong. Vòng lỗ: dời ra xa lỗ (vào bê tông).
        /// </summary>
        private static List<FPoint2> OffsetLoop(List<FPoint2> src, List<double> covers, bool isOuter)
        {
            int n = src.Count;
            if (n < 3 || covers.Count != n) return new List<FPoint2>();

            var pts = new List<FPoint2>(src);
            var d = new List<double>(covers);
            double area = FenderGeometryService.SignedArea(pts);
            // Vòng ngoài cần ngược chiều kim đồng hồ, vòng lỗ cần cùng chiều: khi đó bê tông luôn ở bên trái cạnh.
            if ((isOuter && area < 0) || (!isOuter && area > 0))
            {
                pts.Reverse();
                // Cạnh j của vòng đảo = cạnh (n-2-j) của vòng gốc, đi ngược chiều.
                d = Enumerable.Range(0, n).Select(j => covers[((n - 2 - j) % n + n) % n]).ToList();
            }

            var result = new List<FPoint2>(n);
            for (int i = 0; i < n; i++)
            {
                var p0 = pts[(i - 1 + n) % n];
                var p1 = pts[i];
                var p2 = pts[(i + 1) % n];
                double d1 = d[(i - 1 + n) % n];
                double d2 = d[i];
                var n1 = LeftNormal(p0, p1);
                var n2 = LeftNormal(p1, p2);

                // Giao hai đường: p0+n1*d1 → p1+n1*d1  và  p1+n2*d2 → p2+n2*d2
                double ax = p0.X + n1.X * d1, ay = p0.Y + n1.Y * d1;
                double bx = p1.X + n1.X * d1, by = p1.Y + n1.Y * d1;
                double cx = p1.X + n2.X * d2, cy = p1.Y + n2.Y * d2;
                double dx = p2.X + n2.X * d2, dy = p2.Y + n2.Y * d2;
                double r1x = bx - ax, r1y = by - ay, r2x = dx - cx, r2y = dy - cy;
                double den = r1x * r2y - r1y * r2x;

                if (Math.Abs(den) < 1e-9)
                {
                    // Hai cạnh thẳng hàng: cover khác nhau thì tạo bậc.
                    result.Add(new FPoint2(bx, by));
                    if (Math.Abs(d1 - d2) > 0.1) result.Add(new FPoint2(cx, cy));
                    continue;
                }
                double t = ((cx - ax) * r2y - (cy - ay) * r2x) / den;
                var q = new FPoint2(ax + r1x * t, ay + r1y * t);
                double miter = Math.Sqrt((q.X - p1.X) * (q.X - p1.X) + (q.Y - p1.Y) * (q.Y - p1.Y));
                if (miter > 4 * Math.Max(d1, d2)) q = new FPoint2((bx + cx) / 2, (by + cy) / 2);
                result.Add(q);
            }
            return result;
        }

        private static FPoint2 LeftNormal(FPoint2 a, FPoint2 b)
        {
            double ex = b.X - a.X, ey = b.Y - a.Y;
            double len = Math.Sqrt(ex * ex + ey * ey);
            return len < 1e-9 ? new FPoint2(0, 0) : new FPoint2(-ey / len, ex / len);
        }

        private static Brush Freeze(SolidColorBrush b)
        {
            b.Freeze();
            return b;
        }

        // ------------------------------------------------------------------
        // Sự kiện
        // ------------------------------------------------------------------

        private void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            Guard("Chọn mặt cắt", () =>
            {
                UpdatePlanes();
                RedrawAll2D();
            });
        }

        private void Canvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            Guard("Vẽ lại hình 2D", () =>
            {
                if (ReferenceEquals(sender, ElevationCanvas)) DrawElevation();
                else if (ReferenceEquals(sender, PlanCanvas)) DrawPlan();
                else DrawSection();
            });
        }

        private void DimCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            Guard("Ẩn/hiện dim", DrawSection);
        }

        private void ShowAllPlanes_Changed(object sender, RoutedEventArgs e)
        {
            Guard("Hiện mặt phẳng cắt", UpdatePlanes);
        }

        private void DefaultView_Click(object sender, RoutedEventArgs e) => Guard("Góc nhìn mặc định", SetDefaultCamera);

        private void ZoomExtents_Click(object sender, RoutedEventArgs e) => Guard("Zoom", () => _viewport.ZoomExtents(200));

        private void AddSection_Click(object sender, RoutedEventArgs e)
        {
            Guard("Thêm mặt cắt", () =>
            {
                var axis = AxisCombo.SelectedIndex switch
                {
                    1 => FenderCutAxis.Depth,
                    2 => FenderCutAxis.Height,
                    _ => FenderCutAxis.Length
                };
                double max = axis switch
                {
                    FenderCutAxis.Length => _model.LengthMm,
                    FenderCutAxis.Depth => _model.DepthMm,
                    _ => _model.HeightMm
                };
                if (!TryParseMm(PositionBox.Text, out double pos) || pos <= 0 || pos >= max)
                {
                    MessageBox.Show(this, $"Nhập vị trí (mm) trong khoảng 0 – {max:0}.", "Thêm mặt cắt",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var s = _service.CreateSection(axis, pos);
                s.IsUserDefined = true;
                _userSectionCounter++;
                s.Name = $"T{_userSectionCounter}-T{_userSectionCounter}";
                s.Ranges.Add(new FenderRange(pos, pos));
                _sections.Add(s);
                UpdateSectionCount();
                SectionList.SelectedItem = s;
                SectionList.ScrollIntoView(s);
            });
        }

        private void RemoveSection_Click(object sender, RoutedEventArgs e) => Guard("Xoá mặt cắt", RemoveSelectedSection);

        private void SectionList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Delete) return;
            e.Handled = true;
            Guard("Xoá mặt cắt", RemoveSelectedSection);
        }

        /// <summary>Xoá mặt cắt đang chọn (cả tự động lẫn thêm tay); chọn tiếp mặt cắt ở cùng vị trí trong danh sách.</summary>
        private void RemoveSelectedSection()
        {
            if (SelectedSection is not { } s) return;
            int index = SectionList.SelectedIndex;
            _sections.Remove(s);
            UpdateSectionCount();
            if (_sections.Count > 0)
            {
                SectionList.SelectedIndex = Math.Min(index, _sections.Count - 1);
            }
            else
            {
                UpdatePlanes();
                RedrawAll2D();
            }
        }

        /// <summary>Đưa các mặt cắt tự động đã xoá trở lại, đúng thứ tự ban đầu; mặt cắt thêm tay giữ nguyên ở cuối.</summary>
        private void RestoreSections_Click(object sender, RoutedEventArgs e)
        {
            Guard("Khôi phục mặt cắt tự động", () =>
            {
                var selected = SelectedSection;
                var user = _sections.Where(s => s.IsUserDefined).ToList();
                _sections.Clear();
                foreach (var s in _model.Sections) _sections.Add(s);
                foreach (var s in user) _sections.Add(s);
                UpdateSectionCount();
                SectionList.SelectedItem = selected != null && _sections.Contains(selected) ? selected : _sections.FirstOrDefault();
                UpdatePlanes();
                RedrawAll2D();
            });
        }

        private void FlipFront_Click(object sender, RoutedEventArgs e)
        {
            Guard("Đảo mặt trước/sau", () =>
            {
                bool hadUser = _sections.Any(s => s.IsUserDefined) || _overrides.Count > 0;
                _flip = !_flip;
                _service = FenderGeometryService.Create(_host, _flip);
                LoadModel(_service.Build());
                if (hadUser)
                {
                    StatusText.Text = "Đã đảo mặt trước/sau: mặt cắt thêm tay và cover riêng đã bị xoá vì hệ trục thay đổi. " + StatusText.Text;
                    StatusText.Foreground = Brushes.DarkOrange;
                }
            });
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private static bool TryParseMm(string? text, out double value)
        {
            text = (text ?? "").Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                   || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        }

        private void Guard(string context, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                FenderLog.Write($"FenderPreviewWindow – {context}", ex);
                MessageBox.Show(this, $"{context}: lỗi\n{ex.Message}\n\nChi tiết đã ghi vào:\n{FenderLog.LogPath}",
                    "Fender Downstand", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
