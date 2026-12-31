using Microsoft.Maui.Storage;

namespace Agate.Services;

/// <summary>
/// 回收站：删除先移入本应用回收站，而不是直接物理删除。
///
/// 关键坑：App 私有目录 /data/user/0/... 和手机存储 /storage/emulated/0/... 属于不同挂载点，
/// 跨挂载点调用 Directory.Move / File.Move 会失败（EXDEV / EPERM），表现为「文件夹删不掉」。
/// 因此给手机存储里的项目准备同卷的外部回收站（Android/data/&lt;本应用&gt;/files/.trash）；
/// 万一 rename 仍被 FUSE 拒绝（跨应用目录等），再回退为「逐项复制 + 删除源」。
/// </summary>
public static class TrashService
{
    /// <summary>手机存储同卷回收站（Android 上在应用外部私有目录，其余平台为临时目录）。</summary>
    public static string ExternalRoot
    {
        get
        {
#if ANDROID
            var dir = Android.App.Application.Context.GetExternalFilesDir(".trash")?.AbsolutePath;
            if (!string.IsNullOrEmpty(dir)) return dir!;
#endif
            return Path.Combine(FileSystem.CacheDirectory, ".agate_trash");
        }
    }

    /// <summary>应用私有目录回收站（沙盒内项目用这个）。</summary>
    public static string PrivateRoot => Path.Combine(FileSystem.AppDataDirectory, ".trash");

    /// <summary>所有可能的回收站根目录（用于「清理回收站」）。</summary>
    public static IEnumerable<string> Roots
    {
        get
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { PrivateRoot, ExternalRoot })
                if (seen.Add(root)) yield return root;
        }
    }

    public static async Task MoveToTrashAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        var isDir = Directory.Exists(path);
        if (!isDir && !File.Exists(path)) return;

        var root = PickRoot(path);
        Directory.CreateDirectory(root);
        var target = UniqueTarget(root, path);

        try
        {
            if (isDir) Directory.Move(path, target);
            else File.Move(path, target);
            return;
        }
        catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
        {
            // 跨卷 / FUSE 拒绝 rename：先退化为「复制到回收站 + 删除源」
            try
            {
                if (isDir)
                {
                    CopyDirectory(path, target);
                    Directory.Delete(path, recursive: true);
                }
                else
                {
                    File.Copy(path, target, overwrite: true);
                    File.Delete(path);
                }
                return;
            }
            catch (Exception copyEx)
            {
                // 受限目录（Android/data、obb）：若 Shizuku 已就绪，借 shell 身份 mv 进同卷回收站
                if (ShellAccess.IsRestricted(path) && await ShellAccess.GetStateAsync() == ShellState.Ready)
                {
                    var (ok, err) = await ShellAccess.RenameAsync(path, target);
                    if (ok) return;

                    throw new IOException(
                        $"移入回收站失败：{moveEx.Message}；复制回退失败：{copyEx.Message}；shell 移动失败：{err}",
                        copyEx);
                }

                throw new IOException(
                    $"移入回收站失败：{moveEx.Message}；回退复制删除也失败：{copyEx.Message}",
                    copyEx);
            }
        }
    }

    /// <summary>清空两端回收站，单个根失败不影响另一个。</summary>
    public static void Clear()
    {
        Exception? first = null;
        foreach (var root in Roots)
        {
            if (!Directory.Exists(root)) continue;
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) { first ??= ex; }
        }
        if (first is not null) throw first;
    }

    private static string PickRoot(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("/sdcard/", StringComparison.OrdinalIgnoreCase))
            normalized = StorageAccess.ExternalRoot + normalized[7..];

        if (normalized.StartsWith(StorageAccess.ExternalRoot + "/", StringComparison.OrdinalIgnoreCase))
            return ExternalRoot;

        return PrivateRoot;
    }

    private static string UniqueTarget(string root, string path)
    {
        var name = Path.GetFileName(path.TrimEnd('/', '\\'));
        if (string.IsNullOrEmpty(name)) name = "item";

        var target = Path.Combine(root, name);
        if (!File.Exists(target) && !Directory.Exists(target)) return target;

        var stamp = DateTime.Now.ToString("HHmmss");
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        target = Path.Combine(root, $"{stem}-{stamp}{ext}");
        for (var i = 2; File.Exists(target) || Directory.Exists(target); i++)
            target = Path.Combine(root, $"{stem}-{stamp}-{i}{ext}");
        return target;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
    }
}
