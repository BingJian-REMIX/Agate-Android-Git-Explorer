using Agate.Cmd;
using Agate.Services;

namespace Agate;

/// <summary>
/// 多实例控制台页面：每个标签是一个独立 ConsoleSession，可各自切换 cmd / bash 语法。
/// 会话运行时状态随页面销毁丢失；命令历史由设置开关决定是否持久化。
/// </summary>
public partial class ConsolePage : ContentPage
{
    private const int MaxDisplayChars = 30_000;
    private const int LowPowerDisplayChars = 8_000;

    private readonly ConsoleSessionManager _manager;
    private ConsoleSession? _current;
    private int _historyCursor = -1;
    private string _draft = string.Empty;

    public ConsolePage(string initialCwd)
    {
        InitializeComponent();

        var history = new CommandHistory(
            AppSettings.KeepCommandHistory,
            () => File.Exists(AppSettings.CommandHistoryFile)
                ? File.ReadAllText(AppSettings.CommandHistoryFile)
                : null,
            text =>
            {
                try { File.WriteAllText(AppSettings.CommandHistoryFile, text); }
                catch (Exception ex) { AppLog.Error("console-history", ex); }
            });

        _manager = new ConsoleSessionManager(DefaultBackendFactory.Create, history);
        CreateTab(initialCwd);
        InputEntry.Loaded += (_, _) => AttachKeyboard();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _manager.SharedHistory.SetPersist(AppSettings.KeepCommandHistory);
    }

    protected override void OnDisappearing()
    {
        Detach(_current);
        base.OnDisappearing();
    }

    // ---------------------------------------------------------------- 标签管理

    private ConsoleSession CreateTab(string cwd)
    {
        var session = _manager.Create(cwd, SyntaxMode.Cmd);
        session.WriteLine($"Agate 控制台 · {session.Title} · {session.Syntax} · {session.Cwd}");
        session.WriteLine("输入 help 查看内建命令；点顶部 + 新建独立会话，点 cmd 切换语法。\n");
        Select(session);
        return session;
    }

    private void Select(ConsoleSession? session)
    {
        Detach(_current);
        _current = session;
        Attach(session);
        RenderTabs();
        RefreshView();
    }

    private void Attach(ConsoleSession? session)
    {
        if (session is null) return;
        session.Output += OnSessionOutput;
        session.Changed += OnSessionChanged;
    }

    private void Detach(ConsoleSession? session)
    {
        if (session is null) return;
        session.Output -= OnSessionOutput;
        session.Changed -= OnSessionChanged;
    }

    private void OnSessionOutput(object? sender, string text)
        => Dispatcher.Dispatch(() => AppendOutput(text));

    private void OnSessionChanged(object? sender, EventArgs e)
        => Dispatcher.Dispatch(() => { RenderTabs(); RefreshView(); });

    private void RenderTabs()
    {
        Tabs.Clear();
        foreach (var s in _manager.Sessions)
        {
            var active = s.Id == _current?.Id;
            var btn = new Button
            {
                Text = $"{s.Title} · {s.Syntax.ToString().ToLowerInvariant()}",
                CommandParameter = s.Id,
                HeightRequest = 34,
                Padding = new Thickness(10, 0),
                CornerRadius = 8,
                FontSize = 11,
                TextColor = active
                    ? Colors.White
                    : (Application.Current?.RequestedTheme == AppTheme.Light ? Color.FromArgb("#14161F") : Color.FromArgb("#E9ECF5")),
                BackgroundColor = active
                    ? Color.FromArgb("#5B4BE0")
                    : (Application.Current?.RequestedTheme == AppTheme.Light ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#161A26"))
            };
            btn.Clicked += OnTabClicked;
            Tabs.Add(btn);
        }
    }

    private void OnTabClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: string id })
            Select(_manager.Get(id));
    }

    private void OnNewTab(object? sender, EventArgs e)
        => CreateTab(_current?.Cwd ?? StorageAccess.ExternalRoot);

    private void OnCloseTab(object? sender, EventArgs e)
    {
        if (_current is null) return;
        var id = _current.Id;
        Select(null);
        _manager.Close(id);

        var next = _manager.Sessions.FirstOrDefault();
        if (next is null) CreateTab(StorageAccess.ExternalRoot);
        else Select(next);
    }

    private void OnToggleSyntax(object? sender, EventArgs e)
    {
        if (_current is null) return;
        var next = _current.Syntax == SyntaxMode.Cmd ? SyntaxMode.Bash : SyntaxMode.Cmd;
        _current.SetSyntax(next);
        _current.WriteLine($"--- 已切换到 {next} 模式，cwd 与历史保持不变 ---\n");
        RenderTabs();
        RefreshView();
    }

    // ---------------------------------------------------------------- 输入输出

    private void OnSendClicked(object? sender, EventArgs e)
        => _ = SendAsync();

    private async Task SendAsync()
    {
        if (_current is null) return;
        var line = InputEntry.Text;
        InputEntry.Text = string.Empty;
        _historyCursor = -1;
        if (string.IsNullOrWhiteSpace(line)) return;

        _current.WriteOutput($"{_current.Cwd}> {line}\n");
        try
        {
            await _current.SendAsync(line);
        }
        catch (Exception ex)
        {
            AppLog.Error("console-exec", ex);
            AppendOutput($"执行出错：{ex.Message}\n");
        }
        RefreshView();
    }

    private void OnHistoryClicked(object? sender, EventArgs e)
        => _ = ShowHistoryAsync();

    // ---------------------------------------------------------------- 历史导航与补全

    private void HistoryPrev()
    {
        var items = _manager.SharedHistory.Items;
        if (items.Count == 0) return;
        if (_historyCursor < 0) { _draft = InputEntry.Text ?? string.Empty; _historyCursor = items.Count; }
        if (_historyCursor > 0)
        {
            _historyCursor--;
            InputEntry.Text = items[_historyCursor];
        }
        InputEntry.CursorPosition = InputEntry.Text.Length;
    }

    private void HistoryNext()
    {
        var items = _manager.SharedHistory.Items;
        if (_historyCursor < 0) return;
        if (_historyCursor + 1 < items.Count)
        {
            _historyCursor++;
            InputEntry.Text = items[_historyCursor];
        }
        else
        {
            _historyCursor = -1;
            InputEntry.Text = _draft;
        }
        InputEntry.CursorPosition = InputEntry.Text.Length;
    }

    private void CompleteInput()
    {
        var text = InputEntry.Text ?? string.Empty;
        var lastSpace = text.LastIndexOf(' ');
        var prefix = lastSpace < 0 ? text : text[(lastSpace + 1)..];
        var head = lastSpace < 0 ? string.Empty : text[..(lastSpace + 1)];

        IEnumerable<string> candidates;
        if (lastSpace < 0)
        {
            candidates = CmdBackend.BuiltinCommands
                .Where(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            try
            {
                candidates = Directory.EnumerateFileSystemEntries(_current?.Cwd ?? string.Empty)
                    .Select(Path.GetFileName)
                    .Where(n => n is not null && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .OfType<string>();
            }
            catch { candidates = Array.Empty<string>(); }
        }

        var list = candidates.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 1)
        {
            InputEntry.Text = head + list[0] + (lastSpace < 0 ? " " : string.Empty);
            InputEntry.CursorPosition = InputEntry.Text.Length;
        }
        else if (list.Count > 1)
        {
            _current?.WriteLine(string.Join("    ", list));
        }
    }

#if ANDROID
    private void AttachKeyboard()
    {
        if (InputEntry.Handler?.PlatformView is Android.Widget.EditText edit)
            edit.SetOnKeyListener(new ConsoleKeyListener(this));
    }

    private sealed class ConsoleKeyListener : Java.Lang.Object, Android.Views.View.IOnKeyListener
    {
        private readonly ConsolePage _page;
        public ConsoleKeyListener(ConsolePage page) => _page = page;

        public bool OnKey(Android.Views.View? v, Android.Views.Keycode keyCode, Android.Views.KeyEvent? e)
        {
            if (e is null || e.Action != Android.Views.KeyEventActions.Down) return false;
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    _page.HistoryPrev();
                    return true;
                case Android.Views.Keycode.DpadDown:
                    _page.HistoryNext();
                    return true;
                case Android.Views.Keycode.Tab:
                    _page.CompleteInput();
                    return true;
                default:
                    return false;
            }
        }
    }
#else
    private void AttachKeyboard() { }
#endif

    private async Task ShowHistoryAsync()
    {
        var items = _manager.SharedHistory.Items;
        if (items.Count == 0)
        {
            await this.SafeAlertAsync("命令历史", "还没有执行过命令。", "好");
            return;
        }

        var recent = items.TakeLast(10).Reverse().ToArray();
        var choice = await DisplayActionSheetAsync("命令历史（点选填入）", "取消", null, recent);
        if (!string.IsNullOrEmpty(choice)) InputEntry.Text = choice;
    }

    private void AppendOutput(string text)
    {
        OutputLabel.Text += text;
        var limit = PerformanceService.IsLowPower ? LowPowerDisplayChars : MaxDisplayChars;
        if (OutputLabel.Text.Length > limit)
            OutputLabel.Text = OutputLabel.Text[^limit..];

        _ = OutputScroll.ScrollToAsync(OutputLabel, ScrollToPosition.End, false);
    }

    private void RefreshView()
    {
        if (_current is null) return;
        SyntaxButton.Text = _current.Syntax.ToString().ToLowerInvariant();
        CwdLabel.Text = $"{_current.Title} · {_current.Cwd}";
        var buffer = _current.GetBuffer();
        var limit = PerformanceService.IsLowPower ? LowPowerDisplayChars : MaxDisplayChars;
        OutputLabel.Text = buffer.Length > limit ? buffer[^limit..] : buffer;
        RenderTabs();
        _ = OutputScroll.ScrollToAsync(OutputLabel, ScrollToPosition.End, false);
    }
}
