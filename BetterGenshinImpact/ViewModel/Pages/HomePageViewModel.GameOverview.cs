using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.GameOverview;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
///     首页「游戏一览」：版本日历、当期卡池、版本活动、挑战刷新倒计时。
///     <para>
///         数据在 <see cref="GameOverviewService" /> 里，这里是纯展示层：把快照转成一组可观察对象，
///         再用 1 秒的 DispatcherTimer 刷新倒计时文字。关掉开关时不发起任何请求。
///     </para>
///     <para>
///         单独成文件（partial）是为了上游同步覆盖 HomePageViewModel.cs 时这段不会被吃掉——
///         和 CommonConfig.Special.cs 同样的理由。
///     </para>
/// </summary>
public partial class HomePageViewModel
{
    private static readonly string[] VersionPoolLabels = ["池一", "池二"];

    /// <summary>深境螺旋：月牙 + 星。</summary>
    private static readonly Geometry AbyssIcon = Geometry.Parse(
        "F0 M12,12 m-9,0 a9,9 0 1,0 18,0 a9,9 0 1,0 -18,0 " +
        "M16.4,12 m-7.6,0 a7.6,7.6 0 1,0 15.2,0 a7.6,7.6 0 1,0 -15.2,0 " +
        "M19.6,1.8 l1.05,2.4 2.4,1.05 -2.4,1.05 -1.05,2.4 -1.05,-2.4 -2.4,-1.05 2.4,-1.05 z");

    /// <summary>幻想真境剧诗：摊开的剧本。</summary>
    private static readonly Geometry TheaterIcon = Geometry.Parse(
        "F0 M2.8,7.4 C2.8,6.2 3.7,5.3 4.9,5.2 L10.8,4.5 L10.8,19.4 L4.6,20.1 " +
        "C3.6,20.2 2.8,19.4 2.8,18.4 Z " +
        "M13.2,4.5 L19.1,5.2 C20.3,5.3 21.2,6.2 21.2,7.4 L21.2,18.4 " +
        "C21.2,19.4 20.4,20.2 19.4,20.1 L13.2,19.4 Z");

    /// <summary>幽境危战：爆裂。</summary>
    private static readonly Geometry WarIcon = Geometry.Parse(
        "F0 M12,1.8 L14.5,8.3 L21.2,6.9 L16.6,12 L20.6,18.8 L13.6,16.3 L11.3,22.2 " +
        "L9.1,15.5 L2.4,18.3 L6.5,12.1 L1.8,6.5 L8.9,8.1 Z");

    private DispatcherTimer? _gameOverviewTimer;
    private bool _gameOverviewAttached;
    private bool _gameOverviewConfigHooked;

    public ObservableCollection<GamePoolCardItem> GamePools { get; } = [];

    public ObservableCollection<GameActivityItem> GameActivities { get; } = [];

    public ObservableCollection<GameChallengeItem> GameChallenges { get; } = [];

    /// <summary>版本号，如 7.2。</summary>
    [ObservableProperty]
    private string _gameVersionNumber = "--";

    [ObservableProperty]
    private string _gameVersionTitle = "";

    [ObservableProperty]
    private string _gameVersionRemaining = "";

    /// <summary>版本剩余进度（100 → 0）。</summary>
    [ObservableProperty]
    private double _gameVersionProgress;

    [ObservableProperty]
    private string _gameVersionFooter = "";

    [ObservableProperty]
    private string _gameOverviewStatus = "正在获取…";

    [ObservableProperty]
    private bool _isGameOverviewBusy;

    [ObservableProperty]
    private bool _hasGameOverview;

    [ObservableProperty]
    private string _gameOverviewError = "";

    [ObservableProperty]
    private bool _hasGameOverviewError;

    /// <summary>「上期 xxx · yyy」，没有上一期就空。</summary>
    [ObservableProperty]
    private string _previousPoolsHint = "";

    /// <summary>面板显示 / 隐藏，直接转发配置，切换后立即生效。</summary>
    public bool ShowGameOverview => Config.CommonConfig.ShowGameOverviewOnHome;

    private static GameOverviewService Overview => GameOverviewService.Instance;

    /// <summary>面板第一次显示时调用：订阅数据变化、启动秒表、按需加载。</summary>
    public void GameOverviewAttach()
    {
        if (!_gameOverviewConfigHooked)
        {
            Config.CommonConfig.PropertyChanged += OnGameOverviewConfigChanged;
            _gameOverviewConfigHooked = true;
        }

        if (_gameOverviewAttached) return;
        _gameOverviewAttached = true;

        if (!ShowGameOverview) return;

        Overview.Changed += OnOverviewChanged;
        Overview.EnsureLoaded();

        _gameOverviewTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _gameOverviewTimer.Tick += (_, _) => GameOverviewTick();
        _gameOverviewTimer.Start();

        ApplySnapshot();
    }

    public void GameOverviewDetach()
    {
        if (_gameOverviewTimer is not null)
        {
            _gameOverviewTimer.Stop();
            _gameOverviewTimer = null;
        }

        if (_gameOverviewAttached)
        {
            _gameOverviewAttached = false;
            Overview.Changed -= OnOverviewChanged;
        }

        if (_gameOverviewConfigHooked)
        {
            _gameOverviewConfigHooked = false;
            Config.CommonConfig.PropertyChanged -= OnGameOverviewConfigChanged;
        }
    }

    /// <summary>每秒一次，只改文字，不动集合。</summary>
    public void GameOverviewTick()
    {
        var now = DateTimeOffset.Now;

        foreach (var pool in GamePools)
        {
            pool.Remaining = FormatCountdown(pool.End, now, true);
            pool.RemainingPercent = RemainingPercent(pool.Start, pool.End, now);
            pool.IsUrgent = IsUrgent(pool.End, now);
        }

        foreach (var activity in GameActivities)
        {
            activity.Remaining = FormatCountdown(activity.End, now, false);
            activity.RemainingPercent = RemainingPercent(activity.Start, activity.End, now);
            activity.IsUrgent = IsUrgent(activity.End, now);
        }

        foreach (var challenge in GameChallenges)
        {
            challenge.Remaining = FormatCountdown(challenge.End, now, false);
            challenge.NextTime = challenge.End is { } end ? end.ToString("MM-dd HH:mm") : "—";
            challenge.RemainingPercent = RemainingPercent(challenge.Start, challenge.End, now);
            challenge.IsActive = challenge.Start is { } start && start <= now && challenge.End > now;
        }

        var version = Overview.Data?.Version;
        if (version is not null)
        {
            GameVersionRemaining = FormatCountdown(version.End, now, false);
            GameVersionProgress = RemainingPercent(version.Start, version.End, now);
        }
    }

    [RelayCommand]
    private async Task RefreshGameOverviewAsync()
    {
        if (!ShowGameOverview) return;

        IsGameOverviewBusy = true;
        try
        {
            await Overview.RefreshAsync(true);
            ApplySnapshot();
        }
        finally
        {
            IsGameOverviewBusy = false;
        }
    }

    private void OnGameOverviewConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CommonConfig.ShowGameOverviewOnHome)) return;

        OnPropertyChanged(nameof(ShowGameOverview));

        GameOverviewDetach();
        if (ShowGameOverview)
        {
            GameOverviewAttach();
        }
    }

    private void OnOverviewChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplySnapshot();
        }
        else
        {
            dispatcher.BeginInvoke(ApplySnapshot);
        }
    }

    /// <summary>把当前快照铺到界面上。集合重建一次，之后每秒只改文字。</summary>
    private void ApplySnapshot()
    {
        var service = Overview;
        var data = service.Data;

        IsGameOverviewBusy = service.IsRefreshing;
        HasGameOverviewError = !string.IsNullOrEmpty(service.LastError) && data is null;
        GameOverviewError = service.LastError ?? "";

        if (data is null)
        {
            GameOverviewStatus = service.LastError is null ? "正在获取…" : $"获取失败：{service.LastError}";
            return;
        }

        HasGameOverview = data.Pools.Count > 0 || data.Activities.Count > 0;

        ApplyVersion(data.Version);
        ApplyPools(data.Pools, data.PreviousPools);
        ApplyActivities(data.Activities);
        ApplyChallenges(data.Challenges);

        GameOverviewStatus = data.FetchedAt is { } fetched
            ? $"数据更新于 {fetched.ToLocalTime():MM-dd HH:mm} · {SourceLabel(data.Source)}"
            : SourceLabel(data.Source);

        GameOverviewTick();
    }

    private void ApplyVersion(GameVersionInfo? version)
    {
        if (version is null)
        {
            GameVersionNumber = "--";
            GameVersionTitle = "";
            GameVersionFooter = "";
            return;
        }

        GameVersionNumber = version.Number;
        GameVersionTitle = string.IsNullOrWhiteSpace(version.Title) ? "" : version.Title;

        var parts = new System.Collections.Generic.List<string>();
        if (version.Preview is { } preview)
        {
            parts.Add($"前瞻 {preview.ToLocalTime():MM-dd HH:mm}");
        }

        if (version.NextNumber is { } next && version.NextStart is { } nextStart)
        {
            parts.Add($"{next} 版本 {nextStart.ToLocalTime():MM-dd HH:mm}");
        }
        else if (version.MaintenanceNotice is { } notice)
        {
            parts.Add($"维护预告 {notice.ToLocalTime():MM-dd HH:mm}");
        }

        GameVersionFooter = string.Join("  ·  ", parts);
    }

    private void ApplyPools(System.Collections.Generic.IReadOnlyList<GachaPoolInfo> pools,
        System.Collections.Generic.IReadOnlyList<GachaPoolInfo> previousPools)
    {
        GamePools.Clear();

        // 上期只列名字，摆在标题右边当参照，不占版面
        var previous = previousPools.Select(p => p.Short).Distinct().ToList();
        PreviousPoolsHint = previous.Count == 0 ? "" : "上期 " + string.Join(" · ", previous);

        var index = 0;
        foreach (var pool in pools)
        {
            var label = pool.Type switch
            {
                "weapon" => "武器池",
                "chronicled" => "集录池",
                _ => index < VersionPoolLabels.Length ? VersionPoolLabels[index] : "角色池"
            };
            if (pool.Type == "character") index++;

            // 武器池第二把五星跟在主五星后面
            var fiveStar = pool.FiveStar ?? (pool.Type == "chronicled" ? "集录祈愿" : pool.Short);
            var fiveStarExtra = pool.Type == "weapon" && pool.Up.Count > 1 ? pool.Up[1] : "";
            var fiveStarLine = string.IsNullOrEmpty(fiveStarExtra)
                ? fiveStar
                : $"{fiveStar} ＋ {fiveStarExtra}";

            var item = new GamePoolCardItem
            {
                Title = pool.Short,
                TypeLabel = label,
                FiveStar = fiveStar,
                FiveStarLine = fiveStarLine,
                PeriodLabel = pool.Period ?? "",
                Start = pool.Start,
                End = pool.End,
                IsWeapon = pool.Type == "weapon",
                IsChronicled = pool.Type == "chronicled",
                IconBoxSize = pool.Type == "chronicled" ? 40 : 88,
                Initial = pool.FiveStar is { Length: > 0 } star ? star[..1]
                    : pool.Type == "chronicled" ? "集" : "?",
                AccentHex = pool.Type switch
                {
                    "weapon" => "#7FB4E3",
                    "chronicled" => "#B98BE0",
                    _ => "#D9B45B"
                }
            };

            // 集录池是混池，没有「那个五星」，把池里的五星角色排成一行小头像
            if (item.IsChronicled)
            {
                foreach (var up in pool.Up.Take(6))
                {
                    if (string.IsNullOrWhiteSpace(up)) continue;
                    item.ChronicledUp.Add(new PoolUpChip { Name = up });
                }
            }

            GamePools.Add(item);
            LoadPoolAvatar(item);
            item.Remaining = FormatCountdown(item.End, DateTimeOffset.Now, true);
        }
    }

    private void ApplyActivities(System.Collections.Generic.IReadOnlyList<GameActivityInfo> activities)
    {
        GameActivities.Clear();

        foreach (var activity in activities.Take(5))
        {
            GameActivities.Add(new GameActivityItem
            {
                Name = activity.Short,
                Start = activity.Start,
                End = activity.End,
                Range = activity.Start is { } start && activity.End is { } end
                    ? $"{start.ToLocalTime():MM-dd} ~ {end.ToLocalTime():MM-dd}"
                    : ""
            });
        }
    }

    private void ApplyChallenges(System.Collections.Generic.IReadOnlyList<ChallengeInfo> challenges)
    {
        GameChallenges.Clear();

        foreach (var challenge in challenges)
        {
            var (icon, accent) = challenge.Key switch
            {
                "abyss" => (AbyssIcon, "#8E7CC3"),
                "theater" => (TheaterIcon, "#5FA8A0"),
                _ => (WarIcon, "#C97B63")
            };

            GameChallenges.Add(new GameChallengeItem
            {
                Key = challenge.Key,
                Name = challenge.Name,
                Subtitle = string.IsNullOrWhiteSpace(challenge.Subtitle) ? challenge.Rule : challenge.Subtitle,
                BuffTitle = challenge.BuffTitle,
                Buff = challenge.Buff,
                PeriodLabel = challenge.Period,
                Icon = icon,
                AccentHex = accent,
                Start = challenge.Start,
                End = challenge.End
            });
        }
    }

    // 兑换码不在这里处理：原版 BGI 已有「兑换码」窗口（FeedWindow）+ 自动兑换任务，
    // 首页再列一遍属于重复，反而把版面撑长。

    private void LoadPoolAvatar(GamePoolCardItem item)
    {
        if (item.IsWeapon)
        {
            LoadWeaponIcon(item);
            return;
        }

        if (item.IsChronicled)
        {
            foreach (var chip in item.ChronicledUp)
            {
                LoadChipAvatar(chip);
            }

            return;
        }

        var name = item.FiveStar;
        if (string.IsNullOrWhiteSpace(name)) return;

        // 已下载过的直接同步读，避免每次刷新头像闪一下
        var cached = Overview.TryGetCachedAvatarPath(name);
        if (cached is not null)
        {
            item.Avatar = LoadBitmap(cached);
            return;
        }

        _ = LoadAvatarAsync(item, name);
    }

    private void LoadWeaponIcon(GamePoolCardItem item)
    {
        // 武器池的五星是一串「朏魄含光 ＋ 霜结的誓金枝」，图标只取第一把
        var name = item.FiveStar;
        if (string.IsNullOrWhiteSpace(name)) return;

        var cached = Overview.TryGetCachedWeaponIconPath(name);
        if (cached is not null)
        {
            item.Avatar = LoadBitmap(cached);
            return;
        }

        _ = LoadWeaponIconAsync(item, name);
    }

    private async Task LoadWeaponIconAsync(GamePoolCardItem item, string name)
    {
        try
        {
            var path = await Overview.GetWeaponIconAsync(name);
            if (path is null) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;

            await dispatcher.BeginInvoke(() => item.Avatar = LoadBitmap(path));
        }
        catch
        {
            // 拿不到就留剪影占位
        }
    }

    private void LoadChipAvatar(PoolUpChip chip)
    {
        var cached = Overview.TryGetCachedAvatarPath(chip.Name);
        if (cached is not null)
        {
            chip.Avatar = LoadBitmap(cached);
            return;
        }

        _ = LoadChipAvatarAsync(chip);
    }

    private async Task LoadChipAvatarAsync(PoolUpChip chip)
    {
        try
        {
            var path = await Overview.GetAvatarAsync(chip.Name);
            if (path is null) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;

            await dispatcher.BeginInvoke(() => chip.Avatar = LoadBitmap(path));
        }
        catch
        {
            // 小头像只是标识，失败就留首字
        }
    }

    private async Task LoadAvatarAsync(GamePoolCardItem item, string name)
    {
        try
        {
            var path = await Overview.GetAvatarAsync(name);
            if (path is null) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;

            await dispatcher.BeginInvoke(() => item.Avatar = LoadBitmap(path));
        }
        catch
        {
            // 头像只是装饰，失败就保留首字占位
        }
    }

    private static ImageSource? LoadBitmap(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.UriSource = new Uri(Path.GetFullPath(path));
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUrgent(DateTimeOffset? end, DateTimeOffset now)
    {
        return end is { } value && value > now && value - now < TimeSpan.FromDays(3);
    }

    private static double RemainingPercent(DateTimeOffset? start, DateTimeOffset? end, DateTimeOffset now)
    {
        if (start is null || end is null) return 0;

        var total = (end.Value - start.Value).TotalSeconds;
        if (total <= 0) return 0;

        var left = (end.Value - now).TotalSeconds;
        return Math.Clamp(left / total * 100.0, 0, 100);
    }

    private static string FormatCountdown(DateTimeOffset? end, DateTimeOffset now, bool withSeconds)
    {
        if (end is null) return "—";

        var span = end.Value - now;
        if (span <= TimeSpan.Zero) return "已结束";

        if (span.TotalDays >= 1)
        {
            return withSeconds
                ? $"{(int)span.TotalDays}天{span.Hours}时{span.Minutes}分{span.Seconds}秒"
                : $"{(int)span.TotalDays} 天 {span.Hours} 时";
        }

        if (span.TotalHours >= 1)
        {
            return withSeconds
                ? $"{span.Hours}时{span.Minutes}分{span.Seconds}秒"
                : $"{span.Hours} 时 {span.Minutes} 分";
        }

        return withSeconds ? $"{span.Minutes}分{span.Seconds}秒" : $"{span.Minutes} 分";
    }

    private static string SourceLabel(string source)
    {
        return source switch
        {
            "komaniya" => "狛荷屋",
            "bwiki" => "BWiki",
            "cache" => "本地缓存",
            "seed" => "内置数据",
            _ => source
        };
    }
}

/// <summary>一个卡池卡片。</summary>
public partial class GamePoolCardItem : ObservableObject
{
    public required string Title { get; init; }

    public required string TypeLabel { get; init; }

    /// <summary>五星 UP，同时用于找头像。</summary>
    public required string FiveStar { get; init; }

    /// <summary>主五星 + 武器池第二把五星，拼好直接显示。</summary>
    public string FiveStarLine { get; init; } = "";

    /// <summary>期数，如「109期」。</summary>
    public string PeriodLabel { get; init; } = "";

    public DateTimeOffset? Start { get; init; }

    public DateTimeOffset? End { get; init; }

    public string Initial { get; init; } = "?";

    public string AccentHex { get; init; } = "#D9B45B";

    /// <summary>武器池的图标是武器立绘，不是角色头像。</summary>
    public bool IsWeapon { get; init; }

    /// <summary>集录池是混池，没有单一大头像，左侧只放一个小标记。</summary>
    public bool IsChronicled { get; init; }

    /// <summary>左侧图标框边长：角色池 / 武器池 88，集录池 40。</summary>
    public double IconBoxSize { get; init; } = 88;

    /// <summary>集录池里的五星角色，排成一行小头像。</summary>
    public ObservableCollection<PoolUpChip> ChronicledUp { get; } = [];

    [ObservableProperty]
    private string _remaining = "";

    [ObservableProperty]
    private double _remainingPercent;

    [ObservableProperty]
    private bool _isUrgent;

    [ObservableProperty]
    private ImageSource? _avatar;
}

/// <summary>集录池里的一个五星角色，只放一张小头像。</summary>
public partial class PoolUpChip : ObservableObject
{
    public required string Name { get; init; }

    public string Initial => Name.Length > 0 ? Name[..1] : "?";

    [ObservableProperty]
    private ImageSource? _avatar;
}

/// <summary>一行活动。</summary>
public partial class GameActivityItem : ObservableObject
{
    public required string Name { get; init; }

    public string Range { get; init; } = "";

    public DateTimeOffset? Start { get; init; }

    public DateTimeOffset? End { get; init; }

    [ObservableProperty]
    private string _remaining = "";

    [ObservableProperty]
    private double _remainingPercent;

    [ObservableProperty]
    private bool _isUrgent;
}

/// <summary>一个挑战：深境螺旋 / 幻想真境剧诗 / 幽境危战。</summary>
public partial class GameChallengeItem : ObservableObject
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    public string Subtitle { get; init; } = "";

    /// <summary>本期机制：渊月祝福 / 紊乱爆发期。</summary>
    public string BuffTitle { get; init; } = "";

    public string Buff { get; init; } = "";

    public string PeriodLabel { get; init; } = "";

    public Geometry? Icon { get; init; }

    public string AccentHex { get; init; } = "#8E7CC3";

    public DateTimeOffset? Start { get; init; }

    public DateTimeOffset? End { get; init; }

    [ObservableProperty]
    private string _remaining = "";

    [ObservableProperty]
    private string _nextTime = "";

    [ObservableProperty]
    private double _remainingPercent;

    [ObservableProperty]
    private bool _isActive;
}
