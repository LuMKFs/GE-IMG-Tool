using System.IO;
using System.Text.Json;

namespace GE_IMG_Tool;

/// <summary>
/// 本地配置文件管理：保存/读取拟合参数等用户设置到本地
/// </summary>
public static class LocalProfile
{
    private static readonly string ProfileDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GE_IMG_Tool");

    // Start with the user's original defaults, but keep the LPGS 1.4 options
    // and calibrated weights separate so switching back never rewrites them.
    private static readonly string ProfilePath = Path.Combine(ProfileDir, "profile-lpgs14.json");

    public static ProfileData Current { get; private set; } = new();

    static LocalProfile()
    {
        Load();
    }

    public static void Load()
    {
        try
        {
            var path = File.Exists(ProfilePath) ? ProfilePath : Path.Combine(ProfileDir, "profile.json");
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                Current = JsonSerializer.Deserialize<ProfileData>(json) ?? new ProfileData();
            }
        }
        catch { }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(ProfileDir);
            var json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ProfilePath, json);
        }
        catch { }
    }

    /// <summary>从 Step3ViewModel 的设置更新 profile</summary>
    public static void UpdateFromFittingSettings(int maxShapes, int precisionAddCount, int bgColorIndex, bool isTransparentMode,
        bool useAlternateBg, int alternateInterval)
    {
        Current.MaxShapes = maxShapes;
        Current.PrecisionAddCount = precisionAddCount;
        Current.BgColorIndex = bgColorIndex;
        Current.IsTransparentMode = isTransparentMode;
        Current.UseAlternateBg = useAlternateBg;
        Current.AlternateInterval = alternateInterval;
        Save();
    }

    /// <summary>公共账号 UID：没有自己 UID 的用户可以直接用它进入（注册窗口上的「以公共账号登录」）。</summary>
    public const string PublicUid = "100000000";

    /// <summary>检查 UID 是否为公共账号</summary>
    public static bool IsPublicAccount(string? uid)
    {
        return uid == PublicUid;
    }
}

/// <summary>本地持久化的用户配置</summary>
public class ProfileData
{
    // 拟合参数
    public int MaxShapes { get; set; } = 500;
    public int PrecisionAddCount { get; set; } = 50;
    public int BgColorIndex { get; set; } = 2;
    public bool IsTransparentMode { get; set; } = true;
    public bool? DetectAlphaOnLoad { get; set; }
    public bool UseAlternateBg { get; set; } = false;
    public int AlternateInterval { get; set; } = 30;

    // 用户信息
    public string? LastUid { get; set; }

    // 高级参数
    public int Candidates { get; set; } = 64;
    public int Speed { get; set; } = 5;
    public double ReserveRatio { get; set; } = 20;
    public int AlphaThreshold { get; set; } = 128;
    public bool EdgeAwareMode { get; set; } = false;
    public bool TransparentEdgeAware { get; set; } = true;
    public string? LpgsKernel { get; set; }
    public Dictionary<string, string>? LpgsOptions { get; set; }
    public Lpgs.QualityWeights? VisualWeights { get; set; }

    // 图像分辨率（大图模式）
    public int MaxDim { get; set; } = 500;
    public bool UseCustomMaxDim { get; set; } = false;
    public int MaxDimPercent { get; set; } = 100;

    // 数据集导出：Lua 侧的绑定参数（编辑器里才有，用户填一次就该记住）
    public int LuaImagePrefabId { get; set; }
    /// <summary>
    /// 圆形贴图资源 ID。取实验收通过的那份实机脚本里的值（100002），故作为默认值固化。
    /// </summary>
    public int LuaCircleAssetId { get; set; } = 100002;
    public string LuaContainerName { get; set; } = "GEIMG_Canvas";

    // 图元数据落地方式：off | inline | external（见 LuaPackWriter.PackMode）。默认内联：
    // 自包含单文件、不需要在沙箱里多映射一个文件。
    public string LuaPackMode { get; set; } = "inline";

    // 背景参考图
    public string? BackgroundImagePath { get; set; }
    public float BackgroundOpacity { get; set; } = 0.5f;
    public bool ShowBackground { get; set; } = true;

    // 云端同步时间
    public string? LastCloudSync { get; set; }
}
