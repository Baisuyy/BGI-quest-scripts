using System;
using System.IO;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.GameTask.StoryContainer;

/// <summary>
/// 剧情容器内置资源与用户数据路径。
/// 路网、安柏主线与示例剧情随客户端一起发布在 Assets/StoryContainer；
/// 用户勾选、进度、卡死点写在 User/StoryContainer，升级主程序不会覆盖。
/// </summary>
public static class StoryContainerPaths
{
    public const string AssetRelativeFolder = "Assets/StoryContainer";
    public const string UserRelativeFolder = "User/StoryContainer";

    public static string AssetRoot => Global.Absolute(Path.Combine("Assets", "StoryContainer"));
    public static string UserRoot => Global.Absolute(Path.Combine("User", "StoryContainer"));
    public static string ConfigFile => Path.Combine(UserRoot, "config.json");
    public static string ProgressFile => Path.Combine(UserRoot, "amber_progress.json");
    public static string NodeProgressFile => Path.Combine(UserRoot, "node_progress.json");
    public static string StuckFile => Path.Combine(UserRoot, "stuck_points.json");

    /// <summary>读取资源文件：优先用户目录下的同名覆盖文件，其次客户端内置资源。</summary>
    public static string? ReadText(string relative)
    {
        var path = Resolve(relative);
        if (path is null) return null;
        try { return File.ReadAllText(path); }
        catch { return null; }
    }

    /// <summary>定位一个可读文件：User/StoryContainer 优先，其次 Assets/StoryContainer。</summary>
    public static string? Resolve(string relative)
    {
        relative = relative.Replace('\\', '/').TrimStart('/');
        var userPath = Path.Combine(UserRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(userPath)) return userPath;
        var assetPath = Path.Combine(AssetRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(assetPath) ? assetPath : null;
    }

    public static void EnsureUserDir()
    {
        try { Directory.CreateDirectory(UserRoot); } catch { }
    }
}
