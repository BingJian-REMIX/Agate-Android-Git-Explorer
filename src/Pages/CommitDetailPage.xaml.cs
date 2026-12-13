using System.Collections.ObjectModel;
using Agate.Services;

namespace Agate;

/// <summary>
/// 单次提交的详情：完整 message + 该提交改动的文件清单。
/// 点文件看这次提交对它的 diff（不是工作区 diff）。
/// </summary>
public partial class CommitDetailPage : ContentPage
{
    private readonly string _repoRoot;
    private readonly string _sha;
    private readonly GitService _git = new();

    public ObservableCollection<CommitFileChange> Files { get; } = new();

    public CommitDetailPage(string repoRoot, string sha, string? summary = null)
    {
        InitializeComponent();

        _repoRoot = repoRoot;
        _sha = sha;
        BindingContext = this;

        ShaLabel.Text = sha.Length >= 7 ? sha[..7] : sha;
        if (!string.IsNullOrWhiteSpace(summary)) SummaryLabel.Text = summary;

        _ = LoadAsync();
    }

    private async void OnBackTapped(object? sender, TappedEventArgs e) => await Navigation.PopAsync();

    private async Task LoadAsync()
    {
        try
        {
            var detail = await _git.GetCommitDetailAsync(_repoRoot, _sha);
            if (detail is null)
            {
                FilesEmptyLabel.Text = "找不到这次提交（可能已被丢弃或仓库被重置）";
                FilesEmptyLabel.IsVisible = true;
                return;
            }

            ShaLabel.Text = detail.ShortSha;
            SummaryLabel.Text = detail.Summary;

            // 单行提交（如 "init: seed test repo"）的 message 就是 summary，
            // 原样再显示一遍等于同一句话出现两次。
            var message = detail.Message ?? string.Empty;
            var duplicate = message.Length == 0 || message.Trim() == detail.Summary.Trim();
            MessageLabel.Text = duplicate ? string.Empty : message;
            MessageLabel.IsVisible = !duplicate;

            MetaLabel.Text = string.IsNullOrWhiteSpace(detail.AuthorEmail)
                ? $"{detail.Author} · {detail.When}"
                : $"{detail.Author} <{detail.AuthorEmail}> · {detail.When}";

            Files.Clear();
            foreach (var file in detail.Files) Files.Add(file);

            FileCountLabel.Text = $"{detail.Files.Count} 个文件";
            FilesEmptyLabel.IsVisible = detail.Files.Count == 0;
        }
        catch (Exception ex)
        {
            AppLog.Error("commit-detail", ex);
            await this.SafeAlertAsync("读取提交失败", ex.Message, "好");
        }
    }

    private async void OnFileTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not BindableObject bindable || bindable.BindingContext is not CommitFileChange change) return;

        try
        {
            var diff = await _git.GetCommitFileDiffAsync(_repoRoot, _sha, change.Path);
            if (string.IsNullOrWhiteSpace(diff))
            {
                await this.SafeAlertAsync("没有文本差异",
                    "这个文件是二进制，或改动不足以生成文本 diff。", "好");
                return;
            }

            await Navigation.PushAsync(new DiffPage(change.Path, diff, $"{ShaLabel.Text} · {change.Letter}"));
        }
        catch (Exception ex)
        {
            AppLog.Error("commit-file-diff", ex);
            await this.SafeAlertAsync("读取差异失败", ex.Message, "好");
        }
    }
}
