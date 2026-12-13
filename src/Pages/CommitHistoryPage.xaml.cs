using System.Collections.ObjectModel;
using Agate.Services;

namespace Agate;

/// <summary>
/// 完整的提交历史：一次 60 条，滚到底自动续下一批。
/// 点任意一条进 <see cref="CommitDetailPage"/> 看它改了哪些文件。
/// </summary>
public partial class CommitHistoryPage : ContentPage
{
    private const int PageSize = 60;

    private readonly string _repoRoot;
    private readonly GitService _git = new();

    private bool _loading;
    private bool _exhausted;

    public ObservableCollection<CommitInfo> Commits { get; } = new();

    public CommitHistoryPage(string repoRoot)
    {
        InitializeComponent();

        _repoRoot = repoRoot;
        BindingContext = this;

        try { BranchLabel.Text = GitService.GetBranchName(repoRoot); }
        catch (Exception ex) { AppLog.Error("history-branch", ex); }

        _ = LoadMoreAsync();
    }

    private async void OnBackTapped(object? sender, TappedEventArgs e) => await Navigation.PopAsync();

    private async Task LoadMoreAsync()
    {
        if (_loading || _exhausted) return;

        _loading = true;
        FooterSpinner.IsVisible = true;
        FooterSpinner.IsRunning = true;

        try
        {
            var batch = await _git.GetHistoryAsync(_repoRoot, PageSize, Commits.Count);

            foreach (var commit in batch) Commits.Add(commit);

            if (batch.Count < PageSize)
            {
                _exhausted = true;
                FooterLabel.Text = Commits.Count == 0 ? string.Empty : "已经到底了";
            }
            else
            {
                FooterLabel.Text = string.Empty;
            }

            CountLabel.Text = Commits.Count == 0 ? string.Empty : $"{Commits.Count} 条";
        }
        catch (Exception ex)
        {
            AppLog.Error("history-load", ex);
            _exhausted = true;
            await this.SafeAlertAsync("读取历史失败", ex.Message, "好");
        }
        finally
        {
            _loading = false;
            FooterSpinner.IsRunning = false;
            FooterSpinner.IsVisible = false;

            // 首屏不满一屏时不会再触发 Threshold，补一次
            if (!_exhausted && Commits.Count < 12) _ = LoadMoreAsync();
        }
    }

    private void OnRemainingItemsThresholdReached(object? sender, EventArgs e) => _ = LoadMoreAsync();

    private async void OnCommitTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not BindableObject bindable || bindable.BindingContext is not CommitInfo commit) return;

        await Navigation.PushAsync(new CommitDetailPage(_repoRoot, commit.Sha, commit.Summary));
    }
}
