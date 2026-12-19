using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoLensWin.App.Services;
using PhotoLensWin.Core;
using SkiaSharp;

namespace PhotoLensWin.App.Views;

public partial class MainWindow : Window
{
    /// <summary>底部提示随滚轮设置变化，避免文案与实际行为不符</summary>
    private string HintText => _settings.WheelMode == "Navigate"
        ? "滚轮切换 · Ctrl+滚轮缩放 · 拖动平移 · 按住 Z 放大镜 · ←/→ 切换"
        : "滚轮缩放 · 拖动平移 · 按住 Z 放大镜 · ←/→ 切换";

    private readonly ThumbnailStore _thumbs = new();
    private readonly ImageStore _imageStore = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _slideshowTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly MenuFlyout SortFlyout = new();

    private List<ImageEntry> _images = new();
    private int _currentIndex = -1;
    private PhotoSort _sort = PhotoSort.NameAscending;
    private bool _showStrip = true;
    private bool _compareOn;
    private bool _infoOn;
    private string? _comparePath;
    private FullImage? _current;
    private AppSettings _settings = new();
    private readonly List<MemoryStream> _clipboardStreams = new();
    private int _loadVersion;
    /// <summary>展示代次：每次"切换当前图 / 重建列表 / 拖入预览"都递增，异步续体据此判断结果是否已过时。</summary>
    private int _presentVersion;
    private bool _rebuildingPicker;
    private bool _slideshowOn;
    private bool _deleting;
    private bool _deleteHeld;
    private bool _mainLoading;
    private int _compareVersion;
    /// <summary>用户拖好的胶片栏宽度，隐藏/显示时保持。</summary>
    private double _stripWidth = 232;
    private MenuItem? _themeSystemItem, _themeDarkItem, _themeLightItem;
    private MenuItem? _wheelZoomItem, _wheelNavItem;
    private readonly string _appTitle;

    private static readonly Geometry MaximizeIcon = Geometry.Parse("M0,0 L10,0 L10,10 L0,10 Z");
    private static readonly Geometry RestoreIcon = Geometry.Parse("M2,0 L10,0 L10,8 M0,2 L8,2 L8,10 L0,10 Z");

    public MainWindow()
    {
        InitializeComponent();
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        _appTitle = ver is not null ? $"PhotoLens v{ver.Major}.{ver.Minor}.{ver.Build}" : "PhotoLens";
        Title = _appTitle;
        TitleBarVersion.Text = ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "";
        UpdateMaximizeButton();
        if (GenerateAppIcon() is { } icon)
        {
            TitleBarIcon.Source = icon;
            Icon = new WindowIcon(icon);
        }
        Strip.Store = _thumbs;
        // 淘汰缩略图时跳过仍在屏幕上的图，否则会释放正被渲染的位图
        _thumbs.IsProtected = Strip.IsThumbnailInUse;
        WireControls();
        ApplyColumnConstraints();
        UpdateToolbarEnabled();
        _toastTimer.Tick += (_, _) => ResetHint();
        _slideshowTimer.Tick += (_, _) => Step(1);
    }

    // MARK: 自绘标题栏

    /// <summary>拖动标题栏移动窗口；双击在最大化与还原之间切换。点在窗口按钮上时不接管。</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>最大化后切换为"还原"图标与读屏名称。</summary>
    private void UpdateMaximizeButton()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = maximized ? RestoreIcon : MaximizeIcon;
        string text = maximized ? "还原" : "最大化";
        Avalonia.Automation.AutomationProperties.SetName(BtnMaximize, text);
        ToolTip.SetTip(BtnMaximize, text);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && BtnMaximize is not null)
            UpdateMaximizeButton();
    }

    /// <summary>设置 Grid 列宽约束：列表 120~480，主图不低于 200</summary>
    private void ApplyColumnConstraints()
    {
        var grid = Strip.Parent as Grid;
        if (grid is null || grid.ColumnDefinitions.Count < 3) return;
        grid.ColumnDefinitions[0].MinWidth = 120;
        grid.ColumnDefinitions[0].MaxWidth = 480;
        grid.ColumnDefinitions[2].MinWidth = 200;
    }

    /// <summary>只把本地路径当作"可自动访问"：UNC 会在没有用户操作的情况下触发 SMB 认证（泄露 NTLM）。</summary>
    private static bool IsLocalFolderPath(string path)
    {
        try
        {
            return Path.IsPathRooted(path)
                && !path.StartsWith(@"\\", StringComparison.Ordinal)
                && !path.StartsWith("//", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>没有图片时禁用与之相关的工具按钮，而不是等用户点了才弹提示。</summary>
    private void UpdateToolbarEnabled()
    {
        bool hasImages = _images.Count > 0;
        bool canCompare = _images.Count >= 2;
        BtnSort.IsEnabled = hasImages;
        BtnInfo.IsEnabled = hasImages;
        BtnFit.IsEnabled = hasImages;
        BtnActual.IsEnabled = hasImages;
        BtnCompare.IsEnabled = canCompare;
        BtnSlideshow.IsEnabled = canCompare;
    }

    // MARK: 启动

#if DEBUG
    // 仅 Debug 自检使用：显式指定设置文件，避免依赖 APPDATA（.NET 不读进程内临时改写的 APPDATA）
    private static string? SnapshotSettingsPath =>
        Environment.GetEnvironmentVariable("PHOTOLENS_SETTINGS_PATH");
#else
    private static string? SnapshotSettingsPath => null;
#endif

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        try
        {
            _settings = SettingsStore.Load(SnapshotSettingsPath);
            _sort = PhotoSortExtensions.FromName(_settings.SortRule) ?? PhotoSort.NameAscending;
            _showStrip = _settings.ShowFilmstrip;
            ApplyListVisibility();
            UpdateSortButton();
            ApplyTheme(_settings.Theme);
            MainViewer.WheelZooms = _settings.WheelMode != "Navigate";
            CompareViewer.WheelZooms = MainViewer.WheelZooms;
            SyncMenuChecks();
            UpdateRecentMenu();
            ResetHint();
            RestoreWindowBounds();

            var args = Environment.GetCommandLineArgs().Skip(1).Where(a => !a.StartsWith('-')).ToArray();

            if (args.Length > 0)
            {
                LoadFromPaths(args);
            }
            else if (!string.IsNullOrEmpty(_settings.LastFolder)
                     && IsLocalFolderPath(_settings.LastFolder)
                     && Directory.Exists(_settings.LastFolder))
            {
                // 只自动打开本地路径：指向 UNC 的 LastFolder 会在启动时触发 SMB 认证
                LoadFolder(_settings.LastFolder);
            }

#if DEBUG
            // 自验快照只在 Debug 构建里存在：Release 产物不应保留"环境变量即可写任意路径并自动退出"的入口
            var snapshotPath = Environment.GetEnvironmentVariable("PHOTOLENS_SNAPSHOT");
            var snapshotFolder = Environment.GetEnvironmentVariable("PHOTOLENS_SNAPSHOT_FOLDER");
            if (snapshotPath is not null)
            {
                // 自检是调试用途：fire-and-forget，并把异常记到日志（不再冒泡成 async void）
                _ = RunSelfCheckSnapshotAsync(snapshotPath, snapshotFolder)
                    .ContinueWith(t => LogError("snapshot failed: " + t.Exception),
                        TaskContinuationOptions.OnlyOnFaulted);
            }
#endif
        }
        catch (Exception ex)
        {
            // async void 里未捕获的异常会直接结束进程，必须在这里兜住
            LogError("OnOpened failed: " + ex);
            ShowToast("启动时出错：" + ex.Message);
        }
    }

#if DEBUG
    /// <summary>自验模式：环境变量触发，渲染窗口截图后自动退出。仅 Debug 构建可用。</summary>
    private async Task RunSelfCheckSnapshotAsync(string snapshotPath, string? snapshotFolder)
    {
        if (!string.IsNullOrEmpty(snapshotFolder))
        {
            LoadFolder(snapshotFolder);
        }
        await Task.Delay(2500);

        if (Environment.GetEnvironmentVariable("PHOTOLENS_SNAPSHOT_BROWSE") == "1" && _images.Count > 0)
        {
            for (int i = 0; i < _images.Count; i++)
            {
                SelectIndex(i, scrollStrip: false);
                await Task.Delay(350);
            }
            await Task.Delay(600);
        }

        // 指定选中第 N 张：箭头只在中间位置同时可见，重叠类断言需要它
        var selectEnv = Environment.GetEnvironmentVariable("PHOTOLENS_SNAPSHOT_SELECT");
        if (int.TryParse(selectEnv, out int wanted) && wanted >= 0 && wanted < _images.Count)
        {
            SelectIndex(wanted, scrollStrip: false);
            await Task.Delay(450);
        }

        if (!string.IsNullOrEmpty(snapshotFolder))
        {
            bool wantInfo = Environment.GetEnvironmentVariable("PHOTOLENS_SNAPSHOT_INFO") == "1";
            bool wantCompare = Environment.GetEnvironmentVariable("PHOTOLENS_SNAPSHOT_COMPARE") == "1";
            if (wantInfo) ToggleInfo();
            if (wantCompare) ToggleCompare();
            if (wantInfo || wantCompare) await Task.Delay(500);
        }

        // 等首图真正解码完成：信息面板高度依赖元数据，若在"未选择图片"状态下断言，
        // 「箭头让位」这条分支永远不会被触发，自检会在没覆盖关键场景时误报 PASS。
        // 测试夹具一定有图片；等不到就由 CheckLayoutBounds 写 FAIL，不允许空窗假绿。
        for (int i = 0; i < 50 && _current is null; i++) await Task.Delay(100);

        await Dispatcher.UIThread.InvokeAsync(() => CheckLayoutBounds(snapshotPath, requireImage: true));

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            try
            {
                double scaling = RenderScaling;
                using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    new PixelSize((int)(Bounds.Width * scaling), (int)(Bounds.Height * scaling)),
                    new Vector(96, 96) * scaling);
                rtb.Render(this);
                using var fs = File.Create(snapshotPath);
                rtb.Save(fs);
            }
            catch (Exception ex)
            {
                LogError("snapshot failed: " + ex.Message);
            }
        });
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(0);
    }

    /// <summary>
    /// 布局不变量自检（随快照模式一起跑）：已布局的可见元素不得超出父容器边界。
    /// 容忍 0.5px 取整误差；滚动内容、Canvas 定位、Popup 属于合法越界，跳过。
    /// 结果写入快照同目录 layout-check.txt，有越界时同时记错误日志。
    /// </summary>
    private void CheckLayoutBounds(string snapshotPath, bool requireImage = false)
    {
        const double tolerance = 1.0; // 允许亚像素取整（1* 分栏会出现 0.6px 级别偏差）
        var violations = new List<string>();
        if (requireImage && _current is null)
            violations.Add("首图在 5s 内未就绪（目录不存在/解码失败/启动被单实例转发），本次布局断言无效");

        static bool IsExempt(Visual v) =>
            v is Canvas ||
            v is Avalonia.Controls.Presenters.ScrollContentPresenter ||
            v is Avalonia.Controls.Primitives.Popup ||
            v is Avalonia.Controls.Primitives.ScrollBar ||
            v is Avalonia.Controls.Primitives.Track ||
            v is Avalonia.Controls.Primitives.Thumb ||
            v.GetType().Name is "RepeatButton" or "Viewbox";

        static string Describe(Visual v)
        {
            string chain = "";
            Visual? cur = v;
            for (int i = 0; i < 3 && cur is not null; i++)
            {
                string name = cur is Control c && !string.IsNullOrEmpty(c.Name) ? "#" + c.Name : "";
                chain = string.IsNullOrEmpty(chain) ? cur.GetType().Name + name : cur.GetType().Name + name + ">" + chain;
                cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(cur);
            }
            return chain;
        }

        /// <summary>是否位于滚动内容里：向下/向右溢出属于正常滚动区，不算越界。</summary>
        static bool InScrollContent(Visual v)
        {
            Visual? cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v);
            for (int i = 0; i < 3 && cur is not null; i++)
            {
                if (cur is Avalonia.Controls.Presenters.ScrollContentPresenter) return true;
                cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(cur);
            }
            return false;
        }

        /// <summary>内容宿主/浮层：与兄弟相交是设计意图（画布上的箭头、信息面板、Toast）。</summary>
        static bool IsOverlayLike(Visual v) =>
            v is ImageViewer ||
            (v is Control c && (c.Classes.Contains("infoPanel") || c.Classes.Contains("toastHost")));

        /// <summary>ImageViewer 内部是自绘叠加层（放大镜/拖放高亮/提示），不做重叠判定。</summary>
        static bool UnderImageViewer(Visual v)
        {
            Visual? cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v);
            for (int i = 0; i < 8 && cur is not null; i++)
            {
                if (cur is ImageViewer) return true;
                cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(cur);
            }
            return false;
        }

        /// <summary>控件模板内部（PART_*、ScrollBar 轨道等）由主题负责，不参与重叠判定。</summary>
        static bool InTemplate(Visual v) => (v as Control)?.TemplatedParent is not null;

        void Visit(Visual parent)
        {
            var kids = new List<Visual>();
            foreach (var child in Avalonia.VisualTree.VisualExtensions.GetVisualChildren(parent))
            {
                if (child is not Visual cv || !cv.IsVisible || cv.Bounds.Width <= 0 || cv.Bounds.Height <= 0)
                    continue;

                if (!IsExempt(parent) && !IsExempt(cv))
                {
                    var b = cv.Bounds;
                    double left = -b.X;
                    double top = -b.Y;
                    double right = b.Right - parent.Bounds.Width;
                    double bottom = b.Bottom - parent.Bounds.Height;
                    if (left > tolerance || top > tolerance ||
                        (!InScrollContent(parent) && (right > tolerance || bottom > tolerance)))
                    {
                        violations.Add($"{Describe(cv)} 超出：right={right:F1} bottom={bottom:F1} (left={left:F1} top={top:F1})");
                    }
                }

                kids.Add(cv);
                Visit(cv);
            }

            // 兄弟重叠：同一父容器内、可见、非浮层元素不得相交
            // （1.2.6 的箭头钳制曾把右箭头推进左箭头，越界断言查不出，这里补上）
            if (IsExempt(parent) || UnderImageViewer(parent) || InTemplate(parent)) return;
            for (int i = 0; i < kids.Count; i++)
            {
                for (int j = i + 1; j < kids.Count; j++)
                {
                    var a = kids[i];
                    var c = kids[j];
                    if (IsOverlayLike(a) || IsOverlayLike(c)) continue;
                    if (InTemplate(a) || InTemplate(c)) continue;
                    double ix = Math.Min(a.Bounds.Right, c.Bounds.Right) - Math.Max(a.Bounds.Left, c.Bounds.Left);
                    double iy = Math.Min(a.Bounds.Bottom, c.Bounds.Bottom) - Math.Max(a.Bounds.Top, c.Bounds.Top);
                    if (ix > tolerance && iy > tolerance)
                        violations.Add($"{Describe(a)} 与 {Describe(c)} 重叠：{ix:F1}x{iy:F1}");
                }
            }
        }

        try
        {
            Visit(this);
            var dir = Path.GetDirectoryName(snapshotPath);
            if (!string.IsNullOrEmpty(dir))
                File.WriteAllText(Path.Combine(dir, "layout-check.txt"),
                    violations.Count == 0
                        ? "PASS：无元素越界、无兄弟重叠"
                        : $"FAIL：{violations.Count} 处问题{Environment.NewLine}" + string.Join(Environment.NewLine, violations));
            if (violations.Count > 0)
                LogError("layout check: " + string.Join(" | ", violations));
        }
        catch (Exception ex)
        {
            LogError("layout check failed: " + ex.Message);
        }
    }
#endif

    // MARK: 窗口持久化

    private void SaveWindowBounds()
    {
        try
        {
            // 最大化/全屏时保存的尺寸是工作区不是用户窗口：只记录状态，不覆盖正常窗口的恢复矩形
            if (WindowState == WindowState.Normal)
            {
                _settings.WindowLeft = (int)(Position.X + 0.5);
                _settings.WindowTop = (int)(Position.Y + 0.5);
                _settings.WindowWidth = (int)(Bounds.Width + 0.5);
                _settings.WindowHeight = (int)(Bounds.Height + 0.5);
            }
            _settings.WindowMaximized = WindowState == WindowState.Maximized;
        }
        catch { /* 位置可能未设置（首次启动），忽略 */ }
    }

    private void RestoreWindowBounds()
    {
        try
        {
            bool hasSavedPosition = !(_settings.WindowLeft == -1 && _settings.WindowTop == -1);
            var savedPoint = new PixelPoint(_settings.WindowLeft, _settings.WindowTop);
            // 按保存点所在的屏幕取缩放与工作区：副屏/负坐标（主屏左侧）也能正确恢复
            Screen? screen = null;
            if (hasSavedPosition)
                screen = Screens.All.FirstOrDefault(s => s.Bounds.Contains(savedPoint));
            screen ??= Screens.Primary ?? Screens.All.FirstOrDefault();
            double scale = screen?.Scaling is > 0 and var s ? s : (RenderScaling <= 0 ? 1 : RenderScaling);
            var wa = screen?.WorkingArea;

            // 工作区的 DIP 尺寸：窗口超过它时，高 DPI 小屏上右侧内容会被系统裁掉
            double maxW = wa is null ? double.MaxValue : wa.Value.Width / scale;
            double maxH = wa is null ? double.MaxValue : wa.Value.Height / scale;

            double wantW = _settings.WindowWidth > 0 ? _settings.WindowWidth : Width;
            double wantH = _settings.WindowHeight > 0 ? _settings.WindowHeight : Height;
            // 先按屏幕上限收敛，再保证不低于最小尺寸（若屏幕比最小尺寸还小，则让位于屏幕）
            double width = Math.Max(Math.Min(wantW, maxW), Math.Min(MinWidth, maxW));
            double height = Math.Max(Math.Min(wantH, maxH), Math.Min(MinHeight, maxH));

            Width = width;
            Height = height;

            if (wa is { } area)
            {
                int physW = (int)Math.Round(width * scale);
                int physH = (int)Math.Round(height * scale);

                if (hasSavedPosition)
                {
                    // 位置钳制进目标屏工作区，避免窗口落在屏幕外或右/下边缘被裁
                    int left = Math.Clamp(_settings.WindowLeft, area.X, Math.Max(area.X, area.Right - physW));
                    int top = Math.Clamp(_settings.WindowTop, area.Y, Math.Max(area.Y, area.Bottom - physH));
                    Position = new PixelPoint(left, top);
                }
                else
                {
                    // 首次启动或未记录位置：在主屏居中
                    Position = new PixelPoint(
                        area.X + Math.Max(0, (area.Width - physW) / 2),
                        area.Y + Math.Max(0, (area.Height - physH) / 2));
                }
            }

            if (_settings.WindowMaximized) WindowState = WindowState.Maximized;
        }
        catch { /* 无效值忽略 */ }
    }

    // MARK: 主题

    private void ApplyTheme(string? themeName)
    {
        var variant = themeName?.ToLowerInvariant() switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default, // 跟随系统
        };
        if (Application.Current is not null)
            Application.Current.RequestedThemeVariant = variant;
    }

    private void SetTheme(string theme)
    {
        _settings.Theme = theme;
        SettingsStore.Save(_settings, SnapshotSettingsPath);
        ApplyTheme(theme);
        SyncMenuChecks();
        ShowToast(theme switch
        {
            "Light" => "主题：浅色",
            "Dark" => "主题：深色",
            _ => "主题：跟随系统",
        });
    }

    /// <summary>滚轮行为：Zoom 缩放（默认）/ Navigate 切换图片；Ctrl+滚轮始终缩放。</summary>
    private void SetWheelMode(string mode)
    {
        _settings.WheelMode = mode;
        SettingsStore.Save(_settings, SnapshotSettingsPath);
        MainViewer.WheelZooms = mode != "Navigate";
        CompareViewer.WheelZooms = mode != "Navigate";
        SyncMenuChecks();
        ResetHint();
        ShowToast(mode == "Navigate" ? "滚轮：切换图片（Ctrl+滚轮缩放）" : "滚轮：缩放");
    }

    // MARK: 控件接线

    /// <summary>设置加载后同步菜单勾选状态：菜单在构造函数里按默认设置构建。</summary>
    private void SyncMenuChecks()
    {
        if (_themeSystemItem is not null) _themeSystemItem.IsChecked = _settings.Theme == "System";
        if (_themeDarkItem is not null) _themeDarkItem.IsChecked = _settings.Theme == "Dark";
        if (_themeLightItem is not null) _themeLightItem.IsChecked = _settings.Theme == "Light";
        if (_wheelZoomItem is not null) _wheelZoomItem.IsChecked = _settings.WheelMode != "Navigate";
        if (_wheelNavItem is not null) _wheelNavItem.IsChecked = _settings.WheelMode == "Navigate";
    }

    private void WireControls()
    {
        _imageStore.IsProtected = img =>
            ReferenceEquals(img, _current) || ReferenceEquals(img, CompareViewer.Current);

        BtnOpenFolder.Click += async (_, _) => await OpenFolderAsync();
        BtnOpenImages.Click += async (_, _) => await OpenFilesAsync();
        BuildMenuBar();

        BtnSort.Click += (_, _) =>
        {
            BuildSortFlyout();
            SortFlyout.ShowAt(BtnSort);
        };
        BtnCompare.Click += (_, _) => ToggleCompare();
        BtnInfo.Click += (_, _) => ToggleInfo();
        BtnList.Click += (_, _) => ToggleList();
        BtnSlideshow.Click += (_, _) => ToggleSlideshow();

        // 对比模式下同时作用于右图，避免"右图没有任何适配控件"的割裂感
        BtnFit.Click += (_, _) => {
            MainViewer.FitToWindow();
            if (_compareOn) CompareViewer.FitToWindow();
        };
        BtnActual.Click += (_, _) => {
            MainViewer.SetActualSize();
            if (_compareOn) CompareViewer.SetActualSize();
        };
        BtnPrev.Click += (_, _) => Step(-1);
        BtnNext.Click += (_, _) => Step(1);

        MainViewer.OnDropFiles += HandleMainDrop;
        MainViewer.WheelStepped += dir => Step(dir);
        CompareViewer.WheelStepped += dir => Step(dir);
        CompareViewer.OnDropFiles += HandleCompareDrop;
        MainViewer.ScaleChanged += scale => {
            UpdateZoomLabel(scale, MainViewer.IsFitted);
            UpdateFitButtonState();
        };
        MainViewer.ArrowsChanged += (prev, next) =>
        {
            // 对比模式下箭头仍作用于左图（右侧用下拉框选图），不再整体隐藏
            BtnPrev.IsVisible = prev;
            BtnNext.IsVisible = next;
        };

        Strip.SelectionChanged += entry =>
        {
            int index = _images.FindIndex(e => ReferenceEquals(e, entry) || PathEquals(e.FullPath, entry.FullPath));
            if (index >= 0) SelectIndex(index);
        };
        ComparePicker.SelectionChanged += OnComparePicked;

        ResetHint();
        // 信息面板浮在整窗右上角，窗口较矮时会把右箭头盖住；布局变化后重新让位
        InfoPanel.LayoutUpdated += (_, _) => UpdateNextArrowMargin();
        MainViewer.SizeChanged += (_, _) => UpdateNextArrowMargin();

        MainViewer.ContextMenu = BuildViewerMenu(isMain: true);
        CompareViewer.ContextMenu = BuildViewerMenu(isMain: false);

        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
        Deactivated += (_, _) =>
        {
            _deleteHeld = false;
            MainViewer.ToggleLoupe(false);
        };
        Closed += (_, _) =>
        {
            StopSlideshow();
            _toastTimer.Stop();
            SaveWindowBounds();
            SaveSettings();
            // 缓存与剪贴板流活到窗口关闭才释放：缓存里是全尺寸位图；
            // 剪贴板可能是延迟渲染，提前释放会让粘贴读到已关闭的流。
            _thumbs.Dispose();
            _imageStore.Dispose();
            foreach (var stream in _clipboardStreams)
            {
                try { stream.Dispose(); } catch { }
            }
            _clipboardStreams.Clear();
        };
    }

    /// <summary>菜单在代码中构建：复用已有的操作方法，快捷键文案与 OnKeyDown 保持一处维护。</summary>
    private void BuildMenuBar()
    {
        static MenuItem Item(string header, Action click)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => click();
            return item;
        }

        // 单选菜单项：同一父菜单内自动互斥
        static MenuItem Radio(string header, bool isChecked, Action click)
        {
            var item = new MenuItem
            {
                Header = header,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = isChecked,
            };
            item.Click += (_, _) => click();
            return item;
        }

        // 文件
        var file = new MenuItem { Header = "文件(_F)" };
        file.Items.Add(Item("打开文件夹…　Ctrl+O", () => _ = OpenFolderAsync()));
        file.Items.Add(Item("打开图片…　Ctrl+Shift+O", () => _ = OpenFilesAsync()));

        // 最近文件夹（动态重建）
        var recentSub = new MenuItem { Header = "最近打开" };
        recentSub.Items.Add(Item("（加载中…）", () => { }));
        file.Items.Add(recentSub);
        UpdateRecentMenu(recentSub);

        file.Items.Add(new Separator());
        file.Items.Add(Item("退出", () => Close()));

        // 视图
        var view = new MenuItem { Header = "视图(_V)" };
        view.Items.Add(Item("显示/隐藏列表　L", ToggleList));
        view.Items.Add(Item("适合窗口　9", MainViewer.FitToWindow));
        view.Items.Add(Item("实际大小　0", MainViewer.SetActualSize));
        view.Items.Add(Item("放大　+", () => MainViewer.ZoomBy(1.25)));
        view.Items.Add(Item("缩小　-", () => MainViewer.ZoomBy(0.8)));
        view.Items.Add(Item("顺时针旋转　R / Ctrl+R", MainViewer.RotateClockwise));
        view.Items.Add(new Separator());
        view.Items.Add(Item("图片信息　I", ToggleInfo));
        view.Items.Add(Item("全屏　F11", ToggleFullscreen));
        view.Items.Add(new Separator());

        // 主题：对齐 Windows 照片的设置习惯，新增「跟随系统」
        var themeMenu = new MenuItem { Header = "主题" };
        _themeSystemItem = Radio("跟随系统", _settings.Theme == "System", () => SetTheme("System"));
        _themeDarkItem = Radio("深色", _settings.Theme == "Dark", () => SetTheme("Dark"));
        _themeLightItem = Radio("浅色", _settings.Theme == "Light", () => SetTheme("Light"));
        themeMenu.Items.Add(_themeSystemItem);
        themeMenu.Items.Add(_themeDarkItem);
        themeMenu.Items.Add(_themeLightItem);
        view.Items.Add(themeMenu);

        // 鼠标滚轮：Windows 照片同样提供「缩放 / 切换图片」二选一
        var wheelMenu = new MenuItem { Header = "鼠标滚轮" };
        _wheelZoomItem = Radio("缩放", _settings.WheelMode != "Navigate", () => SetWheelMode("Zoom"));
        _wheelNavItem = Radio("切换上一张/下一张", _settings.WheelMode == "Navigate", () => SetWheelMode("Navigate"));
        wheelMenu.Items.Add(_wheelZoomItem);
        wheelMenu.Items.Add(_wheelNavItem);
        view.Items.Add(wheelMenu);

        view.Items.Add(new Separator());
        view.Items.Add(Item("上一张　[", () => Step(-1)));
        view.Items.Add(Item("下一张　]", () => Step(1)));
        view.Items.Add(Item("开始幻灯片", ToggleSlideshow));

        TopMenu.Items.Add(file);
        TopMenu.Items.Add(view);
    }

    /// <summary>更新最近文件夹子菜单。传入指定 sub 或自动找。</summary>
    private void UpdateRecentMenu(MenuItem? targetSub = null)
    {
        MenuItem? sub = targetSub ?? FindRecentSub();
        if (sub is null) return;
        sub.Items.Clear();

        // 只显示本地且当前存在的目录：历史 UNC 路径不做 Directory.Exists（会触发 SMB 认证并卡 UI）
        var folders = _settings.RecentFolders
            .Where(f => IsLocalFolderPath(f) && Directory.Exists(f))
            .Take(AppSettings.MaxRecentFolders)
            .ToList();
        if (folders.Count == 0)
        {
            sub.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
            return;
        }
        foreach (var folder in folders)
        {
            var captured = folder;
            var item = new MenuItem { Header = captured };
            item.Click += (_, _) => LoadFolder(captured);
            sub.Items.Add(item);
        }
    }

    private MenuItem? FindRecentSub()
    {
        var fileMenu = TopMenu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header?.ToString()?.Contains("文件") == true);
        return fileMenu?.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header?.ToString()?.Contains("最近") == true);
    }

    // MARK: 打开与载入

    private async Task OpenFolderAsync()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false,
                Title = "选择文件夹",
            });
            if (folders.Count > 0) LoadFolder(folders[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            LogError("OpenFolderAsync failed: " + ex.Message);
            ShowToast("无法打开文件夹选择器");
        }
    }

    private async Task OpenFilesAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = true,
                Title = "选择图片",
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("图片文件")
                    {
                        Patterns = ImageCatalog.ImageExtensions.Select(e => "*." + e).ToArray(),
                    },
                },
            });
            if (files.Count > 0) LoadFromPaths(files.Select(f => f.Path.LocalPath).ToArray());
        }
        catch (Exception ex)
        {
            LogError("OpenFilesAsync failed: " + ex.Message);
            ShowToast("无法打开图片选择器");
        }
    }

    private void LoadFolder(string folder)
    {
        _settings.LastFolder = folder;
        SettingsStore.TouchRecentFolder(_settings, folder);
        SaveSettings();
        UpdateRecentMenu();
        LoadFromPaths(new[] { folder }, keepCurrent: true);
    }

    /// <summary>统一入口：文件/文件夹混合载入（拖放、菜单、启动参数共用）。</summary>
    private void LoadFromPaths(string[] paths, bool keepCurrent = false)
    {
        string? currentPath = keepCurrent && _current is not null ? _current.Path : null;
        var sort = _sort;
        int version = ++_loadVersion;
        _ = LoadFromPathsAsync(paths, currentPath, sort, version);
    }

    /// <summary>第二实例通过命名管道转发的打开请求：激活窗口并载入路径。</summary>
    public void OpenPathsFromExternal(string[] paths)
    {
        // 过滤开关样式参数（-x），避免把选项当路径去载入
        paths = paths.Where(p => !string.IsNullOrWhiteSpace(p) && !p.StartsWith('-')).ToArray();
        if (paths.Length == 0) return;
        try
        {
            Activate();
            LoadFromPaths(paths);
        }
        catch (Exception ex)
        {
            LogError("OpenPathsFromExternal failed: " + ex.Message);
        }
    }

    private async Task LoadFromPathsAsync(string[] paths, string? currentPath, PhotoSort sort, int version)
    {
        List<ImageEntry> collected;
        try
        {
            collected = await Task.Run(() => sort.Apply(ImageCatalog.CollectFromPaths(paths)));
        }
        catch (Exception ex)
        {
            LogError("LoadFromPathsAsync failed: " + ex.Message);
            if (version == _loadVersion) ShowToast("载入失败：" + ex.Message);
            return;
        }
        if (version != _loadVersion) return;
        // 在途请求可能用的是旧排序规则：完成时按当前规则重排，避免"列表顺序与排序按钮不一致"
        collected = _sort.Apply(collected);
        if (collected.Count == 0)
        {
            if (paths.Any(p => Directory.Exists(p)))
            {
                // 空文件夹必须清空界面，否则主图/文件名/序号还挂着上一个文件夹的内容，看起来像没响应
                _images = new List<ImageEntry>();
                Strip.SetItems(_images, null, scrollIntoView: false);
                ShowEmpty();
                ShowToast("这个文件夹里没有可显示的图片");
            }
            else
            {
                // 传入的是非图片路径（命令行/管道）：提示即可，不要清掉当前正在看的列表
                ShowToast("没有找到可显示的图片");
            }
            return;
        }
        PresentList(collected, currentPath);
    }

    private void PresentList(List<ImageEntry> collected, string? currentPath)
    {
        try
        {
            // 新一代列表：让所有在途的旧展示结果作废
            _presentVersion++;
            _images = collected;
            int startIndex = ImageCatalog.StartIndexFor(_images, currentPath);
            Strip.SetItems(_images, startIndex >= 0 ? _images[startIndex].FullPath : null, scrollIntoView: false);
            RebuildComparePicker();
            if (_compareOn && _comparePath is not null &&
                !_images.Any(i => PathEquals(i.FullPath, _comparePath)))
            {
                _comparePath = null;
                ComparePicker.SelectedIndex = -1;
                CompareViewer.ShowMessage("从上方下拉框选择对比图，或把缩略图拖到这里");
            }
            UpdateToolbarEnabled();
            SelectIndex(startIndex, scrollStrip: false);
        }
        catch (Exception ex)
        {
            LogError("PresentList failed: " + ex);
            ShowToast("列表显示失败：" + ex.Message);
        }
    }

    // MARK: 排序

    private void UpdateSortButton()
    {
        // 按钮固定显示"排序 ▾"保留下拉指示；当前排序放 ToolTip，放按钮文本里窄窗会先被裁
        ToolTip.SetTip(BtnSort, "当前排序：" + _sort.Title());
    }

    private void BuildSortFlyout()
    {
        SortFlyout.Items.Clear();
        foreach (var sort in Enum.GetValues<PhotoSort>())
        {
            var item = new MenuItem
            {
                Header = (sort == _sort ? "✓　" : "　　") + sort.Title(),
            };
            var captured = sort;
            item.Click += (_, _) => ApplySort(captured);
            SortFlyout.Items.Add(item);
        }
    }

    private void ApplySort(PhotoSort sort)
    {
        if (_sort == sort) return;
        _sort = sort;
        _settings.SortRule = sort.ToString();
        SaveSettings();
        UpdateSortButton();

        string? currentPath = _current?.Path;
        _images = sort.Apply(_images);
        int index = ImageCatalog.StartIndexFor(_images, currentPath);
        Strip.SetItems(_images, currentPath, scrollIntoView: false);
        RebuildComparePicker();
        SelectIndex(index, scrollStrip: false);
    }

    // MARK: 选择与展示

    private void SelectIndex(int index, bool scrollStrip = true)
    {
        if (_images.Count == 0)
        {
            ShowEmpty();
            return;
        }
        index = ImageNavigator.ClampIndex(index, _images.Count);

        _currentIndex = index;
        var entry = _images[index];
        NameLabel.Text = entry.Name;
        IndexLabel.Text = $"{index + 1} / {_images.Count}";
        Title = _appTitle;

        _mainLoading = true;
        if (_infoOn) InfoText.Text = "正在载入…";
        int version = ++_presentVersion;
        _ = LoadAndPresentAsync(entry, version);

        if (_compareOn && (_comparePath is null || PathEquals(_comparePath, entry.FullPath)))
        {
            int candidate = index + 1 < _images.Count ? index + 1 : index - 1;
            if (candidate >= 0 && candidate < _images.Count)
            {
                SetCompareImage(_images[candidate].FullPath, updatePicker: true);
            }
        }

        _thumbs.Prefetch(_images[(index + 1) % _images.Count].FullPath);
        _thumbs.Prefetch(_images[(index - 1 + _images.Count) % _images.Count].FullPath);

        Strip.SelectPath(entry.FullPath, scrollIntoView: scrollStrip);
        MainViewer.SetArrows(CanStep(-1), CanStep(1));
    }

    private async Task LoadAndPresentAsync(ImageEntry entry, int version)
    {
        try
        {
            var cached = _imageStore.Get(entry.FullPath);
            if (cached is not null)
            {
                if (version == _presentVersion && IsStillCurrent(entry)) PresentCurrent(cached);
                return;
            }

            NameLabel.Text = entry.Name;
            var loaded = await ImageStore.LoadAsync(entry.FullPath);
            if (version != _presentVersion)
            {
                // 迟到结果：仍放回缓存（否则解出来的大图无人释放也无人复用），不展示即可
                if (loaded is not null) _imageStore.Put(loaded);
                return;
            }

            if (loaded is null)
            {
                if (IsStillCurrent(entry))
                {
                    _current = null;
                    _mainLoading = false;
                    MainViewer.ShowMessage("这张图片无法解码：" + entry.Name);
                    if (_infoOn) RefreshInfo();
                    ShowToast("无法解码 " + entry.Name);
                }
                return;
            }
            _imageStore.Put(loaded);
            if (IsStillCurrent(entry))
            {
                PresentCurrent(loaded);
            }
        }
        catch (Exception ex)
        {
            // fire-and-forget 的异步方法必须自带兜底，否则异常会变成"界面没反应"
            LogError("LoadAndPresentAsync failed: " + ex);
            ShowToast("显示失败：" + entry.Name);
        }
    }

    private bool IsStillCurrent(ImageEntry entry) =>
        _currentIndex >= 0 && _currentIndex < _images.Count
        && PathEquals(_images[_currentIndex].FullPath, entry.FullPath);

    private void PresentCurrent(FullImage image)
    {
        _current = image;
        _mainLoading = false;
        MainViewer.Present(image);
        UpdateZoomLabel(MainViewer.Scale, MainViewer.IsFitted);
        if (_infoOn) RefreshInfo();
    }

    private void ShowEmpty()
    {
        // 展示代次递增：清空后迟到的载入/拖入预览结果不得把旧图重新显示出来
        _presentVersion++;
        _loadVersion++;
        _mainLoading = false;
        StopSlideshow();
        _current = null;
        _currentIndex = -1;
        // 清空对比状态：否则删完最后一张后，旧 EXIF 与对比图还留在面板上
        _comparePath = null;
        ComparePicker.SelectedItem = null;
        CompareViewer.ShowMessage("");
        if (_compareOn)
        {
            _compareOn = false;
            CompareArea.IsVisible = false;
            CompareDivider.IsVisible = false;
            ComparePicker.IsVisible = false;
            MainSplit.ColumnDefinitions = new ColumnDefinitions("1*,0,0");
            BtnCompare.Classes.Remove("toggleOn");
        }
        if (_infoOn) RefreshInfo();
        NameLabel.Text = "PhotoLens";
        IndexLabel.Text = "";
        ZoomLabel.Text = "";
        Title = _appTitle;
        MainViewer.ShowMessage("把图片或文件夹拖到这里\n或者按 Ctrl+O 打开");
        MainViewer.SetArrows(false, false);
        RebuildComparePicker();
        UpdateToolbarEnabled();
    }

    private bool CanStep(int direction)
    {
        if (_images.Count == 0) return false;
        return ImageNavigator.CanStep(_images.Count, _currentIndex, direction);
    }

    private void Step(int direction)
    {
        if (!CanStep(direction))
        {
            if (_slideshowOn && _images.Count > 0)
            {
                // 幻灯片模式：到末尾自动回绕（纯下标逻辑在 Core.ImageNavigator，已被单测覆盖）
                SelectIndex(ImageNavigator.WrapStep(_currentIndex, _images.Count, direction));
            }
            return;
        }
        SelectIndex(_currentIndex + direction);
    }

    // MARK: 幻灯片

    private void ToggleSlideshow()
    {
        // 先处理"停止"：图片只剩 <2 张时也必须能停掉正在运行的幻灯片
        if (_slideshowOn)
        {
            StopSlideshow();
            return;
        }
        if (_images.Count < 2)
        {
            ShowToast("至少需要两张图片才能幻灯片");
            return;
        }
        StartSlideshow();
    }

    private void StartSlideshow()
    {
        _slideshowOn = true;
        BtnSlideshow.Classes.Add("toggleOn");
        _slideshowTimer.Start();
        ShowToast("开始幻灯片（3 秒/张，按 Esc 停止）");
    }

    private void StopSlideshow()
    {
        _slideshowOn = false;
        BtnSlideshow.Classes.Remove("toggleOn");
        _slideshowTimer.Stop();
    }

    // MARK: 对比模式

    private void ToggleCompare()
    {
        if (!_compareOn)
        {
            if (_images.Count < 2)
            {
                ShowToast("至少需要两张图片才能对比");
                return;
            }
            _compareOn = true;
            CompareArea.IsVisible = true;
            CompareDivider.IsVisible = true;
            ComparePicker.IsVisible = true;
            MainSplit.ColumnDefinitions = new ColumnDefinitions("1*,Auto,1*");
            BtnCompare.Classes.Add("toggleOn");

            // 自动选下一张作为对比（同图也允许，用户可能想对比不同缩放级别）
            int candidate = _currentIndex + 1 < _images.Count ? _currentIndex + 1 : 0;
            SetCompareImage(_images[candidate].FullPath, updatePicker: true);
        }
        else
        {
            _compareOn = false;
            _comparePath = null;
            CompareViewer.ShowMessage("");
            CompareArea.IsVisible = false;
            CompareDivider.IsVisible = false;
            ComparePicker.IsVisible = false;
            MainSplit.ColumnDefinitions = new ColumnDefinitions("1*,0,0");
            BtnCompare.Classes.Remove("toggleOn");
        }
        MainViewer.SetArrows(CanStep(-1), CanStep(1));
    }

    private void OnComparePicked(object? sender, SelectionChangedEventArgs e)
    {
        if (!_compareOn || _rebuildingPicker) return;
        if (ComparePicker.SelectedItem is ImageEntry entry)
        {
            SetCompareImage(entry.FullPath, updatePicker: false);
        }
    }

    private void SetCompareImage(string path, bool updatePicker)
    {
        try
        {
            _compareVersion++;
            _comparePath = path;
            if (updatePicker)
            {
                int index = _images.FindIndex(i => PathEquals(i.FullPath, path));
                // 静音赋值：否则 SelectedIndex 会同步触发 OnComparePicked → 又一次 SetCompareImage
                // → 对同一路径发起第二次全量解码
                _rebuildingPicker = true;
                try { ComparePicker.SelectedIndex = index; }
                finally { _rebuildingPicker = false; }
            }
            _ = PresentCompareAsync(path);
        }
        catch (Exception ex)
        {
            ShowToast($"对比图设置失败：{ex.Message}");
        }
    }

    private async Task PresentCompareAsync(string path)
    {
        try
        {
            var cached = _imageStore.Get(path);
            if (cached is null)
            {
                cached = await ImageStore.LoadAsync(path);
                if (cached is null)
                {
                    if (IsCurrentCompare(path))
                    {
                        _comparePath = null;
                        ComparePicker.SelectedIndex = -1;
                        CompareViewer.ShowMessage("这张图片无法解码：" + Path.GetFileName(path));
                    }
                    return;
                }
                _imageStore.Put(cached);
            }
            if (!IsCurrentCompare(path)) return;
            CompareViewer.Present(cached);
        }
        catch (Exception ex)
        {
            ShowToast($"对比展示失败：{ex.Message}");
        }
    }

    private bool IsCurrentCompare(string path) => _compareOn && PathEquals(_comparePath, path);

    private void HandleCompareDrop(string[] paths)
    {
        if (!_compareOn || paths.Length == 0) return;
        _ = HandleCompareDropAsync(paths);
    }

    private async Task HandleCompareDropAsync(string[] paths)
    {
        try
        {
            int version = _compareVersion;
            // 目录展开可能很慢，放后台线程，避免拖入大文件夹时 UI 假死
            var files = await Task.Run(() => ImageCatalog.CollectFromPaths(paths));
            if (!_compareOn || version != _compareVersion) return;
            if (files.Count == 0)
            {
                ShowToast("没有找到可对比的图片");
                return;
            }
            SetCompareImage(files[0].FullPath, updatePicker: false);
            ShowToast("已放入对比栏");
        }
        catch (Exception ex)
        {
            ShowToast($"拖入对比视图失败：{ex.Message}");
        }
    }

    /// <summary>拖入主画布：列表里有的就选中，没有的只展示不改列表（对齐 Mac 原版行为）。</summary>
    private void HandleMainDrop(string[] paths)
    {
        if (paths.Length == 0) return;
        _ = HandleMainDropAsync(paths);
    }

    private async Task HandleMainDropAsync(string[] paths)
    {
        // 收集阶段就占据新的展示代次：两次拖入并发时，旧的大目录即使后完成也不能覆盖新拖入
        int version = ++_presentVersion;
        _loadVersion++;
        try
        {
            var files = await Task.Run(() => ImageCatalog.CollectFromPaths(paths));
            if (version != _presentVersion) return;
            if (files.Count == 0) { ShowToast("没有找到可显示的图片"); return; }

            string targetPath = files[0].FullPath;
            int idx = _images.FindIndex(i => PathEquals(i.FullPath, targetPath));
            if (idx >= 0) SelectIndex(idx);
            else await LoadAndDropInAsync(targetPath);
        }
        catch (Exception ex)
        {
            ShowToast($"拖入失败：{ex.Message}");
        }
    }

    private async Task LoadAndDropInAsync(string path)
    {
        // 拖入预览也算一次"当前展示"：展示与载入两套代次都作废在途列表载入
        int version = ++_presentVersion;
        _loadVersion++;
        _mainLoading = true;
        try
        {
            // 先查缓存：同一文件如果已经在对比栏等地方解码过，复用同一实例，
            // 避免重复解码并在 Put 覆盖时释放仍被另一视图持有的位图。
            var loaded = _imageStore.Get(path);
            if (loaded is null)
            {
                var decoded = await ImageStore.LoadAsync(path);
                if (version != _presentVersion)
                {
                    // 迟到结果不能直接丢弃：它没有进入缓存，也不会再有人释放
                    if (decoded is not null) _imageStore.Put(decoded);
                    return;
                }
                if (decoded is null)
                {
                    _mainLoading = false;
                    ShowToast("无法解码 " + Path.GetFileName(path));
                    return;
                }
                _imageStore.Put(decoded);
                loaded = decoded;
            }
            else if (version != _presentVersion)
            {
                return;
            }
            // 必须登记为当前图：删除/另存为/复制都按 _current 定位，
            // 否则拖入预览后这些操作会作用到列表里上一张图上（误删真实文件）。
            _current = loaded;
            _mainLoading = false;
            MainViewer.Present(loaded);
            NameLabel.Text = Path.GetFileName(path);
            IndexLabel.Text = "拖入预览";
            Title = _appTitle;
            if (_infoOn) RefreshInfo();
        }
        catch (Exception ex)
        {
            _mainLoading = false;
            ShowToast($"无法显示 {Path.GetFileName(path)}：{ex.Message}");
        }
    }

    private void RebuildComparePicker()
    {
        _rebuildingPicker = true;
        try
        {
            ComparePicker.ItemTemplate = new FuncDataTemplate<ImageEntry>(
                (entry, _) => new TextBlock
                {
                    Text = entry.Name,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                });
            ComparePicker.ItemsSource = _images;
            if (_comparePath is not null)
            {
                int index = _images.FindIndex(i => PathEquals(i.FullPath, _comparePath));
                ComparePicker.SelectedIndex = index;
                if (index < 0) ComparePicker.SelectedIndex = -1;
            }
            else
            {
                ComparePicker.SelectedIndex = -1;
            }
        }
        finally
        {
            _rebuildingPicker = false;
        }
    }

    // MARK: 信息面板

    private void ToggleInfo()
    {
        _infoOn = !_infoOn;
        InfoPanel.IsVisible = _infoOn;
        if (_infoOn) BtnInfo.Classes.Add("toggleOn"); else BtnInfo.Classes.Remove("toggleOn");
        if (_infoOn) RefreshInfo();
        UpdateNextArrowMargin();
    }

    /// <summary>信息面板可能压住右箭头。窄画布下不再把箭头横向挤到左箭头旁边，
    /// 而是把两枚箭头一起移到画布底部两角；宽画布仍保持垂直居中、右箭头左移避让。</summary>
    private void UpdateNextArrowMargin()
    {
        double arrowHeight = BtnNext.Bounds.Height > 0 ? BtnNext.Bounds.Height : 44;
        double viewerWidth = MainViewer.Bounds.Width;
        bool narrow = viewerWidth > 0 && viewerWidth < 420;

        if (narrow)
        {
            BtnPrev.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
            BtnNext.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
            BtnPrev.Margin = new Thickness(14, 0, 0, 16);
            BtnNext.Margin = new Thickness(0, 0, 14, 16);
            return;
        }

        BtnPrev.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        BtnNext.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        BtnPrev.Margin = new Thickness(14, 0, 0, 0);

        double arrowTop = (MainViewer.Bounds.Height - arrowHeight) / 2;
        // 面板与箭头都用整窗行的坐标比较：对比模式下画布变窄，面板可能已经不在箭头正上方
        bool covered = false;
        if (InfoPanel.IsVisible && InfoPanel.Bounds.Height > 0 && InfoPanel.Parent is Visual row
            && MainViewer.TranslatePoint(new Point(0, 0), row) is { } origin)
        {
            double arrowRight = origin.X + MainViewer.Bounds.Width - 14;
            bool vertical = origin.Y + arrowTop < InfoPanel.Bounds.Top + InfoPanel.Bounds.Height;
            bool horizontal = InfoPanel.Bounds.X < arrowRight;
            covered = vertical && horizontal;
        }
        // 至少给左箭头（14~58）留出空间：右箭头左缘不得小于 66。
        // 420~428px 这种"刚超过窄窗阈值"的画布也不能只按自身宽度减 52。
        double maxRight = Math.Max(14, Math.Min(viewerWidth - 44 - 8, viewerWidth - 110));
        double right = covered ? Math.Min(InfoPanel.Bounds.Width + 18 + 10, maxRight) : 14;
        // LayoutUpdated 会高频触发，值没变就不要改，避免反复重新布局
        if (Math.Abs(BtnNext.Margin.Right - right) < 0.5 && BtnNext.Margin.Bottom < 0.5) return;
        BtnNext.Margin = new Thickness(0, 0, right, 0);
    }

    private void RefreshInfo()
    {
        if (_current is null)
        {
            // 没有当前图时不要留一个只有内边距的空白圆角盒
            InfoText.Text = "未选择图片";
            return;
        }
        var image = _current;
        var lines = new List<string>();

        // 评分条目按两列排版：原来一行塞 5 项，窄面板里会被拆得断词
        var items = image.Quality.Items;
        if (items.Length == 0)
        {
            lines.Add("画质评分 不可用");
        }
        else
        {
            lines.Add($"画质评分 {image.Quality.Score:F1} / 10");
            for (int i = 0; i < items.Length; i += 2)
            {
                string left = $"{items[i].Name} {items[i].Score:F1}";
                string right = i + 1 < items.Length ? $"    {items[i + 1].Name} {items[i + 1].Score:F1}" : "";
                lines.Add("  " + left + right);
            }
        }
        lines.Add("");
        // 用解码时预缓存的 directories，避免重复磁盘读取
        lines.AddRange(ExifLines.Build(image.Path, image.DisplayWidth, image.DisplayHeight, image.ModifiedUtc, image.CachedDirectories));
        InfoText.Text = string.Join('\n', lines);
    }

    // MARK: 列表显隐

    private void ToggleList()
    {
        _showStrip = !_showStrip;
        ApplyListVisibility();
        _settings.ShowFilmstrip = _showStrip;
        SaveSettings();
    }

    private void ApplyListVisibility()
    {
        Strip.IsVisible = _showStrip;
        var grid = Strip.Parent as Grid;
        if (grid is null) return;
        var splitter = grid.Children.OfType<GridSplitter>().FirstOrDefault();
        if (splitter is not null) splitter.IsVisible = _showStrip;

        if (_showStrip)
        {
            grid.ColumnDefinitions = new ColumnDefinitions("232,Auto,1*,Auto");
            if (grid.ColumnDefinitions[0].Width.Value >= 120)
                grid.ColumnDefinitions[0].Width = new GridLength(_stripWidth);
            ApplyColumnConstraints();
            BtnList.Content = "隐藏列表";
        }
        else
        {
            // 记住用户拖好的宽度，重新显示时不要跳回默认值
            if (grid.ColumnDefinitions.Count > 0 && grid.ColumnDefinitions[0].ActualWidth >= 120)
                _stripWidth = grid.ColumnDefinitions[0].ActualWidth;
            grid.ColumnDefinitions = new ColumnDefinitions("0,0,1*,Auto");
            BtnList.Content = "显示列表";
        }
    }

    // MARK: 提示与底部栏

    private void ShowToast(string message)
    {
        // Toast 走独立浮层：底部快捷键提示保持常驻，不再被提示文案覆盖或挤位
        ToastLabel.Text = message;
        ToastHost.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ResetHint()
    {
        _toastTimer.Stop();
        ToastHost.IsVisible = false;
        HintLabel.Text = HintText;
    }

    private void UpdateZoomLabel(double scale, bool fitted)
    {
        ZoomLabel.Text = scale <= 0
            ? ""
            : (fitted ? $"适合窗口 {Math.Round(scale * 100)}%" : $"{Math.Round(scale * 100)}%");
    }

    /// <summary>适合窗口/实际大小按钮激活态：IsFitted 决定哪个高亮</summary>
    private void UpdateFitButtonState()
    {
        // 只有真正处在 100% 才点亮"实际大小"；滚动缩放到 37% 之类不应算激活
        bool isActual = !MainViewer.IsFitted && Math.Abs(MainViewer.Scale - 1.0) < 1e-3;
        bool isFit = MainViewer.IsFitted;
        if (isFit) BtnFit.Classes.Add("toggleOn"); else BtnFit.Classes.Remove("toggleOn");
        if (isActual) BtnActual.Classes.Add("toggleOn"); else BtnActual.Classes.Remove("toggleOn");
    }

    // MARK: 键盘

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: Step(-1); e.Handled = true; break;
            case Key.Right: Step(1); e.Handled = true; break;
            // Windows 惯例：Home / End 跳首尾，Delete 删除到回收站，F5 幻灯片
            case Key.Home: if (_images.Count > 0) { SelectIndex(0); e.Handled = true; } break;
            case Key.End: if (_images.Count > 0) { SelectIndex(_images.Count - 1); e.Handled = true; } break;
            case Key.Delete:
                // 忽略按住不放的按键自动重复：否则会长按 Delete 连续删掉整组文件
                if (_deleteHeld) { e.Handled = true; break; }
                _deleteHeld = true;
                _ = DeleteCurrentFileAsync();
                e.Handled = true;
                break;
            case Key.F5: ToggleSlideshow(); e.Handled = true; break;
            case Key.Space:
                if (MainViewer.Current is not null)
                {
                    if (MainViewer.IsFitted) MainViewer.SetActualSize(); else MainViewer.FitToWindow();
                }
                e.Handled = true; break;
            case Key.F: MainViewer.FitToWindow(); e.Handled = true; break;
            case Key.F11: ToggleFullscreen(); e.Handled = true; break;
            case Key.O when e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                _ = OpenFilesAsync(); e.Handled = true; break;
            case Key.O when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                _ = OpenFolderAsync(); e.Handled = true; break;
            case Key.I: ToggleInfo(); e.Handled = true; break;
            case Key.L: ToggleList(); e.Handled = true; break;
            case Key.R when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                // Windows 照片用 Ctrl+R 旋转；保留单键 R 兼容原快捷键
                MainViewer.RotateClockwise(); e.Handled = true; break;
            case Key.R: MainViewer.RotateClockwise(); e.Handled = true; break;
            case Key.D9: MainViewer.FitToWindow(); e.Handled = true; break;
            case Key.D0 or Key.D1: MainViewer.SetActualSize(); e.Handled = true; break;
            case Key.OemCloseBrackets or Key.PageDown: Step(1); e.Handled = true; break;
            case Key.OemOpenBrackets or Key.PageUp: Step(-1); e.Handled = true; break;
            case Key.OemPlus or Key.Add: MainViewer.ZoomBy(1.25); e.Handled = true; break;
            case Key.OemMinus or Key.Subtract: MainViewer.ZoomBy(0.8); e.Handled = true; break;
            case Key.Z when e.KeyModifiers == KeyModifiers.None:
                MainViewer.ToggleLoupe(true); e.Handled = true; break;
            case Key.Escape:
                if (_slideshowOn) { StopSlideshow(); e.Handled = true; break; }
                if (WindowState == WindowState.FullScreen)
                {
                    WindowState = WindowState.Normal;
                    e.Handled = true;
                    break;
                }
                if (_compareOn) { ToggleCompare(); e.Handled = true; }
                break;
        }
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            _deleteHeld = false;
            return;
        }
        // 松开 Z 就关闭放大镜，不再要求"此时修饰键仍为空"（否则按住 Z 时按了 Ctrl/Shift 会关不掉）
        if (e.Key == Key.Z)
        {
            MainViewer.ToggleLoupe(false);
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }

    // MARK: 右键菜单

    private ContextMenu BuildViewerMenu(bool isMain)
    {
        var menu = new ContextMenu();
        var items = new List<MenuItem>();

        var copyBitmap = new MenuItem { Header = "复制图像" };
        copyBitmap.Click += async (_, _) => await CopyCurrentBitmapAsync(isMain);
        items.Add(copyBitmap);

        var copyFile = new MenuItem { Header = "复制文件" };
        copyFile.Click += async (_, _) => await CopyCurrentFile(isMain);
        items.Add(copyFile);

        var copyPath = new MenuItem { Header = "复制文件路径" };
        copyPath.Click += async (_, _) =>
        {
            if (isMain && _mainLoading) { ShowToast("图片仍在加载，请稍候"); return; }
            await CopyTextAsync(PathOf(isMain) ?? "");
        };
        items.Add(copyPath);

        var reveal = new MenuItem { Header = "打开文件所在的位置" };
        reveal.Click += (_, _) => RevealInExplorer(isMain);
        items.Add(reveal);

        // Windows 资源管理器右键惯例：打开方式 / 属性
        var openWith = new MenuItem { Header = "打开方式…" };
        openWith.Click += (_, _) => LaunchShellVerb(isMain, "openas");
        items.Add(openWith);

        var properties = new MenuItem { Header = "属性" };
        properties.Click += (_, _) => LaunchShellVerb(isMain, "properties");
        items.Add(properties);

        var saveJpeg = new MenuItem { Header = "另存为 JPEG…" };
        saveJpeg.Click += async (_, _) => await SaveCurrentAsAsync(isMain, jpeg: true);
        items.Add(saveJpeg);

        var savePng = new MenuItem { Header = "另存为 PNG…" };
        savePng.Click += async (_, _) => await SaveCurrentAsAsync(isMain, jpeg: false);
        items.Add(savePng);

        if (isMain)
        {
            // 删除只在主菜单出现，对比栏不需要
            var deleteItem = new MenuItem { Header = "移到回收站" };
            deleteItem.Click += async (_, _) => await DeleteCurrentFileAsync();
            items.Add(deleteItem);
        }

        foreach (var item in items)
        {
            menu.Items.Add(item);
        }
        menu.Opening += (_, _) =>
        {
            bool hasImage = PathOf(isMain) is not null;
            foreach (var item in items) item.IsEnabled = hasImage;
        };
        return menu;
    }

    private string? PathOf(bool isMain) => (isMain ? MainViewer.Current : CompareViewer.Current)?.Path;

    private async Task CopyTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            await clipboard.SetTextAsync(text);
            ShowToast("已复制文件路径");
        }
        catch
        {
            // 剪贴板被其他进程独占时 SetTextAsync 会抛 COMException，不能让它冒泡
            ShowToast("剪贴板被占用，复制失败");
        }
    }

    private async Task CopyCurrentFile(bool isMain)
    {
        if (isMain && _mainLoading) { ShowToast("图片仍在加载，请稍候"); return; }
        var path = PathOf(isMain);
        if (path is null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            var data = new DataObject();
            data.Set(DataFormats.FileNames, new[] { path });
            await clipboard.SetDataObjectAsync(data);
            ShowToast("已复制文件");
        }
        catch
        {
            ShowToast("复制文件失败");
        }
    }

    private async Task CopyCurrentBitmapAsync(bool isMain)
    {
        if (isMain && _mainLoading) { ShowToast("图片仍在加载，请稍候"); return; }
        var viewer = isMain ? MainViewer : CompareViewer;
        var image = viewer.Current;
        if (image is null) return;
        MemoryStream? ms = null;
        try
        {
            ms = new MemoryStream();
            // 复制图像必须与屏幕所见一致：EXIF 方向 2–8 或按过 R 时先把变换烘进像素，
            // 否则粘到别处是躺倒的（另存为已同样处理）。
            if (image.Orientation is >= 2 and <= 8 || viewer.RotationTurns != 0)
            {
                var (matrix, w, h) = viewer.ExportTransform();
                using var flattened = Flatten(image, matrix, w, h);
                using var skImage = SkiaSharp.SKImage.FromBitmap(flattened);
                using var encoded = skImage.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using (encoded) { encoded.SaveTo(ms); }
            }
            else
            {
                image.Bitmap.Save(ms);
            }
            ms.Position = 0;
            var data = new DataObject();
            data.Set("PNG", ms);
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                ms.Dispose();
                return;
            }
            await clipboard.SetDataObjectAsync(data);
            // 不立即释放上一份：剪贴板可能是延迟渲染，消费者要读到流关闭/进程退出
            _clipboardStreams.Add(ms);
            // 只保留最近两份，防止反复复制大图把内存无限堆高
            while (_clipboardStreams.Count > 2)
            {
                var stale = _clipboardStreams[0];
                _clipboardStreams.RemoveAt(0);
                try { stale.Dispose(); } catch { }
            }
            ShowToast("已复制图像");
        }
        catch
        {
            ms?.Dispose();
            ShowToast("复制图像失败（剪贴板不支持）");
        }
    }

    private void RevealInExplorer(bool isMain)
    {
        var path = PathOf(isMain);
        if (path is null) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path) ?? "/") { UseShellExecute = true });
            }
        }
        catch
        {
            ShowToast("无法打开文件所在位置");
        }
    }

    /// <summary>调用 Windows Shell 动词（openas / properties），与资源管理器右键菜单一致。</summary>
    private void LaunchShellVerb(bool isMain, string verb)
    {
        if (isMain && _mainLoading) { ShowToast("图片仍在加载，请稍候"); return; }
        var path = PathOf(isMain);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = verb });
        }
        catch (Exception ex)
        {
            LogError($"shell verb {verb} failed: {ex.Message}");
            ShowToast("操作失败：" + ex.Message);
        }
    }

    private async Task SaveCurrentAsAsync(bool isMain, bool jpeg)
    {
        if (isMain && _mainLoading) { ShowToast("图片仍在加载，请稍候"); return; }
        var viewer = isMain ? MainViewer : CompareViewer;
        var image = viewer.Current;
        if (image is null) return;

        var (matrix, targetWidth, targetHeight) = viewer.ExportTransform();
        // EXIF 方向 2–8、或用户按过 R：显示期只是矩阵变换，直接编码原像素会让产物在所有
        // 软件里都是歪的，并丢掉全部 EXIF。这里把变换烘进像素再编码。
        bool needsFlatten = image.Orientation is >= 2 and <= 8 || viewer.RotationTurns != 0;
        string suffix = needsFlatten ? "-校正" : "";

        // 先编码到内存，再弹保存对话框：await 期间用户可能切图/开幻灯片，
        // 旧 FullImage 失去保护后可能被缓存淘汰并 Dispose，不能等对话框回来再读 Source。
        MemoryStream? encodedStream = null;
        try
        {
            using var flattened = Flatten(image, matrix, targetWidth, targetHeight);
            using var skImage = SkiaSharp.SKImage.FromBitmap(flattened);
            using var encoded = skImage.Encode(
                jpeg ? SkiaSharp.SKEncodedImageFormat.Jpeg : SkiaSharp.SKEncodedImageFormat.Png,
                92);
            if (encoded is null) throw new InvalidOperationException("图像编码失败");
            encodedStream = new MemoryStream();
            encoded.SaveTo(encodedStream);
            encodedStream.Position = 0;
        }
        catch (Exception ex)
        {
            encodedStream?.Dispose();
            LogError("SaveCurrentAsAsync encode failed: " + ex.Message);
            ShowToast("保存失败：图像编码出错");
            return;
        }

        IStorageFile? file;
        try
        {
            file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "另存为 " + (jpeg ? "JPEG" : "PNG"),
                // 加后缀：避免用户顺手覆盖原图，把降级产物（无 EXIF）留在原位
                SuggestedFileName = Path.GetFileNameWithoutExtension(image.Path) + suffix + (jpeg ? ".jpg" : ".png"),
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(jpeg ? "JPEG 图像" : "PNG 图像")
                    {
                        Patterns = new[] { jpeg ? "*.jpg" : "*.png" },
                    },
                },
            });
        }
        catch (Exception ex)
        {
            encodedStream.Dispose();
            LogError("SaveCurrentAsAsync picker failed: " + ex.Message);
            ShowToast("无法打开保存对话框");
            return;
        }
        if (file is null)
        {
            encodedStream.Dispose();
            return;
        }
        // 目标就是原图时拒绝写入：无变换的另存为默认文件名与原图同名，不能降质覆盖原图
        if (string.Equals(file.Path.LocalPath, image.Path, StringComparison.OrdinalIgnoreCase))
        {
            encodedStream.Dispose();
            ShowToast("不能覆盖原图，请另选文件名");
            return;
        }
        try
        {
            // 先写同目录临时文件再原子替换：磁盘满/中断不会把已存在的目标文件毁成空/半截
            var destPath = file.Path.LocalPath;
            var tmpPath = string.IsNullOrEmpty(destPath) ? "" : destPath + ".tmp";
            if (!string.IsNullOrEmpty(destPath) && Path.IsPathRooted(destPath))
            {
                try
                {
                    await using (var tmp = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        encodedStream.Position = 0;
                        await encodedStream.CopyToAsync(tmp);
                    }
                    File.Move(tmpPath, destPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }
            else
            {
                await using var stream = await file.OpenWriteAsync();
                // OpenWriteAsync 不保证截断：保存到更大的同名文件时旧尾部会残留、产物损坏
                stream.SetLength(0);
                encodedStream.Position = 0;
                await encodedStream.CopyToAsync(stream);
            }
            ShowToast("已保存 " + file.Name);
        }
        catch (Exception ex)
        {
            LogError("SaveCurrentAsAsync failed: " + ex.Message);
            ShowToast("保存失败：" + file.Name);
        }
        finally
        {
            encodedStream.Dispose();
        }
    }

    /// <summary>把来源位图按显示变换（EXIF 方向 × 用户旋转）绘制到新位图，尺寸取摆正后的显示尺寸。</summary>
    private static SkiaSharp.SKBitmap Flatten(FullImage image, Affine matrix, int width, int height)
    {
        var info = new SkiaSharp.SKImageInfo(
            Math.Max(1, width), Math.Max(1, height),
            SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        var target = new SkiaSharp.SKBitmap(info);
        using var canvas = new SkiaSharp.SKCanvas(target);
        canvas.Clear(SkiaSharp.SKColors.Transparent);
        // Affine(A,B,C,D,E,F) 与 SKMatrix 的字段一一对应：
        // x' = ScaleX·x + SkewX·y + TransX，y' = SkewY·x + ScaleY·y + TransY
        var skMatrix = new SkiaSharp.SKMatrix
        {
            ScaleX = (float)matrix.A,
            SkewX = (float)matrix.C,
            TransX = (float)matrix.E,
            SkewY = (float)matrix.B,
            ScaleY = (float)matrix.D,
            TransY = (float)matrix.F,
            Persp2 = 1,
        };
        canvas.SetMatrix(skMatrix);
        using var paint = new SkiaSharp.SKPaint { FilterQuality = SkiaSharp.SKFilterQuality.High };
        canvas.DrawBitmap(image.Source, 0, 0, paint);
        return target;
    }

    /// <summary>删除当前图片到回收站，并从列表同步移除。</summary>
    private async Task DeleteCurrentFileAsync()
    {
        if (_deleting) return; // 连击两次会让第二次报"删除失败"，并重复选择
        if (_current is null || string.IsNullOrEmpty(_current.Path)) return;

        var path = _current.Path;
        // 按路径定位列表行：当前画面可能是拖入的预览图，_currentIndex 并不指向它
        int listIndex = _images.FindIndex(i => PathEquals(i.FullPath, path));
        // 切图时 _currentIndex 先变、_current 要等解码完成才换；二者不一致说明新图尚未就绪。
        // 此时删除会作用于上一张旧图，必须挡住。列表外的拖入预览（listIndex<0）不受影响。
        if (listIndex >= 0 && _currentIndex >= 0 && _currentIndex < _images.Count
            && !PathEquals(_images[_currentIndex].FullPath, path))
        {
            ShowToast("图片仍在加载，请加载完成后再删除");
            return;
        }
        // 目标必须仍是普通文件且不是重解析点：期间被替换为目录时，SHFileOperation 会整棵删除
        if (!NativeMethods.IsPlainFile(path))
        {
            ShowToast("目标已不是普通文件，已取消删除");
            return;
        }

        bool canRecycle = NativeMethods.CanRecycle(path);

        _deleting = true;
        try
        {
            // 回收站不可用（非 NTFS 本地卷 / UNC / U 盘未启用回收站）时先应用内确认，默认取消
            if (!canRecycle && !await ConfirmPermanentDeleteAsync(path)) return;

            // 确认框期间目标可能被替换为目录/联接点：真正删除前必须复检（TOCTOU）
            if (!NativeMethods.IsPlainFile(path))
            {
                ShowToast("目标已不是普通文件，已取消删除");
                return;
            }

            // 在 UI 线程同步删除：Shell 的"Nuke 警告"对话框需要消息泵，
            // 丢到线程池线程上会弹不出来，那就等于又退化为静默永久删除。
            IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            (int code, bool wasAborted) = NativeMethods.DeleteToRecycleBin(path, hwnd, allowNukeWarning: canRecycle);
            if (wasAborted) return;
            if (code != 0)
                throw new InvalidOperationException("SHFileOperation failed: " + code);

            // 顺序很关键：先把画面从位图上摘掉，再摘缓存并释放。
            // 反过来会在一帧渲染里用到已释放的位图（同图对比时两个视图共享同一实例，必崩）。
            DetachImage(path);
            _imageStore.Remove(path)?.Dispose();

            // 按路径在当前列表里重新定位（不再依赖确认框前的旧下标：期间可能被排序/重建）
            int currentIndex = _images.FindIndex(i => PathEquals(i.FullPath, path));
            if (currentIndex >= 0)
            {
                _images.RemoveAt(currentIndex);
                if (_comparePath is not null && PathEquals(_comparePath, path)) _comparePath = null;
                Strip.SetItems(_images, null, scrollIntoView: false);
                RebuildComparePicker();
                if (_images.Count > 0) SelectIndex(Math.Min(currentIndex, _images.Count - 1));
                else ShowEmpty();
            }
            else
            {
                // 拖入预览图，或列表在确认框期间已被切换成不含该文件的列表：只删文件，不动列表
                if (_comparePath is not null && PathEquals(_comparePath, path))
                {
                    _comparePath = null;
                    RebuildComparePicker();
                }
                if (_images.Count > 0 && _currentIndex >= 0 && _currentIndex < _images.Count)
                    SelectIndex(_currentIndex);
                else
                    ShowEmpty();
            }
            if (_images.Count < 2) StopSlideshow();
            UpdateToolbarEnabled();
            // 回收站可用时是"移到回收站"，不可用时是用户确认过的永久删除，文案不能混
            ShowToast((canRecycle ? "已移到回收站：" : "已永久删除：") + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            LogError("DeleteCurrentFileAsync failed: " + ex.Message);
            ShowToast("删除失败：" + ex.Message);
        }
        finally
        {
            _deleting = false;
        }
    }

    /// <summary>目标位置不支持回收站时，删除前必须由用户明确确认（默认取消）。</summary>
    private async Task<bool> ConfirmPermanentDeleteAsync(string path)
    {
        bool confirmed = false;
        var dialog = new Window
        {
            Title = "无法放入回收站",
            Width = 420,
            // 高度随内容自适应：完整路径会折行，固定高度会把末尾裁掉
            SizeToContent = SizeToContent.Height,
            MinHeight = 150,
            MaxHeight = 360,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            // 自建对话框也跟随应用主题，避免与主窗体出现底色色差
            Background = Background,
        };
        var message = new TextBlock
        {
            Text = $"回收站不可用，删除后将无法找回：\n{path}\n\n是否继续？",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(18, 18, 18, 8),
        };
        var confirm = new Button { Content = "永久删除", Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", IsDefault = true };
        confirm.Click += (_, _) => { confirmed = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(18, 0, 18, 16),
        };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        var root = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(message);
        dialog.Content = root;
        await dialog.ShowDialog(this);
        return confirmed;
    }

    /// <summary>把指定路径从两个画布上撤下来（只清 Source，不释放位图）。</summary>
    private void DetachImage(string path)
    {
        if (MainViewer.Current is { } main && PathEquals(main.Path, path))
            MainViewer.ShowMessage("已移到回收站");
        if (CompareViewer.Current is { } compare && PathEquals(compare.Path, path))
            CompareViewer.ShowMessage("对比图已移除");
        if (_current is not null && PathEquals(_current.Path, path)) _current = null;
    }

    /// <summary>Windows 路径比较统一忽略大小写，避免不同来源的大小写差异导致选中/删除错位。</summary>
    private static bool PathEquals(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>WindowIcon 从 app.png 文件读取，与 exe 的 ApplicationIcon (app.ico) 同源。
    /// 改图标只需换 app.ico + app.png 两个文件，两边自动同步。</summary>
    private static Bitmap? GenerateAppIcon()
    {
        // 单文件发布时 Assembly.Location 为空，必须用 AppContext.BaseDirectory
        try
        {
            var pngPath = Path.Combine(AppContext.BaseDirectory, "app.png");
            if (!File.Exists(pngPath)) return null;
            using var stream = File.OpenRead(pngPath);
            return new Bitmap(stream);
        }
        catch
        {
            // 图标缺失不应阻止启动（历史上有过因此白屏的情况）
            return null;
        }
    }

    /// <summary>Windows Shell API：SHFileOperation 删除到回收站。零 NuGet 依赖。</summary>
    internal static class NativeMethods
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct SHFILEOPSTRUCTW
        {
            public IntPtr hwnd;
            public int wFunc;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)]
            public string pFrom;
            public IntPtr pTo;
            public int fFlags;
            public int fAnyOps;
            public IntPtr hNameMappings;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)]
            public string lpszProgressTitle;
        }

        private const int FO_DELETE = 3;
        private const int FOF_ALLOWUNDO = 0x40;
        private const int FOF_NOCONFIRMATION = 0x10;   // 跳过确认框（我们自己做）
        private const int FOF_SILENT = 0x0004;
        // 回收站不可用而必须永久删除时，仍让 Shell 弹一次警告（部分覆盖 FOF_NOCONFIRMATION）
        private const int FOF_WANTNUKEWARNING = 0x4000;

        [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCTW FileOp);

        /// <summary>目标位置能否真正进回收站：只有本地 NTFS 卷可以；UNC 与 FAT/exFAT 会变成永久删除。</summary>
        public static bool CanRecycle(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root)) return false;
                var drive = new DriveInfo(root);
                if (!drive.IsReady) return false;
                if (drive.DriveType == DriveType.Removable)
                {
                    // 可移动卷（U 盘/读卡器）不一定启用回收站：只有卷根真的存在 $Recycle.Bin
                    // 才认为能回收，否则 FOF_ALLOWUNDO 会退化为永久删除。
                    return Directory.Exists(Path.Combine(root, "$Recycle.Bin"));
                }
                if (drive.DriveType != DriveType.Fixed) return false;
                return string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>目标是否仍是普通文件（非目录、非重解析点）。删除前必须确认，
        /// 否则期间被替换为目录时 SHFileOperation 会递归删除整棵目录。</summary>
        public static bool IsPlainFile(string path)
        {
            try
            {
                var attrs = File.GetAttributes(path);
                return (attrs & FileAttributes.Directory) == 0
                    && (attrs & FileAttributes.ReparsePoint) == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>删除到回收站。
        /// allowNukeWarning=true 时，若文件无法回收而将被永久删除，Shell 会弹一次警告
        /// （部分覆盖 FOF_NOCONFIRMATION）；已在应用内确认过永久删除的调用方可传 false 避免二次打扰。</summary>
        /// <returns>Code：0=成功，其他=Shell 错误码；Aborted：操作被中止（用户取消或系统拒绝）。</returns>
        public static (int Code, bool Aborted) DeleteToRecycleBin(string path, IntPtr owner, bool allowNukeWarning)
        {
            var op = new SHFILEOPSTRUCTW
            {
                // 绑定主窗口：Shell 的"无法回收将永久删除"警告框不会被主窗遮住
                hwnd = owner,
                wFunc = FO_DELETE,
                pFrom = path + "\0\0", // 双 null 结尾
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
                         | (allowNukeWarning ? FOF_WANTNUKEWARNING : 0),
            };
            int code = SHFileOperation(ref op);
            return (code, op.fAnyOps != 0);
        }
    }

    // MARK: 设置

    private void SaveSettings()
    {
        try
        {
            SaveWindowBounds();
            SettingsStore.Save(_settings, SnapshotSettingsPath);
        }
        catch
        {
            // 持久化失败不影响使用
        }
    }

    // MARK: 日志

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PhotoLensWin", "error.log");

    private static void LogError(string message)
    {
        try
        {
            var dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {Sanitize(message)}{Environment.NewLine}");
        }
        catch { /* 日志写不了就算了 */ }
    }

    /// <summary>剥离控制字符（防止日志行被注入/伪造）并截断超长内容。</summary>
    private static string Sanitize(string message)
    {
        const int maxLength = 4000;
        if (message.Length > maxLength) message = message[..maxLength] + "…";
        var sb = new System.Text.StringBuilder(message.Length);
        // 全部控制字符（含换行/制表）替换为空格：日志保持单行，防止伪造多行记录
        foreach (char c in message)
        {
            sb.Append(char.IsControl(c) ? ' ' : c);
        }
        return sb.ToString();
    }
}
