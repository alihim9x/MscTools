using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;

namespace ElementCoordinateExtractor.Models
{
    public enum SmartSelectMode
    {
        RulePick = 0,    // Quét chọn / Lọc theo quy tắc
        DeepFilter = 1   // Bóc tách lọc từ tập đối tượng đang chọn
    }

    public enum SelectionScope
    {
        ActiveView = 0,  // Chỉ trong View hiện hành
        EntireProject = 1 // Toàn bộ dự án
    }

    public enum FilterOperator
    {
        Equals,
        NotEquals,
        Contains,
        NotContains,
        StartsWith,
        EndsWith,
        GreaterThan,
        GreaterThanOrEqual,
        LessThan,
        LessThanOrEqual,
        IsEmpty,
        IsNotEmpty
    }

    /// <summary>
    /// Model đại diện cho một tham số của đối tượng mẫu (Exemplar) để người dùng tích chọn
    /// </summary>
    public class ParameterFilterItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string _parameterName = string.Empty;
        private string _displayValue = string.Empty;
        private string _groupName = "Thông số khác";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ParameterName
        {
            get => _parameterName;
            set
            {
                if (_parameterName != value)
                {
                    _parameterName = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DisplayValue
        {
            get => _displayValue;
            set
            {
                if (_displayValue != value)
                {
                    _displayValue = value;
                    OnPropertyChanged();
                }
            }
        }

        public string GroupName
        {
            get => _groupName;
            set
            {
                if (_groupName != value)
                {
                    _groupName = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsTypeParameter { get; set; }
        public bool IsRemovable { get; set; } = true;
        public StorageType StorageType { get; set; } = StorageType.String;
        public object? RawValue { get; set; }
        public BuiltInParameter BuiltInParam { get; set; } = BuiltInParameter.INVALID;

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        }
    }

    /// <summary>
    public enum RuleCombineMode
    {
        And,
        Or
    }

    /// <summary>
    /// Model định nghĩa một quy tắc lọc tùy chỉnh dạng cây phân cấp (Rule-based Filter)
    /// </summary>
    public class CustomFilterRuleItem : INotifyPropertyChanged
    {
        private bool _isEnabled = true;
        private string _category = "All Categories";
        private string _parameterName = string.Empty;
        private FilterOperator _operator = FilterOperator.Equals;
        private string _targetValue = string.Empty;
        private bool _isExpanded = true;
        private RuleCombineMode _childCombineMode = RuleCombineMode.And;

        public CustomFilterRuleItem? Parent { get; set; }
        public ObservableCollection<CustomFilterRuleItem> Children { get; } = new();
        public bool HasChildren => Children.Count > 0;

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                }
            }
        }

        public RuleCombineMode ChildCombineMode
        {
            get => _childCombineMode;
            set
            {
                if (_childCombineMode != value)
                {
                    _childCombineMode = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ChildCombineModeLabel));
                }
            }
        }

        public string ChildCombineModeLabel => _childCombineMode == RuleCombineMode.And ? "AND" : "OR";

        public void NotifyChildrenChanged()
        {
            OnPropertyChanged(nameof(HasChildren));
        }

        public Action<CustomFilterRuleItem>? OnCategoryChangedAction { get; set; }
        public Action<CustomFilterRuleItem>? OnParameterChangedAction { get; set; }
        public Func<string, string, List<string>>? FetchDistinctValuesFunc { get; set; }

        public List<string> AllCategories { get; set; } = new();
        public ObservableCollection<string> FilteredCategorySuggestions { get; } = new();

        public List<string> AllCategoryParameters { get; set; } = new();
        public ObservableCollection<string> FilteredSuggestions { get; } = new();

        public List<string> AllDistinctValues { get; set; } = new();
        public ObservableCollection<string> FilteredValueSuggestions { get; } = new();

        public bool IsEnabled
        {
            get => _isEnabled;
            set { _isEnabled = value; OnPropertyChanged(); }
        }

        public string Category
        {
            get => _category;
            set
            {
                if (_category != value)
                {
                    _category = value;
                    OnPropertyChanged();
                    AllDistinctValues.Clear();
                    FilteredValueSuggestions.Clear();
                    OnCategoryChangedAction?.Invoke(this);
                }
            }
        }

        public string ParameterName
        {
            get => _parameterName;
            set
            {
                if (_parameterName != value)
                {
                    _parameterName = value;
                    OnPropertyChanged();
                    AllDistinctValues.Clear();
                    FilteredValueSuggestions.Clear();
                    OnParameterChangedAction?.Invoke(this);
                }
            }
        }

        public FilterOperator Operator
        {
            get => _operator;
            set { _operator = value; OnPropertyChanged(); }
        }

        public string TargetValue
        {
            get => _targetValue;
            set { _targetValue = value; OnPropertyChanged(); }
        }

        public void UpdateAvailableCategories(List<string> catList)
        {
            AllCategories = catList ?? new List<string>();
            FilterCategorySuggestions(_category);
        }

        public void FilterCategorySuggestions(string? filterText)
        {
            FilteredCategorySuggestions.Clear();
            if (AllCategories == null || AllCategories.Count == 0) return;

            IEnumerable<string> matches;
            if (string.IsNullOrWhiteSpace(filterText) ||
                string.Equals(filterText.Trim(), "All Categories", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(filterText.Trim(), "Tất cả Category", StringComparison.OrdinalIgnoreCase))
            {
                // Khi xóa trắng hoặc bấm vào ô đang hiển thị "Tất cả Category":
                // Hiển thị đầy đủ 100% tất cả các Category để người dùng tự do cuộn chuột tìm kiếm (không giới hạn 30 mục)
                matches = AllCategories;
            }
            else
            {
                var query = filterText.Trim();
                matches = AllCategories
                    .Where(c => c.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(c => c.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(c => c);
            }

            foreach (var m in matches)
            {
                FilteredCategorySuggestions.Add(m);
            }
        }

        public void UpdateCategoryParameters(List<string> paramList)
        {
            AllCategoryParameters = paramList ?? new List<string>();
            FilterSuggestions(_parameterName);
        }

        public void FilterSuggestions(string? filterText)
        {
            FilteredSuggestions.Clear();
            if (AllCategoryParameters == null || AllCategoryParameters.Count == 0) return;

            IEnumerable<string> matches;
            if (string.IsNullOrWhiteSpace(filterText))
            {
                // Hiển thị đầy đủ 100% danh sách tham số của Category đã chọn
                matches = AllCategoryParameters;
            }
            else
            {
                var query = filterText.Trim();
                matches = AllCategoryParameters
                    .Where(p => p.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(p => p.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(p => p);
            }

            foreach (var m in matches)
            {
                FilteredSuggestions.Add(m);
            }
        }

        public void RefreshDistinctValues()
        {
            if (FetchDistinctValuesFunc != null && !string.IsNullOrWhiteSpace(_parameterName))
            {
                try
                {
                    AllDistinctValues = FetchDistinctValuesFunc(_category, _parameterName) ?? new List<string>();
                }
                catch
                {
                    AllDistinctValues = new List<string>();
                }
            }
            else
            {
                AllDistinctValues = new List<string>();
            }
            FilterValueSuggestions(_targetValue);
        }

        public void FilterValueSuggestions(string? filterText)
        {
            FilteredValueSuggestions.Clear();
            if (AllDistinctValues == null || AllDistinctValues.Count == 0) return;

            IEnumerable<string> matches;
            if (string.IsNullOrWhiteSpace(filterText))
            {
                matches = AllDistinctValues;
            }
            else
            {
                var query = filterText.Trim();
                matches = AllDistinctValues
                    .Where(v => v.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(v => v.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(v => v);
            }

            foreach (var m in matches)
            {
                FilteredValueSuggestions.Add(m);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        }
    }

    /// <summary>
    /// Node phân cấp đệ quy trong cây Deep Filter (hỗ trợ phân tách cục bộ từng nhánh theo Parameter)
    /// </summary>
    public class DeepFilterNodeItem : INotifyPropertyChanged
    {
        private bool? _isSelected = true;
        private bool _isExpanded = true;
        private string _splitParameterName = string.Empty;

        public string PrefixLabel { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public int LevelDepth { get; set; }
        public bool IsRootCategory => LevelDepth == 0;
        public bool HasPrefix => !string.IsNullOrEmpty(PrefixLabel);
        public bool HasChildren => Children.Count > 0;

        public string SplitParameterName
        {
            get => _splitParameterName;
            set
            {
                if (_splitParameterName != value)
                {
                    _splitParameterName = value;
                    OnPropertyChanged();
                }
            }
        }

        public List<ElementId> ElementIds { get; set; } = new List<ElementId>();
        public int ElementCount => ElementIds.Count;

        public DeepFilterNodeItem? Parent { get; set; }
        public ObservableCollection<DeepFilterNodeItem> Children { get; } = new ObservableCollection<DeepFilterNodeItem>();

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool? IsSelected
        {
            get => _isSelected;
            set => SetIsSelected(value ?? false, updateChildren: true, updateParent: true);
        }

        public void NotifyChildrenChanged()
        {
            OnPropertyChanged(nameof(HasChildren));
        }

        public void ClearChildren()
        {
            if (Children.Count == 0) return;

            bool hadAnySelected = _isSelected != false;
            Children.Clear();
            SplitParameterName = string.Empty;
            NotifyChildrenChanged();

            if (_isSelected == null)
            {
                SetIsSelected(hadAnySelected, updateChildren: false, updateParent: true);
            }
        }

        private void SetIsSelected(bool? value, bool updateChildren, bool updateParent)
        {
            if (_isSelected == value) return;

            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));

            if (updateChildren && value.HasValue)
            {
                foreach (var child in Children)
                {
                    child.SetIsSelected(value.Value, updateChildren: true, updateParent: false);
                }
            }

            if (updateParent && Parent != null)
            {
                Parent.VerifyCheckState();
            }
        }

        private void VerifyCheckState()
        {
            if (Children.Count == 0) return;

            bool? state = Children[0]._isSelected;
            for (int i = 1; i < Children.Count; i++)
            {
                if (Children[i]._isSelected != state)
                {
                    state = null;
                    break;
                }
            }

            SetIsSelected(state, updateChildren: false, updateParent: true);
        }

        public void CollectSelectedElementIds(HashSet<ElementId> target)
        {
            if (Children.Count == 0)
            {
                if (_isSelected == true)
                {
                    foreach (var id in ElementIds)
                    {
                        target.Add(id);
                    }
                }
                return;
            }

            foreach (var child in Children)
            {
                child.CollectSelectedElementIds(target);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        }
    }
}
