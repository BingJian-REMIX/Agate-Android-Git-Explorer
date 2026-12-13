using System.Collections.ObjectModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Agate.Models;
using Agate.Services;

namespace Agate;

/// <summary>
/// Git 操作中心：拉取 / 推送 / rebase 现场控制 / 分支 / 提交历史 / 危险操作。
/// 主界面的抽屉只放最常用的「提交」，其余都收在这里，避免下拉菜单越堆越长。
/// </summary>
public partial class GitOpsPage : ContentPage
{
    private readonly string _repoRoot;
    private readonly GitService _git = new();
    private bool _busy;

    public ObservableCollection<BranchInfo> Branches { get; } = new();
    public ObservableCollection<CommitInfo> Commits { get; } = new();

    public GitOpsPage(string repoRoot)
    {
        InitializeComponent();

        _repoRoot = repoRoot;
        BindingContext = this;

        _ = ReloadAsync();
    }

    private async void OnBackTapped(object? sender, TappedEventArgs e) => await Navigation.PopAsync();

    // ---------------------------------------------------------------- 状态

    private async Task ReloadAsync()
    {
        try
        {
            var branches = await _git.ListBranchesAsync(_repoRoot);
            var commits = await _git.GetHistoryAsync(_repoRoot);

            Branches.Clear();
            foreach (var branch in branches) Branches.Add(branch);

            Commits.Clear();
            foreach (var commit in commits) Commits.Add(commit);

            var current = branches.FirstOrDefault(b => b.IsCurrent);
            BranchLabel.Text = current?.Name ?? "—";
            UpstreamLabel.Text = current is null
                ? string.Empty
                : string.IsNullOrWhiteSpace(current.Upstream)
                    ? "没有上游分支 · 推送一次即可建立"
                    : $"↑ {current.Upstream}";

            BranchEmptyLabel.IsVisible = Branches.Count == 0;
            HistoryEmptyLabel.IsVisible = Commits.Count == 0;
            HistoryCountLabel.Text = Commits.Count == 0 ? string.Empty : $"最近 {Commits.Count} 条";

            RebasePanel.IsVisible = await Task.Run(() => _git.IsRebaseInProgress(_repoRoot));
        }
        catch (Exception ex)
        {
            AppLog.Error("git-ops-reload", ex);
            await this.SafeAlertAsync("读取仓库失败", ex.Message, "好");
        }
    }

    /// <summary>统一执行一个 Git 操作：转圈、弹结果、刷新页面状态。</summary>
    private async Task RunAsync(string title, Func<Task<GitOpResult>> operation)
    {
        if (_busy) return;

        _busy = true;
        BusyIndicator.IsVisible = true;
        BusyIndicator.IsRunning = true;

        try
        {
            var result = await operation();
            await this.SafeAlertAsync(result.Success ? title : $"{title}未完成", result.Message, "好");
        }
        catch (Exception ex)
        {
            AppLog.Error("git-ops", ex);
            await this.SafeAlertAsync(title, ex.Message, "好");
        }
        finally
        {
            _busy = false;
            BusyIndicator.IsRunning = false;
            BusyIndicator.IsVisible = false;

            await ReloadAsync();
        }
    }

    // ---------------------------------------------------------------- 同步

    private async void OnPullRebaseClicked(object? sender, EventArgs e)
        => await RunAsync("拉取（rebase）", () => _git.PullAsync(_repoRoot, PullStrategy.Rebase));

    private async void OnPullMergeClicked(object? sender, EventArgs e)
    {
        var merge = await this.SafeConfirmAsync("拉取（merge）",
            "merge 会在需要时生成一个合并提交。如果只想让历史保持线性，用 rebase 更合适。",
            "merge 拉取", "取消");
        if (!merge) return;

        await RunAsync("拉取（merge）", () => _git.PullAsync(_repoRoot, PullStrategy.Merge));
    }

    private async void OnFetchClicked(object? sender, EventArgs e)
        => await RunAsync("抓取", () => _git.FetchAsync(_repoRoot));

    private async void OnPushClicked(object? sender, EventArgs e)
        => await RunAsync("推送", () => _git.PushAsync(_repoRoot));

    private async void OnForcePushClicked(object? sender, EventArgs e)
    {
        var confirmed = await this.SafeConfirmAsync("强制推送",
            $"用本地「{BranchLabel.Text}」的历史覆盖远端同名分支。\n\n远端多出来的提交会从分支上消失，只有在确定没有别人往这个分支推过时才用。",
            "强制推送", "取消");
        if (!confirmed) return;

        await RunAsync("强制推送", () => _git.PushAsync(_repoRoot, force: true));
    }

    // ---------------------------------------------------------------- rebase

    private async void OnContinueRebaseClicked(object? sender, EventArgs e)
        => await RunAsync("继续 rebase", () => _git.ContinueRebaseAsync(_repoRoot));

    private async void OnAbortRebaseClicked(object? sender, EventArgs e)
    {
        var confirmed = await this.SafeConfirmAsync("中止 rebase",
            "回到 rebase 开始前的状态，期间解决冲突所做的修改会一并撤销。", "中止", "取消");
        if (!confirmed) return;

        await RunAsync("中止 rebase", () => _git.AbortRebaseAsync(_repoRoot));
    }

    // ---------------------------------------------------------------- 分支

    private async void OnNewBranchClicked(object? sender, EventArgs e)
    {
        var name = await DisplayPromptAsync("新建分支", "基于当前提交创建，并立即切换过去",
            "创建", "取消", "例如 feature/login", maxLength: 64);
        if (string.IsNullOrWhiteSpace(name)) return;

        await RunAsync("新建分支", () => _git.CreateBranchAsync(_repoRoot, name, switchTo: true));
    }

    private async void OnBranchTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not BindableObject bindable || bindable.BindingContext is not BranchInfo branch) return;

        var options = new List<string>();
        if (!branch.IsCurrent) options.Add("切换到此分支");
        options.Add("复制分支名");
        if (!branch.IsRemote) options.Add("删除此分支");

        var choice = await DisplayActionSheetAsync(branch.Name, "取消", null, options.ToArray());

        switch (choice)
        {
            case "切换到此分支":
                await RunAsync("切换分支", () => _git.SwitchBranchAsync(_repoRoot, branch.Name));
                break;

            case "复制分支名":
                await Clipboard.Default.SetTextAsync(branch.Name);
                await this.SafeAlertAsync("已复制", branch.Name, "好");
                break;

            case "删除此分支":
                var confirmed = await this.SafeConfirmAsync("删除分支",
                    $"删除本地分支「{branch.Name}」。\n\n只删分支指针，提交还在 reflog 里，但界面上找不回来了。",
                    "删除", "取消");
                if (!confirmed) return;

                await RunAsync("删除分支", () => _git.DeleteBranchAsync(_repoRoot, branch.Name));
                break;
        }
    }

    // ---------------------------------------------------------------- 历史

    private async void OnAllHistoryTapped(object? sender, TappedEventArgs e)
        => await Navigation.PushAsync(new CommitHistoryPage(_repoRoot));

    private async void OnCommitTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not BindableObject bindable || bindable.BindingContext is not CommitInfo commit) return;

        var choice = await DisplayActionSheetAsync($"{commit.ShortSha} · {commit.Summary}", "取消", null,
            "查看详情", "复制完整 SHA", "复制提交信息");

        switch (choice)
        {
            case "查看详情":
                await Navigation.PushAsync(new CommitDetailPage(_repoRoot, commit.Sha, commit.Summary));
                break;

            case "复制完整 SHA":
                await Clipboard.Default.SetTextAsync(commit.Sha);
                await this.SafeAlertAsync("已复制", commit.Sha, "好");
                break;

            case "复制提交信息":
                await Clipboard.Default.SetTextAsync($"{commit.ShortSha} {commit.Summary}");
                await this.SafeAlertAsync("已复制", $"{commit.ShortSha} {commit.Summary}", "好");
                break;
        }
    }

    // ---------------------------------------------------------------- 危险操作

    private async void OnDiscardClicked(object? sender, EventArgs e)
    {
        var confirmed = await this.SafeConfirmAsync("丢弃改动",
            "把所有已跟踪文件恢复到最后一次提交的状态。\n\n这些修改无法找回（未跟踪的新文件不受影响）。",
            "丢弃", "取消");
        if (!confirmed) return;

        await RunAsync("丢弃改动", () => _git.DiscardChangesAsync(_repoRoot));
    }

    private async void OnUndoCommitClicked(object? sender, EventArgs e)
    {
        var confirmed = await this.SafeConfirmAsync("撤销上次提交",
            "只把提交本身撤掉，改动会退回暂存区，文件内容不受影响。", "撤销", "取消");
        if (!confirmed) return;

        await RunAsync("撤销上次提交", () => _git.UndoLastCommitAsync(_repoRoot));
    }
}
