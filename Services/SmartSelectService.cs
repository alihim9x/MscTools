using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using ElementCoordinateExtractor.Models;

namespace ElementCoordinateExtractor.Services
{
    public class SmartSelectService
    {
        private readonly Document _doc;

        // Static cache theo tài liệu để mở cửa sổ và nạp dữ liệu tức thì (~0s)
        private static string _lastDocTitle = string.Empty;
        private static List<string>? _cachedModelCategories;
        private static readonly Dictionary<string, List<string>> _categoryParamCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, List<string>> _paramDistinctValuesCache = new(StringComparer.OrdinalIgnoreCase);

        public SmartSelectService(Document doc)
        {
            _doc = doc ?? throw new ArgumentNullException(nameof(doc));

            // Nếu người dùng đổi sang file dự án khác, tự động xóa cache cũ
            if (!string.Equals(_lastDocTitle, _doc.Title, StringComparison.OrdinalIgnoreCase))
            {
                _cachedModelCategories = null;
                _categoryParamCache.Clear();
                _paramDistinctValuesCache.Clear();
                _lastDocTitle = _doc.Title;
            }
        }

        /// <summary>
        /// Nạp tức thì các thông số nhận dạng cốt lõi (Category, Family, Type, Level).
        /// Siêu nhanh, không bị delay khi chuyển đổi hoặc chọn mẫu.
        /// </summary>
        public List<ParameterFilterItem> GetBasicExemplarParameters(Element elem)
        {
            var result = new List<ParameterFilterItem>();
            if (elem == null) return result;

            try
            {
                if (elem.Category != null)
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Category",
                        DisplayValue = elem.Category.Name,
                        GroupName = "Nhận dạng cơ bản",
                        IsSelected = true, // Mặc định tích chọn cùng Category
                        IsRemovable = false
                    });
                }

                var typeId = elem.GetTypeId();
                ElementType? elemType = null;
                if (typeId != ElementId.InvalidElementId)
                {
                    elemType = _doc.GetElement(typeId) as ElementType;
                }

                if (elem is FamilyInstance fi && fi.Symbol?.Family != null)
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Family Name",
                        DisplayValue = fi.Symbol.Family.Name,
                        GroupName = "Nhận dạng cơ bản",
                        IsSelected = false,
                        IsRemovable = false
                    });
                }

                if (elemType != null && !string.IsNullOrWhiteSpace(elemType.Name))
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Type Name",
                        DisplayValue = elemType.Name,
                        GroupName = "Nhận dạng cơ bản",
                        IsSelected = false,
                        IsRemovable = false
                    });
                }

                var level = GetElementLevel(elem);
                if (level != null)
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Level / Tầng",
                        DisplayValue = level.Name,
                        GroupName = "Nhận dạng cơ bản",
                        IsSelected = false,
                        IsRemovable = false
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetBasicExemplarParameters] Exception: {ex}");
            }

            return result;
        }

        /// <summary>
        /// Lấy danh sách tên tất cả các tham số có sẵn của đối tượng (chỉ lấy tên chuỗi, không parse dữ liệu nên cực nhanh).
        /// </summary>
        public List<string> GetAvailableParameterNames(Element elem)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (elem == null) return names.ToList();

            try
            {
                foreach (Parameter p in elem.Parameters)
                {
                    if (p != null && p.HasValue && !string.IsNullOrWhiteSpace(p.Definition?.Name))
                    {
                        names.Add(p.Definition.Name);
                    }
                }

                var typeId = elem.GetTypeId();
                if (typeId != ElementId.InvalidElementId && _doc.GetElement(typeId) is ElementType elemType)
                {
                    foreach (Parameter p in elemType.Parameters)
                    {
                        if (p != null && p.HasValue && !string.IsNullOrWhiteSpace(p.Definition?.Name))
                        {
                            names.Add(p.Definition.Name);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetAvailableParameterNames] Exception: {ex}");
            }

            return names.OrderBy(n => n).ToList();
        }

        /// <summary>
        /// Đọc giá trị của một tham số cụ thể được người dùng chỉ định thêm vào điều kiện lọc.
        /// </summary>
        public ParameterFilterItem? GetSingleExemplarParameter(Element elem, string paramName)
        {
            if (elem == null || string.IsNullOrWhiteSpace(paramName)) return null;

            try
            {
                // 1. Kiểm tra tham số Instance
                var pInst = elem.LookupParameter(paramName);
                if (pInst != null && pInst.HasValue)
                {
                    var valStr = GetParameterStringValue(pInst);
                    return new ParameterFilterItem
                    {
                        ParameterName = paramName,
                        DisplayValue = string.IsNullOrWhiteSpace(valStr) ? "(Trống / Rỗng)" : valStr,
                        GroupName = "Tham số đối tượng (Instance)",
                        IsTypeParameter = false,
                        IsRemovable = true,
                        IsSelected = true,
                        StorageType = pInst.StorageType,
                        RawValue = GetParameterRawValue(pInst)
                    };
                }

                // 2. Kiểm tra tham số Type
                var typeId = elem.GetTypeId();
                if (typeId != ElementId.InvalidElementId && _doc.GetElement(typeId) is ElementType elemType)
                {
                    var pType = elemType.LookupParameter(paramName);
                    if (pType != null && pType.HasValue)
                    {
                        var valStr = GetParameterStringValue(pType);
                        return new ParameterFilterItem
                        {
                            ParameterName = paramName,
                            DisplayValue = string.IsNullOrWhiteSpace(valStr) ? "(Trống / Rỗng)" : valStr,
                            GroupName = "Tham số kiểu loại (Type)",
                            IsTypeParameter = true,
                            IsRemovable = true,
                            IsSelected = true,
                            StorageType = pType.StorageType,
                            RawValue = GetParameterRawValue(pType)
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetSingleExemplarParameter] Exception: {ex}");
            }

            return null;
        }

        /// <summary>
        /// Trích xuất toàn bộ tham số (Instance, Type và thông tin cơ bản) của đối tượng mẫu.
        /// </summary>
        public List<ParameterFilterItem> GetExemplarParameters(Element elem)
        {
            var result = new List<ParameterFilterItem>();
            if (elem == null) return result;

            try
            {
                // 1. Nhóm thông tin nhận dạng chính (Identity Data)
                if (elem.Category != null)
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Category",
                        DisplayValue = elem.Category.Name,
                        GroupName = "1. Nhận dạng cơ bản",
                        IsSelected = true // Mặc định tích chọn cùng Category
                    });
                }

                var typeId = elem.GetTypeId();
                ElementType? elemType = null;
                if (typeId != ElementId.InvalidElementId)
                {
                    elemType = _doc.GetElement(typeId) as ElementType;
                }

                if (elem is FamilyInstance fi && fi.Symbol?.Family != null)
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Family Name",
                        DisplayValue = fi.Symbol.Family.Name,
                        GroupName = "1. Nhận dạng cơ bản",
                        IsSelected = false
                    });
                }

                if (elemType != null && !string.IsNullOrWhiteSpace(elemType.Name))
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Type Name",
                        DisplayValue = elemType.Name,
                        GroupName = "1. Nhận dạng cơ bản",
                        IsSelected = false
                    });
                }

                // Level thông qua LevelId hoặc tham số
                var level = GetElementLevel(elem);
                if (level != null)
                {
                    result.Add(new ParameterFilterItem
                    {
                        ParameterName = "Level / Tầng",
                        DisplayValue = level.Name,
                        GroupName = "1. Nhận dạng cơ bản",
                        IsSelected = false
                    });
                }

                // 2. Các tham số Instance
                var addedNames = new HashSet<string>(result.Select(r => r.ParameterName), StringComparer.OrdinalIgnoreCase);

                foreach (Parameter p in elem.Parameters)
                {
                    try
                    {
                        if (p == null || !p.HasValue) continue;
                        var name = p.Definition?.Name;
                        if (string.IsNullOrWhiteSpace(name) || addedNames.Contains(name)) continue;

                        var valStr = GetParameterStringValue(p);
                        if (string.IsNullOrWhiteSpace(valStr)) continue;

                        addedNames.Add(name);
                        result.Add(new ParameterFilterItem
                        {
                            ParameterName = name,
                            DisplayValue = valStr,
                            GroupName = "2. Tham số đối tượng (Instance)",
                            IsTypeParameter = false,
                            StorageType = p.StorageType,
                            RawValue = GetParameterRawValue(p)
                        });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[SmartSelectService] Lỗi đọc parameter instance: {ex.Message}");
                    }
                }

                // 3. Các tham số Type (Kiểu)
                if (elemType != null)
                {
                    foreach (Parameter p in elemType.Parameters)
                    {
                        try
                        {
                            if (p == null || !p.HasValue) continue;
                            var name = p.Definition?.Name;
                            if (string.IsNullOrWhiteSpace(name) || addedNames.Contains(name)) continue;

                            var valStr = GetParameterStringValue(p);
                            if (string.IsNullOrWhiteSpace(valStr)) continue;

                            addedNames.Add(name);
                            result.Add(new ParameterFilterItem
                            {
                                ParameterName = name,
                                DisplayValue = valStr,
                                GroupName = "3. Tham số kiểu loại (Type)",
                                IsTypeParameter = true,
                                StorageType = p.StorageType,
                                RawValue = GetParameterRawValue(p)
                            });
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[SmartSelectService] Lỗi đọc parameter type: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetExemplarParameters] Exception: {ex}");
            }

            return result;
        }

        /// <summary>
        /// Lọc toàn bộ đối tượng theo danh sách Parameter đã chọn từ đối tượng mẫu (Chế độ 1)
        /// </summary>
        public List<ElementId> FilterByExemplar(
            Element exemplar,
            List<ParameterFilterItem> selectedParams,
            SelectionScope scope,
            View? activeView)
        {
            var result = new List<ElementId>();
            if (exemplar == null || selectedParams == null || selectedParams.Count == 0) return result;

            try
            {
                FilteredElementCollector collector = (scope == SelectionScope.ActiveView && activeView != null)
                    ? new FilteredElementCollector(_doc, activeView.Id)
                    : new FilteredElementCollector(_doc);

                // Lọc cơ bản: chỉ lấy các phần tử mô hình (không lấy ElementType)
                collector.WhereElementIsNotElementType();

                // Nếu có tiêu chí Category, tối ưu collector bằng CategoryId
                var catParam = selectedParams.FirstOrDefault(p => string.Equals(p.ParameterName, "Category", StringComparison.OrdinalIgnoreCase));
                if (catParam != null && exemplar.Category != null)
                {
                    collector.OfCategoryId(exemplar.Category.Id);
                }

                var candidates = collector.ToElements();

                foreach (var candidate in candidates)
                {
                    if (candidate.Id == exemplar.Id)
                    {
                        // Luôn bao gồm chính đối tượng mẫu
                        result.Add(candidate.Id);
                        continue;
                    }

                    if (MatchesExemplarCriteria(candidate, selectedParams))
                    {
                        result.Add(candidate.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.FilterByExemplar] Exception: {ex}");
            }

            return result;
        }

        private static bool IsAllCategories(string? categoryName) =>
            string.IsNullOrWhiteSpace(categoryName) ||
            string.Equals(categoryName.Trim(), "All Categories", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(categoryName.Trim(), "Tất cả Category", StringComparison.OrdinalIgnoreCase);

        private static bool IsLevelParam(string? paramName) =>
            string.Equals(paramName, "Level", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "Level / Tầng", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Kiểm tra một nhánh quy tắc (hoặc cây con của nó) có ít nhất 1 điều kiện thực thi hợp lệ hay không
        /// </summary>
        public bool HasActiveRuleInSubtree(CustomFilterRuleItem? node)
        {
            if (node == null || !node.IsEnabled) return false;

            if (!IsAllCategories(node.Category) || !string.IsNullOrWhiteSpace(node.ParameterName))
            {
                return true;
            }

            return node.Children.Any(HasActiveRuleInSubtree);
        }

        /// <summary>
        /// Lọc danh sách đối tượng theo cây quy tắc tùy chỉnh phân cấp (Chế độ 2)
        /// </summary>
        public List<ElementId> FilterByCustomRules(
            List<CustomFilterRuleItem> rules,
            SelectionScope scope,
            View? activeView,
            ICollection<ElementId>? candidatePool = null,
            RuleCombineMode rootCombineMode = RuleCombineMode.Or)
        {
            var result = new List<ElementId>();
            var activeRoots = rules?.Where(HasActiveRuleInSubtree).ToList();

            if (activeRoots == null || activeRoots.Count == 0) return result;

            try
            {
                IList<Element> candidates;

                if (candidatePool != null && candidatePool.Count > 0)
                {
                    candidates = candidatePool
                        .Select(id => _doc.GetElement(id))
                        .Where(e => e != null)
                        .ToList()!;
                }
                else
                {
                    FilteredElementCollector collector = (scope == SelectionScope.ActiveView && activeView != null)
                        ? new FilteredElementCollector(_doc, activeView.Id)
                        : new FilteredElementCollector(_doc);

                    collector.WhereElementIsNotElementType();
                    candidates = collector.ToElements();
                }

                foreach (var candidate in candidates)
                {
                    if (MatchesRuleTree(candidate, activeRoots, rootCombineMode))
                    {
                        result.Add(candidate.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.FilterByCustomRules] Exception: {ex}");
            }

            return result;
        }

        /// <summary>
        /// Lấy danh sách tất cả tên Parameter (Instance + Type + thuộc tính nhận dạng) có trong tập đối tượng đang chọn.
        /// </summary>
        public List<string> GetAvailableParametersForSelection(ICollection<ElementId> elementIds)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Type Name",
                "Family Name",
                "Level"
            };

            if (elementIds == null || elementIds.Count == 0)
            {
                return names.OrderBy(n => n).ToList();
            }

            try
            {
                var visitedTypeIds = new HashSet<ElementId>();

                foreach (var id in elementIds)
                {
                    var elem = _doc.GetElement(id);
                    if (elem == null) continue;

                    foreach (Parameter p in elem.Parameters)
                    {
                        if (p?.Definition != null && !string.IsNullOrWhiteSpace(p.Definition.Name))
                        {
                            names.Add(p.Definition.Name);
                        }
                    }

                    var typeId = elem.GetTypeId();
                    if (typeId != ElementId.InvalidElementId && visitedTypeIds.Add(typeId))
                    {
                        if (_doc.GetElement(typeId) is ElementType elemType)
                        {
                            foreach (Parameter p in elemType.Parameters)
                            {
                                if (p?.Definition != null && !string.IsNullOrWhiteSpace(p.Definition.Name))
                                {
                                    names.Add(p.Definition.Name);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetAvailableParametersForSelection] Exception: {ex}");
            }

            return names.OrderBy(n => n).ToList();
        }

        /// <summary>
        /// Phân tích tập đối tượng hiện có thành cây phân cấp động (Cấp 1: Category cố định, Cấp 2..N: theo Parameter người dùng quy định).
        /// </summary>
        public List<DeepFilterNodeItem> AnalyzeSelectionHierarchy(ICollection<ElementId> elementIds, List<string>? groupingParameters)
        {
            var result = new List<DeepFilterNodeItem>();
            if (elementIds == null || elementIds.Count == 0) return result;

            try
            {
                var elemCache = new Dictionary<ElementId, Element>();
                var catDict = new Dictionary<string, DeepFilterNodeItem>(StringComparer.OrdinalIgnoreCase);

                foreach (var id in elementIds)
                {
                    var elem = _doc.GetElement(id);
                    if (elem == null) continue;

                    elemCache[id] = elem;
                    var catName = elem.Category?.Name ?? "Unassigned";
                    if (!catDict.TryGetValue(catName, out var catNode))
                    {
                        catNode = new DeepFilterNodeItem
                        {
                            Title = catName,
                            LevelDepth = 0,
                            IsExpanded = true
                        };
                        catDict[catName] = catNode;
                    }

                    catNode.ElementIds.Add(id);
                }

                var activeParams = groupingParameters?
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Trim())
                    .ToList() ?? new List<string>();

                var orderedRoots = catDict.Values.OrderBy(c => c.Title).ToList();

                if (activeParams.Count > 0)
                {
                    foreach (var root in orderedRoots)
                    {
                        BuildDeepFilterChildNodes(root, activeParams, 0, elemCache);
                    }
                }

                result = orderedRoots;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.AnalyzeSelectionHierarchy] Exception: {ex}");
            }

            return result;
        }

        private void BuildDeepFilterChildNodes(
            DeepFilterNodeItem parentNode,
            List<string> groupingParameters,
            int paramIndex,
            Dictionary<ElementId, Element> elemCache)
        {
            if (paramIndex >= groupingParameters.Count || parentNode.ElementIds.Count == 0) return;

            string paramName = groupingParameters[paramIndex];
            const string emptyLabel = "(Empty / No Value)";
            var groupDict = new Dictionary<string, DeepFilterNodeItem>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in parentNode.ElementIds)
            {
                if (!elemCache.TryGetValue(id, out var elem)) continue;

                string val = GetGroupingParameterValue(elem, paramName);
                if (string.IsNullOrWhiteSpace(val))
                {
                    val = emptyLabel;
                }

                if (!groupDict.TryGetValue(val, out var childNode))
                {
                    childNode = new DeepFilterNodeItem
                    {
                        PrefixLabel = $"{paramName}: ",
                        Title = val,
                        LevelDepth = paramIndex + 1,
                        Parent = parentNode,
                        IsExpanded = true
                    };
                    groupDict[val] = childNode;
                }

                childNode.ElementIds.Add(id);
            }

            var orderedChildren = groupDict.Values
                .OrderBy(n => string.Equals(n.Title, emptyLabel, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

                foreach (var child in orderedChildren)
            {
                parentNode.Children.Add(child);
                if (paramIndex + 1 < groupingParameters.Count)
                {
                    BuildDeepFilterChildNodes(child, groupingParameters, paramIndex + 1, elemCache);
                }
            }
        }

        /// <summary>
        /// Phân tách cục bộ một node bất kỳ trên cây thành các node con theo Parameter được chọn.
        /// </summary>
        public void SplitNodeByParameter(DeepFilterNodeItem parentNode, string paramName)
        {
            if (parentNode == null || string.IsNullOrWhiteSpace(paramName) || parentNode.ElementIds.Count == 0)
            {
                return;
            }

            try
            {
                string trimmedParam = paramName.Trim();
                const string emptyLabel = "(Empty / No Value)";
                var groupDict = new Dictionary<string, DeepFilterNodeItem>(StringComparer.OrdinalIgnoreCase);
                bool defaultChildChecked = parentNode.IsSelected != false;

                foreach (var id in parentNode.ElementIds)
                {
                    var elem = _doc.GetElement(id);
                    if (elem == null) continue;

                    string val = GetGroupingParameterValue(elem, trimmedParam);
                    if (string.IsNullOrWhiteSpace(val))
                    {
                        val = emptyLabel;
                    }

                    if (!groupDict.TryGetValue(val, out var childNode))
                    {
                        childNode = new DeepFilterNodeItem
                        {
                            PrefixLabel = $"{trimmedParam}: ",
                            Title = val,
                            LevelDepth = parentNode.LevelDepth + 1,
                            Parent = parentNode,
                            IsExpanded = true,
                            IsSelected = defaultChildChecked
                        };
                        groupDict[val] = childNode;
                    }

                    childNode.ElementIds.Add(id);
                }

                var orderedChildren = groupDict.Values
                    .OrderBy(n => string.Equals(n.Title, emptyLabel, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                parentNode.Children.Clear();
                foreach (var child in orderedChildren)
                {
                    parentNode.Children.Add(child);
                }

                parentNode.SplitParameterName = trimmedParam;
                parentNode.IsExpanded = true;
                parentNode.NotifyChildrenChanged();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.SplitNodeByParameter] Exception: {ex}");
            }
        }

        private string GetGroupingParameterValue(Element elem, string paramName)
        {
            if (string.Equals(paramName, "Type Name", StringComparison.OrdinalIgnoreCase))
            {
                return GetElementTypeName(elem);
            }
            if (string.Equals(paramName, "Family Name", StringComparison.OrdinalIgnoreCase))
            {
                return GetElementFamilyName(elem);
            }
            if (IsLevelParam(paramName))
            {
                return GetElementLevel(elem)?.Name ?? string.Empty;
            }
            if (string.Equals(paramName, "Category", StringComparison.OrdinalIgnoreCase))
            {
                return elem.Category?.Name ?? string.Empty;
            }

            return GetElementParameterValue(elem, paramName, null);
        }

        /// <summary>
        /// Tạo bộ lọc ISelectionFilter cho thao tác kéo quét chuột trên Revit
        /// </summary>
        public ISelectionFilter CreateSmartRectangleFilter(List<CustomFilterRuleItem> rules, RuleCombineMode rootCombineMode = RuleCombineMode.Or)
        {
            return new SmartSelectionFilter(this, rules, rootCombineMode);
        }

        /// <summary>
        /// Lấy danh sách tất cả các tên Category mô hình có trong tài liệu
        /// </summary>
        public List<string> GetAllModelCategories()
        {
            if (_cachedModelCategories != null)
            {
                return _cachedModelCategories.ToList();
            }

            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            list.Add("All Categories");

            try
            {
                var categories = _doc.Settings.Categories;
                foreach (Category c in categories)
                {
                    if (c.CategoryType == CategoryType.Model && !string.IsNullOrWhiteSpace(c.Name))
                    {
                        list.Add(c.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetAllModelCategories] Exception: {ex}");
            }

            _cachedModelCategories = list.OrderBy(c => c == "All Categories" ? 0 : 1).ThenBy(c => c).ToList();
            return _cachedModelCategories.ToList();
        }

        /// <summary>
        /// Lấy danh sách tên tất cả các tham số ứng với Category được chọn (dùng cho autocomplete của Rule).
        /// Có bộ đệm cache để chỉ quét 1 lần, tốc độ phản hồi cực nhanh.
        /// </summary>
        public List<string> GetParameterNamesForCategory(string categoryName)
        {
            if (IsAllCategories(categoryName)) categoryName = "All Categories";

            if (_categoryParamCache.TryGetValue(categoryName, out var cached))
            {
                return cached;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                // Thêm các tham số định danh cơ bản luôn luôn có
                names.Add("Category");
                names.Add("Family Name");
                names.Add("Type Name");
                names.Add("Level");
                names.Add("Comments");
                names.Add("Mark");
                names.Add("Phase Created");
                names.Add("Phase Demolished");

                if (IsAllCategories(categoryName))
                {
                    // Lấy các tham số Project Parameter và Shared Parameter được gắn vào tài liệu (siêu nhanh)
                    var it = _doc.ParameterBindings.ForwardIterator();
                    while (it.MoveNext())
                    {
                        if (it.Key is Definition def && !string.IsNullOrWhiteSpace(def.Name))
                        {
                            names.Add(def.Name);
                        }
                    }
                }
                else
                {
                    // Tìm Category theo tên
                    Category? targetCat = null;
                    foreach (Category c in _doc.Settings.Categories)
                    {
                        if (string.Equals(c.Name, categoryName, StringComparison.OrdinalIgnoreCase))
                        {
                            targetCat = c;
                            break;
                        }
                    }

                    if (targetCat != null)
                    {
                        // 1. Thử lấy 1 phần tử mẫu của Category này
                        var sampleElem = new FilteredElementCollector(_doc)
                            .OfCategoryId(targetCat.Id)
                            .WhereElementIsNotElementType()
                            .FirstElement();

                        if (sampleElem != null)
                        {
                            foreach (Parameter p in sampleElem.Parameters)
                            {
                                if (p?.Definition != null && !string.IsNullOrWhiteSpace(p.Definition.Name))
                                {
                                    names.Add(p.Definition.Name);
                                }
                            }

                            var typeId = sampleElem.GetTypeId();
                            if (typeId != ElementId.InvalidElementId && _doc.GetElement(typeId) is ElementType et)
                            {
                                foreach (Parameter p in et.Parameters)
                                {
                                    if (p?.Definition != null && !string.IsNullOrWhiteSpace(p.Definition.Name))
                                    {
                                        names.Add(p.Definition.Name);
                                    }
                                }
                            }
                        }

                        // 2. Lấy các ParameterBindings liên kết với Category này
                        var it = _doc.ParameterBindings.ForwardIterator();
                        while (it.MoveNext())
                        {
                            if (it.Key is Definition def && it.Current is ElementBinding binding)
                            {
                                if (binding.Categories != null && binding.Categories.Contains(targetCat))
                                {
                                    names.Add(def.Name);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetParameterNamesForCategory] Exception: {ex}");
            }

            var result = names.OrderBy(n => n).ToList();
            _categoryParamCache[categoryName] = result;
            return result;
        }

        /// <summary>
        /// Lấy danh sách các giá trị phân biệt (distinct values) của một tham số theo Category từ Model
        /// </summary>
        public List<string> GetDistinctValuesForParameter(string categoryName, string paramName, int maxResults = 50)
        {
            if (string.IsNullOrWhiteSpace(paramName)) return new List<string>();
            if (IsAllCategories(categoryName))
            {
                return new List<string>();
            }

            var cacheKey = $"{categoryName}::{paramName}";
            if (_paramDistinctValuesCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                Category? targetCat = null;
                foreach (Category c in _doc.Settings.Categories)
                {
                    if (string.Equals(c.Name, categoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        targetCat = c;
                        break;
                    }
                }

                if (targetCat == null) return new List<string>();

                FilteredElementCollector collector = new FilteredElementCollector(_doc);
                collector.WhereElementIsNotElementType();
                collector.OfCategoryId(targetCat.Id);

                // Duyệt qua mẫu tối đa 50 phần tử của đúng Category đó để lấy các giá trị hiện hữu
                var sampleElements = collector.Take(50);
                foreach (var elem in sampleElements)
                {
                    string valStr;
                    if (string.Equals(paramName, "Family Name", StringComparison.OrdinalIgnoreCase))
                    {
                        valStr = GetElementFamilyName(elem);
                    }
                    else if (string.Equals(paramName, "Type Name", StringComparison.OrdinalIgnoreCase))
                    {
                        valStr = GetElementTypeName(elem);
                    }
                    else if (string.Equals(paramName, "Category", StringComparison.OrdinalIgnoreCase))
                    {
                        valStr = elem.Category?.Name ?? string.Empty;
                    }
                    else if (IsLevelParam(paramName))
                    {
                        valStr = GetElementLevel(elem)?.Name ?? string.Empty;
                    }
                    else
                    {
                        valStr = GetElementParameterValue(elem, paramName, null);
                    }

                    if (!string.IsNullOrWhiteSpace(valStr))
                    {
                        values.Add(valStr.Trim());
                        if (values.Count >= maxResults) break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SmartSelectService.GetDistinctValuesForParameter] Exception: {ex}");
            }

            var result = values.OrderBy(v => v).ToList();
            _paramDistinctValuesCache[cacheKey] = result;
            return result;
        }

        // ================= PRIVATE HELPER METHODS =================

        private bool MatchesExemplarCriteria(Element candidate, List<ParameterFilterItem> criteria)
        {
            foreach (var rule in criteria)
            {
                if (!rule.IsSelected) continue;

                if (string.Equals(rule.ParameterName, "Category", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(candidate.Category?.Name, rule.DisplayValue, StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                if (string.Equals(rule.ParameterName, "Family Name", StringComparison.OrdinalIgnoreCase))
                {
                    var candFam = GetElementFamilyName(candidate);
                    if (!string.Equals(candFam, rule.DisplayValue, StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                if (string.Equals(rule.ParameterName, "Type Name", StringComparison.OrdinalIgnoreCase))
                {
                    var candType = GetElementTypeName(candidate);
                    if (!string.Equals(candType, rule.DisplayValue, StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                if (string.Equals(rule.ParameterName, "Level / Tầng", StringComparison.OrdinalIgnoreCase))
                {
                    var candLevel = GetElementLevel(candidate);
                    if (!string.Equals(candLevel?.Name, rule.DisplayValue, StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                // So sánh theo parameter thực tế của candidate
                var candVal = GetElementParameterValue(candidate, rule.ParameterName, rule.IsTypeParameter);
                if (!string.Equals(candVal, rule.DisplayValue, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        public bool MatchesCustomRules(Element candidate, List<CustomFilterRuleItem> rules)
        {
            return MatchesRuleTree(candidate, rules, RuleCombineMode.And);
        }

        public bool MatchesRuleTree(Element candidate, List<CustomFilterRuleItem> rootRules, RuleCombineMode rootCombineMode)
        {
            var activeRoots = rootRules?.Where(HasActiveRuleInSubtree).ToList();
            if (activeRoots == null || activeRoots.Count == 0) return false;

            if (rootCombineMode == RuleCombineMode.Or)
            {
                return activeRoots.Any(r => MatchesRuleNode(candidate, r));
            }
            return activeRoots.All(r => MatchesRuleNode(candidate, r));
        }

        private bool MatchesRuleNode(Element candidate, CustomFilterRuleItem r)
        {
            if (!r.IsEnabled) return false;

            // 1. Kiểm tra Category (nếu có chỉ định)
            if (!IsAllCategories(r.Category))
            {
                if (!string.Equals(candidate.Category?.Name, r.Category, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            // 2. Kiểm tra điều kiện Parameter của chính node này (nếu có nhập ParameterName)
            if (!string.IsNullOrWhiteSpace(r.ParameterName))
            {
                string candValue = GetGroupingParameterValue(candidate, r.ParameterName);
                if (!EvaluateOperator(candValue, r.Operator, r.TargetValue))
                {
                    return false;
                }
            }

            // 3. Kiểm tra các nhánh con (nếu có) theo ChildCombineMode (AND / OR)
            var activeChildren = r.Children.Where(HasActiveRuleInSubtree).ToList();
            if (activeChildren.Count > 0)
            {
                if (r.ChildCombineMode == RuleCombineMode.Or)
                {
                    return activeChildren.Any(c => MatchesRuleNode(candidate, c));
                }
                return activeChildren.All(c => MatchesRuleNode(candidate, c));
            }

            return true;
        }

        private bool EvaluateOperator(string actualValue, FilterOperator op, string targetValue)
        {
            actualValue ??= string.Empty;
            targetValue ??= string.Empty;

            switch (op)
            {
                case FilterOperator.Equals:
                    return string.Equals(actualValue.Trim(), targetValue.Trim(), StringComparison.OrdinalIgnoreCase);

                case FilterOperator.NotEquals:
                    return !string.Equals(actualValue.Trim(), targetValue.Trim(), StringComparison.OrdinalIgnoreCase);

                case FilterOperator.Contains:
                    return actualValue.IndexOf(targetValue.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;

                case FilterOperator.NotContains:
                    return actualValue.IndexOf(targetValue.Trim(), StringComparison.OrdinalIgnoreCase) < 0;

                case FilterOperator.StartsWith:
                    return actualValue.StartsWith(targetValue.Trim(), StringComparison.OrdinalIgnoreCase);

                case FilterOperator.EndsWith:
                    return actualValue.EndsWith(targetValue.Trim(), StringComparison.OrdinalIgnoreCase);

                case FilterOperator.IsEmpty:
                    return string.IsNullOrWhiteSpace(actualValue);

                case FilterOperator.IsNotEmpty:
                    return !string.IsNullOrWhiteSpace(actualValue);

                case FilterOperator.GreaterThan:
                case FilterOperator.GreaterThanOrEqual:
                case FilterOperator.LessThan:
                case FilterOperator.LessThanOrEqual:
                    // Thử parse thành số thực
                    if (double.TryParse(actualValue, NumberStyles.Any, CultureInfo.InvariantCulture, out double numActual) &&
                        double.TryParse(targetValue, NumberStyles.Any, CultureInfo.InvariantCulture, out double numTarget))
                    {
                        if (op == FilterOperator.GreaterThan) return numActual > numTarget;
                        if (op == FilterOperator.GreaterThanOrEqual) return numActual >= numTarget;
                        if (op == FilterOperator.LessThan) return numActual < numTarget;
                        if (op == FilterOperator.LessThanOrEqual) return numActual <= numTarget;
                    }
                    // Nếu không phải số, fallback so sánh chuỗi
                    int cmp = string.Compare(actualValue, targetValue, StringComparison.OrdinalIgnoreCase);
                    if (op == FilterOperator.GreaterThan) return cmp > 0;
                    if (op == FilterOperator.GreaterThanOrEqual) return cmp >= 0;
                    if (op == FilterOperator.LessThan) return cmp < 0;
                    if (op == FilterOperator.LessThanOrEqual) return cmp <= 0;
                    return false;

                default:
                    return true;
            }
        }

        private string GetElementParameterValue(Element elem, string paramName, bool? preferTypeParam)
        {
            // Kiểm tra Instance trước (trừ khi chỉ định tìm Type)
            if (preferTypeParam != true)
            {
                var p = elem.LookupParameter(paramName);
                if (p != null && p.HasValue)
                {
                    return GetParameterStringValue(p);
                }
            }

            // Kiểm tra Type
            var typeId = elem.GetTypeId();
            if (typeId != ElementId.InvalidElementId)
            {
                var elemType = _doc.GetElement(typeId);
                var p = elemType?.LookupParameter(paramName);
                if (p != null && p.HasValue)
                {
                    return GetParameterStringValue(p);
                }
            }

            return string.Empty;
        }

        private string GetParameterStringValue(Parameter p)
        {
            if (p == null || !p.HasValue) return string.Empty;

            try
            {
                // Thử lấy chuỗi định dạng có đơn vị
                var valStr = p.AsValueString();
                if (!string.IsNullOrWhiteSpace(valStr)) return valStr;

                switch (p.StorageType)
                {
                    case StorageType.String:
                        return p.AsString() ?? string.Empty;

                    case StorageType.Integer:
                        return p.AsInteger().ToString();

                    case StorageType.Double:
                        return p.AsDouble().ToString("0.###", CultureInfo.InvariantCulture);

                    case StorageType.ElementId:
                        var refId = p.AsElementId();
                        if (refId != ElementId.InvalidElementId)
                        {
                            var refElem = _doc.GetElement(refId);
                            if (refElem != null) return refElem.Name;
                        }
                        return refId.ToString();

                    default:
                        return string.Empty;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private object? GetParameterRawValue(Parameter p)
        {
            if (p == null || !p.HasValue) return null;
            return p.StorageType switch
            {
                StorageType.String => p.AsString(),
                StorageType.Integer => p.AsInteger(),
                StorageType.Double => p.AsDouble(),
                StorageType.ElementId => p.AsElementId(),
                _ => null
            };
        }

        private Level? GetElementLevel(Element elem)
        {
            if (elem.LevelId != ElementId.InvalidElementId)
            {
                return _doc.GetElement(elem.LevelId) as Level;
            }

            var p = elem.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM) ??
                    elem.get_Parameter(BuiltInParameter.SCHEDULE_LEVEL_PARAM) ??
                    elem.get_Parameter(BuiltInParameter.LEVEL_PARAM);

            if (p != null && p.HasValue && p.StorageType == StorageType.ElementId)
            {
                return _doc.GetElement(p.AsElementId()) as Level;
            }

            return null;
        }

        private string GetElementTypeName(Element elem)
        {
            var typeId = elem.GetTypeId();
            if (typeId != ElementId.InvalidElementId)
            {
                var type = _doc.GetElement(typeId);
                return type?.Name ?? string.Empty;
            }
            return string.Empty;
        }

        private string GetElementFamilyName(Element elem)
        {
            if (elem is FamilyInstance fi && fi.Symbol?.Family != null)
            {
                return fi.Symbol.Family.Name;
            }

            var typeId = elem.GetTypeId();
            if (typeId != ElementId.InvalidElementId && _doc.GetElement(typeId) is ElementType et)
            {
                return et.FamilyName;
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// Custom SelectionFilter cho phép bắt đối tượng thỏa mãn cây quy tắc trong lúc quét chuột PickElementsByRectangle
    /// </summary>
    public class SmartSelectionFilter : ISelectionFilter
    {
        private readonly SmartSelectService _service;
        private readonly List<CustomFilterRuleItem> _rules;
        private readonly RuleCombineMode _rootCombineMode;

        public SmartSelectionFilter(SmartSelectService service, List<CustomFilterRuleItem> rules, RuleCombineMode rootCombineMode = RuleCombineMode.Or)
        {
            _service = service;
            _rules = rules;
            _rootCombineMode = rootCombineMode;
        }

        public bool AllowElement(Element elem)
        {
            if (elem == null) return false;
            return _service.MatchesRuleTree(elem, _rules, _rootCombineMode);
        }

        public bool AllowReference(Reference reference, XYZ position)
        {
            return false;
        }
    }
}
