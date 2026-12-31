namespace Agate.Services;

/// <summary>App 级持久化设置：GitHub Token、主题、服务器端口。基于 Preferences（Android 上等价 SharedPreferences）。</summary>
public static class AppSettings
{
    private const string KeyTheme = "theme";
    private const string KeyPort = "server_port";

    public static AppTheme Theme
    {
        get
        {
            var stored = Preferences.Default.Get(KeyTheme, "system");
            return stored switch
            {
                "light" => AppTheme.Light,
                "dark" => AppTheme.Dark,
                _ => AppTheme.Unspecified
            };
        }
        set
        {
            var key = value switch
            {
                AppTheme.Light => "light",
                AppTheme.Dark => "dark",
                _ => "system"
            };
            Preferences.Default.Set(KeyTheme, key);

            if (Application.Current is not null)
                Application.Current.UserAppTheme = value;
        }
    }

    public static int ServerPort
    {
        get => Preferences.Default.Get(KeyPort, 8080);
        set => Preferences.Default.Set(KeyPort, value);
    }

    // ---------------------------------------------------------------- 提交与推送策略

    private const string KeyAutoPush = "push_auto";
    private const string KeyForcePush = "push_force";
    private const string KeyPullStrategy = "push_pull";

    /// <summary>提交后是否自动推送。关掉后只做本地提交。</summary>
    public static bool AutoPush
    {
        get => Preferences.Default.Get(KeyAutoPush, true);
        set => Preferences.Default.Set(KeyAutoPush, value);
    }

    /// <summary>是否强制推送（覆盖远端分支）。默认关闭。</summary>
    public static bool ForcePush
    {
        get => Preferences.Default.Get(KeyForcePush, false);
        set => Preferences.Default.Set(KeyForcePush, value);
    }

    /// <summary>推送前是否先拉取，以及用 rebase 还是 merge。</summary>
    public static PullStrategy PullBeforePush
    {
        get => (PullStrategy)Preferences.Default.Get(KeyPullStrategy, (int)PullStrategy.None);
        set => Preferences.Default.Set(KeyPullStrategy, (int)value);
    }

    /// <summary>把当前设置同步到 GitService。改完设置或启动时调用。</summary>
    public static void ApplyPushPolicy()
        => GitService.Policy = new GitPushPolicy(AutoPush, ForcePush, PullBeforePush);

    // ---------------------------------------------------------------- 性能档位

    private const string KeyPerfMode = "perf_mode";

    /// <summary>auto（自动检测）/ low（低性能模式）/ full（完整效果）。</summary>
    public static string PerformanceMode
    {
        get => PerformanceService.Mode;
        set => PerformanceService.Mode = value;
    }

    // ---------------------------------------------------------------- 控制台

    private const string KeyKeepHistory = "console_keep_history";
    private const string KeyPtyHost = "console_pty_host";

    /// <summary>是否保留控制台命令历史（会话运行时状态始终随进程退出丢失）。</summary>
    public static bool KeepCommandHistory
    {
        get => Preferences.Default.Get(KeyKeepHistory, true);
        set => Preferences.Default.Set(KeyKeepHistory, value);
    }

    public static string CommandHistoryFile => Path.Combine(FileSystem.AppDataDirectory, "console_history.txt");

    /// <summary>bash 模式首选 PTY 宿主：""=自动、shizuku、termux。</summary>
    public static string PreferredPtyHost
    {
        get => Preferences.Default.Get(KeyPtyHost, string.Empty);
        set
        {
            Preferences.Default.Set(KeyPtyHost, value);
            Agate.Cmd.DefaultBackendFactory.PreferredHost = value switch
            {
                "shizuku" => Agate.Cmd.DefaultBackendFactory.RegisteredHosts.FirstOrDefault(h => h.Name == "Shizuku shell"),
                "termux" => Agate.Cmd.DefaultBackendFactory.RegisteredHosts.FirstOrDefault(h => h.Name == "Termux PTY"),
                _ => null
            };
        }
    }

    // ---------------------------------------------------------------- GitHub Token

    /// <summary>读 GitHub Token。SecureStorage 在部分设备上可能不可用，读失败返回 null 而非抛异常。</summary>
    public static async Task<string?> GetGitHubTokenAsync()
    {
        try { return await SecureStorage.Default.GetAsync("github_token"); }
        catch (Exception ex) { AppLog.Error("secure-read", ex); return null; }
    }

    public static async Task SetGitHubTokenAsync(string? token)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(token)) SecureStorage.Default.Remove("github_token");
            else await SecureStorage.Default.SetAsync("github_token", token.Trim());
        }
        catch (Exception ex) { AppLog.Error("secure-write", ex); }
    }
}
