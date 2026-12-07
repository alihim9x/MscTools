using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;

namespace ElementCoordinateExtractor.Views
{
    /// <summary>
    /// Modeless Export DWG + eTransmit window:
    ///  1. Revit exports each sheet to DWG (through an ExternalEvent – Revit API context).
    ///  2. AutoCAD Core Console runs in the background to eTransmit + zip; the window reads the progress file every second.
    /// </summary>
    public partial class EtransmitExportWindow : Window
    {
        private const string WindowCaption = "Export DWG + eTransmit";

        // Row statuses (also compared in code – keep them as constants)
        private const string StatusWaitingDwg = "Waiting for DWG export";
        private const string StatusExportingDwg = "Exporting DWG...";
        private const string StatusDwgFailed = "✘ DWG export failed";
        private const string StatusWaitingEtransmit = "Waiting for eTransmit";
        private const string StatusEtransmitting = "eTransmitting...";
        private const string StatusDone = "✔ Done";
        private const string StatusEtransmitFailed = "✘ eTransmit failed";
        private const string StatusAcadNotRun = "✘ AutoCAD did not run";
        private const string StatusNoResult = "✘ No result";

        private readonly Document _doc;
        private readonly RevitExternalEventHandler _handler;
        private readonly ObservableCollection<EtransmitSheetRow> _rows = new ObservableCollection<EtransmitSheetRow>();
        private readonly ICollectionView _rowsView;

        // Parameter values cached when the window opens (no Revit API calls from the modeless UI)
        private readonly Dictionary<ElementId, Dictionary<string, string>> _sheetValues = new Dictionary<ElementId, Dictionary<string, string>>();
        private readonly Dictionary<string, string> _projectValues;
        private readonly List<string> _sheetParamNames;

        private EtransmitProjectSettings _settings;
        private bool _suppressEvents;

        // Revit View/Sheet Sets (cached) and the set currently filtering the list (null = all sheets)
        private List<EtransmitSheetSet> _sheetSets = new List<EtransmitSheetSet>();
        private HashSet<ElementId>? _sheetSetFilter;

        // Profile being used + its working copy (edits are kept here until 💾 Save)
        private EtransmitProfile? _activeProfile;
        private List<EtransmitNamePart> _workingParts = new List<EtransmitNamePart>();

        // State of the current run
        private bool _isRunning;
        private Process? _acadProcess;
        private DispatcherTimer? _progressTimer;
        private string _jobFolder = string.Empty;
        private string _logPath = string.Empty;
        private string _progressPath = string.Empty;
        private readonly Dictionary<string, EtransmitSheetRow> _jobRows = new Dictionary<string, EtransmitSheetRow>();
        private int _jobTotal;
        private int _plannedCount;

        public EtransmitExportWindow(UIApplication uiapp, RevitExternalEventHandler handler)
        {
            InitializeComponent();

            _doc = uiapp.ActiveUIDocument.Document;
            _handler = handler;

            // ---- Read Revit data (still inside the command context → safe) ----
            var sheets = EtransmitExportService.GetPrintableSheets(_doc);
            var sheetParamSet = new HashSet<string>(StringComparer.CurrentCulture);
            foreach (var sheet in sheets)
            {
                var values = EtransmitExportService.GetParameterValues(sheet);
                _sheetValues[sheet.Id] = values;
                foreach (var key in values.Keys) sheetParamSet.Add(key);
                _rows.Add(new EtransmitSheetRow(sheet.Id, sheet.SheetNumber, sheet.Name, EtransmitExportService.GetCurrentRevision(sheet)));
            }
            _projectValues = EtransmitExportService.GetParameterValues(_doc.ProjectInformation);
            _sheetParamNames = sheetParamSet.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();

            try
            {
                _sheetSets = EtransmitExportService.GetSheetSets(_doc);
            }
            catch (Exception ex)
            {
                EtransmitExportService.AppendLog(Path.Combine(EtransmitExportService.LogFolder, "ui_errors.log"),
                    $"Could not read the View/Sheet Sets of the project:{Environment.NewLine}{ex}");
                _sheetSets = new List<EtransmitSheetSet>();
            }

            _rowsView = CollectionViewSource.GetDefaultView(_rows);
            _rowsView.Filter = FilterRow;
            DgrSheets.ItemsSource = _rowsView;

            // ---- Saved settings of this project ----
            string projectKey = EtransmitExportService.GetProjectKey(_doc);
            try
            {
                _settings = EtransmitProjectSettings.Load(projectKey);
            }
            catch (Exception ex)
            {
                EtransmitExportService.AppendLog(Path.Combine(EtransmitExportService.LogFolder, "settings_errors.log"),
                    $"Could not read the settings of project '{projectKey}':{Environment.NewLine}{ex}");
                MessageBox.Show(this, $"Could not read the saved profiles of this project; a default profile will be used.\n\n{ex.Message}",
                    WindowCaption, MessageBoxButton.OK, MessageBoxImage.Warning);
                _settings = new EtransmitProjectSettings { ProjectKey = projectKey };
                _settings.EnsureDefaultProfile();
            }

            // A previous run was interrupted (Revit crashed...) → restore AutoCAD's default profile
            try
            {
                AcadProfileService.RecoverIfNeeded(Path.Combine(EtransmitExportService.LogFolder, "profile_recovery.log"));
            }
            catch (Exception ex)
            {
                EtransmitExportService.AppendLog(Path.Combine(EtransmitExportService.LogFolder, "profile_recovery.log"), ex.ToString());
                MessageBox.Show(this,
                    $"Could not restore AutoCAD's default profile after the previous run.\nOpen AutoCAD → Options → Profiles and select your profile again.\n\n{ex.Message}",
                    WindowCaption, MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            Title = $"{WindowCaption} – {_doc.Title}";
            LoadComboBoxes();
            _activeProfile = _settings.FindProfile(_settings.ActiveProfileName) ?? _settings.Profiles[0];
            RefreshProfileCombo();
            LoadProfileIntoWorking(_activeProfile);
            RefreshSheetSetCombo(_settings.LastSheetSetName);
            ApplySelectedSheetSet(saveChoice: false);
            UpdateStatus($"{_rows.Count} sheets in the project. Select sheets, then click \"Export DWG + eTransmit\".");

            Closing += Window_Closing;
        }

        // ==================================================================
        // Initialisation
        // ==================================================================

        private void LoadComboBoxes()
        {
            _suppressEvents = true;
            try
            {
                var setups = EtransmitExportService.GetExportSetupNames(_doc);
                CboExportSetup.ItemsSource = setups;
                CboExportSetup.SelectedItem = setups.FirstOrDefault(s => s == _settings.ExportSetupName) ?? setups.FirstOrDefault();

                var acads = EtransmitExportService.FindAcadInstallations();
                CboAcad.ItemsSource = acads;
                CboAcad.SelectedItem = acads.FirstOrDefault(a => string.Equals(a.CoreConsolePath, _settings.AcadCoreConsolePath, StringComparison.OrdinalIgnoreCase))
                                       ?? acads.FirstOrDefault();

                if (setups.Count == 0)
                {
                    MessageBox.Show(this, "The project has no DWG export setup. Create one in Revit first (File > Export > Export Setups DWG/DXF).",
                        WindowCaption, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                if (acads.Count == 0)
                {
                    MessageBox.Show(this, $"No AutoCAD {EtransmitExportService.MinAcadYear} or later was found on this machine.",
                        WindowCaption, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        // ==================================================================
        // Sheet list
        // ==================================================================

        private bool FilterRow(object obj)
        {
            if (obj is not EtransmitSheetRow row) return false;
            if (_sheetSetFilter != null && !_sheetSetFilter.Contains(row.SheetId)) return false;
            string q = TxtSearch.Text?.Trim() ?? string.Empty;
            if (q.Length == 0) return true;
            return row.SheetNumber.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || row.SheetName.Contains(q, StringComparison.CurrentCultureIgnoreCase);
        }

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => _rowsView.Refresh();

        private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (EtransmitSheetRow row in _rowsView) row.IsSelected = true;
            UpdateSelectionStatus();
        }

        private void BtnSelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (EtransmitSheetRow row in _rowsView) row.IsSelected = false;
            UpdateSelectionStatus();
        }

        /// <summary>Ticking one box while several rows are highlighted applies it to all highlighted rows.</summary>
        private void ChkRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox chk && chk.DataContext is EtransmitSheetRow clicked && DgrSheets.SelectedItems.Contains(clicked))
            {
                foreach (var row in DgrSheets.SelectedItems.OfType<EtransmitSheetRow>())
                {
                    row.IsSelected = clicked.IsSelected;
                }
            }
            UpdateSelectionStatus();
        }

        private void UpdateSelectionStatus()
        {
            if (_isRunning) return;
            UpdateStatus($"{_rows.Count(r => r.IsSelected)}/{_rows.Count} sheets selected.");
        }

        // ==================================================================
        // View/Sheet Sets
        // ==================================================================

        private void RefreshSheetSetCombo(string? selectName)
        {
            var items = new List<EtransmitSheetSet> { new EtransmitSheetSet { Name = EtransmitSheetSet.AllSheetsName } };
            items.AddRange(_sheetSets);

            _suppressEvents = true;
            try
            {
                CboSheetSets.ItemsSource = items;
                CboSheetSets.SelectedItem = items.FirstOrDefault(s => !s.IsAllSheets
                                                && string.Equals(s.Name, selectName, StringComparison.CurrentCultureIgnoreCase))
                                            ?? items[0];
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private void CboSheetSets_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            ApplySelectedSheetSet(saveChoice: true);
        }

        /// <summary>A set: show only its sheets and tick them all (others are unticked). "All sheets": show everything.</summary>
        private void ApplySelectedSheetSet(bool saveChoice)
        {
            var set = CboSheetSets.SelectedItem as EtransmitSheetSet;
            _sheetSetFilter = set?.SheetIds;

            if (_sheetSetFilter != null)
            {
                foreach (var row in _rows) row.IsSelected = _sheetSetFilter.Contains(row.SheetId);
            }
            _rowsView.Refresh();

            if (saveChoice)
            {
                _settings.LastSheetSetName = set == null || set.IsAllSheets ? null : set.Name;
                SaveSettingsSafe();
            }

            if (set != null && !set.IsAllSheets)
            {
                int shown = _rows.Count(r => _sheetSetFilter!.Contains(r.SheetId));
                UpdateStatus($"Sheet set \"{set.Name}\": {shown} sheet(s) ticked.");
            }
            else
            {
                UpdateSelectionStatus();
            }
        }

        private void BtnSaveSheetSet_Click(object sender, RoutedEventArgs e)
        {
            if (_isRunning) return;
            var ticked = _rows.Where(r => r.IsSelected).ToList();
            if (ticked.Count == 0) { Warn("Tick the sheets to save in the sheet set first."); return; }

            var current = CboSheetSets.SelectedItem as EtransmitSheetSet;
            string suggestion = current != null && !current.IsAllSheets ? current.Name : "New sheet set";
            string? name = PromptForText("Save as Sheet Set",
                $"Sheet set name ({ticked.Count} ticked sheet(s) will be saved in the Revit project):", suggestion);
            if (name == null) return;

            if (string.Equals(name, EtransmitSheetSet.AllSheetsName, StringComparison.CurrentCultureIgnoreCase))
            {
                Warn("This name is reserved. Choose another name.");
                return;
            }

            if (_sheetSets.Any(s => string.Equals(s.Name, name, StringComparison.CurrentCultureIgnoreCase))
                && MessageBox.Show(this, $"Sheet set \"{name}\" already exists in the project. Replace its sheets with the {ticked.Count} ticked sheet(s)?",
                    WindowCaption, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }

            var ids = ticked.Select(r => r.SheetId).ToList();
            BtnSaveSheetSet.IsEnabled = false;
            UpdateStatus($"Saving sheet set \"{name}\"...");

            _handler.Run(app =>
            {
                try
                {
                    EtransmitExportService.SaveSheetSet(_doc, name, ids);
                    _sheetSets = EtransmitExportService.GetSheetSets(_doc);
                    RefreshSheetSetCombo(name);
                    ApplySelectedSheetSet(saveChoice: true);
                    UpdateStatus($"Saved sheet set \"{name}\" ({ids.Count} sheet(s)) in the project.");
                }
                catch (Exception ex)
                {
                    ShowError($"Could not save sheet set \"{name}\".", ex);
                }
                finally
                {
                    BtnSaveSheetSet.IsEnabled = !_isRunning;
                }
            });
        }

        // ==================================================================
        // Profiles (custom file name + output folder)
        // ==================================================================

        private void RefreshProfileCombo()
        {
            _suppressEvents = true;
            try
            {
                CboProfiles.ItemsSource = null;
                CboProfiles.ItemsSource = _settings.Profiles;
                CboProfiles.SelectedItem = _activeProfile;
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        /// <summary>Puts the profile's file name and output folder into the window (working copy).</summary>
        private void LoadProfileIntoWorking(EtransmitProfile? profile)
        {
            _workingParts = EtransmitNamePart.CloneList(profile?.Parts);
            _suppressEvents = true;
            try
            {
                TxtOutputFolder.Text = profile?.OutputFolder ?? string.Empty;
            }
            finally
            {
                _suppressEvents = false;
            }
            UpdateZipNames();
            UpdateDirty();
        }

        private static string NormalizeFolder(string? folder) => (folder ?? string.Empty).Trim().TrimEnd('\\');

        /// <summary>True when the file name or output folder differs from the saved profile.</summary>
        private bool IsDirty =>
            _activeProfile != null
            && (!EtransmitNamePart.SameParts(_workingParts, _activeProfile.Parts)
                || !string.Equals(NormalizeFolder(TxtOutputFolder.Text), NormalizeFolder(_activeProfile.OutputFolder), StringComparison.OrdinalIgnoreCase));

        private void UpdateDirty()
        {
            if (TxtDirty != null) TxtDirty.Visibility = IsDirty ? System.Windows.Visibility.Visible : System.Windows.Visibility.Hidden;
        }

        private void TxtOutputFolder_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressEvents) return;
            UpdateDirty();
        }

        /// <summary>Asks whether to save unsaved changes. Returns false when the user cancels.</summary>
        private bool ConfirmSaveChanges()
        {
            if (!IsDirty || _activeProfile == null) return true;
            var answer = MessageBox.Show(this,
                $"The custom file name / output folder of profile \"{_activeProfile.Name}\" has unsaved changes.\n\nSave them to the profile?",
                WindowCaption, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return false;
            if (answer == MessageBoxResult.Yes) SaveWorkingToActiveProfile();
            return true;
        }

        private void SaveWorkingToActiveProfile()
        {
            if (_activeProfile == null) return;
            _activeProfile.Parts = EtransmitNamePart.CloneList(_workingParts);
            string folder = TxtOutputFolder.Text.Trim();
            _activeProfile.OutputFolder = folder.Length == 0 ? null : folder;
            _settings.ActiveProfileName = _activeProfile.Name;
            if (SaveSettingsSafe())
            {
                UpdateStatus($"Saved profile \"{_activeProfile.Name}\".");
            }
            UpdateDirty();
        }

        private void CboProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (CboProfiles.SelectedItem is not EtransmitProfile selected || ReferenceEquals(selected, _activeProfile)) return;

            if (!ConfirmSaveChanges())
            {
                RefreshProfileCombo(); // back to the previous profile
                return;
            }

            _activeProfile = selected;
            _settings.ActiveProfileName = selected.Name;
            SaveSettingsSafe();
            LoadProfileIntoWorking(selected);
            UpdateStatus($"Profile \"{selected.Name}\" loaded.");
        }

        private void BtnSaveProfile_Click(object sender, RoutedEventArgs e) => SaveWorkingToActiveProfile();

        private void BtnNewProfile_Click(object sender, RoutedEventArgs e)
        {
            string? name = PromptForText("New profile", "Profile name (created from the current file name and output folder):",
                _activeProfile == null ? "New profile" : _activeProfile.Name + " copy");
            if (name == null) return;

            if (_settings.FindProfile(name) != null
                && MessageBox.Show(this, $"Profile \"{name}\" already exists. Overwrite it?", WindowCaption,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }

            string folder = TxtOutputFolder.Text.Trim();
            _activeProfile = _settings.UpsertProfile(new EtransmitProfile
            {
                Name = name,
                Parts = EtransmitNamePart.CloneList(_workingParts),
                OutputFolder = folder.Length == 0 ? null : folder
            });
            _settings.ActiveProfileName = _activeProfile.Name;
            SaveSettingsSafe();
            RefreshProfileCombo();
            UpdateDirty();
            UpdateStatus($"Created profile \"{_activeProfile.Name}\".");
        }

        private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
        {
            if (_activeProfile == null) return;
            if (MessageBox.Show(this, $"Delete profile \"{_activeProfile.Name}\"?", WindowCaption,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _settings.Profiles.Remove(_activeProfile);
            _settings.ActiveProfileName = null;
            _settings.EnsureDefaultProfile();
            SaveSettingsSafe();
            _activeProfile = _settings.FindProfile(_settings.ActiveProfileName);
            RefreshProfileCombo();
            LoadProfileIntoWorking(_activeProfile);
        }

        private void BtnExportProfiles_Click(object sender, RoutedEventArgs e)
        {
            if (!ConfirmSaveChanges()) return;

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export profiles",
                Filter = "MscTools eTransmit profiles (*.json)|*.json",
                FileName = $"MscTools_EtransmitProfiles_{EtransmitExportService.SanitizeFileName(_doc.Title)}.json"
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                _settings.ExportProfiles(dlg.FileName);
                UpdateStatus($"Exported {_settings.Profiles.Count} profile(s) to {dlg.FileName}");
            }
            catch (Exception ex)
            {
                ShowError("Could not export the profiles.", ex);
            }
        }

        private void BtnImportProfiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import profiles",
                Filter = "MscTools eTransmit profiles (*.json)|*.json"
            };
            if (dlg.ShowDialog(this) != true) return;

            bool hadChanges = IsDirty;
            try
            {
                int count = _settings.ImportProfiles(dlg.FileName);
                SaveSettingsSafe();
                RefreshProfileCombo();
                // The active profile may have been overwritten: show it, unless the user has unsaved edits
                if (!hadChanges) LoadProfileIntoWorking(_activeProfile);
                else UpdateDirty();
                UpdateStatus($"Imported {count} profile(s) (profiles with the same name were overwritten).");
            }
            catch (Exception ex)
            {
                ShowError("Could not import the profiles.", ex);
            }
        }

        // ==================================================================
        // Custom file name
        // ==================================================================

        private void UpdateZipNames()
        {
            foreach (var row in _rows)
            {
                row.ZipName = EtransmitExportService.ResolveFileName(
                    _workingParts,
                    _sheetValues.TryGetValue(row.SheetId, out var v) ? v : new Dictionary<string, string>(),
                    _projectValues,
                    row.SheetNumber);
            }
        }

        /// <summary>Sheet used for the preview: highlighted row → first ticked row → first row.</summary>
        private EtransmitSheetRow? GetSampleRow() =>
            DgrSheets.SelectedItem as EtransmitSheetRow
            ?? _rows.FirstOrDefault(r => r.IsSelected)
            ?? _rows.FirstOrDefault();

        private void BtnCustomFileName_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true; // do not let the column header react (sorting)
            if (_isRunning) return;

            var sample = GetSampleRow();
            var sampleValues = sample != null && _sheetValues.TryGetValue(sample.SheetId, out var v)
                ? v
                : new Dictionary<string, string>();
            string sampleLabel = sample == null ? "no sheet" : $"sheet {sample.SheetNumber}";

            try
            {
                var editor = new EtransmitNameEditorWindow(
                    _workingParts,
                    _activeProfile?.Name ?? string.Empty,
                    _sheetParamNames,
                    _projectValues,
                    sampleValues,
                    sampleLabel,
                    sample?.SheetNumber ?? "Sheet")
                {
                    Owner = this
                };

                if (editor.ShowDialog() != true || editor.Result == null) return;

                _workingParts = editor.Result;
                UpdateZipNames();
                UpdateDirty();
                UpdateStatus(IsDirty ? "Custom file name changed – click 💾 to save it to the profile." : "Custom file name unchanged.");
            }
            catch (Exception ex)
            {
                ShowError("Could not open the Custom File Name editor.", ex);
            }
        }

        /// <summary>Small modal text input. Returns null when cancelled or empty.</summary>
        private string? PromptForText(string title, string label, string initial)
        {
            var input = new System.Windows.Controls.TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 12) };
            var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 6, 0) };
            var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var panel = new StackPanel { Margin = new Thickness(14) };
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(input);
            panel.Children.Add(buttons);

            var dialog = new Window
            {
                Title = title,
                Content = panel,
                Owner = this,
                Width = 420,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                FontFamily = FontFamily,
                FontSize = FontSize
            };
            ok.Click += (s, e) => dialog.DialogResult = true;
            dialog.Loaded += (s, e) => { input.Focus(); input.SelectAll(); };

            if (dialog.ShowDialog() != true) return null;
            string text = input.Text.Trim();
            return text.Length == 0 ? null : text;
        }

        private bool SaveSettingsSafe()
        {
            try
            {
                _settings.Save();
                return true;
            }
            catch (Exception ex)
            {
                ShowError("Could not save the project settings.", ex);
                return false;
            }
        }

        // ==================================================================
        // Output folder / log
        // ==================================================================

        private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select the zip output folder" };
            if (Directory.Exists(TxtOutputFolder.Text)) dlg.InitialDirectory = TxtOutputFolder.Text;
            if (dlg.ShowDialog(this) == true)
            {
                TxtOutputFolder.Text = dlg.FolderName;
            }
        }

        private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e) => OpenInExplorer(TxtOutputFolder.Text);

        private void BtnOpenLog_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(EtransmitExportService.LogFolder);
            OpenInExplorer(EtransmitExportService.LogFolder);
        }

        private void OpenInExplorer(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowError("Could not open the folder.", ex);
            }
        }

        // ==================================================================
        // Run: Revit exports DWG → AutoCAD eTransmit + zip
        // ==================================================================

        private void BtnRun_Click(object sender, RoutedEventArgs e)
        {
            if (_isRunning) return;

            var selected = _rows.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0) { Warn("No sheet selected."); return; }
            if (CboExportSetup.SelectedItem is not string setupName) { Warn("No DWG export setup selected."); return; }
            if (CboAcad.SelectedItem is not AcadInstallation acad) { Warn($"No AutoCAD ({EtransmitExportService.MinAcadYear} or later) selected."); return; }

            string outputFolder = TxtOutputFolder.Text.Trim();
            if (outputFolder.Length == 0) { Warn("No zip output folder selected."); return; }

            if (EtransmitExportService.FindWorkerDll() == null)
            {
                Warn($"The AutoCAD eTransmit DLL ({EtransmitExportService.WorkerDllName}) was not found in:\n" +
                     $"{EtransmitExportService.DescribeWorkerSearchLocations()}\n\nPlease reinstall MscTools.");
                return;
            }

            try
            {
                Directory.CreateDirectory(outputFolder);
            }
            catch (Exception ex)
            {
                ShowError($"Could not create the output folder:\n{outputFolder}", ex);
                return;
            }

            // Remember the choices for next time (the output folder belongs to the profile – saved with 💾)
            _settings.ExportSetupName = setupName;
            _settings.AcadCoreConsolePath = acad.CoreConsolePath;
            SaveSettingsSafe();

            // Unique zip names within this run
            var plan = new List<(EtransmitSheetRow Row, string Name)>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in selected)
            {
                string name = row.ZipName;
                int n = 2;
                while (!used.Add(name)) name = $"{row.ZipName}_{n++}";
                plan.Add((row, name));
            }

            var existing = plan.Where(p => File.Exists(Path.Combine(outputFolder, p.Name + ".zip"))).ToList();
            if (existing.Count > 0)
            {
                string list = string.Join("\n", existing.Take(10).Select(p => "  • " + p.Name + ".zip")) + (existing.Count > 10 ? "\n  ..." : string.Empty);
                if (MessageBox.Show(this, $"{existing.Count} zip file(s) already exist and will be OVERWRITTEN:\n{list}\n\nContinue?",
                        WindowCaption, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _jobFolder = Path.Combine(Path.GetTempPath(), "MscTools", "Etransmit", stamp);
            _logPath = Path.Combine(EtransmitExportService.LogFolder, $"Etransmit_{stamp}.log");
            _progressPath = Path.Combine(_jobFolder, "progress.json");
            _jobRows.Clear();

            foreach (var row in _rows) row.Status = string.Empty;
            foreach (var p in plan) p.Row.Status = StatusWaitingDwg;

            SetRunning(true);
            EtransmitExportService.AppendLog(_logPath,
                $"Start. Project: {_doc.Title} | Setup: {setupName} | AutoCAD: {acad.CoreConsolePath} | Folder: {outputFolder} | Sheets: {plan.Count}");

            _handler.Run(app => ExportDwgsAndStartAcad(plan, setupName, outputFolder, acad));
        }

        /// <summary>Runs in the Revit API context (ExternalEvent).</summary>
        private void ExportDwgsAndStartAcad(List<(EtransmitSheetRow Row, string Name)> plan, string setupName, string outputFolder, AcadInstallation acad)
        {
            var job = new EtransmitJob { LogPath = _logPath, ProgressPath = _progressPath };
            try
            {
                Directory.CreateDirectory(_jobFolder);
                _plannedCount = plan.Count;
                PrgProgress.Maximum = plan.Count;
                PrgProgress.Value = 0;

                for (int i = 0; i < plan.Count; i++)
                {
                    var (row, name) = plan[i];
                    row.Status = StatusExportingDwg;
                    UpdateStatus($"Revit is exporting DWG {i + 1}/{plan.Count}: {row.SheetNumber}");
                    DoEvents();

                    try
                    {
                        if (_doc.GetElement(row.SheetId) is not ViewSheet sheet)
                        {
                            throw new InvalidOperationException("The sheet no longer exists in the project.");
                        }

                        string sheetFolder = Path.Combine(_jobFolder, (i + 1).ToString("000"));
                        string dwg = EtransmitExportService.ExportSheetToDwg(_doc, sheet, setupName, sheetFolder, name);

                        string key = row.SheetId.ToString();
                        job.Items.Add(new EtransmitJobItem
                        {
                            Key = key,
                            DwgPath = dwg,
                            PackageFolder = sheetFolder + "_pkg",
                            ZipPath = Path.Combine(outputFolder, name + ".zip")
                        });
                        _jobRows[key] = row;
                        row.Status = StatusWaitingEtransmit;
                        EtransmitExportService.AppendLog(_logPath, $"DWG export OK: {row.SheetNumber} → {dwg}");
                    }
                    catch (Exception ex)
                    {
                        row.Status = StatusDwgFailed;
                        EtransmitExportService.AppendLog(_logPath, $"ERROR exporting DWG {row.SheetNumber}:{Environment.NewLine}{ex}");
                    }

                    PrgProgress.Value = i + 1;
                }

                if (job.Items.Count == 0)
                {
                    FinishRun("No DWG could be exported – see the log for details.", MessageBoxImage.Error);
                    return;
                }

                _jobTotal = job.Items.Count;
                PrgProgress.Maximum = _plannedCount + _jobTotal; // first part: DWG export, second part: eTransmit
                PrgProgress.Value = _plannedCount;
                UpdateStatus($"AutoCAD is eTransmitting {_jobTotal} drawing(s) in the background – you can keep working in Revit...");
                _acadProcess = EtransmitExportService.StartAcadWorker(acad, job, _jobFolder);

                _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _progressTimer.Tick += ProgressTimer_Tick;
                _progressTimer.Start();
            }
            catch (Exception ex)
            {
                EtransmitExportService.AppendLog(_logPath, $"ERROR:{Environment.NewLine}{ex}");
                FinishRun($"Error: {ex.Message}\n\nDetails in the log.", MessageBoxImage.Error);
            }
        }

        private void ProgressTimer_Tick(object? sender, EventArgs e)
        {
            try
            {
                var progress = EtransmitExportService.TryReadProgress(_progressPath);
                if (progress != null) ApplyProgress(progress);

                if (_acadProcess == null || !_acadProcess.HasExited) return;

                // AutoCAD has exited → read one last time and summarise
                _progressTimer?.Stop();
                _acadProcess.WaitForExit(); // make sure all output has been received
                progress = EtransmitExportService.TryReadProgress(_progressPath);
                if (progress != null) ApplyProgress(progress);

                if (progress == null || !progress.Started)
                {
                    foreach (var row in _jobRows.Values) row.Status = StatusAcadNotRun;
                    EtransmitExportService.AppendLog(_logPath, $"AutoCAD exited (code {_acadProcess.ExitCode}) without running the eTransmit command (DLL not loaded).");
                    EnsureAcadProfileRestored();
                    FinishRun(
                        "AutoCAD could not load the MscTools eTransmit DLL, so no zip file was created.\n\n" +
                        "AutoCAD's output (.console.txt file) is saved next to the log file – click 📄 Log to view it.",
                        MessageBoxImage.Error);
                    return;
                }

                foreach (var row in _jobRows.Values.Where(r => r.Status == StatusWaitingEtransmit || r.Status == StatusEtransmitting))
                {
                    row.Status = StatusNoResult;
                }

                EnsureAcadProfileRestored();

                int ok = progress.Results.Count(r => r.Success);
                int failed = _jobRows.Count - ok;
                int exportFailed = _rows.Count(r => r.Status == StatusDwgFailed);

                if (failed == 0 && exportFailed == 0 && progress.FatalError == null)
                {
                    TryDeleteJobFolder();
                    FinishRun($"Completed {ok} zip file(s).", MessageBoxImage.Information);
                }
                else
                {
                    string msg = $"Completed {ok} zip file(s), {failed + exportFailed} sheet(s) failed."
                                 + (progress.FatalError != null ? $"\nAutoCAD error: {progress.FatalError}" : string.Empty)
                                 + "\n\nDetails in the log (📄 Log button).";
                    FinishRun(msg, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                _progressTimer?.Stop();
                EtransmitExportService.AppendLog(_logPath, $"ERROR while tracking progress:{Environment.NewLine}{ex}");
                FinishRun($"Error while tracking progress: {ex.Message}", MessageBoxImage.Error);
            }
        }

        private void ApplyProgress(EtransmitProgress progress)
        {
            var done = new HashSet<string>();
            foreach (var r in progress.Results)
            {
                done.Add(r.Key);
                if (_jobRows.TryGetValue(r.Key, out var row))
                {
                    row.Status = r.Success ? StatusDone : StatusEtransmitFailed;
                }
            }

            // Next sheet being processed
            var next = _jobRows.FirstOrDefault(kv => !done.Contains(kv.Key) && kv.Value.Status == StatusWaitingEtransmit);
            if (progress.Started && !progress.Finished && next.Value != null)
            {
                next.Value.Status = StatusEtransmitting;
            }

            PrgProgress.Value = _plannedCount + progress.Results.Count;
            UpdateStatus($"AutoCAD eTransmit: {progress.Results.Count}/{_jobTotal} drawing(s)...");
        }

        private void FinishRun(string message, MessageBoxImage icon)
        {
            _acadProcess?.Dispose();
            _acadProcess = null;
            SetRunning(false);
            PrgProgress.Value = PrgProgress.Maximum;
            UpdateStatus(message.Split('\n')[0]);
            EtransmitExportService.AppendLog(_logPath, "Finished: " + message.Replace("\n", " "));
            if (IsVisible)
            {
                MessageBox.Show(this, message, WindowCaption, MessageBoxButton.OK, icon);
            }
        }

        /// <summary>
        /// Normally the AutoCAD profile is already restored when AutoCAD exits (Process.Exited).
        /// Called again here to make sure; if it still fails, tell the user.
        /// </summary>
        private void EnsureAcadProfileRestored()
        {
            try
            {
                AcadProfileService.RecoverIfNeeded(_logPath);
            }
            catch (Exception ex)
            {
                ShowError($"Could not restore AutoCAD's default profile (profile '{AcadProfileService.ProfileName}' may still be the default).\n" +
                          "Open AutoCAD → Options → Profiles and select your profile again.", ex);
            }
        }

        private void TryDeleteJobFolder()
        {
            try
            {
                if (Directory.Exists(_jobFolder)) Directory.Delete(_jobFolder, true);
            }
            catch (Exception ex)
            {
                EtransmitExportService.AppendLog(_logPath, $"Could not delete the temp folder {_jobFolder}:{Environment.NewLine}{ex}");
            }
        }

        private void SetRunning(bool running)
        {
            _isRunning = running;
            BtnRun.IsEnabled = !running;
            CboExportSetup.IsEnabled = !running;
            CboAcad.IsEnabled = !running;
            TxtOutputFolder.IsEnabled = !running;
            CboProfiles.IsEnabled = !running;
            CboSheetSets.IsEnabled = !running;
            BtnSaveSheetSet.IsEnabled = !running;
            BtnNewProfile.IsEnabled = !running;
            BtnDeleteProfile.IsEnabled = !running;
            BtnImportProfiles.IsEnabled = !running;
        }

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (_isRunning)
            {
                var answer = MessageBox.Show(this,
                    "AutoCAD is still running eTransmit in the background. If you close this window the process continues and the zip files are still created, " +
                    "but progress and the result message will no longer be shown (see the log).\n\nClose the window?",
                    WindowCaption, MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            if (!ConfirmSaveChanges())
            {
                e.Cancel = true;
                return;
            }
            _progressTimer?.Stop();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        // ==================================================================
        // Helpers
        // ==================================================================

        private void UpdateStatus(string text) => TxtStatus.Text = text;

        private void Warn(string message) =>
            MessageBox.Show(this, message, WindowCaption, MessageBoxButton.OK, MessageBoxImage.Warning);

        private void ShowError(string message, Exception ex)
        {
            EtransmitExportService.AppendLog(
                string.IsNullOrEmpty(_logPath) ? Path.Combine(EtransmitExportService.LogFolder, "ui_errors.log") : _logPath,
                $"{message}{Environment.NewLine}{ex}");
            MessageBox.Show(this, $"{message}\n\n{ex.Message}", WindowCaption, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        /// <summary>Lets WPF repaint between DWG exports (the loop runs on Revit's UI thread).</summary>
        private static void DoEvents()
        {
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        }
    }
}
