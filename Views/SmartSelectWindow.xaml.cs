using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Models;
using ElementCoordinateExtractor.Services;
using TextBox = System.Windows.Controls.TextBox;
using ListBox = System.Windows.Controls.ListBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Button = System.Windows.Controls.Button;
using Grid = System.Windows.Controls.Grid;

namespace ElementCoordinateExtractor.Views
{
    public partial class SmartSelectWindow : Window
    {
        private readonly UIApplication _uiapp;
        private readonly RevitExternalEventHandler _handler;
        private readonly SmartSelectService _service;

        private readonly ObservableCollection<CustomFilterRuleItem> _rules = new();
        private readonly ObservableCollection<DeepFilterNodeItem> _deepFilterNodes = new();
        private readonly ObservableCollection<string> _filteredNodeParams = new();
        private List<string> _activeNodeAvailableParams = new();
        private DeepFilterNodeItem? _activeSplitTargetNode;

        public List<string> ModelCategories { get; set; } = new();
        public List<FilterOperator> FilterOperators { get; set; } = Enum.GetValues(typeof(FilterOperator)).Cast<FilterOperator>().ToList();

        public SmartSelectWindow(
            UIApplication uiapp,
            RevitExternalEventHandler handler,
            SmartSelectMode initialMode,
            ICollection<ElementId> initialSelection)
        {
            InitializeComponent();
            DataContext = this;

            _uiapp = uiapp ?? throw new ArgumentNullException(nameof(uiapp));
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            _service = new SmartSelectService(_uiapp.ActiveUIDocument.Document);

            TvRules.ItemsSource = _rules;
            TvDeepFilter.ItemsSource = _deepFilterNodes;
            LstNodeParamSuggestions.ItemsSource = _filteredNodeParams;

            // Nạp danh mục Category
            LoadModelCategories();

            // Khởi tạo quy tắc mặc định cho Tab Rules
            InitDefaultRules();

            // Khởi tạo theo ngữ cảnh ban đầu (Context-aware)
            ApplyInitialContext(initialMode, initialSelection);
        }

        private void LoadModelCategories()
        {
            try
            {
                ModelCategories = _service.GetAllModelCategories();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LoadModelCategories] Lỗi: {ex}");
            }
        }

        private void InitDefaultRules()
        {
            _rules.Add(CreateNewRule("All Categories", "Comments", FilterOperator.Contains, ""));
        }

        private CustomFilterRuleItem CreateNewRule(
            string category = "All Categories", 
            string paramName = "", 
            FilterOperator op = FilterOperator.Equals, 
            string targetVal = "")
        {
            var rule = new CustomFilterRuleItem
            {
                IsEnabled = true,
                Category = category,
                ParameterName = paramName,
                Operator = op,
                TargetValue = targetVal,
                FetchDistinctValuesFunc = (cat, pName) => _service.GetDistinctValuesForParameter(cat, pName),
                OnCategoryChangedAction = r =>
                {
                    try
                    {
                        var paramsForCat = _service.GetParameterNamesForCategory(r.Category);
                        r.UpdateCategoryParameters(paramsForCat);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[SmartSelectWindow.OnCategoryChangedAction] Exception: {ex}");
                    }
                },
                OnParameterChangedAction = r =>
                {
                    try
                    {
                        r.RefreshDistinctValues();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[SmartSelectWindow.OnParameterChangedAction] Exception: {ex}");
                    }
                }
            };

            try
            {
                rule.UpdateAvailableCategories(ModelCategories);
                var initialParams = _service.GetParameterNamesForCategory(category);
                rule.UpdateCategoryParameters(initialParams);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.CreateNewRule] Exception: {ex}");
            }

            return rule;
        }

        private void ApplyInitialContext(SmartSelectMode mode, ICollection<ElementId> selection)
        {
            var doc = _uiapp.ActiveUIDocument?.Document;
            if (doc == null) return;

            if (mode == SmartSelectMode.DeepFilter && selection != null && selection.Count > 0)
            {
                MainTabControl.SelectedItem = TabDeepFilter;
                LoadDeepFilter(selection);
            }
            else
            {
                MainTabControl.SelectedItem = TabRulePick;
            }
        }

        // ================= TAB 1: RULE-BASED PICK & FILTER =================

        private void BtnRuleAddSibling_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button btn && btn.Tag is CustomFilterRuleItem node)
                {
                    if (node.Parent == null)
                    {
                        int idx = _rules.IndexOf(node);
                        var newRule = CreateNewRule();
                        if (idx >= 0 && idx < _rules.Count - 1)
                            _rules.Insert(idx + 1, newRule);
                        else
                            _rules.Add(newRule);
                    }
                    else
                    {
                        var parent = node.Parent;
                        int idx = parent.Children.IndexOf(node);
                        var newRule = CreateNewRule(parent.Category);
                        newRule.Parent = parent;
                        if (idx >= 0 && idx < parent.Children.Count - 1)
                            parent.Children.Insert(idx + 1, newRule);
                        else
                            parent.Children.Add(newRule);
                        parent.NotifyChildrenChanged();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.BtnRuleAddSibling_Click] Exception: {ex}");
            }
        }

        private void BtnRuleAddChild_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button btn && btn.Tag is CustomFilterRuleItem node)
                {
                    var child = CreateNewRule(node.Category);
                    child.Parent = node;
                    node.Children.Add(child);
                    node.IsExpanded = true;
                    node.NotifyChildrenChanged();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.BtnRuleAddChild_Click] Exception: {ex}");
            }
        }

        private void BtnRuleDelete_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button btn && btn.Tag is CustomFilterRuleItem node)
                {
                    if (node.Parent == null)
                    {
                        if (_rules.Count <= 1)
                        {
                            // Keep at least 1 root rule so user always has '+'/'↳+' controls available
                            node.Children.Clear();
                            node.NotifyChildrenChanged();
                            node.Category = "All Categories";
                            node.ParameterName = "Comments";
                            node.Operator = FilterOperator.Contains;
                            node.TargetValue = string.Empty;
                        }
                        else
                        {
                            _rules.Remove(node);
                        }
                    }
                    else
                    {
                        var parent = node.Parent;
                        parent.Children.Remove(node);
                        parent.NotifyChildrenChanged();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.BtnRuleDelete_Click] Exception: {ex}");
            }
        }

        private void BtnRuleToggleChildMode_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button btn && btn.Tag is CustomFilterRuleItem node)
                {
                    node.ChildCombineMode = (node.ChildCombineMode == RuleCombineMode.And)
                        ? RuleCombineMode.Or
                        : RuleCombineMode.And;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.BtnRuleToggleChildMode_Click] Exception: {ex}");
            }
        }

        // ================= AUTOCOMPLETE CHO CỘT CATEGORY Ở TAB RULES =================

        private void TxtRuleCategory_GotFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!this.IsLoaded) return;

                if (sender is TextBox tb && tb.DataContext is CustomFilterRuleItem rule)
                {
                    rule.FilterCategorySuggestions(tb.Text);
                    var popup = FindPopupInGrid(tb);
                    if (popup != null && rule.FilteredCategorySuggestions.Count > 0)
                    {
                        popup.IsOpen = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleCategory_GotFocus] Exception: {ex}");
            }
        }

        private void TxtRuleCategory_LostFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is TextBox tb)
                {
                    var popup = FindPopupInGrid(tb);
                    if (popup != null && !popup.IsKeyboardFocusWithin)
                    {
                        popup.IsOpen = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleCategory_LostFocus] Exception: {ex}");
            }
        }

        private void TxtRuleCategory_TextChanged(object sender, TextChangedEventArgs e)
        {
            try
            {
                if (sender is TextBox tb && tb.DataContext is CustomFilterRuleItem rule)
                {
                    if (!tb.IsKeyboardFocused && !tb.IsFocused) return;

                    rule.FilterCategorySuggestions(tb.Text);
                    var popup = FindPopupInGrid(tb);
                    if (popup != null)
                    {
                        popup.IsOpen = rule.FilteredCategorySuggestions.Count > 0;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleCategory_TextChanged] Exception: {ex}");
            }
        }

        private void TxtRuleCategory_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (sender is TextBox tb)
                {
                    var popup = FindPopupInGrid(tb);
                    if (e.Key == System.Windows.Input.Key.Down)
                    {
                        if (popup != null)
                        {
                            if (!popup.IsOpen)
                            {
                                if (tb.DataContext is CustomFilterRuleItem rule)
                                {
                                    rule.FilterCategorySuggestions(tb.Text);
                                    popup.IsOpen = rule.FilteredCategorySuggestions.Count > 0;
                                }
                            }

                            if (popup.IsOpen && popup.Child is Border border && border.Child is ListBox lst)
                            {
                                lst.Focus();
                                if (lst.Items.Count > 0)
                                {
                                    lst.SelectedIndex = 0;
                                }
                                e.Handled = true;
                            }
                        }
                    }
                    else if (e.Key == System.Windows.Input.Key.Escape)
                    {
                        if (popup != null && popup.IsOpen)
                        {
                            popup.IsOpen = false;
                            e.Handled = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleCategory_PreviewKeyDown] Exception: {ex}");
            }
        }

        private void LstRuleCatSuggestions_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                if (sender is ListBox lst)
                {
                    var item = (e.OriginalSource as FrameworkElement)?.DataContext as string;
                    if (!string.IsNullOrEmpty(item))
                    {
                        if (lst.DataContext is CustomFilterRuleItem rule)
                        {
                            rule.Category = item;
                            var popup = FindPopupFromDescendant(lst);
                            if (popup != null) popup.IsOpen = false;
                        }
                        e.Handled = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstRuleCatSuggestions_PreviewMouseDown] Exception: {ex}");
            }
        }

        private void LstRuleCatSuggestions_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (sender is ListBox lst)
                {
                    if (e.Key == System.Windows.Input.Key.Enter)
                    {
                        if (lst.SelectedItem is string selectedCat && lst.DataContext is CustomFilterRuleItem rule)
                        {
                            rule.Category = selectedCat;
                            var popup = FindPopupFromDescendant(lst);
                            if (popup != null) popup.IsOpen = false;
                        }
                        e.Handled = true;
                    }
                    else if (e.Key == System.Windows.Input.Key.Escape)
                    {
                        var popup = FindPopupFromDescendant(lst);
                        if (popup != null) popup.IsOpen = false;
                        e.Handled = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstRuleCatSuggestions_PreviewKeyDown] Exception: {ex}");
            }
        }

        // ================= AUTOCOMPLETE CHO CỘT PARAMETER Ở TAB 2 =================

        private static System.Windows.Controls.Primitives.Popup? FindPopupInGrid(TextBox? textBox)
        {
            if (textBox?.Parent is Grid grid)
            {
                return grid.Children.OfType<System.Windows.Controls.Primitives.Popup>().FirstOrDefault();
            }
            return null;
        }

        private static System.Windows.Controls.Primitives.Popup? FindPopupFromDescendant(DependencyObject? d)
        {
            while (d != null)
            {
                if (d is System.Windows.Controls.Primitives.Popup p) return p;
                var parent = System.Windows.LogicalTreeHelper.GetParent(d);
                if (parent == null && d is FrameworkElement fe)
                {
                    parent = fe.Parent ?? System.Windows.Media.VisualTreeHelper.GetParent(fe);
                }
                d = parent;
            }
            return null;
        }

        private void TxtRuleParam_GotFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!this.IsLoaded) return;

                if (sender is TextBox tb && tb.DataContext is CustomFilterRuleItem rule)
                {
                    rule.FilterSuggestions(tb.Text);
                    var popup = FindPopupInGrid(tb);
                    if (popup != null && rule.FilteredSuggestions.Count > 0)
                    {
                        popup.IsOpen = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleParam_GotFocus] Exception: {ex}");
            }
        }

        private void TxtRuleParam_LostFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is TextBox tb)
                {
                    var popup = FindPopupInGrid(tb);
                    if (popup != null && !popup.IsKeyboardFocusWithin)
                    {
                        popup.IsOpen = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleParam_LostFocus] Exception: {ex}");
            }
        }

        private void TxtRuleParam_TextChanged(object sender, TextChangedEventArgs e)
        {
            try
            {
                if (sender is TextBox tb && tb.DataContext is CustomFilterRuleItem rule)
                {
                    if (!tb.IsKeyboardFocused && !tb.IsFocused) return;

                    rule.FilterSuggestions(tb.Text);
                    var popup = FindPopupInGrid(tb);
                    if (popup != null)
                    {
                        popup.IsOpen = rule.FilteredSuggestions.Count > 0;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleParam_TextChanged] Exception: {ex}");
            }
        }

        private void TxtRuleParam_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (sender is TextBox tb)
                {
                    var popup = FindPopupInGrid(tb);
                    if (e.Key == System.Windows.Input.Key.Down)
                    {
                        if (popup != null)
                        {
                            if (!popup.IsOpen)
                            {
                                if (tb.DataContext is CustomFilterRuleItem rule)
                                {
                                    rule.FilterSuggestions(tb.Text);
                                    popup.IsOpen = rule.FilteredSuggestions.Count > 0;
                                }
                            }

                            if (popup.IsOpen && popup.Child is Border border && border.Child is ListBox lst)
                            {
                                lst.Focus();
                                if (lst.Items.Count > 0)
                                {
                                    lst.SelectedIndex = 0;
                                }
                                e.Handled = true;
                            }
                        }
                    }
                    else if (e.Key == System.Windows.Input.Key.Escape)
                    {
                        if (popup != null && popup.IsOpen)
                        {
                            popup.IsOpen = false;
                            e.Handled = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleParam_PreviewKeyDown] Exception: {ex}");
            }
        }

        private void LstRuleSuggestions_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                if (sender is ListBox lst)
                {
                    var item = (e.OriginalSource as FrameworkElement)?.DataContext as string;
                    if (!string.IsNullOrEmpty(item))
                    {
                        if (lst.DataContext is CustomFilterRuleItem rule)
                        {
                            rule.ParameterName = item;
                            var popup = FindPopupFromDescendant(lst);
                            if (popup != null) popup.IsOpen = false;
                        }
                        e.Handled = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstRuleSuggestions_PreviewMouseDown] Exception: {ex}");
            }
        }

        private void LstRuleSuggestions_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (sender is ListBox lst)
                {
                    if (e.Key == System.Windows.Input.Key.Enter)
                    {
                        if (lst.SelectedItem is string selectedParam && lst.DataContext is CustomFilterRuleItem rule)
                        {
                            rule.ParameterName = selectedParam;
                            var popup = FindPopupFromDescendant(lst);
                            if (popup != null) popup.IsOpen = false;
                        }
                        e.Handled = true;
                    }
                    else if (e.Key == System.Windows.Input.Key.Escape)
                    {
                        var popup = FindPopupFromDescendant(lst);
                        if (popup != null) popup.IsOpen = false;
                        e.Handled = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstRuleSuggestions_PreviewKeyDown] Exception: {ex}");
            }
        }

        // ================= AUTOCOMPLETE CHO CỘT VALUE Ở TAB RULES =================

        private void TxtRuleValue_GotFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!this.IsLoaded) return;

                if (sender is TextBox tb && tb.DataContext is CustomFilterRuleItem rule)
                {
                    rule.RefreshDistinctValues();
                    var popup = FindPopupInGrid(tb);
                    if (popup != null && rule.FilteredValueSuggestions.Count > 0)
                    {
                        popup.IsOpen = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleValue_GotFocus] Exception: {ex}");
            }
        }

        private void TxtRuleValue_LostFocus(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is TextBox tb)
                {
                    var popup = FindPopupInGrid(tb);
                    if (popup != null && !popup.IsKeyboardFocusWithin)
                    {
                        popup.IsOpen = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleValue_LostFocus] Exception: {ex}");
            }
        }

        private void TxtRuleValue_TextChanged(object sender, TextChangedEventArgs e)
        {
            try
            {
                if (sender is TextBox tb && tb.DataContext is CustomFilterRuleItem rule)
                {
                    if (!tb.IsKeyboardFocused && !tb.IsFocused) return;

                    rule.FilterValueSuggestions(tb.Text);
                    var popup = FindPopupInGrid(tb);
                    if (popup != null)
                    {
                        popup.IsOpen = rule.FilteredValueSuggestions.Count > 0;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleValue_TextChanged] Exception: {ex}");
            }
        }

        private void TxtRuleValue_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (sender is TextBox tb)
                {
                    var popup = FindPopupInGrid(tb);
                    if (e.Key == System.Windows.Input.Key.Down)
                    {
                        if (popup != null)
                        {
                            if (!popup.IsOpen)
                            {
                                if (tb.DataContext is CustomFilterRuleItem rule)
                                {
                                    rule.FilterValueSuggestions(tb.Text);
                                    popup.IsOpen = rule.FilteredValueSuggestions.Count > 0;
                                }
                            }

                            if (popup.IsOpen && popup.Child is Border border && border.Child is ListBox lst)
                            {
                                lst.Focus();
                                if (lst.Items.Count > 0)
                                {
                                    lst.SelectedIndex = 0;
                                }
                                e.Handled = true;
                            }
                        }
                    }
                    else if (e.Key == System.Windows.Input.Key.Escape)
                    {
                        if (popup != null && popup.IsOpen)
                        {
                            popup.IsOpen = false;
                            e.Handled = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtRuleValue_PreviewKeyDown] Exception: {ex}");
            }
        }

        private void LstRuleValSuggestions_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                if (sender is ListBox lst)
                {
                    var item = (e.OriginalSource as FrameworkElement)?.DataContext as string;
                    if (!string.IsNullOrEmpty(item))
                    {
                        if (lst.DataContext is CustomFilterRuleItem rule)
                        {
                            rule.TargetValue = item;
                            var popup = FindPopupFromDescendant(lst);
                            if (popup != null) popup.IsOpen = false;
                        }
                        e.Handled = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstRuleValSuggestions_PreviewMouseDown] Exception: {ex}");
            }
        }

        private void LstRuleValSuggestions_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (sender is ListBox lst)
                {
                    if (e.Key == System.Windows.Input.Key.Enter)
                    {
                        if (lst.SelectedItem is string selectedVal && lst.DataContext is CustomFilterRuleItem rule)
                        {
                            rule.TargetValue = selectedVal;
                            var popup = FindPopupFromDescendant(lst);
                            if (popup != null) popup.IsOpen = false;
                        }
                        e.Handled = true;
                    }
                    else if (e.Key == System.Windows.Input.Key.Escape)
                    {
                        var popup = FindPopupFromDescendant(lst);
                        if (popup != null) popup.IsOpen = false;
                        e.Handled = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstRuleValSuggestions_PreviewKeyDown] Exception: {ex}");
            }
        }

        private void BtnRectanglePick_Click(object sender, RoutedEventArgs e)
        {
            var activeRules = _rules.Where(r => _service.HasActiveRuleInSubtree(r)).ToList();
            if (activeRules.Count == 0)
            {
                MessageBox.Show("Please configure at least one valid rule (Category or Parameter Name) before picking.", "Notice", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Temporarily hide the add-in window so the user has full view visibility
            this.Hide();

            _handler.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    if (uidoc == null) return;

                    var filter = _service.CreateSmartRectangleFilter(activeRules, RuleCombineMode.Or);
                    var pickedElements = uidoc.Selection.PickElementsByRectangle(
                        filter,
                        "Drag a rectangle on the view to filter and select elements:");

                    if (pickedElements != null && pickedElements.Count > 0)
                    {
                        var ids = pickedElements.Select(el => el.Id).ToList();
                        uidoc.Selection.SetElementIds(ids);

                        Dispatcher.Invoke(() =>
                        {
                            TxtStatus.Text = $"Picked and selected {ids.Count} matching elements!";
                        });
                    }
                    else
                    {
                        Dispatcher.Invoke(() =>
                        {
                            TxtStatus.Text = "No elements matched the rules in the picked region.";
                        });
                    }
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    // User pressed ESC
                    Dispatcher.Invoke(() =>
                    {
                        TxtStatus.Text = "Drag-select canceled.";
                    });
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SmartSelectWindow.BtnRectanglePick_Click] Error: {ex}");
                    TaskDialog.Show("Pick Error", ex.Message);
                }
                finally
                {
                    // Luôn luôn hiện lại và kích hoạt cửa sổ sau khi quét xong hoặc hủy
                    Dispatcher.Invoke(() =>
                    {
                        this.Show();
                        this.Activate();
                    });
                }
            });
        }

        // ================= TAB 3: BÓC TÁCH VÙNG CHỌN (DEEP FILTER) =================

        public void LoadDeepFilter(ICollection<ElementId> selectionIds)
        {
            _deepFilterNodes.Clear();
            PopupNodeParamPicker.IsOpen = false;
            _activeSplitTargetNode = null;

            if (selectionIds == null || selectionIds.Count == 0)
            {
                TxtDeepFilterSummary.Text = "Total: 0 elements selected";
                return;
            }

            var analyzed = _service.AnalyzeSelectionHierarchy(selectionIds, null);
            foreach (var node in analyzed)
            {
                _deepFilterNodes.Add(node);
            }

            TxtDeepFilterSummary.Text = $"Total: {selectionIds.Count} elements ({_deepFilterNodes.Count} Categories)";
            TxtStatus.Text = $"Broken down {selectionIds.Count} elements";
        }

        private void BtnNodeSplit_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button btn && btn.Tag is DeepFilterNodeItem node)
                {
                    _activeSplitTargetNode = node;
                    _activeNodeAvailableParams = _service.GetAvailableParametersForSelection(node.ElementIds);

                    TxtNodeParamSearch.Text = string.Empty;
                    FilterNodeParamSuggestions(string.Empty);

                    PopupNodeParamPicker.PlacementTarget = btn;
                    PopupNodeParamPicker.IsOpen = true;

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        TxtNodeParamSearch.Focus();
                    }), System.Windows.Threading.DispatcherPriority.Input);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.BtnNodeSplit_Click] Exception: {ex}");
            }
        }

        private void BtnNodeClearSplit_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button btn && btn.Tag is DeepFilterNodeItem node)
                {
                    node.ClearChildren();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.BtnNodeClearSplit_Click] Exception: {ex}");
            }
        }

        private void FilterNodeParamSuggestions(string? filterText)
        {
            _filteredNodeParams.Clear();
            if (_activeNodeAvailableParams == null || _activeNodeAvailableParams.Count == 0) return;

            IEnumerable<string> matches;
            if (string.IsNullOrWhiteSpace(filterText))
            {
                matches = _activeNodeAvailableParams;
            }
            else
            {
                var query = filterText.Trim();
                matches = _activeNodeAvailableParams
                    .Where(p => p.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(p => p.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(p => p);
            }

            foreach (var m in matches)
            {
                _filteredNodeParams.Add(m);
            }
        }

        private void ApplyNodeSplit(string paramName)
        {
            if (_activeSplitTargetNode == null || string.IsNullOrWhiteSpace(paramName)) return;

            _service.SplitNodeByParameter(_activeSplitTargetNode, paramName);
            PopupNodeParamPicker.IsOpen = false;
            _activeSplitTargetNode = null;
        }

        private void TxtNodeParamSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            try
            {
                FilterNodeParamSuggestions(TxtNodeParamSearch.Text);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtNodeParamSearch_TextChanged] Exception: {ex}");
            }
        }

        private void TxtNodeParamSearch_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (e.Key == System.Windows.Input.Key.Down)
                {
                    LstNodeParamSuggestions.Focus();
                    if (LstNodeParamSuggestions.Items.Count > 0)
                    {
                        LstNodeParamSuggestions.SelectedIndex = 0;
                    }
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Enter)
                {
                    var typed = TxtNodeParamSearch.Text?.Trim();
                    var exact = _activeNodeAvailableParams.FirstOrDefault(p => string.Equals(p, typed, StringComparison.OrdinalIgnoreCase));
                    var targetParam = exact ?? _filteredNodeParams.FirstOrDefault() ?? typed;
                    if (!string.IsNullOrWhiteSpace(targetParam))
                    {
                        ApplyNodeSplit(targetParam);
                    }
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    PopupNodeParamPicker.IsOpen = false;
                    e.Handled = true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.TxtNodeParamSearch_PreviewKeyDown] Exception: {ex}");
            }
        }

        private void LstNodeParamSuggestions_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                var item = (e.OriginalSource as FrameworkElement)?.DataContext as string;
                if (!string.IsNullOrEmpty(item))
                {
                    ApplyNodeSplit(item);
                    e.Handled = true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstNodeParamSuggestions_PreviewMouseDown] Exception: {ex}");
            }
        }

        private void LstNodeParamSuggestions_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            try
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                {
                    if (LstNodeParamSuggestions.SelectedItem is string selectedParam)
                    {
                        ApplyNodeSplit(selectedParam);
                    }
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    PopupNodeParamPicker.IsOpen = false;
                    e.Handled = true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectWindow.LstNodeParamSuggestions_PreviewKeyDown] Exception: {ex}");
            }
        }

        private void BtnReloadDeepFilter_Click(object sender, RoutedEventArgs e)
        {
            _handler.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    if (uidoc == null) return;

                    var selectedIds = uidoc.Selection.GetElementIds();
                    Dispatcher.Invoke(() => LoadDeepFilter(selectedIds));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SmartSelectWindow.BtnReloadDeepFilter_Click] Lỗi: {ex}");
                }
            });
        }

        private void BtnDeepFilterSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var node in _deepFilterNodes)
            {
                node.IsSelected = true;
            }
        }

        private void BtnDeepFilterDeselectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var node in _deepFilterNodes)
            {
                node.IsSelected = false;
            }
        }

        // ================= HÀNH ĐỘNG CHUNG (BOTTOM BAR) =================

        private SelectionScope CurrentScope => (RbEntireProject.IsChecked == true) ? SelectionScope.EntireProject : SelectionScope.ActiveView;

        private List<ElementId> GetFilteredElementIds(Document doc, View? activeView)
        {
            var result = new List<ElementId>();

            if (MainTabControl.SelectedItem == TabRulePick)
            {
                var activeRules = _rules.Where(r => _service.HasActiveRuleInSubtree(r)).ToList();
                result = _service.FilterByCustomRules(activeRules, CurrentScope, activeView, null, RuleCombineMode.Or);
            }
            else if (MainTabControl.SelectedItem == TabDeepFilter)
            {
                var ids = new HashSet<ElementId>();
                foreach (var node in _deepFilterNodes)
                {
                    node.CollectSelectedElementIds(ids);
                }
                result = ids.ToList();
            }

            return result;
        }

        private void BtnApplySelection_Click(object sender, RoutedEventArgs e)
        {
            _handler.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    if (uidoc == null) return;

                    var matchedIds = GetFilteredElementIds(uidoc.Document, uidoc.ActiveView);
                    uidoc.Selection.SetElementIds(matchedIds);

                    Dispatcher.Invoke(() =>
                    {
                        TxtStatus.Text = $"Selected {matchedIds.Count} elements in Revit!";
                    });
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SmartSelectWindow.BtnApplySelection_Click] Error: {ex}");
                    TaskDialog.Show("Selection Error", ex.Message);
                }
            });
        }
    }
}
