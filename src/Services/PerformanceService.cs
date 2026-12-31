using Microsoft.Maui.Storage;

namespace Agate.Services;

/// <summary>
/// 低性能机档位：自动按设备内存 / CPU / IsLowRamDevice 判定，用户可在设置里覆盖。
/// 开启后只削减动效与后台重复扫描，所有功能保持可用。
/// </summary>
public static class PerformanceService
{
    private const string KeyMode = "perf_mode";   // auto | low | full

    private static bool? _detectedLowRam;
    private static string _reason = string.Empty;

    public static string Mode
    {
        get => Preferences.Default.Get(KeyMode, "auto");
        set => Preferences.Default.Set(KeyMode, value);
    }

    public static bool IsLowPower => Mode switch
    {
        "low" => true,
        "full" => false,
        _ => DetectLowRam()
    };

    public static string Reason
    {
        get
        {
            _ = IsLowPower;   // 确保已探测
            var mode = Mode;
            var head = mode switch
            {
                "low" => "已手动开启低性能模式",
                "full" => "已手动关闭低性能模式",
                _ => IsLowPower ? "自动识别为低性能机" : "自动识别为常规性能机"
            };
            return string.IsNullOrEmpty(_reason) ? head : $"{head}（{_reason}）";
        }
    }

    private static bool DetectLowRam()
    {
        if (_detectedLowRam.HasValue) return _detectedLowRam.Value;

        var low = false;
        var reason = string.Empty;

#if ANDROID
        try
        {
            var am = Android.App.Application.Context.GetSystemService(
                Android.Content.Context.ActivityService) as Android.App.ActivityManager;
            if (am is not null)
            {
                if (am.IsLowRamDevice)
                {
                    low = true;
                    reason = "系统标记低内存设备";
                }
                else
                {
                    var info = new Android.App.ActivityManager.MemoryInfo();
                    am.GetMemoryInfo(info);
                    var gb = info.TotalMem / (1024d * 1024 * 1024);
                    if (gb <= 3.0)
                    {
                        low = true;
                        reason = $"内存 {gb:0.0} GB";
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("perf-detect", ex);
        }
#endif
        if (!low && Environment.ProcessorCount <= 4)
        {
            low = true;
            reason = string.IsNullOrEmpty(reason) ? $"{Environment.ProcessorCount} 核 CPU" : reason;
        }

        _detectedLowRam = low;
        _reason = reason;
        return low;
    }
}
