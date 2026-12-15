using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GE_IMG_Tool.Services;

/// <summary>
/// “这块玻璃到底能不能糊”——背景材质（Mica / 亚克力）的可用性判定。
///
/// <para><b>为什么需要这一层（Win11 实测教训）</b></para>
/// <para>
/// 原来判断“Mica 生效了没有”用的是 <c>DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE)</c>
/// 返回 S_OK + <c>DwmGetWindowAttribute</c> 回读到 2。**这个验证是假的**：
/// DWM 只是把你设的值记下来再原样还给你，跟它到底画不画没有关系。
/// </para>
/// <para>
/// 实测（Win11 26H1 + 远程桌面）：连“只设属性、不碰 WindowChrome、不扩展边框”的最小窗口
/// 都拿不到 Mica，窗口底下一片纯黑；回读依然是 2。
/// 于是应用以为自己拿到了材质，把窗口底色设成透明、把 Background/Surface/Card/Input
/// 换成 30%–80% 半透明的 Mica 令牌 —— 这些半透明色叠在没有材质的黑底上，
/// 观感就是“标题栏一条黑、整窗发黑发闷”。这就是用户在 Win11 上看到的怪样子。
/// </para>
/// <para><b>所以</b>：在“设属性”之前，先用环境事实把不可用的场景挡掉。</para>
/// </summary>
internal static class MaterialCapability
{
    private const int SmRemoteSession = 0x1000;

    /// <summary>Mica（DWMWA_SYSTEMBACKDROP_TYPE）从 Win11 22H2 起才有。</summary>
    private const int MicaMinimumBuild = 22621;

    private static string? _preference;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    /// <summary>当前是不是远程桌面（RDP / 远程协助）。远程会话里 DWM 为了流畅不画 backdrop。</summary>
    public static bool IsRemoteSession
    {
        get
        {
            try { return GetSystemMetrics(SmRemoteSession) != 0; }
            catch { return false; }
        }
    }

    /// <summary>系统 build 号（26000 = Win11 24H2 之类）。</summary>
    public static int WindowsBuild { get; } = ReadBuild();

    public static bool IsWindows11 => WindowsBuild >= 22000;

    /// <summary>
    /// “设置 → 个性化 → 颜色 → 透明效果”。它关掉时系统同样不画 Mica，
    /// 只留下“透明窗口底下是黑的”这个结果。缺省（读不到）按“开”处理。
    /// </summary>
    public static bool TransparencyEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("EnableTransparency") is int value) return value != 0;
            }
            catch
            {
                // 读不到就按系统默认（开）
            }
            return true;
        }
    }

    /// <summary>
    /// material.cfg：<c>auto</c>（默认，按环境自动判断）/ <c>on</c>（强制开）/ <c>off</c>（强制关）。
    /// 设置页的「透明材质」开关写的就是这一项；不想开界面也能直接改文件。
    /// </summary>
    public static string Preference
    {
        get => _preference ??= ReadPreference();
        set
        {
            _preference = Normalize(value);
            WritePreference(_preference);
        }
    }

    /// <summary>用户是否手动指定过（强制开 / 强制关）。</summary>
    public static bool IsForced => Normalize(Preference) is "on" or "off";

    /// <summary>
    /// 现在应不应该让窗口透明、换成半透明令牌层。
    /// 强制 <c>on</c> 时不再看环境（给“我确信我这台机器能画”的人留后门），
    /// 否则必须同时满足：Win11 22H2+、不是远程会话、透明效果开启。
    /// </summary>
    public static bool MicaAllowed
    {
        get
        {
            switch (Normalize(Preference))
            {
                case "off":
                    return false;
                case "on":
                    return true;
                default:
                    return WindowsBuild >= MicaMinimumBuild && !IsRemoteSession && TransparencyEnabled;
            }
        }
    }

    /// <summary>给设置页显示的一行状态说明（为什么可用 / 为什么不可用）。</summary>
    public static string Describe()
    {
        if (Normalize(Preference) == "off") return "已关闭：始终使用不透明底色。";
        if (Normalize(Preference) == "on" && !AutoAvailable)
            return "已强制开启（当前环境不绘制材质，可能显示为黑底）。";
        if (WindowsBuild < MicaMinimumBuild)
            return $"不可用：系统版本过低（build {WindowsBuild}，需要 Win11 22H2 / build 22621+）。";
        if (IsRemoteSession)
            return "不可用：远程桌面会话里系统不绘制 Mica，已自动改用不透明底色。";
        if (!TransparencyEnabled)
            return "不可用：系统「透明效果」已关闭，已自动改用不透明底色。";
        return "可用：窗口背景使用 Mica 云母材质。";
    }

    /// <summary>不看用户强制项，单看环境能不能画。</summary>
    public static bool AutoAvailable =>
        WindowsBuild >= MicaMinimumBuild && !IsRemoteSession && TransparencyEnabled;

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" or "force" => "on",
        "off" or "false" or "0" or "none" or "solid" => "off",
        _ => "auto",
    };

    private static string ConfigPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool");
            return Path.Combine(dir, "material.cfg");
        }
    }

    private static string ReadPreference()
    {
        try
        {
            var path = ConfigPath;
            return File.Exists(path) ? Normalize(File.ReadAllText(path)) : "auto";
        }
        catch
        {
            return "auto";
        }
    }

    private static void WritePreference(string value)
    {
        try
        {
            var path = ConfigPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }
        catch
        {
            // 写不进去就只影响下次启动，不影响本次
        }
    }

    private static int ReadBuild()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key?.GetValue("CurrentBuildNumber") is string text && int.TryParse(text, out var build))
                return build;
        }
        catch
        {
            // 读不到就走下面的兜底
        }

        try { return Environment.OSVersion.Version.Build; }
        catch { return 0; }
    }
}
