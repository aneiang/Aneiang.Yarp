using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>SQLite implementation of <see cref="IAutoMitigationRepository"/>.</summary>
public sealed class SqliteAutoMitigationRepository : IAutoMitigationRepository
{
    private const string PolicyColumns =
        "Id, Name, Enabled, ScopeKind, Scope, ClusterId, Trigger, Threshold, WindowSeconds,"
        + " ForSeconds, MinSamples, Action, ActionValue, MaxStepPercent, CooldownSeconds,"
        + " DryRun, CreatedBy, CreatedAt, LastExecutedAt, LastAction";

    private const string ActionColumns =
        "Id, PolicyId, ScopeKind, Scope, Action, Target, Mode, Success, Message, MetricValue,"
        + " BeforeVersion, AfterVersion, DetailsJson, ExecutedAt";

    private readonly SqliteConnectionFactory _connections;

    public SqliteAutoMitigationRepository(SqliteConnectionFactory connections)
    {
        _connections = connections;
    }

    public async Task<List<AutoMitigationPolicyEntity>> ListPoliciesAsync(
        CancellationToken ct = default
    )
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {PolicyColumns} FROM auto_mitigation_policies ORDER BY CreatedAt DESC";
        var list = new List<AutoMitigationPolicyEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(MapPolicy(reader));
        return list;
    }

    public async Task<AutoMitigationPolicyEntity?> GetPolicyAsync(
        string id,
        CancellationToken ct = default
    )
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyColumns} FROM auto_mitigation_policies WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapPolicy(reader) : null;
    }

    public async Task SavePolicyAsync(
        AutoMitigationPolicyEntity policy,
        CancellationToken ct = default
    )
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO auto_mitigation_policies
                (Id, Name, Enabled, ScopeKind, Scope, ClusterId, Trigger, Threshold,
                 WindowSeconds, ForSeconds, MinSamples, Action, ActionValue, MaxStepPercent,
                 CooldownSeconds, DryRun, CreatedBy, CreatedAt, LastExecutedAt, LastAction)
            VALUES
                (@id, @name, @enabled, @scopeKind, @scope, @cluster, @trigger, @threshold,
                 @window, @forSeconds, @minSamples, @action, @actionValue, @maxStep,
                 @cooldown, @dryRun, @createdBy, @createdAt, @lastExecutedAt, @lastAction)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                Enabled = excluded.Enabled,
                ScopeKind = excluded.ScopeKind,
                Scope = excluded.Scope,
                ClusterId = excluded.ClusterId,
                Trigger = excluded.Trigger,
                Threshold = excluded.Threshold,
                WindowSeconds = excluded.WindowSeconds,
                ForSeconds = excluded.ForSeconds,
                MinSamples = excluded.MinSamples,
                Action = excluded.Action,
                ActionValue = excluded.ActionValue,
                MaxStepPercent = excluded.MaxStepPercent,
                CooldownSeconds = excluded.CooldownSeconds,
                DryRun = excluded.DryRun,
                LastExecutedAt = excluded.LastExecutedAt,
                LastAction = excluded.LastAction
            """;
        BindPolicy(cmd, policy);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> DeletePolicyAsync(string id, CancellationToken ct = default)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM auto_mitigation_policies WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<long> AppendActionAsync(
        AutoMitigationActionEntity action,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(action.ExecutedAt))
            action.ExecutedAt = DateTime.Now.ToString("O");
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO auto_mitigation_actions
                (PolicyId, ScopeKind, Scope, Action, Target, Mode, Success, Message,
                 MetricValue, BeforeVersion, AfterVersion, DetailsJson, ExecutedAt)
            VALUES
                (@policyId, @scopeKind, @scope, @action, @target, @mode, @success, @message,
                 @metric, @before, @after, @details, @executedAt);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@policyId", action.PolicyId);
        cmd.Parameters.AddWithValue("@scopeKind", action.ScopeKind);
        cmd.Parameters.AddWithValue("@scope", (object?)action.Scope ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@action", action.Action);
        cmd.Parameters.AddWithValue("@target", (object?)action.Target ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@mode", action.Mode);
        cmd.Parameters.AddWithValue("@success", action.Success ? 1 : 0);
        cmd.Parameters.AddWithValue("@message", (object?)action.Message ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@metric", (object?)action.MetricValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@before", (object?)action.BeforeVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@after", (object?)action.AfterVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@details", (object?)action.DetailsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@executedAt", action.ExecutedAt);
        var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        action.Id = id;
        return id;
    }

    public async Task<List<AutoMitigationActionEntity>> ListActionsAsync(
        string? policyId = null,
        int limit = 100,
        CancellationToken ct = default
    )
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var where = policyId is null ? "1=1" : "PolicyId = @policyId";
        if (policyId is not null)
            cmd.Parameters.AddWithValue("@policyId", policyId);
        cmd.CommandText = $"""
            SELECT {ActionColumns}
            FROM auto_mitigation_actions
            WHERE {where}
            ORDER BY Id DESC
            LIMIT @lim
            """;
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 500));
        var list = new List<AutoMitigationActionEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(MapAction(reader));
        return list;
    }

    private static void BindPolicy(SqliteCommand cmd, AutoMitigationPolicyEntity policy)
    {
        cmd.Parameters.AddWithValue("@id", policy.Id);
        cmd.Parameters.AddWithValue("@name", policy.Name);
        cmd.Parameters.AddWithValue("@enabled", policy.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@scopeKind", policy.ScopeKind);
        cmd.Parameters.AddWithValue("@scope", (object?)policy.Scope ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cluster", (object?)policy.ClusterId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@trigger", policy.Trigger);
        cmd.Parameters.AddWithValue("@threshold", policy.Threshold);
        cmd.Parameters.AddWithValue("@window", policy.WindowSeconds);
        cmd.Parameters.AddWithValue("@forSeconds", policy.ForSeconds);
        cmd.Parameters.AddWithValue("@minSamples", policy.MinSamples);
        cmd.Parameters.AddWithValue("@action", policy.Action);
        cmd.Parameters.AddWithValue("@actionValue", (object?)policy.ActionValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@maxStep", policy.MaxStepPercent);
        cmd.Parameters.AddWithValue("@cooldown", policy.CooldownSeconds);
        cmd.Parameters.AddWithValue("@dryRun", policy.DryRun ? 1 : 0);
        cmd.Parameters.AddWithValue("@createdBy", policy.CreatedBy);
        cmd.Parameters.AddWithValue("@createdAt", policy.CreatedAt);
        cmd.Parameters.AddWithValue(
            "@lastExecutedAt",
            (object?)policy.LastExecutedAt ?? DBNull.Value
        );
        cmd.Parameters.AddWithValue("@lastAction", (object?)policy.LastAction ?? DBNull.Value);
    }

    private static AutoMitigationPolicyEntity MapPolicy(SqliteDataReader r) =>
        new()
        {
            Id = r.GetString(0),
            Name = r.GetString(1),
            Enabled = r.GetInt32(2) == 1,
            ScopeKind = r.GetString(3),
            Scope = r.IsDBNull(4) ? null : r.GetString(4),
            ClusterId = r.IsDBNull(5) ? null : r.GetString(5),
            Trigger = r.GetString(6),
            Threshold = r.GetDouble(7),
            WindowSeconds = r.GetInt32(8),
            ForSeconds = r.GetInt32(9),
            MinSamples = r.GetInt32(10),
            Action = r.GetString(11),
            ActionValue = r.IsDBNull(12) ? null : r.GetString(12),
            MaxStepPercent = r.GetInt32(13),
            CooldownSeconds = r.GetInt32(14),
            DryRun = r.GetInt32(15) == 1,
            CreatedBy = r.GetString(16),
            CreatedAt = r.GetString(17),
            LastExecutedAt = r.IsDBNull(18) ? null : r.GetString(18),
            LastAction = r.IsDBNull(19) ? null : r.GetString(19),
        };

    private static AutoMitigationActionEntity MapAction(SqliteDataReader r) =>
        new()
        {
            Id = r.GetInt64(0),
            PolicyId = r.GetString(1),
            ScopeKind = r.GetString(2),
            Scope = r.IsDBNull(3) ? null : r.GetString(3),
            Action = r.GetString(4),
            Target = r.IsDBNull(5) ? null : r.GetString(5),
            Mode = r.GetString(6),
            Success = r.GetInt32(7) == 1,
            Message = r.IsDBNull(8) ? null : r.GetString(8),
            MetricValue = r.IsDBNull(9) ? null : r.GetDouble(9),
            BeforeVersion = r.IsDBNull(10) ? null : r.GetInt64(10),
            AfterVersion = r.IsDBNull(11) ? null : r.GetInt64(11),
            DetailsJson = r.IsDBNull(12) ? null : r.GetString(12),
            ExecutedAt = r.GetString(13),
        };
}
