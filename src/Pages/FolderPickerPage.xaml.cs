using System.Collections.ObjectModel;
using Agate.Models;
using Agate.Services;

namespace Agate;

/// <summary>
/// 选一个目录，作为「本地服务 → 部署预览」的网站根目录。
/// 通过 <see cref="Result"/> 回传选中的绝对路径；返回或返回键取消时为 null。
/// </summary>
public partial class FolderPickerPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _result = new();
    private readonly ObservableCollection<FileItem> _items = new();

    private string _path;
    private bool _completed;

    public Task<string?> Result => _result.Task;

    public FolderPickerPage(string startPath)
    {
        InitializeComponent();

        _path = startPath;
        List.ItemsSource = _items;
        _ = LoadAsync();
    }

    protected override bool OnBackButtonPressed()
    {
        Complete(null);
        return base.OnBackButtonPressed();
    }

    private async Task LoadAsync()
    {
        PathLabel.Text = _path;

        try
        {
            var entries = await FileOperations.ListAsync(_path, string.Empty, false);

            _items.Clear();
            foreach (var dir in entries
                         .Where(i => i.IsDirectory)
                         .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
                _items.Add(dir);
        }
        catch (Exception ex)
        {
            AppLog.Error("folder-picker", ex);
            await this.SafeAlertAsync("无法读取目录", ex.Message, "好");
        }
    }

    private async void OnDirTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not BindableObject bindable || bindable.BindingContext is not FileItem item) return;

        _path = item.FullPath;
        await LoadAsync();
    }

    private async void OnUpTapped(object? sender, TappedEventArgs e)
    {
        var parent = Path.GetDirectoryName(_path);
        if (string.IsNullOrEmpty(parent)) return;

        _path = parent;
        await LoadAsync();
    }

    private async void OnConfirmClicked(object? sender, EventArgs e)
    {
        if (_completed) return;

        Complete(_path);
        await Navigation.PopAsync();
    }

    private void Complete(string? path)
    {
        if (_completed) return;

        _completed = true;
        _result.TrySetResult(path);
    }
}
