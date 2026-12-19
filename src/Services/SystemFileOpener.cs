#if ANDROID
using Android.Content;
#endif
using Microsoft.Maui.Storage;

namespace Agate.Services;

/// <summary>
/// 打开内置预览不支持的扩展名：直接唤起系统原生应用选择器，
/// 由系统列出能处理该文件的应用（不再弹内置「打开方式」面板）。
/// </summary>
public static class SystemFileOpener
{
    public static Task OpenAsync(string filePath)
    {
#if ANDROID
        OpenWithChooser(filePath);
        return Task.CompletedTask;
#else
        return Launcher.Default.OpenAsync(new OpenFileRequest(Path.GetFileName(filePath), new ReadOnlyFile(filePath)));
#endif
    }

#if ANDROID
    /// <summary>优先按后缀查 MIME；无后缀或系统不认识时用 */* 让选择器尽量列全。</summary>
    private static string ResolveMimeType(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        if (!string.IsNullOrEmpty(extension))
        {
            var mime = Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension(
                extension.TrimStart('.').ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(mime)) return mime!;
        }
        return "*/*";
    }

    /// <summary>经 FileProvider 暴露成 content://；路径不在暴露范围内时复制到缓存目录再暴露。</summary>
    private static Android.Net.Uri CreateContentUri(string filePath)
    {
        var context = Android.App.Application.Context;
        var authority = context.PackageName + ".fileProvider";
        try
        {
            return AndroidX.Core.Content.FileProvider.GetUriForFile(context, authority, new Java.IO.File(filePath))
                ?? throw new InvalidOperationException("无法为文件生成 content:// 地址");
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            var name = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(name)) name = "file";
            var copyPath = Path.Combine(FileSystem.CacheDirectory, "openwith", name);
            Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
            File.Copy(filePath, copyPath, overwrite: true);
            return AndroidX.Core.Content.FileProvider.GetUriForFile(context, authority, new Java.IO.File(copyPath))
                ?? throw new InvalidOperationException("无法为缓存副本生成 content:// 地址");
        }
    }

    private static void OpenWithChooser(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"文件不存在：{filePath}");

        var context = Android.App.Application.Context;
        var uri = CreateContentUri(filePath);
        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, ResolveMimeType(filePath));
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        intent.ClipData = ClipData.NewRawUri(Path.GetFileName(filePath), uri);

        var chooser = Intent.CreateChooser(intent, "打开方式")
            ?? throw new InvalidOperationException("无法唤起应用选择器");
        chooser.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
        context.StartActivity(chooser);
    }
#endif
}
