using System;
using System.IO;
using System.Linq;
using System.Text;
using BetterGenshinImpact.Pulonia.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace BetterGenshinImpact.Pulonia.Services;

/// <summary>
/// 特别版兼容层：上游 0.68.0-special.7.13 合并的 Pulonia 重构把计划格式从 v4 升到 v6、
/// 运行状态从 v7 升到 v9，并按开发期约定「不转换、不读取旧格式」。正式用户从 7.12-fix2 升级后：
/// 旧计划因废弃字段（<c>resource_version</c> 等）读不出来，旧 <c>state.json</c> 让调度整体失败。
/// <para>
/// 这里在读取入口做一次性兼容：计划/历史/快照只删除已废弃字段并补齐缺省值（不改变任务语义）；
/// 运行状态无法安全升级，备份后重置为空状态，由当前版本重新建立调度状态。
/// </para>
/// </summary>
public static class PuloniaLegacyCompat
{
    /// <summary>能按新格式读取的最旧计划格式版本（7.12-fix2 写出的计划是 v4）。</summary>
    public const int MinLegacyPlanSchema = 4;

    /// <summary>旧运行记录中已被当前格式删除的字段。</summary>
    private static readonly string[] RemovedRunRecordFields =
    [
        "account_source", "uid_check", "observed_uid", "completed_task_addresses",
        "resume_from_task_address", "resumed_from_run_id",
    ];

    /// <summary>旧请求中已被当前格式删除的字段。</summary>
    private static readonly string[] RemovedRequestFields =
    [
        "allow_displace_online_instance", "parameter_overrides", "timeout_seconds",
    ];

    /// <summary>
    /// 把旧版计划（schema 4–5）升到当前格式；已是当前版本、版本未知或内容无法解析时原样返回，交给原流程报错。
    /// <para>
    /// v5 删除了资源版本（任务节点 <c>resource_version</c>、<c>resource.approved_revision</c>、
    /// <c>source.version</c>）；v6 增加了计划级 <c>combat_team_id</c> 与 <c>completion</c>，
    /// 并把秘境/首领/幽境危战/地脉花的战斗设置并入参数 <c>combat</c>。
    /// 旧战斗子字段留在参数里不会影响读取；缺少 <c>combat</c> 时新执行器按默认战斗队伍处理。
    /// </para>
    /// </summary>
    public static string UpgradePlanJson(string json)
    {
        var root = TryParseObject(json);
        if (root is null || !TryGetInt(root, "schema_version", out var schemaVersion))
        {
            return json;
        }

        var current = PuloniaTaskPlan.CurrentSchemaVersion;
        if (schemaVersion < MinLegacyPlanSchema || schemaVersion >= current)
        {
            return json;
        }

        try
        {
            if (root["root_task"] is JObject rootTask)
            {
                RemoveLegacyTaskFields(rootTask);
            }

            if (root["completion"] is null)
            {
                root["completion"] = new JObject();
            }

            root["schema_version"] = current;
            return root.ToString(Formatting.None);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Debug(e, "Pulonia 旧版计划（v{Version}）转换失败，按原内容读取", schemaVersion);
            return json;
        }
    }

    /// <summary>
    /// 删除旧运行记录里已被当前模型移除的字段（运行记录与请求都没有版本号，只按废弃字段识别）。
    /// 当前格式的记录不含这些字段，原样返回。
    /// </summary>
    public static string UpgradeRunRecordJson(string json)
    {
        var root = TryParseObject(json);
        if (root is null)
        {
            return json;
        }

        var changed = false;
        foreach (var field in RemovedRunRecordFields)
        {
            changed |= root.Remove(field);
        }

        if (root["request"] is JObject request)
        {
            foreach (var field in RemovedRequestFields)
            {
                changed |= request.Remove(field);
            }
        }

        if (root["node_results"] is JArray nodeResults)
        {
            foreach (var node in nodeResults.OfType<JObject>())
            {
                changed |= node.Remove("evidence");
            }
        }

        if (changed)
        {
            // 旧枚举多了 TimedOut（位于 Cancelled 与 Interrupted 之间），被删后后续数值顺移：
            // Cancelled 及之前不变；TimedOut 归入 Failed，Interrupted/NeedsAttention/Expired 各前移一位。
            if (root["status"] is JValue { Type: JTokenType.Integer } status
                && status.Value is not null
                && int.TryParse(status.Value.ToString(), out var code)
                && code >= 6)
            {
                root["status"] = code switch
                {
                    6 => (int)PuloniaTaskRunStatus.Failed,
                    7 => (int)PuloniaTaskRunStatus.Interrupted,
                    8 => (int)PuloniaTaskRunStatus.NeedsAttention,
                    9 => (int)PuloniaTaskRunStatus.Expired,
                    _ => code,
                };
            }
        }

        return changed ? root.ToString(Formatting.None) : json;
    }

    /// <summary>
    /// 删除旧运行快照里的废弃字段（<c>preset_json_by_id</c>、节点的资源版本字段），让旧历史详情仍能打开。
    /// </summary>
    public static string UpgradeSnapshotJson(string json)
    {
        var root = TryParseObject(json);
        if (root is null)
        {
            return json;
        }

        var changed = root.Remove("preset_json_by_id");
        if (root["root_task"] is JObject rootTask)
        {
            changed |= RemoveLegacyTaskFields(rootTask);
        }

        return changed ? root.ToString(Formatting.None) : json;
    }

    /// <summary>
    /// 只读读取其他实例的运行状态：旧格式（版本号不是当前版本）直接返回 null（按“没有数据”处理），
    /// 损坏文件仍按原规则抛出。只供只读展示使用，不改磁盘。
    /// </summary>
    public static PuloniaTaskState? ReadStateOrNull(string json)
    {
        var root = TryParseObject(json);
        if (root is not null && TryGetInt(root, "schema_version", out var version)
            && version != PuloniaTaskState.CurrentSchemaVersion)
        {
            return null;
        }

        return PuloniaTaskJson.ReadState(json);
    }

    /// <summary>
    /// 加载运行状态前检查是否为旧格式（<c>schema_version</c> 不是当前版本）：
    /// 是则把 <c>state.json</c> 与备份文件移到 <c>*.legacy-v版本.bak</c> 并返回 true，调用方按空状态继续。
    /// 文件不存在、无法解析或读写失败时返回 false，交给原有流程处理。
    /// </summary>
    /// <param name="statePath">本实例的 state.json 完整路径。</param>
    /// <param name="legacyVersion">识别到的旧格式版本号。</param>
    public static bool TryResetLegacyState(string statePath, out int legacyVersion)
    {
        legacyVersion = 0;
        if (!File.Exists(statePath))
        {
            return false;
        }

        string json;
        try
        {
            using var stream = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            json = reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var root = TryParseObject(json);
        if (root is null || !TryGetInt(root, "schema_version", out var version)
            || version == PuloniaTaskState.CurrentSchemaVersion)
        {
            return false;
        }

        legacyVersion = version;
        try
        {
            var directory = Path.GetDirectoryName(statePath) ?? ".";
            var fileName = Path.GetFileName(statePath);
            var backupPath = Path.Combine(directory, $"{fileName}.legacy-v{version}.bak");
            if (File.Exists(backupPath))
            {
                backupPath = Path.Combine(directory,
                    $"{fileName}.legacy-v{version}-{DateTime.Now:yyyyMMddHHmmssfff}.bak");
            }

            File.Move(statePath, backupPath, overwrite: true);

            var oldBackup = statePath + ".bak";
            if (File.Exists(oldBackup))
            {
                var oldBackupTarget = Path.Combine(directory, $"{fileName}.bak.legacy-v{version}.bak");
                if (File.Exists(oldBackupTarget))
                {
                    File.Delete(oldBackup);
                }
                else
                {
                    File.Move(oldBackup, oldBackupTarget);
                }
            }

            Log.Warning("Pulonia 旧版运行状态（schema v{Version}）已备份为 {Backup} 并重置", version, backupPath);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Pulonia 旧版运行状态备份失败，继续按原流程读取");
            return false;
        }
    }

    private static bool RemoveLegacyTaskFields(JObject task)
    {
        var changed = task.Remove("resource_version");
        if (task["resource"] is JObject resource)
        {
            changed |= resource.Remove("approved_revision");
        }

        if (task["source"] is JObject source)
        {
            changed |= source.Remove("version");
            if (source["resource"] is JObject sourceResource)
            {
                changed |= sourceResource.Remove("approved_revision");
            }
        }

        if (task["children"] is JArray children)
        {
            foreach (var child in children.OfType<JObject>())
            {
                changed |= RemoveLegacyTaskFields(child);
            }
        }

        return changed;
    }

    private static JObject? TryParseObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var input = new StringReader(json);
            using var reader = new JsonTextReader(input)
            {
                DateParseHandling = DateParseHandling.None,
                MaxDepth = 256,
            };
            return JObject.Load(reader, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetInt(JObject root, string name, out int value)
    {
        value = 0;
        return root.TryGetValue(name, out var token)
               && token.Type == JTokenType.Integer
               && token is JValue { Value: var raw }
               && int.TryParse(raw?.ToString(), out value);
    }
}
