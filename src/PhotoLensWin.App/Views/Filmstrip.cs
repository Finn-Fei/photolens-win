using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoLensWin.App.Services;
using PhotoLensWin.Core;

namespace PhotoLensWin.App.Views;

/// <summary>
/// 胶片缩略图栏：外层 Border 负责拖拽/点击事件，内部 ScrollViewer 负责滚动。
/// 两者职责分离，互不抢占事件路由。
/// 只给可视区附近的条目挂缩略图，其余释放引用，让 ThumbnailStore 的 LRU 能正常淘汰。
/// </summary>
public class Filmstrip : Border
{
    private const double DragThreshold = 4;
    private const int HighPriorityCount = 20;
    private const double ViewBuffer = 400;

    private readonly ScrollViewer _scroller = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(10),
    };
    private readonly StackPanel _list = new();
    private readonly List<FilmItem> _items = new();
    private readonly HashSet<int> _attached = new();
    private bool _pointerDown;
    private bool _dragging;
    private Point _pressPoint;
    private FilmItem? _pressItem;
    private int _windowFirst = -1;
    private int _windowLast = -1;

    public event Action<ImageEntry>? SelectionChanged;

    public ImageEntry? Selected { get; private set; }

    /// <summary>该缩略图位图是否仍被可视区内的条目显示中（供缓存淘汰时保护）。</summary>
    public bool IsThumbnailInUse(Bitmap bitmap)
    {
        foreach (var index in _attached)
        {
            if (index >= 0 && index < _items.Count && ReferenceEquals(_items[index].Thumbnail, bitmap))
                return true;
        }
        return false;
    }

    public ThumbnailStore Store { get; set; } = new();

    public Filmstrip()
    {
        Focusable = true;
        _scroller.Content = _list;
        Child = _scroller;

        // 卡片宽度锁定为列表可视宽度：StackPanel 会按子项 DesiredSize 排列，
        // 横图缩略图天然宽度大于列宽时会被排到列外、右侧被裁掉。
        _list.SizeChanged += (_, e) =>
        {
            SyncItemWidths(e.NewSize.Width);
            UpdateVisibleWindow();
        };
        _scroller.ScrollChanged += (_, _) => UpdateVisibleWindow();

        // 外层 Border 处理拖拽/点击：Capture(this) 后事件都路由到 Border，
        // 内部 ScrollViewer 不会被干扰（滚轮由 ScrollViewer 基类自己处理）
        PointerPressed += OnPress;
        PointerMoved += OnMove;
        PointerReleased += OnRelease;
        PointerCaptureLost += (_, _) =>
        {
            _pointerDown = false;
            _dragging = false;
            _pressItem = null;
        };
        KeyDown += OnKeyDown;
    }

    // MARK: 对外 API

    public void SetItems(IReadOnlyList<ImageEntry> entries, string? selectedPath, bool scrollIntoView)
    {
        foreach (var item in _items) item.Detach();
        _items.Clear();
        _attached.Clear();
        _windowFirst = -1;
        _windowLast = -1;
        _list.Children.Clear();

        for (int i = 0; i < entries.Count; i++)
        {
            var item = new FilmItem(entries[i], Store, i < HighPriorityCount);
            if (_list.Bounds.Width > 0)
            {
                item.Width = _list.Bounds.Width;
                item.Height = CardHeight(_list.Bounds.Width);
            }
            _list.Children.Add(item);
            _items.Add(item);
        }

        Selected = null;
        var target = selectedPath is null ? null : _items.FirstOrDefault(i =>
            string.Equals(i.Entry.FullPath, selectedPath, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
        {
            Select(target, scrollIntoView: false, notify: false);
        }
        // 布局完成后再计算可视窗口并发起缩略图加载
        Dispatcher.UIThread.Post(UpdateVisibleWindow, DispatcherPriority.Background);
    }

    private static double CardHeight(double width) => Math.Max(60, Math.Round(width * 0.72));

    /// <summary>卡片宽度跟随列宽，避免横图缩略图撑出列外被裁；高度统一保证列节奏整齐。</summary>
    private void SyncItemWidths(double width)
    {
        if (width <= 0) return;
        double height = CardHeight(width);
        foreach (var item in _items)
        {
            item.Width = width;
            item.Height = height;
        }
    }

    /// <summary>只加载可视区（含上下缓冲）内的缩略图；移出窗口的条目立即释放位图引用。</summary>
    private void UpdateVisibleWindow()
    {
        int count = _items.Count;
        if (count == 0)
        {
            _attached.Clear();
            _windowFirst = -1;
            _windowLast = -1;
            return;
        }

        double offset = _scroller.Offset.Y;
        double viewport = _scroller.Viewport.Height > 0 ? _scroller.Viewport.Height : 600;
        double top = offset - ViewBuffer;
        double bottom = offset + viewport + ViewBuffer;

        int first = -1, last = -1;
        for (int i = 0; i < count; i++)
        {
            var item = _items[i];
            double y = item.Bounds.Y;
            double h = item.Bounds.Height > 0 ? item.Bounds.Height : item.DesiredSize.Height;
            if (h <= 0)
            {
                if (first < 0) first = i;
                last = i;
                continue;
            }
            if (y + h < top) continue;
            if (y > bottom) break;
            if (first < 0) first = i;
            last = i;
        }
        if (first < 0)
        {
            first = 0;
            last = Math.Min(count - 1, 12);
        }
        if (first == _windowFirst && last == _windowLast) return;
        _windowFirst = first;
        _windowLast = last;

        // 释放窗口外的缩略图引用：否则全部条目都被视作"正在显示"，LRU 永远淘汰不掉
        if (_attached.Count > 0)
        {
            var stale = new List<int>();
            foreach (var index in _attached)
            {
                if (index < first || index > last) stale.Add(index);
            }
            foreach (var index in stale)
            {
                if (index >= 0 && index < _items.Count) _items[index].ReleaseThumbnail();
                _attached.Remove(index);
            }
        }
        for (int i = first; i <= last; i++)
        {
            if (_attached.Add(i)) _items[i].BeginLoad();
        }
    }

    /// <summary>外部切换当前图（方向键/拖入预览）时同步选中态与滚动位置。
    /// notify:false —— 不回调宿主，避免"宿主改选中 → 列表回调宿主"的递归。</summary>
    public void SelectPath(string fullPath, bool scrollIntoView)
    {
        var target = _items.FirstOrDefault(i =>
            string.Equals(i.Entry.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (target is null) return;

        bool same = Selected is not null
            && string.Equals(Selected.FullPath, target.Entry.FullPath, StringComparison.OrdinalIgnoreCase);
        if (same)
        {
            if (scrollIntoView)
            {
                try { target.BringIntoView(); } catch { }
            }
            return;
        }
        Select(target, scrollIntoView: scrollIntoView, notify: false);
    }

    public void RefreshSelectionBorder()
    {
        foreach (var item in _items)
        {
            item.SetSelected(item.Entry == Selected);
        }
    }

    // MARK: 选中

    private void Select(FilmItem item, bool scrollIntoView = true, bool notify = true)
    {
        Selected = item.Entry;
        RefreshSelectionBorder();
        if (scrollIntoView) item.BringIntoView();
        if (notify) SelectionChanged?.Invoke(item.Entry);
    }

    private FilmItem? ItemUnder(Visual? source)
    {
        while (source is not null && source is not FilmItem)
        {
            source = source.GetVisualParent();
        }
        return source as FilmItem;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_items.Count == 0) return;
        int current = Selected is null
            ? -1
            : _items.FindIndex(i => string.Equals(i.Entry.FullPath, Selected.FullPath, StringComparison.OrdinalIgnoreCase));

        switch (e.Key)
        {
            case Key.Down:
            case Key.Right:
                SelectByKeyboard(Math.Min(_items.Count - 1, current + 1));
                e.Handled = true;
                break;
            case Key.Up:
            case Key.Left:
                SelectByKeyboard(Math.Max(0, current <= 0 ? 0 : current - 1));
                e.Handled = true;
                break;
            case Key.Home:
                SelectByKeyboard(0);
                e.Handled = true;
                break;
            case Key.End:
                SelectByKeyboard(_items.Count - 1);
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.Space:
                if (current >= 0) SelectionChanged?.Invoke(_items[current].Entry);
                e.Handled = true;
                break;
        }
    }

    private void SelectByKeyboard(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        Focus();
        Select(_items[index], scrollIntoView: true, notify: true);
    }

    // MARK: 拖拽/点击

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        var item = ItemUnder(e.Source as Visual);
        if (item is null) return;
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed) return;

        _pointerDown = true;
        _dragging = false;
        _pressItem = item;
        _pressPoint = e.GetPosition(this);
        item.Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private async void OnMove(object? sender, PointerEventArgs e)
    {
        if (!_pointerDown || _dragging || _pressItem is null) return;
        var pos = e.GetPosition(this);
        if (Distance(pos, _pressPoint) < DragThreshold) return;

        _dragging = true;
        var path = _pressItem.Entry.FullPath;
        e.Handled = true;
        try
        {
            var data = new DataObject();
            data.Set(DataFormats.FileNames, new[] { path });
            data.Set("photolens-path", path);
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
        }
        catch
        {
            // 拖放被取消或平台拒绝：复位状态即可
        }
        finally
        {
            _pointerDown = false;
            _dragging = false;
            _pressItem = null;
        }
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressItem is not null && !_dragging &&
            e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased)
        {
            Select(_pressItem);
        }
        _pointerDown = false;
        _dragging = false;
        _pressItem = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    // MARK: FilmItem

    private sealed class FilmItem : Border
    {

        // UniformToFill + Stretch 对齐：缩略图铺满卡片并裁掉溢出部分，
        // 竖图不再缩成细条；配合 ClipToBounds 卡片圆角不会被方角盖住。
        private readonly Image _thumb = new()
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            ClipToBounds = true,
        };
        private readonly TextBlock _placeholder = new()
        {
            Text = "无法预览",
            FontSize = 12,
            Opacity = 0.85,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsVisible = false,
        };
        private readonly ThumbnailStore _thumbs;
        private readonly bool _highPriority;
        private int _generation;

        public FilmItem(ImageEntry entry, ThumbnailStore thumbs, bool highPriority)
        {
            Entry = entry;
            _thumbs = thumbs;
            _highPriority = highPriority;
            // 宽度随胶片栏列宽自适应：列拖窄时缩略图跟着缩，而不是被裁掉两边
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            Height = 140;
            CornerRadius = new CornerRadius(6);
            Margin = new Thickness(0, 0, 0, 10);
            Padding = new Thickness(0);
            // 子项（UniformToFill 的缩略图）不得溢出卡片，否则圆角会被方角盖住
            ClipToBounds = true;
            // 配色交给 Border.filmItem / Border.filmItem.selected 样式，亮暗主题都能跟随
            Classes.Add("filmItem");
            SetSelected(false);
            Focusable = true;
            Avalonia.Automation.AutomationProperties.SetName(this, entry.Name);
            Avalonia.Automation.AutomationProperties.SetHelpText(this, "照片缩略图，可用上下方向键选择，回车打开");
            Child = new Panel { Children = { _thumb, _placeholder } };
        }

        public ImageEntry Entry { get; }

        /// <summary>当前显示的缩略图位图，用于缓存淘汰时判断该图是否还在屏幕上。</summary>
        public Bitmap? Thumbnail => _thumb.Source as Bitmap;

        public void SetSelected(bool selected)
        {
            if (selected) Classes.Add("selected");
            else Classes.Remove("selected");
            // Avalonia 11 的 AutomationProperties 没有 IsSelected；用 ItemStatus 把选中状态读给读屏
            Avalonia.Automation.AutomationProperties.SetItemStatus(this, selected ? "已选中" : "未选中");
        }

        public void Detach()
        {
            _generation++;
            _thumb.Source = null;
            _placeholder.IsVisible = false;
        }

        /// <summary>进入可视窗口：优先取缓存，否则异步解码。</summary>
        public void BeginLoad()
        {
            var generation = ++_generation;
            var path = Entry.FullPath;
            var cached = _thumbs.GetCached(path);
            if (cached is not null)
            {
                _thumb.Source = cached;
                _placeholder.IsVisible = false;
                return;
            }
            _ = LoadThumbAsync(path, generation);
        }

        /// <summary>离开可视窗口：释放位图引用，使缩略图缓存可以正常淘汰。</summary>
        public void ReleaseThumbnail()
        {
            _generation++;
            _thumb.Source = null;
            _placeholder.IsVisible = false;
        }

        private async Task LoadThumbAsync(string path, int generation)
        {
            try
            {
                var bitmap = await _thumbs.LoadAsync(path, _highPriority);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (generation != _generation) return;
                    if (bitmap is null)
                    {
                        // 解码失败时给出明确占位，而不是留一张空底卡
                        _placeholder.IsVisible = true;
                    }
                    else
                    {
                        _thumb.Source = bitmap;
                        _placeholder.IsVisible = false;
                    }
                });
            }
            catch
            {
                // 关闭窗口等场景下缓存已销毁：静默忽略
            }
        }
    }
}
