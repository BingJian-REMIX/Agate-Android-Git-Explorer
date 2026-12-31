using Agate.Cmd;
using Agate.Services;

namespace Agate;

public partial class SettingsPage : ContentPage
{
    public SettingsPage()
    {
        InitializeComponent();

        ThemePicker.SelectedIndex = AppSettings.Theme switch
        {
            AppTheme.Light => 1,
            AppTheme.Dark => 2,
            _ => 0
        };

        PortEntry.Text = AppSettings.ServerPort.ToString();

        AutoPushSwitch.IsToggled = AppSettings.AutoPush;
        ForcePushSwitch.IsToggled = AppSettings.ForcePush;
        PullPicker.SelectedIndex = (int)AppSettings.PullBeforePush;
        PerfPicker.SelectedIndex = AppSettings.PerformanceMode switch
        {
            "low" => 1,
            "full" => 2,
            _ => 0
        };
        RefreshPerfStatus();
        RefreshShizukuDesc();
        KeepHistorySwitch.IsToggled = AppSettings.KeepCommandHistory;
        PtyHostPicker.SelectedIndex = AppSettings.PreferredPtyHost switch
        {
            "shizuku" => 1,
            "termux" => 2,
            _ => 0
        };
        RefreshPtyStatus();
    }

    private void OnKeepHistoryToggled(object? sender, ToggledEventArgs e)
        => AppSettings.KeepCommandHistory = e.Value;

    private void OnPtyHostChanged(object? sender, EventArgs e)
    {
        if (PtyHostPicker.SelectedIndex < 0) return;
        AppSettings.PreferredPtyHost = PtyHostPicker.SelectedIndex switch
        {
            1 => "shizuku",
            2 => "termux",
            _ => string.Empty
        };
        RefreshPtyStatus();
    }

    private void RefreshPtyStatus()
    {
        var hosts = DefaultBackendFactory.RegisteredHosts;
        PtyStatusLabel.Text = hosts.Count == 0
            ? "PTY 宿主尚未初始化。"
            : string.Join('\n', hosts.Select(h =>
            {
                var reason = h.UnavailableReason;
                return reason is null ? $"{h.Name}：就绪" : $"{h.Name}：{reason}";
            }));
    }

    private async void OnCopyBridgeScript(object? sender, EventArgs e)
    {
        try
        {
            await using var stream = await FileSystem.OpenAppPackageFileAsync("agate-pty-bridge.py");
            using var reader = new StreamReader(stream);
            var script = await reader.ReadToEndAsync();
            await Clipboard.Default.SetTextAsync(script);
            await this.SafeAlertAsync("已复制 Termux 桥脚本",
                "在 Termux 中保存为 ~/agate-pty-bridge.py 后执行：\n\n" +
                "python3 ~/agate-pty-bridge.py\n\n" +
                "保持 Termux 窗口常驻，控制台切到 bash 即可连接 127.0.0.1:8099。", "好");
        }
        catch (Exception ex)
        {
            AppLog.Error("bridge-script", ex);
            await this.SafeAlertAsync("复制失败", ex.Message, "好");
        }
    }

    /// <summary>Android 10 及以下没有 Android/data 的 FUSE 封锁，不该引导用户装 Shizuku。</summary>
    private void RefreshShizukuDesc()
        => ShizukuDescLabel.Text = ShellAccess.IsOsRestricted
            ? "Android/data 与 Android/obb 从 Android 11 起禁止第三方应用访问。装上 Shizuku 并授权后，Agate 可以借它的 shell 身份读写这两个目录。"
            : "Android 10 及以下授予「存储 / 文件与媒体」权限后即可直接读写 Android/data 与 Android/obb，无需 Shizuku；Android 11 起才需要。";

    private void RefreshPerfStatus()
        => PerfStatusLabel.Text = PerformanceService.Reason;

    private void OnPerfModeChanged(object? sender, EventArgs e)
    {
        if (PerfPicker.SelectedIndex < 0) return;
        AppSettings.PerformanceMode = PerfPicker.SelectedIndex switch
        {
            1 => "low",
            2 => "full",
            _ => "auto"
        };
        RefreshPerfStatus();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        RefreshTokenSummary();
        await RefreshShizukuStatusAsync();
    }

    private void RefreshTokenSummary()
    {
        var credentials = CredentialStore.Load();
        TokenCountLabel.Text = credentials.Count == 0
            ? "尚未保存任何 Token（公开仓库可匿名推送）"
            : $"已保存 {credentials.Count} 条：" + string.Join("、", credentials.Select(c => c.DisplayName));
    }

    private async void OnManageTokensClicked(object? sender, EventArgs e)
    {
        await Navigation.PushAsync(new TokenManagerPage());
    }

    private void OnAutoPushToggled(object? sender, ToggledEventArgs e)
    {
        AppSettings.AutoPush = e.Value;
        AppSettings.ApplyPushPolicy();
    }

    private void OnForcePushToggled(object? sender, ToggledEventArgs e)
    {
        AppSettings.ForcePush = e.Value;
        AppSettings.ApplyPushPolicy();
    }

    private void OnPullStrategyChanged(object? sender, EventArgs e)
    {
        if (PullPicker.SelectedIndex < 0) return;
        AppSettings.PullBeforePush = (PullStrategy)PullPicker.SelectedIndex;
        AppSettings.ApplyPushPolicy();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (ThemePicker.SelectedIndex < 0) return;

        AppSettings.Theme = ThemePicker.SelectedIndex switch
        {
            1 => AppTheme.Light,
            2 => AppTheme.Dark,
            _ => AppTheme.Unspecified
        };
    }

    private async void OnSavePortClicked(object? sender, EventArgs e)
    {
        if (!int.TryParse(PortEntry.Text?.Trim(), out var port) || port is < 1024 or > 65535)
        {
            await this.SafeAlertAsync("端口无效", "请输入 1024–65535 之间的端口号。", "好");
            return;
        }

        AppSettings.ServerPort = port;
        await this.SafeAlertAsync("已保存", $"服务器端口设为 {port}。", "好");
    }

    private async void OnNetworkStorageClicked(object? sender, EventArgs e)
    {
        await Navigation.PushAsync(new NetworkStoragePage());
    }

    private async void OnRefreshShizukuClicked(object? sender, EventArgs e) => await RefreshShizukuStatusAsync();

    private async void OnRequestShizukuClicked(object? sender, EventArgs e)
    {
        try
        {
            var state = await ShellAccess.GetStateAsync();

            if (state == ShellState.Unavailable)
            {
                var go = await this.SafeConfirmAsync("需要 Shizuku",
                    "Shizuku 是一个用 adb / root 启动的常驻服务，装好并启动后本应用才能申请 shell 权限。\n\n" +
                    "要到官网下载页看看吗？",
                    "了解 Shizuku", "取消");
                if (go) await Launcher.Default.OpenAsync("https://shizuku.rikka.app/");
                return;
            }

            if (state == ShellState.Ready)
            {
                await this.SafeAlertAsync("已就绪", "Agate 已获得 Shizuku 的 shell 权限，可以直接浏览 Android/data 了。", "好");
                await RefreshShizukuStatusAsync();
                return;
            }

            if (await ShellAccess.RequestPermissionAsync())
            {
                await RefreshShizukuStatusAsync();
                await this.SafeAlertAsync("已授权", "现在可以浏览 Android/data 与 Android/obb 了。", "好");
            }
            else
            {
                await this.SafeAlertAsync("未获得授权", "没有拿到 Shizuku 权限，可以稍后在 Shizuku 应用里为 Agate 手动打开。", "好");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("shizuku-settings", ex);
            await this.SafeAlertAsync("操作失败", ex.Message, "好");
        }
    }

    /// <summary>把 Shizuku 状态写进设置页那一行；非 Android 直接说明不可用。</summary>
    private async Task RefreshShizukuStatusAsync()
    {
        try
        {
            if (!ShellAccess.IsAndroid)
            {
                ShizukuStatusLabel.Text = "当前平台不需要（仅 Android 受限目录才用得到）";
                return;
            }

            var state = await ShellAccess.GetStateAsync();
            ShizukuStatusLabel.Text = state switch
            {
                ShellState.Ready => $"可用 · 服务版本 {await ShellAccess.GetServiceVersionAsync()} · uid {await ShellAccess.GetShellUidAsync()}",
                ShellState.NoPermission => "已安装 Shizuku，但 Agate 还没拿到授权",
                _ => "未检测到 Shizuku（未安装，或服务没启动）"
            };
        }
        catch (Exception ex)
        {
            AppLog.Error("shizuku-status", ex);
            ShizukuStatusLabel.Text = "检测失败：" + ex.Message;
        }
    }

    private async void OnClearTrashClicked(object? sender, EventArgs e)
    {
        if (!TrashService.Roots.Any(Directory.Exists))
        {
            await this.SafeAlertAsync("回收站为空", "没有需要清理的内容。", "好");
            return;
        }

        var confirmed = await this.SafeConfirmAsync("清理回收站",
            "将删除本应用回收站里的所有文件，此操作不可撤销。", "清理", "取消");
        if (!confirmed) return;

        try
        {
            await Task.Run(() => TrashService.Clear());
            await this.SafeAlertAsync("完成", "回收站已清空。", "好");
        }
        catch (Exception ex)
        {
            await this.SafeAlertAsync("清理失败", ex.Message, "好");
        }
    }
}
