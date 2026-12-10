using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Ui;

namespace Brio.UI.Controls.Selectors;

public abstract class Selector<T> where T : class
{
    public T? Selected => _selected;
    public T? SoftSelected => _softSelected;

    public bool SoftSelectionChanged { get; private set; }
    public bool SelectionChanged { get; private set; }

    protected string _id;

    protected volatile T? _selected;
    protected volatile T? _softSelected;

    private readonly List<T> _items = [];
    private List<T>? _filteredAndSortedItems;

    private string _search = "";
    private string _lastSearch = "";

    private bool _scrollToSelected = false;
    private bool _shouldFocusSearch = false;
    private bool _favoritesOnly = false;
    private int _favoriteCount;
    private string _favoriteNameDraft = "";

    protected bool _useAvailableSpace = false;

    // Selectors that can persist favorites opt in and return a stable key per item.
    protected virtual bool FavoritesEnabled => false;
    protected virtual bool FavoriteNamesEnabled => false;
    protected virtual bool ActivateOnSingleClick(T item) => false;

    protected abstract Vector2 MinimumListSize { get; }
    protected abstract float EntrySize { get; }
    protected abstract SelectorFlags Flags { get; }
    protected virtual string SearchHint => "Search";

    private Task _taskQueue = Task.CompletedTask;

    private Vector2 _selectableSize = new();

    public Selector(string id)
    {
        _id = id;
        _filteredAndSortedItems = null;

        InitList();
    }

    public void Select(T? selected, bool shouldScroll = true, bool shouldUpdate = true, bool shouldClear = false)
    {
        _selected = selected;
        _softSelected = selected;

        if(selected != null)
            _shouldFocusSearch = true;

        if(shouldScroll)
            _scrollToSelected = true;

        if(shouldUpdate)
            UpdateList(shouldClear);
    }

    public void ClearSearch()
    {
        _search = string.Empty;
        _lastSearch = string.Empty;
    }

    public unsafe void Draw()
    {

        ImBrio.BlurPopup();

        var items = _filteredAndSortedItems;

        SoftSelectionChanged = false;
        SelectionChanged = false;

        using(ImRaii.PushId($"selector_{_id}"))
        {
            if(Flags.HasFlag(SelectorFlags.AllowSearch))
            {
                ImGui.SetNextItemWidth(-1);

                if(_shouldFocusSearch)
                    ImGui.SetKeyboardFocusHere();

                if(ImGui.InputTextWithHint($"###search", SearchHint, ref _search, 256))
                {
                    // Only update if search actually changed
                    if(_search != _lastSearch)
                    {
                        _lastSearch = _search;
                        UpdateList();
                    }
                }
            }
            _shouldFocusSearch = false;

            if (FavoritesEnabled)
            {
                int favoriteCount = Volatile.Read(ref _favoriteCount);
                if (ImGui.Checkbox($"{UiText.T("收藏夹", "Favorites")} ({favoriteCount})###favorites_only", ref _favoritesOnly))
                    UpdateList();
                if (_favoritesOnly && favoriteCount == 0)
                    ImGui.TextDisabled(UiText.T("右键条目可收藏", "Right-click an entry to favorite it"));
            }

            if(Flags.HasFlag(SelectorFlags.ShowOptions))
            {
                using(ImRaii.PushId("options_container"))
                {
                    DrawOptions();
                }
            }

            var minSize = MinimumListSize * ImGuiHelpers.GlobalScale;
            var listSize = minSize;

            if(_useAvailableSpace)
            {
                // Use all available space in the current context (e.g. pinned window) I hate this, kill it
                var availableSize = ImGui.GetContentRegionAvail();
                listSize.X = availableSize.X;
                listSize.Y = availableSize.Y;
            }
            else if(Flags.HasFlag(SelectorFlags.AdaptiveSizing))
            {
                var maxSize = ImGui.GetContentRegionAvail();

                if(listSize.X < maxSize.X)
                {
                    listSize.X = maxSize.X;
                    listSize.Y = minSize.Y * (1.0f + (listSize.X / minSize.X));
                }
            }

            using(var listbox = ImRaii.ListBox($"###listbox", listSize))
            {
                if(items == null)
                    return;

                if(listbox.Success)
                {
                    _selectableSize.X = 0;
                    _selectableSize.Y = EntrySize;

                    float rowPitch = EntrySize + ImGui.GetStyle().ItemSpacing.Y;

                    if(_scrollToSelected)
                    {
                        int selIndex = items.FindIndex(IsItemSoftSelected);
                        if(selIndex >= 0)
                            ImGui.SetScrollY(Math.Max(0f, selIndex * rowPitch - (listSize.Y - rowPitch) * 0.5f));

                        _scrollToSelected = false;
                    }

                    var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
                    clipper.Begin(items.Count, rowPitch);
                    while(clipper.Step())
                    {
                        for(int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                        {
                            var item = items[i];

                            using(ImRaii.PushId(i))
                            {
                                var startPos = ImGui.GetCursorPos();
                                bool isSoftSelected = IsItemSoftSelected(item);
                                bool singleClick = ActivateOnSingleClick(item);
                                var clickFlags = singleClick ? ImGuiSelectableFlags.None : ImGuiSelectableFlags.AllowDoubleClick;
                                bool wasSoftSelected = ImGui.Selectable("###entry", isSoftSelected, clickFlags, _selectableSize);
                                bool wasSelected = wasSoftSelected && (singleClick || ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left));
                                bool visible = ImGui.IsItemVisible();
                                string? favoriteKey = visible ? FavoriteKey(item) : null;
                                if (favoriteKey != null && ImGui.BeginPopupContextItem("###asset_favorite"))
                                {
                                    bool isFavorite = SceneObjectPickerPreferences.IsFavorite(favoriteKey);
                                    string label = isFavorite
                                        ? UiText.T("取消收藏", "Remove favorite") : UiText.T("收藏并置顶", "Favorite and pin");
                                    if (ImGui.MenuItem(label))
                                    {
                                        SceneObjectPickerPreferences.ToggleFavorite(favoriteKey);
                                        UpdateList();
                                    }
                                    if (isFavorite && FavoriteNamesEnabled)
                                    {
                                        if (ImGui.IsWindowAppearing())
                                            _favoriteNameDraft = SceneObjectPickerPreferences.FavoriteName(favoriteKey) ?? "";
                                        ImGui.SetNextItemWidth(175 * ImGuiHelpers.GlobalScale);
                                        if (ImGui.InputTextWithHint("###favorite_name", UiText.T("收藏名称，回车保存", "Favorite name, Enter to save", "お気に入り名を入力して Enter"),
                                            ref _favoriteNameDraft, 129, ImGuiInputTextFlags.EnterReturnsTrue))
                                        {
                                            SceneObjectPickerPreferences.RenameFavorite(favoriteKey, _favoriteNameDraft);
                                            UpdateList();
                                            ImGui.CloseCurrentPopup();
                                        }
                                    }
                                    ImGui.EndPopup();
                                }
                                var endPos = ImGui.GetCursorPos();

                                if(visible)
                                {
                                    ImGui.SetCursorPos(startPos);
                                    using(ImRaii.PushId("item_container"))
                                    {
                                        using(var itemGroup = ImRaii.Group())
                                        {
                                            if (SceneObjectPickerPreferences.IsFavorite(favoriteKey))
                                            {
                                                ImGui.TextUnformatted("★");
                                                ImGui.SameLine();
                                            }
                                            DrawItem(item, isSoftSelected);
                                        }
                                        if(ImGui.IsItemHovered())
                                            DrawTooltip(item);
                                    }
                                    ImGui.SetCursorPos(endPos);
                                }

                                if(wasSoftSelected)
                                {
                                    _softSelected = item;
                                    SoftSelectionChanged = true;

                                    if(wasSelected)
                                    {
                                        _selected = item;
                                        SelectionChanged = true;
                                    }
                                }
                            }
                        }
                    }
                    clipper.End();
                    clipper.Destroy();
                }
            }
        }
    }

    protected void AddItem(T item)
    {
        _items.Add(item);
    }

    protected void AddItems(IEnumerable<T> items)
    {
        _items.AddRange(items);
    }

    protected void QueueItems(IReadOnlyList<T> items)
    {
        if (items.Count == 0) return;
        _taskQueue = _taskQueue.ContinueWith(_ => AddItems(items), TaskScheduler.Default);
    }

    protected abstract void DrawItem(T item, bool isSoftSelected);

    protected virtual void DrawOptions()
    {

    }

    protected virtual void DrawTooltip(T item)
    {

    }

    protected virtual void PopulateList()
    {

    }

    private void InitList()
    {
        _taskQueue = _taskQueue.ContinueWith(_ =>
        {
            PopulateList();
        }, TaskScheduler.Default);

        UpdateList();
    }

    protected void UpdateList(bool shouldClear = false)
    {
        if(shouldClear)
        {
            Interlocked.Exchange(ref _filteredAndSortedItems, null);
        }

        _taskQueue = _taskQueue.ContinueWith(_ =>
        {
            string search = _search;
            var favorites = SceneObjectPickerPreferences.FavoriteSnapshot;
            if (FavoritesEnabled)
                Volatile.Write(ref _favoriteCount,
                    _items.Count(item => FavoriteKey(item) is { } key && favorites.Contains(key)));
            var newList = _items.Where(x =>
            {
                // Selected is always shown
                if(IsItemSelected(x))
                    return true;

                if(_favoritesOnly && !(FavoriteKey(x) is { } favoriteKey && favorites.Contains(favoriteKey)))
                    return false;

                return Filter(x, search);
            }).ToList();
            newList.Sort((left, right) =>
            {
                int pinned = favorites.Count > 0
                    ? favorites.Contains(FavoriteKey(right) ?? string.Empty)
                        .CompareTo(favorites.Contains(FavoriteKey(left) ?? string.Empty))
                    : 0;
                return pinned != 0 ? pinned : CompareForSearch(left, right, search);
            });

            Interlocked.Exchange(ref _filteredAndSortedItems, newList);

        }, TaskScheduler.Default);
    }

    protected virtual bool Filter(T item, string search)
    {
        return true;
    }

    protected virtual int Compare(T itemA, T itemB)
    {
        return 0;
    }

    protected virtual int CompareForSearch(T left, T right, string search) => Compare(left, right);
    protected virtual string? FavoriteKey(T item) => null;

    protected virtual bool IsItemSoftSelected(T item)
    {
        return _softSelected?.Equals(item) ?? false;
    }

    protected virtual bool IsItemSelected(T item)
    {
        return _selected?.Equals(item) ?? false;
    }
}

[Flags]
public enum SelectorFlags
{
    None = 0,
    AllowSearch = 1 << 0,
    ShowOptions = 1 << 1,
    AdaptiveSizing = 1 << 2,
}
