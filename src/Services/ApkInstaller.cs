#if ANDROID
using Android.Content;
using AndroidX.Core.Content;
#endif

namespace Agate.Services;

/// <summary>
/// 安装 APK：Android 8 起除了 manifest 声明 REQUEST_INSTALL_PACKAGES，
/// 还要求用户在系统里为本应用打开「安装未知应用」，两者缺一都会静默失败。
/// </summary>
public static class ApkInstaller
{
    public const string MimeType = "application/vnd.android.package-archive";

    public static bool IsApk(string path)
        => path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否已允许安装未知应用。Android 8 以下恒为 true。</summary>
    public static bool CanInstall()
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return true;

        var context = Android.App.Application.Context;
        return context.PackageManager?.CanRequestPackageInstalls() == true;
#else
        return false;
#endif
    }

    /// <summary>跳到本应用的「安装未知应用」开关页。</summary>
    public static void OpenUnknownSourcesSettings()
    {
#if ANDROID
        var context = Android.App.Application.Context;
        var intent = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
            Android.Net.Uri.Parse("package:" + context.PackageName));
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
#endif
    }

    /// <summary>唤起系统安装器。路径必须是本应用可读的真实文件。</summary>
    public static void Install(string filePath)
    {
#if ANDROID
        var context = Android.App.Application.Context;
        var file = new Java.IO.File(filePath);
        if (!file.Exists())
            throw new FileNotFoundException($"文件不存在：{filePath}");

        var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".fileProvider", file);

        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, MimeType);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
        context.StartActivity(intent);
#else
        throw new PlatformNotSupportedException("仅 Android 支持安装 APK");
#endif
    }
}
