using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Windows.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using Agate.Models;
using Agate.Services;

namespace Agate;

public partial class MainPage : ContentPage
{
    private readonly GitService _git = new();

    /// <summary>当前浏览根：可能是 App 沙盒里的 Git 仓库，也可能是手机存储。</summary>
    private string _root = string.Empty;
    private bool _isGitRepo;

    /// <summary>点了「打开手机存储」但用户还没去设置页授权，返回时要自动接上。</summary>
    private bool _pendingPhoneStorage;

    private string _relativePath = string.Empty; // 永远是 '/' 分隔，根目录为空串

    // 应用内剪贴板：跨目录粘贴，不碰系统剪贴板
    private readonly List<string> _clipboard = new();
    private bool _clipboardIsCut;

    // 抽屉里批量勾选时抑制"勾选即 stage"的副作用
    private bool _suppressStage;

    private IDispatcherTimer? _pressTimer;
    private bool _suppressNextTap;
    private int _animateBudget;   // 每次目录加载最多播几条入场动画；低性能机为 0

    /// <summary>是否显示以 . 开头的隐藏文件。</summary>
    private bool _showHidden;

    public RangeObservableCollection<FileItem> Items { get; } = new();
    public RangeObservableCollection<FileItem> Changes { get; } = new();

    public ICommand RefreshCommand { get; }

    public MainPage()
    {
        InitializeComponent();
        RefreshCommand = new Command(async () => await LoadAsync());
        BindingContext = this;

        // 凭据与推送策略是全局的，在这里接一次即可；GitService 本身保持不依赖 MAUI。
        GitService.CredentialResolver = CredentialStore.ResolveAsync;
        AppSettings.ApplyPushPolicy();
        _ = CredentialStore.MigrateLegacyAsync();
        ApplyPerformanceMode();
    }

    /// <summary>按性能档位开关 FAB 阴影；低性能机下不合成阴影。</summary>
    private void ApplyPerformanceMode()
    {
        NewFab.Shadow = PerformanceService.IsLowPower
            ? null
            : new Shadow
            {
                Brush = new SolidColorBrush(Colors.Black),
                Offset = new Point(0, 8),
                Radius = 20,
                Opacity = 0.4f
            };
    }

    // ------------------------------------------------------------- 绑定属性

    private string _currentPath = "/";
    public string CurrentPath
    {
        get => _currentPath;
        private set => SetField(ref _currentPath, value);
    }

    private string _branchName = "—";
    public string BranchName
    {
        get => _branchName;
        private set => SetField(ref _branchName, value);
    }

    /// <summary>服务器运行状态文本（含局域网 IP），显示在顶栏。</summary>
    public string ServerStatus => LocalServerService.Shared.IsRunning
        ? $"服务运行中 · {LocalServerService.Shared.Url}"
        : string.Empty;

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (_isLoading == value) return;
            _isLoading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotLoading));
        }
    }

    public bool IsNotLoading => !_isLoading;

    private bool _isSelectionMode;
    public bool IsSelectionMode
    {
        get => _isSelectionMode;
        private set
        {
            if (_isSelectionMode == value) return;
            _isSelectionMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsBrowseMode));
            OnPropertyChanged(nameof(FabMargin));
            NotifySelectionChanged();
        }
    }

    public bool IsBrowseMode => !_isSelectionMode;

    /// <summary>当前根是不是 Git 仓库。非仓库时 Git 抽屉、徽章、提交入口全部停用。</summary>
    public bool IsGitRepo
    {
        get => _isGitRepo;
        private set
        {
            if (_isGitRepo == value) return;
            _isGitRepo = value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否显示隐藏文件（. 开头）。</summary>
    public bool ShowHidden
    {
        get => _showHidden;
        private set
        {
            if (_showHidden == value) return;
            _showHidden = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HiddenToggleLabel));
        }
    }

    public string HiddenToggleLabel => _showHidden ? "隐藏文件：开" : "隐藏文件：关";

    /// <summary>顶栏根目录显示名。</summary>
    public string RootLabel => _root == StorageAccess.ExternalRoot
        ? "手机存储"
        : string.IsNullOrEmpty(_root) ? "/" : Path.GetFileName(_root.TrimEnd('/'));

    /// <summary>FAB 会压住底部粘贴条，剪贴板有内容时整体上移让位（而不是隐藏，否则提交入口就没了）。</summary>
    public Thickness FabMargin => _clipboard.Count == 0
        ? new Thickness(0, 0, 18, 18)
        : new Thickness(0, 0, 18, 96);

    public string SelectionSummary
    {
        get
        {
            var count = Items.Count(i => i.IsSelected);
            return count == 0 ? "选择项目" : $"已选 {count} 项";
        }
    }

    /// <summary>只选中一个条目时返回它，用于多选栏里的单条目操作。</summary>
    private FileItem? SingleSelection
    {
        get
        {
            FileItem? only = null;
            foreach (var item in Items)
            {
                if (!item.IsSelected) continue;
                if (only is not null) return null;
                only = item;
            }
            return only;
        }
    }

    public bool CanOpenWith => SingleSelection is { IsDirectory: false };

    public bool CanCreateSubfolder => SingleSelection is { IsDirectory: true };

    public bool CanInitRepo => SingleSelection is { IsDirectory: true } dir
                               && dir.Name != ".git"
                               && !GitService.IsRepository(dir.FullPath);

    /// <summary>选中集合变了，依赖它的四个绑定一起刷新。</summary>
    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(CanOpenWith));
        OnPropertyChanged(nameof(CanCreateSubfolder));
        OnPropertyChanged(nameof(CanInitRepo));
    }

    private int _changeCount;
    public int ChangeCount
    {
        get => _changeCount;
        private set
        {
            if (_changeCount == value) return;
            _changeCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasChanges));
        }
    }

    public bool HasChanges => _changeCount > 0;

    private string _changeSummary = "0 个文件待提交";
    public string ChangeSummary
    {
        get => _changeSummary;
        private set => SetField(ref _changeSummary, value);
    }

    public bool ClipboardVisible => _clipboard.Count > 0;

    public string ClipboardSummary =>
        _clipboard.Count == 0
            ? string.Empty
            : $"剪贴板：{_clipboard.Count} 项（{(_clipboardIsCut ? "移动" : "复制")}）";

    // ---------------------------------------------------------------- 生命周期

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        ApplyPerformanceMode();   // 从设置页改完档位返回时立即生效

        // 从系统「所有文件访问权限」设置页返回时：拿到权限就自动切过去，
        // 不用用户再点一次按钮。
        if (_pendingPhoneStorage)
        {
            if (StorageAccess.HasAllFilesAccess())
            {
                _pendingPhoneStorage = false;
                if (await EnsureExternalStorageReadyAsync())
                {
                    SwitchRoot(StorageAccess.ExternalRoot);
                    return;
                }
            }

            _pendingPhoneStorage = false;
        }

        if (_root.Length > 0)
        {
            // 从子页面返回：若仍停留在多选态，退出并刷新，让批量重命名/分割合并的改动立刻反映。
            if (IsSelectionMode)
            {
                ExitSelection();
                await LoadAsync();
            }
            return;
        }

        IsLoading = true;
        try
        {
            // 先探原生库：Android 上缺 .so 或版本不匹配时，这里给出明确原因而不是后面莫名崩溃。
            if (!GitService.IsNativeLibraryAvailable())
            {
                await this.SafeAlertAsync("Git 原生库不可用",
                    $"{GitService.ProbeNativeLibrary()}\n\n本项目需要 {GitService.ExpectedNativeLibrary}，" +
                    "放在 Platforms/Android/libs/<abi>/ 或随平台包提供（详见 README）。", "好");
            }

            await TlsBootstrap.EnsureCaBundleAsync();

            // 启动路径：优先上次退出路径，其次全盘存储（有权限时），最后才回退演示仓库。
            var last = Preferences.Default.Get("last_path", string.Empty);
            if (last.Length > 0 && Directory.Exists(last))
            {
                var root = ResolveRootFromLastPath(last);
                var rel = ResolveRelativeFromLastPath(last);

                _root = root;
                _relativePath = rel;
                ApplyRepoContext(root);
                OnPropertyChanged(nameof(RootLabel));
                await LoadAsync();
                return;
            }

            if (StorageAccess.HasAllFilesAccess() && StorageAccess.ExternalRootExists()
                && await EnsureExternalStorageReadyAsync())
            {
                SwitchRoot(StorageAccess.ExternalRoot);
                return;
            }

            var demoRepo = await TestRepoFactory.EnsureAsync();
            _root = demoRepo;
            _relativePath = string.Empty;
            ApplyRepoContext(demoRepo);
            OnPropertyChanged(nameof(RootLabel));
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("仓库初始化失败", ex.Message, "好");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>根据根路径刷新仓库识别与分支名（不触发重新加载）。</summary>
    private void ApplyRepoContext(string root)
    {
        var repo = GitService.DiscoverRepository(root);
        IsGitRepo = repo is not null;

        BranchName = IsGitRepo
            ? GitService.GetBranchName(repo!)
            : "外部目录";
    }

    /// <summary>从上次记录的路径里恢复浏览根：能发现 Git 仓库就用仓库根，否则用外部存储根。</summary>
    private string ResolveRootFromLastPath(string lastPath)
    {
        var repo = GitService.DiscoverRepository(lastPath);
        if (repo is not null) return repo;

        // 在外部存储内部：回到 /storage/emulated/0 这个根，让 relativePath 承载剩余部分
        if (lastPath.StartsWith(StorageAccess.ExternalRoot, StringComparison.Ordinal))
            return StorageAccess.ExternalRoot;

        return Path.GetDirectoryName(lastPath) ?? lastPath;
    }

    private string ResolveRelativeFromLastPath(string lastPath)
    {
        var root = ResolveRootFromLastPath(lastPath);
        if (root == lastPath) return string.Empty;

        var rel = Path.GetRelativePath(root, lastPath);
        return rel.Replace(Path.DirectorySeparatorChar, '/').Trim('/');
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        // 记录当前路径，下次启动恢复
        if (_root.Length > 0)
        {
            var full = string.IsNullOrEmpty(_relativePath)
                ? _root
                : Path.Combine(_root, _relativePath.Replace('/', Path.DirectorySeparatorChar));
            Preferences.Default.Set("last_path", full);
        }
    }

    /// <summary>切换浏览根（Git 仓库 / 手机存储），并重置到该根的顶层。</summary>
    private void SwitchRoot(string root)
    {
        _root = root;
        _relativePath = string.Empty;

        // 向上逐层查 .git，手机存储的子目录里也能识别出仓库
        var repo = GitService.DiscoverRepository(root);
        if (repo is not null) _root = repo;

        ApplyRepoContext(_root);

        OnPropertyChanged(nameof(RootLabel));
        OnPropertyChanged(nameof(ServerStatus));
        _ = LoadAsync();
    }

    // ---------------------------------------------------------------- 数据加载

    private async Task LoadAsync()
    {
        if (_root.Length == 0) return;

        var absolutePath = string.IsNullOrEmpty(_relativePath)
            ? _root
            : Path.Combine(_root, _relativePath.Replace('/', Path.DirectorySeparatorChar));

        try
        {
            IReadOnlyList<FileItem> items;
            int? gitChangeCount = null;

            if (IsGitRepo)
            {
                // 一次 status 扫描同时产出当前目录项与全仓库变更数，避免再扫第二遍
                var listing = await _git.GetChildrenWithChangeCountAsync(_root, _relativePath);
                items = listing.Items;
                gitChangeCount = listing.ChangeCount;
                if (!_showHidden)
                    items = items.Where(i => !i.Name.StartsWith('.')).ToList();
            }
            else
            {
                items = await FileOperations.ListAsync(_root, _relativePath, _showHidden);
            }

            ApplyItems(items, gitChangeCount);
        }
        catch (UnauthorizedAccessException)
        {
            // 直接枚举被拒：若目录落在 Android/data/obb 且 Shizuku 已就绪，改用 shell 列
            if (ShellAccess.IsRestricted(absolutePath) && await ShellAccess.GetStateAsync() == ShellState.Ready)
            {
                var shellItems = await ListViaShellAsync(absolutePath);
                ApplyItems(shellItems);
                return;
            }

            // Android 11+ 硬限制：部分机型的 Android/data 与 Android/obb 对第三方应用拒绝，
            // 即使已授予 MANAGE_EXTERNAL_STORAGE，SAF 也不允许选择该目录。
            // 这里给准确解释，而不是把原始 .NET 异常当"读取失败"弹出来。
            var protectedDir = _relativePath.StartsWith("Android/data", StringComparison.OrdinalIgnoreCase)
                ? "Android/data"
                : _relativePath.StartsWith("Android/obb", StringComparison.OrdinalIgnoreCase)
                    ? "Android/obb"
                    : null;

            if (protectedDir is not null && ShellAccess.IsOsRestricted)
            {
                await this.SafeAlertAsync("系统保护目录",
                    $"{protectedDir} 从 Android 11 起禁止第三方应用访问，" +
                    "「所有文件访问」权限也无法绕过。\n\n" +
                    "可用系统自带「文件管理」、或安装 Shizuku 后授权访问。", "好");
            }
            else if (protectedDir is not null)
            {
                await this.SafeAlertAsync("无权限访问",
                    $"无法读取 {protectedDir}。请确认已为 Agate 授予「存储 / 文件与媒体」权限。", "好");
            }
            else
            {
                await this.SafeAlertAsync("无权限访问", "该目录不允许访问（可能是系统或其它应用的私有目录）。", "好");
            }

            await GoUpAsync();
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("读取失败", ex.Message, "好");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>一次性替换列表数据并刷新路径/角标。抽出来是为了本地枚举与 shell 枚举共用。</summary>
    private void ApplyItems(IReadOnlyList<FileItem> items, int? gitChangeCount = null)
    {
        // 常规机只给首屏前几条播入场动画；低性能机完全关闭，滚动复用不再逐行重播。
        _animateBudget = PerformanceService.IsLowPower ? 0 : Math.Min(8, items.Count);

        Items.ReplaceWith(items);

        CurrentPath = _relativePath.Length == 0 ? RootLabel : "/" + _relativePath;
        NotifySelectionChanged();

        ChangeCount = gitChangeCount ?? 0;
    }

    /// <summary>通过 Shizuku 的 shell 通道列目录（用于 Android/data、Android/obb）。</summary>
    private async Task<IReadOnlyList<FileItem>> ListViaShellAsync(string directory)
    {
        var (entries, error) = await ShellAccess.ListAsync(directory);
        if (error.Length > 0)
        {
            throw new UnauthorizedAccessException(
                string.IsNullOrWhiteSpace(error) ? "shell 执行失败" : error);
        }

        return entries
            .Where(e => _showHidden || !e.Name.StartsWith('.'))
            .Select(e => new FileItem
            {
                Name = e.Name,
                FullPath = e.FullPath,
                IsDirectory = e.IsDirectory,
                RelativePath = Path.GetRelativePath(_root, e.FullPath).Replace('\\', '/')
            })
            .OrderBy(i => !i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 进入受限目录前的准备：Shizuku 可用直接放行；没装给下载引导；
    /// 装了但没授权则发起授权请求。任何一步失败都退回上级，避免停在空列表上。
    /// </summary>
    private async Task<bool> EnsureShellReadyAsync()
    {
        var state = await ShellAccess.GetStateAsync();
        if (state == ShellState.Ready) return true;

        if (state == ShellState.Unavailable)
        {
            var install = await this.SafeConfirmAsync("需要 Shizuku",
                "Android/data 与 Android/obb 从 Android 11 起禁止第三方应用访问，" +
                "「所有文件访问」权限也绕不过。\n\n" +
                "安装 Shizuku 并启动服务后，Agate 可以借它的 shell 身份读写这两个目录。",
                "了解 Shizuku", "取消");

            if (install)
            {
                try { await Launcher.Default.OpenAsync("https://shizuku.rikka.app/"); }
                catch (Exception ex) { AppLog.Error("shizuku-open-url", ex); }
            }

            await GoUpAsync();
            return false;
        }

        var request = await this.SafeConfirmAsync("Shizuku 未授权",
            "需要授予 Agate shell 权限才能访问该目录。\n" +
            "点击「去授权」后，请在 Shizuku 弹出的对话框里选择允许。",
            "去授权", "取消");

        if (!request)
        {
            await GoUpAsync();
            return false;
        }

        if (await ShellAccess.RequestPermissionAsync()) return true;

        await this.SafeAlertAsync("未获得授权",
            "没有拿到 Shizuku 权限，该目录仍然不可访问。\n" +
            "可以稍后在 Shizuku 应用里为 Agate 手动打开授权。", "好");
        await GoUpAsync();
        return false;
    }

    /// <summary>列表项入场：常规机仅首屏前 8 条淡入；低性能机直接跳过。</summary>
    private async void OnItemLoaded(object? sender, EventArgs e)
    {
        if (_animateBudget <= 0 || PerformanceService.IsLowPower) return;
        if (sender is not VisualElement view || view.BindingContext is not FileItem item) return;

        var index = Items.IndexOf(item);
        if (index < 0 || index >= 8) return;
        Interlocked.Decrement(ref _animateBudget);

        view.Opacity = 0;
        view.TranslationY = 14;

        try
        {
            await Task.Delay(index * 28);

            await Task.WhenAll(
                view.FadeToAsync(1, 190, Easing.CubicOut),
                view.TranslateToAsync(0, 0, 240, Easing.CubicOut));
        }
        catch (Exception ex)
        {
            AppLog.Error("item-anim", ex);
            view.Opacity = 1;
            view.TranslationY = 0;
        }
    }

    // ---------------------------------------------------------------- 点击 / 长按

    private static FileItem? ItemOf(object? sender)
        => sender is BindableObject bindable && bindable.BindingContext is FileItem item ? item : null;

    private async void OnItemTapped(object? sender, TappedEventArgs e)
    {
        if (_suppressNextTap) { _suppressNextTap = false; return; }
        if (ItemOf(sender) is not FileItem item) return;

        // async void 一旦漏异常就会直接杀进程（AppDomain 兜底只记日志不阻止退出），
        // 所以整个分发链路都要兜住
        try
        {
            if (IsSelectionMode)
            {
                ToggleSelection(item);
                return;
            }

            if (item.IsDirectory)
            {
                await NavigateToAsync(item.FullPath);
                return;
            }

            // M 状态的文件：先问编辑还是看差异
            if (IsGitRepo && item.GitStatus == GitFileStatus.Modified)
            {
                await OpenModifiedFileAsync(item);
                return;
            }

            // 优先直接打开；只有读权限被拒、且 Shizuku 已就绪时，才让 shell 复制到本地再预览
            try
            {
                await DispatchOpenAsync(item);
            }
            catch (UnauthorizedAccessException) when (ShellAccess.IsRestricted(item.FullPath))
            {
                if (await ShellAccess.GetStateAsync() == ShellState.Ready)
                    await OpenRestrictedFileAsync(item);
                else
                    await this.SafeAlertAsync("无权限访问",
                        "该文件所在目录受系统保护。可安装并授权 Shizuku 后再试。", "好");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("item-tap", ex);
            await this.SafeAlertAsync("打开失败", ex.Message, "好");
        }
    }

    /// <summary>安装 APK：先确认「安装未知应用」已为本应用打开，再唤起系统安装器。</summary>
    private async Task InstallApkAsync(FileItem item)
    {
        if (!ApkInstaller.CanInstall())
        {
            var go = await this.SafeConfirmAsync("需要安装权限",
                "Agate 还没有「安装未知应用」权限。\n\n到系统设置里为 Agate 打开这个开关，然后返回再点一次文件。",
                "去设置", "取消");
            if (!go) return;

            try { ApkInstaller.OpenUnknownSourcesSettings(); }
            catch (Exception ex) { AppLog.Error("apk-settings", ex); }
            return;
        }

        try
        {
            ApkInstaller.Install(item.FullPath);
        }
        catch (Exception ex)
        {
            AppLog.Error("apk-install", ex);
            await this.SafeAlertAsync("无法安装", ex.Message, "好");
        }
    }

    /// <summary>
    /// 按后缀优先走内置预览：文本进编辑器、图片/svg 进预览、归档不解压预览、字体/媒体应用内预览；
    /// 后缀不匹配任何内置类型（含无扩展名）则直接唤起系统原生应用选择器。
    /// </summary>
    private async Task DispatchOpenAsync(FileItem item)
    {
        // APK 不走预览：直接交给系统安装器
        if (ApkInstaller.IsApk(item.FullPath))
        {
            await InstallApkAsync(item);
            return;
        }

        switch (FileKinds.Classify(item.FullPath))
        {
            case FileKind.Text:
                // .bak 备份文件：点击即弹「打开方式」，让"恢复备份"置顶
                if (IsBackup(item.FullPath)) { await ShowOpenWithAsync(item); break; }
                await OpenEditorAsync(item);
                break;

            case FileKind.Image:
                if (FileKinds.IsSvg(item.FullPath))
                    await Navigation.PushAsync(new SvgPreviewPage(item));
                else
                    await OpenImagePreviewAsync(item);
                break;

            case FileKind.Archive:
                // 不解压预览：只列举内部目录 / 文件，不往磁盘解压
                await Navigation.PushAsync(new ArchivePreviewPage(item));
                break;

            case FileKind.Font:
                await Navigation.PushAsync(new FontPreviewPage(item));
                break;

            case FileKind.Media:
                await Navigation.PushAsync(new MediaPage(item));
                break;

            default:
                // 后缀不匹配内置类型：交给系统原生「打开方式」选择器
                await OpenWithSystemAsync(item);
                break;
        }
    }

    /// <summary>
    /// 受限目录里的文件无法直接被 .NET 的文件 API 打开，先用 shell 复制到自己可读的
    /// 外部缓存目录，再拿复制出来的副本走预览。副本仅供查看，改不回原文件。
    /// </summary>
    private async Task OpenRestrictedFileAsync(FileItem item)
    {
        if (!await EnsureShellReadyAsync()) return;

        var (localPath, error) = await ShellAccess.CopyToLocalAsync(item.FullPath);
        if (localPath is null)
        {
            await this.SafeAlertAsync("无法读取该文件",
                string.IsNullOrWhiteSpace(error) ? "shell 复制失败" : error, "好");
            return;
        }

        var local = new FileItem
        {
            Name = item.Name,
            FullPath = localPath,
            RelativePath = item.Name,
            IsDirectory = false
        };
        await DispatchOpenAsync(local);
    }

    private async Task OpenModifiedFileAsync(FileItem item)
    {
        var action = await DisplayActionSheetAsync(item.Name, "取消", null, "编辑文件", "查看差异 (Diff)");

        if (action == "编辑文件") await OpenEditorAsync(item);
        else if (action == "查看差异 (Diff)") await OpenDiffAsync(item);
    }

    private async Task OpenDiffAsync(FileItem item)
    {
        IsLoading = true;
        try
        {
            var diff = await _git.GetFileDiffAsync(_root, item.RelativePath);
            if (string.IsNullOrWhiteSpace(diff))
            {
                await this.SafeAlertAsync("没有差异", "该文件没有未提交的修改。", "好");
                return;
            }

            await Navigation.PushAsync(new DiffPage(item.Name, diff));
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("读取差异失败", ex.Message, "好");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task OpenImagePreviewAsync(FileItem item)
    {
        // 传入同目录的兄弟图片，支持左右滑动切换
        var siblings = Items.Where(i => !i.IsDirectory && FileKinds.Classify(i.FullPath) == FileKind.Image).ToList();
        await Navigation.PushAsync(new ImagePreviewPage(item, siblings));
    }

    /// <summary>唤起系统原生应用选择器打开文件（Click 不匹配后缀时的默认去向，也是长按菜单里的「系统打开」）。</summary>
    private async Task OpenWithSystemAsync(FileItem item)
    {
        try
        {
            await SystemFileOpener.OpenAsync(item.FullPath);
        }
        catch (Exception ex)
        {
            AppLog.Error("open-with-system", ex);
            await this.SafeAlertAsync("无法打开",
                $"没有应用能处理这个文件：{item.Name}", "好");
        }
    }

    /// <summary>.bak 备份文件的判定。</summary>
    private static bool IsBackup(string path)
        => Path.GetExtension(path).Equals(".bak", StringComparison.OrdinalIgnoreCase);

    /// <summary>恢复备份：用 .bak 覆盖同名原文件（去掉 .bak 后的文件）。</summary>
    private async Task RestoreBackupAsync(FileItem item)
    {
        var target = item.FullPath;
        if (target.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            target = target[..^4];

        var targetName = Path.GetFileName(target);
        var exists = File.Exists(target);

        var confirm = await this.SafeConfirmAsync("恢复备份",
            exists
                ? $"将用「{item.Name}」覆盖「{targetName}」。确定继续？"
                : $"目标「{targetName}」不存在，将从备份创建它。",
            exists ? "恢复" : "创建", "取消");
        if (!confirm) return;

        try
        {
            File.Copy(item.FullPath, target, overwrite: true);
            await this.SafeAlertAsync("已恢复", $"已用备份恢复：{targetName}", "好");
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("恢复失败", ex.Message, "好");
        }

        await LoadAsync();
    }

    /// <summary>「打开方式」弹窗：按文件类型列出应用内操作 + 系统打开。长按文件、或点击未知/无扩展名文件时触发。</summary>
    private async Task ShowOpenWithAsync(FileItem item)
    {
        var options = new List<string>();
        var kind = FileKinds.Classify(item.FullPath);

        if (ApkInstaller.IsApk(item.FullPath)) options.Add("安装 APK");

        switch (kind)
        {
            case FileKind.Text:
                // .bak 备份文件：提供"恢复备份"（用备份覆盖同名原文件）
                if (IsBackup(item.FullPath)) options.Add("恢复备份");
                options.Add("编辑（源码）");
                if (FileKinds.IsMarkdown(item.FullPath)) options.Add("Markdown 预览");
                break;
            case FileKind.Image:
                if (FileKinds.IsSvg(item.FullPath)) options.Add("查看图像（WebView）");
                else options.Add("预览图片");
                break;
            case FileKind.Archive:
                options.Add("预览（不解压）");
                options.Add("解压到当前目录");
                break;
            case FileKind.Font:
                options.Add("字体预览");
                break;
            case FileKind.Media:
                options.Add("播放");
                break;
            case FileKind.Unknown:
                // 未知 / 无扩展名：提供 Agate 自带的源码查看，而不是只有系统打开
                options.Add("编辑（源码）");
                break;
        }

        // 通用项：始终提供系统打开；未知类型至少能系统打开。
        options.Add("十六进制查看");
        options.Add("系统打开");

        var action = await DisplayActionSheetAsync(item.Name, "取消", null, options.ToArray());
        if (action is null) return;

        switch (action)
        {
            case "安装 APK": await InstallApkAsync(item); break;
            case "十六进制查看": await OpenHexAsync(item); break;
            case "编辑（源码）": await OpenEditorAsync(item); break;
            case "Markdown 预览": await OpenMarkdownPreviewAsync(item); break;
            case "预览图片": await OpenImagePreviewAsync(item); break;
            case "查看图像（WebView）": await Navigation.PushAsync(new SvgPreviewPage(item)); break;
            case "恢复备份": await RestoreBackupAsync(item); break;
            case "预览（不解压）": await Navigation.PushAsync(new ArchivePreviewPage(item)); break;
            case "解压到当前目录": await ExtractArchivesAsync(new[] { item }); break;
            case "字体预览": await Navigation.PushAsync(new FontPreviewPage(item)); break;
            case "播放": await Navigation.PushAsync(new MediaPage(item)); break;
            case "系统打开": await OpenWithSystemAsync(item); break;
        }
    }

    /// <summary>从「打开方式」里的 Markdown 预览入口进入：直接打开编辑器并切到预览。</summary>
    private async Task OpenMarkdownPreviewAsync(FileItem item)
    {
        var editor = new EditorPage(item, openPreview: true);
        editor.Disappearing += async (_, _) => await LoadAsync();
        await Navigation.PushAsync(editor);
    }

    /// <summary>「更多 → 选择项目」进入空多选；长按条目也会直接进多选。</summary>
    private void EnterSelectionMode()
    {
        IsSelectionMode = true;
        NotifySelectionChanged();
    }

    /// <summary>右上「更多」：所有顶层入口收在一个菜单里，不再有「浏览位置」这层二级菜单。</summary>
    private async void OnOverflowTapped(object? sender, TappedEventArgs e)
    {
        var server = LocalServerService.Shared;
        var actions = new List<string>
        {
            _root != StorageAccess.ExternalRoot ? "打开手机存储" : "返回演示仓库",
            "克隆仓库…",
            "书签…"
        };

        // 网络存储连接逐个作为入口列在这里
        foreach (var c in NetworkStore.Connections) actions.Add(c.Name);
        if (NetworkStore.Connections.Count > 0) actions.Add("网络存储管理…");

        if (IsGitRepo)
        {
            actions.Add("提交历史…");
            actions.Add("Git 操作…");
            actions.Add("远程仓库…");
        }

        actions.Add("部署预览…");
        actions.Add("控制台…");
        actions.Add(server.IsRunning ? "本地服务（运行中）" : "启动本地服务");
        actions.Add(_showHidden ? "隐藏隐藏文件" : "显示隐藏文件");
        actions.Add("选择项目");
        actions.Add("设置");

        var choice = await DisplayActionSheetAsync("更多", "取消", null, actions.ToArray());

        switch (choice)
        {
            case "打开手机存储":
                OnPhoneStorageTapped(sender, e);
                break;

            case "返回演示仓库":
                var repo = await TestRepoFactory.EnsureAsync();
                SwitchRoot(repo);
                break;

            case "书签…":
                await ShowBookmarksAsync();
                break;

            case "克隆仓库…":
                await CloneRepositoryAsync();
                break;

            case "Git 操作…":
                await OpenGitOpsAsync();
                break;

            case "提交历史…":
                if (IsGitRepo) await Navigation.PushAsync(new CommitHistoryPage(_root));
                break;

            case "网络存储管理…":
                await Navigation.PushAsync(new NetworkStoragePage());
                break;

            case "部署预览…":
                await StartDeployPreviewAsync();
                break;

            case "控制台…":
                var cwd = string.IsNullOrEmpty(_relativePath)
                    ? _root
                    : Path.Combine(_root, _relativePath.Replace('/', Path.DirectorySeparatorChar));
                await Navigation.PushAsync(new ConsolePage(cwd));
                break;

            case "远程仓库…":
                await ManageRemoteAsync();
                break;

            case "启动本地服务":
            case "本地服务（运行中）":
                OnServerTapped(sender, e);
                break;

            case "显示隐藏文件":
            case "隐藏隐藏文件":
                OnToggleHiddenTapped(sender, e);
                break;

            case "选择项目":
                EnterSelectionMode();
                break;

            case "设置":
                await Navigation.PushAsync(new SettingsPage());
                break;
        }

        // 点中的是某个网络存储连接 → 直接浏览远端目录
        var conn = NetworkStore.Connections.FirstOrDefault(c => c.Name == choice);
        if (conn is not null)
            await Navigation.PushAsync(new NetworkBrowserPage(conn));
    }

    private Point _pressOrigin;

    private void OnItemPressed(object? sender, PointerEventArgs e)
    {
        if (ItemOf(sender) is not FileItem item) return;
        if (IsSelectionMode) return;

        // PointerPressed 在按下的瞬间就触发了，所以这里只启动计时器，
        // 等 420ms 才判定为长按：目录和文件统一进多选（单击仍是目录=进入、文件=按格式打开）。
        _pressOrigin = e.GetPosition(sender as Element) ?? Point.Zero;
        _pressTimer?.Stop();
        _pressTimer = Dispatcher.CreateTimer();
        _pressTimer.Interval = TimeSpan.FromMilliseconds(420);
        _pressTimer.Tick += (_, _) =>
        {
            _pressTimer?.Stop();
            _suppressNextTap = true;   // 长按后松开还会冒一次 Tap，屏蔽掉
            EnterSelection(item);
        };
        _pressTimer.Start();
    }

    /// <summary>手指移动超过 12px 视为滚动/拖拽，撤销长按判定。</summary>
    private void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressTimer is null) return;
        if (e.GetPosition(sender as Element) is not { } pos) return;

        if (Math.Abs(pos.X - _pressOrigin.X) > 12 || Math.Abs(pos.Y - _pressOrigin.Y) > 12)
            _pressTimer.Stop();
    }

    private void OnListScrolled(object? sender, ItemsViewScrolledEventArgs e) => _pressTimer?.Stop();

    /// <summary>长按目录 → 初始化 Git 仓库。</summary>
    private async Task InitRepositoryAsync(FileItem item)
    {
        var confirmed = await this.SafeConfirmAsync("初始化 Git 仓库",
            $"在「{item.Name}」下创建 .git 并初始化？", "初始化", "取消");
        if (!confirmed) return;

        try
        {
            await Task.Run(() => GitService.InitRepository(item.FullPath));

            // 初始化只写了 .git，界面上的仓库上下文（IsGitRepo / 分支名 / M·U·D 徽章）
            // 不会自己变；必须把浏览根切到该目录并重算一次，否则看起来像失败。
            SwitchRoot(item.FullPath);

            await this.SafeAlertAsync("已初始化", $"「{item.Name}」现在是 Git 仓库。", "好");
        }
        catch (Exception ex)
        {
            AppLog.Error("git-init", ex);
            await this.SafeAlertAsync("初始化失败", ex.Message, "好");
        }
    }

    private void OnItemReleased(object? sender, PointerEventArgs e) => _pressTimer?.Stop();

    /// <summary>
    /// 「更多 → 克隆仓库…」：输入 HTTPS 地址 → 选父目录 → Clone，成功后直接把浏览根切过去。
    /// 私有仓库的 Token 按主机名由 CredentialStore 自动匹配。
    /// </summary>
    private async Task CloneRepositoryAsync()
    {
        var url = await DisplayPromptAsync("克隆仓库",
            "HTTPS 地址。私有仓库会按主机名自动匹配「设置 → Token 管理」里的 Token。",
            "下一步", "取消", "https://github.com/user/repo.git",
            keyboard: Keyboard.Url);
        if (string.IsNullOrWhiteSpace(url)) return;

        url = url.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            await this.SafeAlertAsync("地址不支持",
                "Agate 目前只支持 HTTPS 克隆（SSH 需要密钥代理，暂未接入）。\n\n" +
                "把地址换成 https://… 的形式再试。", "好");
            return;
        }

        var folder = DeriveCloneFolderName(url);

        // 选父目录：当前就在手机存储里就从这里开始，否则从存储根开始（App 沙盒里翻不出去）
        var start = _root.StartsWith(StorageAccess.ExternalRoot, StringComparison.Ordinal)
            ? _root
            : StorageAccess.ExternalRoot;

        var picker = new FolderPickerPage(start);
        await Navigation.PushAsync(picker);
        var parent = await picker.Result;
        if (string.IsNullOrWhiteSpace(parent)) return;

        var target = Path.Combine(parent, folder);

        // 目标已存在且非空 → 让用户改个名字，而不是把 clone 失败丢给他
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            var renamed = await DisplayPromptAsync("目标已存在",
                $"「{folder}」已经存在且非空。换一个目录名，或先到文件列表里把它清掉。",
                "用这个名字", "取消", folder, maxLength: 64);
            if (string.IsNullOrWhiteSpace(renamed)) return;
            folder = renamed.Trim();
            target = Path.Combine(parent, folder);
        }

        var confirmed = await this.SafeConfirmAsync("开始克隆",
            $"仓库：{url}\n目标：{target}\n\n大仓库在手机上可能要几分钟，期间请保持前台。",
            "克隆", "取消");
        if (!confirmed) return;

        IsLoading = true;
        var lastPercent = -1;

        try
        {
            // 克隆期间把百分比写在顶栏路径上：比一个转圈更能说明"在动"
            var progress = new Progress<double>(value =>
            {
                var percent = (int)value;
                if (percent == lastPercent) return;

                lastPercent = percent;
                CurrentPath = $"克隆中 {percent}%";
            });

            await _git.CloneAsync(url, target, progress);

            SwitchRoot(target);
            await this.SafeAlertAsync("克隆完成", $"已克隆到：\n{target}", "好");
        }
        catch (Exception ex)
        {
            AppLog.Error("git-clone", ex);
            await this.SafeAlertAsync("克隆失败", GitService.ExplainCloneError(ex.Message, target), "好");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>从仓库 URL 推导一个可用的本地目录名：去 .git、取最后一段、过滤非法字符。</summary>
    private static string DeriveCloneFolderName(string url)
    {
        var name = url.Trim();

        var cut = name.IndexOfAny(new[] { '?', '#' });
        if (cut > 0) name = name[..cut];

        while (name.EndsWith("/", StringComparison.Ordinal)) name = name[..^1];
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

        var slash = name.LastIndexOf('/');
        if (slash >= 0 && slash < name.Length - 1) name = name[(slash + 1)..];

        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');

        return string.IsNullOrWhiteSpace(name) ? "repo" : name;
    }

    /// <summary>打开 Git 操作页（分支 / rebase / 历史 / 危险操作），返回时刷新列表与分支名。</summary>
    private async Task OpenGitOpsAsync()
    {
        if (!IsGitRepo)
        {
            await this.SafeAlertAsync("不是 Git 仓库", "当前目录不在 Git 仓库中。", "好");
            return;
        }

        var page = new GitOpsPage(_root);
        page.Disappearing += (_, _) =>
        {
            // 里面可能切了分支、丢弃了改动、撤销了提交，回来必须重算仓库上下文
            ApplyRepoContext(_root);
            _ = LoadAsync();
        };

        await Navigation.PushAsync(page);
    }

    // ---------------------------------------------------------------- 抽屉快捷操作

    /// <summary>点顶栏的分支名 → Git 操作页（切换分支 / 看历史的最短路径）。</summary>
    private async void OnBranchNameTapped(object? sender, TappedEventArgs e)
    {
        if (!IsGitRepo) return;
        await OpenGitOpsAsync();
    }

    private async void OnSheetPullTapped(object? sender, EventArgs e)
    {
        if (!IsGitRepo) return;

        var choice = await DisplayActionSheetAsync("拉取", "取消", null,
            "rebase（历史保持线性）", "merge（生成合并提交）", "只抓取 fetch");

        switch (choice)
        {
            case "rebase（历史保持线性）":
                await RunGitOpAsync("拉取（rebase）", () => _git.PullAsync(_root, PullStrategy.Rebase));
                break;

            case "merge（生成合并提交）":
                await RunGitOpAsync("拉取（merge）", () => _git.PullAsync(_root, PullStrategy.Merge));
                break;

            case "只抓取 fetch":
                await RunGitOpAsync("抓取", () => _git.FetchAsync(_root));
                break;
        }
    }

    private async void OnSheetPushTapped(object? sender, EventArgs e)
    {
        if (!IsGitRepo) return;
        await RunGitOpAsync("推送", () => _git.PushAsync(_root));
    }

    private async void OnSheetOpsTapped(object? sender, EventArgs e)
    {
        await CloseSheetAsync();
        await OpenGitOpsAsync();
    }

    /// <summary>抽屉里的 Git 操作：执行 → 弹结果 → 刷新变更列表与分支名。</summary>
    private async Task RunGitOpAsync(string title, Func<Task<GitOpResult>> operation)
    {
        IsLoading = true;
        CommitButton.IsEnabled = false;

        try
        {
            var result = await operation();
            await this.SafeAlertAsync(result.Success ? title : $"{title}未完成", result.Message, "好");

            ApplyRepoContext(_root);
            await LoadAsync();
            if (SheetOverlay.IsVisible) await RefreshChangesAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("git-op", ex);
            await this.SafeAlertAsync(title, ex.Message, "好");
        }
        finally
        {
            IsLoading = false;
            CommitButton.IsEnabled = true;
        }
    }

    /// <summary>查看 / 添加 / 修改 / 删除当前仓库的 origin。</summary>
    private async Task ManageRemoteAsync()
    {
        string? current;
        try { current = GitService.GetRemoteUrl(_root); }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("读取远程失败", ex.Message, "好");
            return;
        }

        var options = current is null
            ? new List<string> { "添加 origin" }
            : new List<string> { "修改 origin", "复制地址", "删除 origin" };

        var choice = await DisplayActionSheetAsync(current ?? "未配置 origin", "取消", null, options.ToArray());

        switch (choice)
        {
            case "添加 origin":
            case "修改 origin":
                var url = await DisplayPromptAsync("远程地址", "HTTPS 地址，例如 https://github.com/用户/仓库.git",
                    "保存", "取消", "https://", keyboard: Keyboard.Url, initialValue: current ?? string.Empty);
                if (string.IsNullOrWhiteSpace(url)) return;

                url = url.Trim();
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    await this.SafeAlertAsync("地址不支持",
                        "Agate 只用 HTTPS + Token 访问远程，SSH 地址（git@…）暂不支持。", "好");
                    return;
                }

                try
                {
                    GitService.SetRemoteUrl(_root, url);
                    await this.SafeAlertAsync("已保存", "origin → " + url, "好");
                }
                catch (Exception ex)
                {
                    AppLog.Error("remote-set", ex);
                    await this.SafeAlertAsync("保存失败", ex.Message, "好");
                }
                break;

            case "复制地址":
                if (current is null) return;
                await Clipboard.Default.SetTextAsync(current);
                await this.SafeAlertAsync("已复制", current, "好");
                break;

            case "删除 origin":
                if (!await this.SafeConfirmAsync("删除远程", "移除 origin 之后将无法推送，确定？", "删除", "取消"))
                    return;

                try
                {
                    GitService.RemoveRemote(_root);
                    await this.SafeAlertAsync("已删除", "origin 已移除。", "好");
                }
                catch (Exception ex)
                {
                    AppLog.Error("remote-remove", ex);
                    await this.SafeAlertAsync("删除失败", ex.Message, "好");
                }
                break;
        }
    }


    // 单选时的上下文操作（原「长按目录弹出的菜单」搬到这里）
    private async void OnOpenWithSelectedTapped(object? sender, EventArgs e)
    {
        if (SingleSelection is not { IsDirectory: false } item) return;
        await ShowOpenWithAsync(item);
    }

    private async void OnCreateSubfolderTapped(object? sender, EventArgs e)
    {
        if (SingleSelection is not { IsDirectory: true } dir) return;
        var parent = dir.RelativePath;
        ExitSelection();
        await CreateFolderAsync(parent);
    }

    private async void OnInitRepoTapped(object? sender, EventArgs e)
    {
        if (SingleSelection is not { IsDirectory: true } dir) return;
        ExitSelection();
        await InitRepositoryAsync(dir);
    }

    private void EnterSelection(FileItem item)
    {
        IsSelectionMode = true;
        item.IsSelected = true;
        NotifySelectionChanged();
    }

    private void ToggleSelection(FileItem item)
    {
        item.IsSelected = !item.IsSelected;
        NotifySelectionChanged();

        if (Items.All(i => !i.IsSelected)) ExitSelection();
    }

    private void ExitSelection()
    {
        foreach (var item in Items) item.IsSelected = false;
        IsSelectionMode = false;
        NotifySelectionChanged();
    }

    private void OnExitSelectionTapped(object? sender, TappedEventArgs e) => ExitSelection();

    private void OnSelectAllTapped(object? sender, TappedEventArgs e)
    {
        foreach (var item in Items) item.IsSelected = true;
        NotifySelectionChanged();
    }

    private async Task OpenEditorAsync(FileItem item)
    {
        var editor = new EditorPage(item);
        editor.Disappearing += async (_, _) => await LoadAsync();
        await Navigation.PushAsync(editor);
    }

    /// <summary>十六进制查看：仅支持 ≤ 1 MB 的文件（避免 WebView 按字节铺 span 导致 HTML 爆炸）。</summary>
    private async Task OpenHexAsync(FileItem item)
    {
        var fi = new FileInfo(item.FullPath);
        if (fi.Exists && fi.Length > 1L * 1024 * 1024)
        {
            await this.SafeAlertAsync("文件过大", "Hex 编辑器仅支持 ≤ 1 MB 的文件。", "好");
            return;
        }

        await Navigation.PushAsync(new HexViewerPage(item));
    }

    // ------------------------------------------------------------ 本地静态服务器

    /// <summary>临时部署预览：选一个目录当网站根目录，起服务后直接用浏览器打开。</summary>
    private async Task StartDeployPreviewAsync()
    {
        var picker = new FolderPickerPage(RepoPath.Combine(_root, _relativePath));
        await Navigation.PushAsync(picker);

        var folder = await picker.Result;
        if (string.IsNullOrEmpty(folder)) return;

        var server = LocalServerService.Shared;
        try
        {
            // 已在别的目录上跑着就先停掉，避免显示的还是旧根目录
            if (server.IsRunning) server.Stop();

            var url = server.Start(folder, AppSettings.ServerPort);
            OnPropertyChanged(nameof(ServerStatus));

            var open = await this.SafeConfirmAsync("部署预览",
                $"网站根目录：{folder}\n\n{url}\n\n用浏览器打开？", "打开", "好");
            if (open)
                await Browser.Default.OpenAsync(url, BrowserLaunchMode.SystemPreferred);
        }
        catch (Exception ex)
        {
            AppLog.Error("deploy-preview", ex);
            await this.SafeAlertAsync("启动失败", ex.Message, "好");
        }
    }

    private async void OnServerTapped(object? sender, TappedEventArgs e)
    {
        var server = LocalServerService.Shared;

        if (!server.IsRunning)
        {
            try
            {
                var url = server.Start(_root, AppSettings.ServerPort);
                OnPropertyChanged(nameof(ServerStatus));

                await this.SafeAlertAsync("服务已启动",
                    $"电脑浏览器访问：\n{url}\n\n" +
                    $"根目录：{server.Root}\n\n" +
                    "再点一次该按钮可停止服务。", "好");
            }
            catch (Exception ex)
            {
                await this.SafeAlertAsync("启动失败", ex.Message, "好");
            }
            return;
        }

        var action = await DisplayActionSheetAsync("本地服务运行中", "取消", null,
            "复制地址", "在浏览器打开", "停止服务");

        switch (action)
        {
            case "复制地址":
                await Clipboard.Default.SetTextAsync(server.Url);
                await this.SafeAlertAsync("已复制", server.Url, "好");
                break;

            case "在浏览器打开":
                try { await Browser.Default.OpenAsync(server.Url, BrowserLaunchMode.SystemPreferred); }
                catch (Exception ex) { await this.SafeAlertAsync("打开失败", ex.Message, "好"); }
                break;

            case "停止服务":
                server.Stop();
                OnPropertyChanged(nameof(ServerStatus));
                break;
        }
    }

    // ---------------------------------------------------------------- 批量操作

    private List<FileItem> SelectedItems => Items.Where(i => i.IsSelected).ToList();

    private async Task CaptureSelectionAsync(bool isCut)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        _clipboard.Clear();
        _clipboard.AddRange(selected.Select(i => i.FullPath));
        _clipboardIsCut = isCut;

        ExitSelection();
        NotifyClipboard();

        await this.SafeAlertAsync(isCut ? "已剪切" : "已复制",
            $"共 {_clipboard.Count} 项。进入目标目录后点底部的「粘贴到此处」。", "好");
    }

    private async void OnCopyTapped(object? sender, EventArgs e) => await CaptureSelectionAsync(false);

    private async void OnMoveTapped(object? sender, EventArgs e) => await CaptureSelectionAsync(true);

    /// <summary>多选状态下暂存选中文件（模块三第2点）。仅 Git 仓库中可用。</summary>
    private async void OnStageTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        if (!IsGitRepo)
        {
            await this.SafeAlertAsync("不是 Git 仓库", "当前目录不在 Git 仓库中，无法暂存。", "好");
            return;
        }

        // 拦截 .git 和目录（目录用 Commands.Stage 会递归暂存，风险大）
        var files = selected.Where(i => !i.IsDirectory && i.Name != ".git").Select(i => i.RelativePath).ToList();
        if (files.Count == 0)
        {
            await this.SafeAlertAsync("无可暂存项", "请选择文件（目录暂存请进入后再选）。", "好");
            return;
        }

        try
        {
            var count = await _git.StageFilesAsync(_root, files);
            await this.SafeAlertAsync("已暂存", $"已暂存 {count} 个文件。", "好");
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("暂存失败", ex.Message, "好");
        }

        ExitSelection();
        await LoadAsync();
    }

    /// <summary>多选模式下点「解压」：解压选中的全部归档（zip/rar/7z/gz/分卷）到当前目录。</summary>
    private async void OnExtractTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        var archives = selected.Where(i => !i.IsDirectory && FileKinds.Classify(i.FullPath) == FileKind.Archive).ToList();
        if (archives.Count == 0)
        {
            await this.SafeAlertAsync("没有压缩包", "请选择 zip / rar / 7z / gz 等压缩文件。", "好");
            return;
        }

        await ExtractArchivesAsync(archives);
    }

    /// <summary>解压一组归档到当前目录（覆盖所有格式），含覆盖策略确认。</summary>
    private async Task ExtractArchivesAsync(IReadOnlyList<FileItem> archives)
    {
        if (archives.Count == 0) return;

        var targetDirectory = RepoPath.Combine(_root, _relativePath);

        // 解压前先统一问一次覆盖策略，避免逐个文件弹窗
        var policy = await DisplayActionSheetAsync(
            "解压遇到同名文件时", "取消", null,
            "覆盖", "保留两者", "跳过");

        ConflictAction action;
        if (policy == "保留两者") action = ConflictAction.KeepBoth;
        else if (policy == "跳过") action = ConflictAction.Skip;
        else if (policy == "覆盖") action = ConflictAction.Replace;
        else return;

        try
        {
            await Task.Run(() =>
            {
                foreach (var archive in archives)
                    ArchiveService.Extract(archive.FullPath, targetDirectory, (_, _) => action);
            });

            await this.SafeAlertAsync("已解压", $"解压 {archives.Count} 个压缩包到当前目录。", "好");
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("解压失败", ex.Message, "好");
        }

        if (IsSelectionMode) ExitSelection();
        await LoadAsync();
    }

    private async void OnDeleteTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        // 防呆：禁止对 .git 或系统级隐藏目录动手
        var forbidden = selected.Where(IsProtectedPath).ToList();
        if (forbidden.Count > 0)
        {
            await this.SafeAlertAsync("操作被拦截",
                $"以下项目是系统关键目录，已阻止操作：\n{string.Join("\n", forbidden.Select(i => i.Name))}", "好");
            return;
        }

        var confirmed = await this.SafeConfirmAsync("删除", $"确定删除 {selected.Count} 项？该操作不可撤销。", "删除", "取消");
        if (!confirmed) return;

        try
        {
            await Task.Run(async () =>
            {
                foreach (var item in selected)
                    await TrashService.MoveToTrashAsync(item.FullPath);
            });
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("删除失败", ex.Message, "好");
        }

        ExitSelection();
        await LoadAsync();
    }

    /// <summary>.git 目录、以及 /storage/emulated/0 下的 Android、DCIM 等系统目录禁止删除/移动/覆盖。</summary>
    private static bool IsProtectedPath(FileItem item)
    {
        var name = item.Name;

        if (name == ".git") return true;

        if (item.IsDirectory)
        {
            var full = item.FullPath.Replace('\\', '/');
            // 外部存储根下的系统目录
            if (full.StartsWith(StorageAccess.ExternalRoot + "/", StringComparison.Ordinal))
            {
                var rel = full[(StorageAccess.ExternalRoot.Length + 1)..];
                var top = rel.Split('/')[0];
                if (top is "Android" or "DCIM" or "Movies" or "Music" or "Pictures" or "Alarms" or "Ringtones" or "Notifications" or "Download" or "MIUI" or "Documents")
                    return true;
            }
        }

        return false;
    }

    private async void OnRenameTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count != 1)
        {
            await this.SafeAlertAsync("重命名", "一次只能重命名一项。", "好");
            return;
        }

        var item = selected[0];
        var newName = await DisplayPromptAsync("重命名", "新名称", "确定", "取消", item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;

        try
        {
            await Task.Run(() => FileOperations.Rename(item.FullPath, newName.Trim()));
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("重命名失败", ex.Message, "好");
        }

        ExitSelection();
        await LoadAsync();
    }

    private async void OnCompressTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        var targetDirectory = RepoPath.Combine(_root, _relativePath);

        try
        {
            var zip = await Task.Run(() => FileOperations.Compress(selected.Select(i => i.FullPath).ToList(), targetDirectory));
            await this.SafeAlertAsync("已压缩", Path.GetFileName(zip), "好");
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("压缩失败", ex.Message, "好");
        }

        ExitSelection();
        await LoadAsync();
    }

    /// <summary>多选后批量重命名：序号模板 / 正则替换，先预览再执行。</summary>
    private async void OnBatchRenameTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        // .git 是系统目录，不参与批量改名（避免破坏仓库）
        var items = selected.Where(i => i.Name != ".git").ToList();
        if (items.Count == 0)
        {
            await this.SafeAlertAsync("不可重命名", "选中的项不可改名。", "好");
            return;
        }

        await Navigation.PushAsync(new BatchRenamePage(items));
    }

    /// <summary>文件分割 / 分片合并入口。</summary>
    private async void OnSplitMergeTapped(object? sender, EventArgs e)
    {
        var selected = SelectedItems;
        if (selected.Count == 0) return;

        var files = selected.Where(i => !i.IsDirectory).ToList();
        if (files.Count == 0)
        {
            await this.SafeAlertAsync("需要文件", "分割/合并只支持文件，请选择文件而非目录。", "好");
            return;
        }

        await Navigation.PushAsync(new FileSplitPage(files));
    }

    private async void OnPasteTapped(object? sender, EventArgs e)
    {
        if (_clipboard.Count == 0) return;

        var targetDirectory = RepoPath.Combine(_root, _relativePath);
        var isCut = _clipboardIsCut;
        var sources = _clipboard.ToList();

        // 先在同线程预扫描冲突，逐个决策（支持「应用到所有」），决策完再统一执行，避免后台线程弹窗
        var decisions = new Dictionary<string, ConflictAction>(StringComparer.Ordinal);
        ConflictAction? applyToAll = null;

        foreach (var source in sources)
        {
            var target = Path.Combine(targetDirectory, Path.GetFileName(source));
            if (!File.Exists(target) && !Directory.Exists(target)) continue;

            ConflictAction action;
            if (applyToAll is not null)
            {
                action = applyToAll.Value;
            }
            else
            {
                var choice = await ResolveConflictOnUiAsync(Path.GetFileName(source));
                if (choice is null) return;                 // 用户取消
                if (choice.ApplyToAll) applyToAll = choice.Action;
                action = choice.Action;
            }

            if (action == ConflictAction.Skip) continue;
            decisions[source] = action;
        }

        try
        {
            await Task.Run(() =>
            {
                foreach (var source in sources)
                {
                    var action = decisions.TryGetValue(source, out var d) ? d : ConflictAction.Replace;

                    if (isCut)
                        FileOperations.MoveToWithConflict(source, targetDirectory, (_, _) => action);
                    else
                        FileOperations.CopyToWithConflict(source, targetDirectory, (_, _) => action);
                }
            });
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("粘贴失败", ex.Message, "好");
        }
        finally
        {
            if (isCut) _clipboard.Clear();
            NotifyClipboard();
        }

        await LoadAsync();
    }

    private sealed record ConflictChoice(ConflictAction Action, bool ApplyToAll);

    /// <summary>弹冲突选择（调用方已在主线程）。用户取消返回 null。</summary>
    private async Task<ConflictChoice?> ResolveConflictOnUiAsync(string name)
    {
        var action = await DisplayActionSheetAsync(
            $"目标已存在：{name}", "取消", null,
            "替换", "保留两者", "跳过", "替换（应用到所有）");

        return action switch
        {
            "替换" => new ConflictChoice(ConflictAction.Replace, false),
            "保留两者" => new ConflictChoice(ConflictAction.KeepBoth, false),
            "跳过" => new ConflictChoice(ConflictAction.Skip, false),
            "替换（应用到所有）" => new ConflictChoice(ConflictAction.Replace, true),
            _ => null
        };
    }

    private void NotifyClipboard()
    {
        OnPropertyChanged(nameof(ClipboardVisible));
        OnPropertyChanged(nameof(ClipboardSummary));
        OnPropertyChanged(nameof(FabMargin));
    }

    // ---------------------------------------------------------------- 导航

    private async void OnUpTapped(object? sender, TappedEventArgs e) => await GoUpAsync();

    private async void OnToggleHiddenTapped(object? sender, TappedEventArgs e)
    {
        ShowHidden = !ShowHidden;
        await LoadAsync();
    }

    private async Task GoUpAsync()
    {
        // 先算出"上一级"的绝对路径，再交给统一入口——它会在需要时把浏览根
        // 从手机存储切到仓库根（或反过来），否则从仓库退出去还会停在仓库视角。
        if (_relativePath.Length > 0)
        {
            var index = _relativePath.LastIndexOf('/');
            var parentRel = index < 0 ? string.Empty : _relativePath[..index];

            var parentAbs = parentRel.Length == 0
                ? _root
                : Path.Combine(_root, parentRel.Replace('/', Path.DirectorySeparatorChar));

            await NavigateToAsync(parentAbs);
            return;
        }

        // 已在根：只有"手机存储里的仓库根"允许再退一级（退成普通目录视图）
        if (!_root.StartsWith(StorageAccess.ExternalRoot, StringComparison.Ordinal)) return;
        if (string.Equals(_root, StorageAccess.ExternalRoot, StringComparison.Ordinal)) return;

        var parent = Path.GetDirectoryName(_root);
        if (string.IsNullOrEmpty(parent)) return;

        await NavigateToAsync(parent);
    }

    /// <summary>
    /// 按绝对路径切换视图：路径落在 Git 仓库里就把浏览根切到仓库根、相对路径设为仓库内路径；
    /// 不在仓库里则退回手机存储根。从手机存储钻进仓库、从仓库退出去，都走这一处。
    /// </summary>
    private async Task NavigateToAsync(string absolutePath)
    {
        var abs = RepoPath.NormalizeAbsolute(absolutePath);
        var repo = GitService.DiscoverRepository(abs);

        if (repo is not null)
        {
            _root = repo;
            _relativePath = RelativeOf(repo, abs);
        }
        else if (abs.StartsWith(StorageAccess.ExternalRoot, StringComparison.Ordinal))
        {
            _root = StorageAccess.ExternalRoot;
            _relativePath = RelativeOf(StorageAccess.ExternalRoot, abs);
        }
        else
        {
            _root = abs;
            _relativePath = string.Empty;
        }

        ApplyRepoContext(_root);

        OnPropertyChanged(nameof(RootLabel));
        OnPropertyChanged(nameof(ServerStatus));
        await LoadAsync();
    }

    /// <summary>full 相对 root 的仓库内路径（'/' 分隔；就是 root 本身时返回空串）。</summary>
    private static string RelativeOf(string root, string full)
    {
        if (string.Equals(root, full, StringComparison.Ordinal)) return string.Empty;

        var rel = Path.GetRelativePath(root, full).Replace('\\', '/').Trim('/');
        return rel == "." ? string.Empty : rel;
    }

    protected override bool OnBackButtonPressed()
    {
        if (SheetOverlay.IsVisible)
        {
            Dispatcher.Dispatch(() => _ = CloseSheetAsync());
            return true;
        }

        if (IsSelectionMode)
        {
            Dispatcher.Dispatch(ExitSelection);
            return true;
        }

        // 手机存储里的仓库根也能退一级（退成普通目录视图），不然只能退出 App
        var canGoUpFromRoot = _root.StartsWith(StorageAccess.ExternalRoot, StringComparison.Ordinal)
                              && !string.Equals(_root, StorageAccess.ExternalRoot, StringComparison.Ordinal);

        if (_relativePath.Length == 0 && !canGoUpFromRoot) return base.OnBackButtonPressed();

        Dispatcher.Dispatch(() => _ = GoUpAsync());
        return true;
    }

    // ---------------------------------------------------------------- 新建

    private async void OnNewFabTapped(object? sender, TappedEventArgs e)
    {
        var action = await DisplayActionSheetAsync("新建", "取消", null, "文件", "文件夹");

        if (action == "文件") await CreateFileAsync();
        else if (action == "文件夹") await CreateFolderAsync();
    }

    private async Task CreateFileAsync()
    {
        var name = await DisplayPromptAsync("新建文件", "文件名，可用 src/a.cs 建子目录", "创建", "取消", "untitled.txt");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            await Task.Run(() =>
            {
                var directory = RepoPath.Combine(_root, _relativePath);
                var full = Path.Combine(directory, name.Trim().Replace('\\', '/'));

                var parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                if (!File.Exists(full)) File.WriteAllText(full, string.Empty);
            });
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("创建失败", ex.Message, "好");
        }

        await LoadAsync();
    }

    private async Task CreateFolderAsync() => await CreateFolderAsync(_relativePath);

    private async Task CreateFolderAsync(string insideRelativePath)
    {
        var name = await DisplayPromptAsync("新建文件夹", "文件夹名称", "创建", "取消", "新建文件夹");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            await Task.Run(() => FileOperations.CreateDirectory(_root, insideRelativePath, name));
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("创建失败", ex.Message, "好");
        }

        await LoadAsync();
    }

    /// <summary>长按目录菜单用的单个重命名。</summary>
    private async Task RenameItemAsync(FileItem item)
    {
        var newName = await DisplayPromptAsync("重命名", "新名称", "确定", "取消", item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == item.Name) return;

        try
        {
            await Task.Run(() => FileOperations.Rename(item.FullPath, newName.Trim()));
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("重命名失败", ex.Message, "好");
        }

        await LoadAsync();
    }

    private async Task DeleteItemsAsync(IReadOnlyCollection<FileItem> items)
    {
        if (items.Count == 0) return;

        var confirmed = await this.SafeConfirmAsync("删除",
            $"确定删除 {items.Count} 项？该操作不可撤销。", "删除", "取消");
        if (!confirmed) return;

        try
        {
            await Task.Run(() =>
            {
                foreach (var item in items) FileOperations.Delete(item.FullPath);
            });
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("删除失败", ex.Message, "好");
        }

        await LoadAsync();
    }

    // ------------------------------------------------------------ 浏览位置

    /// <summary>进入手机存储前确保运行时存储权限。Android 12 及以下缺它时 Android/data 会读不到。</summary>
    private async Task<bool> EnsureExternalStorageReadyAsync()
    {
        if (!StorageAccess.NeedsRuntimeStoragePermission) return true;
        if (await StorageAccess.EnsureStoragePermissionAsync()) return true;

        await this.SafeAlertAsync("需要存储权限",
            "Android 12 及以下读取手机存储（含 Android/data）需要「存储 / 文件与媒体」权限，" +
            "请在系统设置中为 Agate 打开后重试。", "好");
        return false;
    }

    private async void OnPhoneStorageTapped(object? sender, TappedEventArgs e)
    {
        if (!StorageAccess.HasAllFilesAccess())
        {
            var go = await this.SafeConfirmAsync("需要「所有文件访问」权限",
                "浏览手机文件需要该权限。\n\n接下来会打开系统设置页，请在列表里找到 Agate 并允许。",
                "去授权", "取消");
            if (!go) return;

            // 记住意图：用户从设置页返回时 OnAppearing 会自动接上
            _pendingPhoneStorage = true;
            StorageAccess.RequestAllFilesAccess();
            return;
        }

        if (!await EnsureExternalStorageReadyAsync()) return;

        if (!StorageAccess.ExternalRootExists())
        {
            await this.SafeAlertAsync("找不到手机存储", $"目录不存在：{StorageAccess.ExternalRoot}", "好");
            return;
        }

        SwitchRoot(StorageAccess.ExternalRoot);
    }

    private async Task ShowBookmarksAsync()
    {
        var builtIn = BookmarkStore.BuiltIn;
        var custom = BookmarkStore.Custom;

        var options = new List<string>();
        foreach (var b in builtIn) options.Add(b.Name);
        foreach (var b in custom) options.Add(b.Name);
        options.Add("+ 添加当前目录为书签");

        var choice = await DisplayActionSheetAsync("快捷书签", "取消", null, options.ToArray());
        if (choice is null) return;

        if (custom.Any(b => b.Name == choice))
        {
            // 打开自定义书签
            var bookmark = custom.FirstOrDefault(b => b.Name == choice);
            if (bookmark is not null && Directory.Exists(bookmark.Path))
                await NavigateToAsync(bookmark.Path);
            return;
        }

        if (choice == "+ 添加当前目录为书签")
        {
            var current = string.IsNullOrEmpty(_relativePath)
                ? _root
                : Path.Combine(_root, _relativePath.Replace('/', Path.DirectorySeparatorChar));

            var label = await DisplayPromptAsync("添加书签", "书签名称", "保存", "取消",
                Path.GetFileName(current.TrimEnd('/', '\\')));
            if (string.IsNullOrWhiteSpace(label)) return;

            BookmarkStore.Add(label, current);
            await this.SafeAlertAsync("已添加", $"书签「{label}」已保存。", "好");
            return;
        }

        // 内置书签
        var target = builtIn.FirstOrDefault(b => b.Name == choice);
        if (target is not null && Directory.Exists(target.Path))
            await NavigateToAsync(target.Path);
        else if (target is not null)
            await this.SafeAlertAsync("目录不存在", target.Path, "好");
    }

    // ---------------------------------------------------------------- Git 抽屉

    private async void OnGitFabTapped(object? sender, TappedEventArgs e)
    {
        // 不做缩放反馈：FAB 带阴影，缩放会每帧重算阴影，低端机上就是一团虚影。
        // 抽屉滑出本身就是最好的反馈。
        await OpenSheetAsync();
    }

    private async Task OpenSheetAsync()
    {
        // 低性能机：直接显示，省掉全屏叠层淡入 + 抽屉位移动画
        if (PerformanceService.IsLowPower)
        {
            SheetOverlay.Opacity = 1;
            SheetPanel.TranslationY = 0;
            SheetOverlay.IsVisible = true;
            await RefreshChangesAsync();
            return;
        }

        var height = SheetPanel.Height > 0 ? SheetPanel.Height : 520;

        // 顺序很关键：先把它摆到屏幕外并设为透明，再显示，然后等布局跑完一帧才启动动画。
        // 直接在 IsVisible=true 的同一帧调 TranslateToAsync，Android 上会因为控件还没完成布局而"瞬移"，看不到过渡。
        SheetOverlay.Opacity = 0;
        SheetPanel.TranslationY = height;
        SheetOverlay.IsVisible = true;

        await Task.Delay(16);

        // 动画和数据加载并行：git 扫描可能要几百毫秒，串行做就会"卡一下才滑出来"。
        var slide = Task.WhenAll(
            SheetOverlay.FadeToAsync(1, 160, Easing.CubicOut),
            SheetPanel.TranslateToAsync(0, 0, 240, Easing.CubicOut));

        await RefreshChangesAsync();
        await slide;
    }

    private async Task CloseSheetAsync()
    {
        if (!SheetOverlay.IsVisible) return;

        if (PerformanceService.IsLowPower)
        {
            SheetOverlay.IsVisible = false;
            return;
        }

        var height = SheetPanel.Height > 0 ? SheetPanel.Height : 520;

        await Task.WhenAll(
            SheetOverlay.FadeToAsync(0, 130, Easing.CubicIn),
            SheetPanel.TranslateToAsync(0, height, 200, Easing.CubicIn));

        SheetOverlay.IsVisible = false;
    }

    private async void OnSheetBackdropTapped(object? sender, TappedEventArgs e) => await CloseSheetAsync();

    private async Task RefreshChangesAsync()
    {
        try
        {
            var changes = await _git.GetWorkingChangesAsync(_root);

            // 批量填充时别把每一行都当成用户手动勾选去 stage，也别发 N 次集合通知
            _suppressStage = true;
            var rows = changes.Select(change =>
            {
                change.IsSelected = true;
                return change;
            }).ToList();
            Changes.ReplaceWith(rows);
            _suppressStage = false;

            ChangeCount = Changes.Count;
            ChangeSummary = Changes.Count == 0 ? "工作区干净" : $"{Changes.Count} 个文件待提交";
        }
        catch (Exception ex)
        {
            _suppressStage = false;
            await this.SafeAlertAsync("读取变更失败", ex.Message, "好");
        }
    }

    private void OnChangeChecked(object? sender, CheckedChangedEventArgs e)
    {
        if (_suppressStage) return;
        if (ItemOf(sender) is not FileItem item || _root.Length == 0) return;

        var stage = e.Value;
        var relativePath = item.RelativePath;

        _ = Task.Run(() =>
        {
            try
            {
                if (stage) _git.StageFile(_root, relativePath);
                else _git.UnstageFile(_root, relativePath);
            }
            catch (Exception)
            {
                // 勾选失败不打断交互，Commit 时会按勾选结果重新 stage。
            }
        });
    }

    private async void OnCommitClicked(object? sender, EventArgs e)
    {
        var message = CommitEntry.Text?.Trim();
        if (string.IsNullOrEmpty(message))
        {
            await this.SafeAlertAsync("缺少提交信息", "请先写一句 Commit message。", "好");
            return;
        }

        var selected = Changes.Where(c => c.IsSelected).Select(c => c.RelativePath).ToList();
        if (selected.Count == 0)
        {
            await this.SafeAlertAsync("没有选中文件", "至少勾选一个文件再提交。", "好");
            return;
        }

        IsLoading = true;
        CommitButton.IsEnabled = false;

        try
        {
            var result = await Task.Run(() => _git.CommitPaths(_root, message, selected));

            await this.SafeAlertAsync(result.Success ? "完成" : "未完成", result.Message, "好");

            if (result.Success)
            {
                CommitEntry.Text = string.Empty;
                BranchName = GitService.GetBranchName(_root);
                await CloseSheetAsync();
            }

            await LoadAsync();
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("提交失败", ex.Message, "好");
        }
        finally
        {
            IsLoading = false;
            CommitButton.IsEnabled = true;
        }
    }

    // ---------------------------------------------------------------- 工具

    private void SetField(ref string field, string value,
        [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(name);
    }
}
