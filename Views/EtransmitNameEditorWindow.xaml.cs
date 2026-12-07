using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;

namespace ElementCoordinateExtractor.Views
{
    /// <summary>A parameter that can be added to the file name (Sheet or Project Information).</summary>
    public class EtransmitParamOption
    {
        public string Name { get; set; } = string.Empty;
        public EtransmitNamePartSource Source { get; set; }
        public string SourceText => Source.ToString();
        public string SampleValue { get; set; } = string.Empty;
    }

    /// <summary>Editable row of the parts grid.</summary>
    public class EtransmitNamePartRow : INotifyPropertyChanged
    {
        private string _value = string.Empty;
        private string _prefix = string.Empty;
        private string _suffix = string.Empty;
        private string _separator = string.Empty;

        public EtransmitNamePartSource Source { get; }
        public string SourceText => Source.ToString();
        public Visibility TextVisibility => Source == EtransmitNamePartSource.Text ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ParameterVisibility => Source == EtransmitNamePartSource.Text ? Visibility.Collapsed : Visibility.Visible;

        public EtransmitNamePartRow(EtransmitNamePart part)
        {
            Source = part.Source;
            _value = part.Value ?? string.Empty;
            _prefix = part.Prefix ?? string.Empty;
            _suffix = part.Suffix ?? string.Empty;
            _separator = part.Separator ?? string.Empty;
        }

        public string Value { get => _value; set => Set(ref _value, value ?? string.Empty); }
        public string Prefix { get => _prefix; set => Set(ref _prefix, value ?? string.Empty); }
        public string Suffix { get => _suffix; set => Set(ref _suffix, value ?? string.Empty); }
        public string Separator { get => _separator; set => Set(ref _separator, value ?? string.Empty); }

        public EtransmitNamePart ToPart() => new EtransmitNamePart
        {
            Source = Source,
            Value = Value,
            Prefix = Prefix,
            Suffix = Suffix,
            Separator = Separator
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set(ref string field, string value, [CallerMemberName] string? name = null)
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// Modal Custom File Name editor (ProSheets style):
    /// left = all Sheet + Project parameters with live search, right = ordered parts with prefix / suffix / separator.
    /// Works only on values cached by the main window (no Revit API calls).
    /// </summary>
    public partial class EtransmitNameEditorWindow : Window
    {
        private readonly List<EtransmitParamOption> _options;
        private readonly ICollectionView _optionsView;
        private readonly ObservableCollection<EtransmitNamePartRow> _parts = new ObservableCollection<EtransmitNamePartRow>();
        private readonly IReadOnlyDictionary<string, string> _sampleSheetValues;
        private readonly IReadOnlyDictionary<string, string> _projectValues;
        private readonly string _sampleFallback;

        /// <summary>The edited file name parts; set when the dialog returns true.</summary>
        public List<EtransmitNamePart>? Result { get; private set; }

        public EtransmitNameEditorWindow(
            IEnumerable<EtransmitNamePart> parts,
            string profileName,
            IEnumerable<string> sheetParameterNames,
            IReadOnlyDictionary<string, string> projectValues,
            IReadOnlyDictionary<string, string> sampleSheetValues,
            string sampleSheetLabel,
            string sampleFallback)
        {
            InitializeComponent();

            _sampleSheetValues = sampleSheetValues;
            _projectValues = projectValues;
            _sampleFallback = sampleFallback;

            _options = sheetParameterNames
                .Select(n => new EtransmitParamOption
                {
                    Name = n,
                    Source = EtransmitNamePartSource.Sheet,
                    SampleValue = sampleSheetValues.TryGetValue(n, out var v) ? v : string.Empty
                })
                .Concat(projectValues.Keys.Select(n => new EtransmitParamOption
                {
                    Name = n,
                    Source = EtransmitNamePartSource.Project,
                    SampleValue = projectValues[n]
                }))
                .OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(o => o.Source)
                .ToList();

            _optionsView = CollectionViewSource.GetDefaultView(_options);
            _optionsView.Filter = FilterOption;
            LstParams.ItemsSource = _optionsView;

            TxtProfileInfo.Text = $"Profile: {profileName}. Click OK to apply, then 💾 Save in the main window to keep it in the profile.";
            foreach (var part in EtransmitNamePart.CloneList(parts))
            {
                AddRow(new EtransmitNamePartRow(part), select: false);
            }
            DgrParts.ItemsSource = _parts;
            _parts.CollectionChanged += Parts_CollectionChanged;

            TxtPreviewSheet.Text = $"Preview ({sampleSheetLabel}):";
            UpdatePreview();

            Loaded += (s, e) => TxtParamSearch.Focus();
        }

        // ==================================================================
        // Parameter list + live search
        // ==================================================================

        private bool FilterOption(object obj)
        {
            if (obj is not EtransmitParamOption o) return false;
            string q = TxtParamSearch?.Text?.Trim() ?? string.Empty;
            if (q.Length == 0) return true;
            return o.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase);
        }

        private void TxtParamSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            _optionsView.Refresh();
            // Highlight the first match so Enter adds it right away
            LstParams.SelectedItem = _optionsView.Cast<EtransmitParamOption>().FirstOrDefault();
            if (LstParams.SelectedItem != null) LstParams.ScrollIntoView(LstParams.SelectedItem);
        }

        private void TxtParamSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                AddSelectedParameter();
                e.Handled = true;
            }
            else if (e.Key == Key.Down && LstParams.Items.Count > 0)
            {
                if (LstParams.SelectedIndex < 0) LstParams.SelectedIndex = 0;
                FocusSelectedListItem();
                e.Handled = true;
            }
        }

        private void LstParams_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                AddSelectedParameter();
                e.Handled = true;
            }
        }

        private void LstParams_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (LstParams.SelectedItem != null) AddSelectedParameter();
        }

        private void FocusSelectedListItem()
        {
            LstParams.ScrollIntoView(LstParams.SelectedItem);
            if (LstParams.ItemContainerGenerator.ContainerFromItem(LstParams.SelectedItem) is ListViewItem item)
            {
                item.Focus();
            }
            else
            {
                LstParams.Focus();
            }
        }

        private void BtnAddParam_Click(object sender, RoutedEventArgs e) => AddSelectedParameter();

        private void AddSelectedParameter()
        {
            var option = LstParams.SelectedItem as EtransmitParamOption
                         ?? _optionsView.Cast<EtransmitParamOption>().FirstOrDefault();
            if (option == null) return;

            AddRow(new EtransmitNamePartRow(new EtransmitNamePart { Source = option.Source, Value = option.Name }), select: true);

            // Ready for the next search
            TxtParamSearch.Clear();
            TxtParamSearch.Focus();
        }

        private void BtnAddText_Click(object sender, RoutedEventArgs e)
        {
            AddRow(new EtransmitNamePartRow(new EtransmitNamePart { Source = EtransmitNamePartSource.Text, Value = "TEXT" }), select: true);
        }

        // ==================================================================
        // Parts grid
        // ==================================================================

        private void AddRow(EtransmitNamePartRow row, bool select)
        {
            row.PropertyChanged += (s, e) => UpdatePreview();
            _parts.Add(row);
            if (select)
            {
                DgrParts.SelectedItem = row;
                DgrParts.ScrollIntoView(row);
            }
        }

        private void Parts_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdatePreview();

        private EtransmitNamePartRow? SelectedRow => DgrParts.SelectedItem as EtransmitNamePartRow;

        private void BtnMoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);

        private void BtnMoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(+1);

        private void MoveSelected(int offset)
        {
            var row = SelectedRow;
            if (row == null) return;
            int index = _parts.IndexOf(row);
            int target = index + offset;
            if (target < 0 || target >= _parts.Count) return;
            _parts.Move(index, target);
            DgrParts.SelectedItem = row;
            DgrParts.ScrollIntoView(row);
        }

        private void BtnRemove_Click(object sender, RoutedEventArgs e)
        {
            var row = SelectedRow;
            if (row == null) return;
            int index = _parts.IndexOf(row);
            _parts.Remove(row);
            if (_parts.Count > 0) DgrParts.SelectedItem = _parts[Math.Min(index, _parts.Count - 1)];
        }

        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            if (_parts.Count == 0) return;
            if (MessageBox.Show(this, "Remove all parts?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _parts.Clear();
            }
        }

        private void UpdatePreview()
        {
            if (TxtPreview == null) return;
            string name = EtransmitExportService.ResolveFileName(
                _parts.Select(p => p.ToPart()), _sampleSheetValues, _projectValues, _sampleFallback);
            TxtPreview.Text = name + ".zip";
        }

        // ==================================================================
        // Save / cancel
        // ==================================================================

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            var parts = _parts
                .Where(p => p.Source != EtransmitNamePartSource.Text || p.Value.Length > 0)
                .Select(p => p.ToPart())
                .ToList();
            if (parts.Count == 0)
            {
                MessageBox.Show(this, "Add at least one parameter or custom text.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                TxtParamSearch.Focus();
                return;
            }

            Result = parts;
            DialogResult = true;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
