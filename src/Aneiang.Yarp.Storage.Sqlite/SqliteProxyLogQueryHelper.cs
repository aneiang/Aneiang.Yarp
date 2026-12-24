using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Shared WHERE-clause builder for paged history search and streaming export. Keeping the
/// two paths on one filter definition prevents "search found rows but export missed them".
/// </summary>
internal sealed class SqliteProxyLogQueryHelper
{
    private readonly HashSet<string> _columns;

    public SqliteProxyLogQueryHelper(HashSet<string> columns) => _columns = columns;

    private bool HasColumn(string name) => _columns.Contains(name);

    public string BuildWhereClause(
        string? routeId,
        string? clusterId,
        string? level,
        int? statusCodeMin,
        int? statusCodeMax,
        DateTime? startTime,
        DateTime? endTime,
        string? keyword,
        string? eventType,
        string? upstreamPath,
        string? traceId
    )
    {
        var conditions = new List<string> { "1=1" };
        if (routeId != null && HasColumn("RouteId"))
            conditions.Add("RouteId = @ri");
        if (clusterId != null && HasColumn("ClusterId"))
            conditions.Add("ClusterId = @ci");
        if (level != null)
            conditions.Add("Level = @lv");
        if (statusCodeMin != null && HasColumn("StatusCode"))
            conditions.Add("StatusCode >= @scmin");
        if (statusCodeMax != null && HasColumn("StatusCode"))
            conditions.Add("StatusCode <= @scmax");
        if (startTime != null)
            conditions.Add("Timestamp >= @st");
        if (endTime != null)
            conditions.Add("Timestamp <= @et");
        if (keyword != null)
        {
            var kwParts = new List<string>();
            if (HasColumn("UpstreamPath"))
                kwParts.Add("UpstreamPath LIKE @kw");
            if (HasColumn("TraceId"))
                kwParts.Add("TraceId LIKE @kw2");
            if (kwParts.Count > 0)
                conditions.Add($"({string.Join(" OR ", kwParts)})");
        }
        if (eventType != null && HasColumn("EventType"))
            conditions.Add("EventType = @evt");
        if (upstreamPath != null && HasColumn("UpstreamPath"))
            conditions.Add("(UpstreamPath = @up OR UpstreamPath LIKE @upq)");
        if (traceId != null && HasColumn("TraceId"))
            conditions.Add("TraceId = @tid");
        return string.Join(" AND ", conditions);
    }

    public void AddParams(
        SqliteCommand command,
        string? routeId,
        string? clusterId,
        string? level,
        int? statusCodeMin,
        int? statusCodeMax,
        DateTime? startTime,
        DateTime? endTime,
        string? keyword,
        string? eventType,
        string? upstreamPath,
        string? traceId
    )
    {
        var parameters = command.Parameters;
        if (routeId != null && HasColumn("RouteId"))
            parameters.AddWithValue("@ri", routeId);
        if (clusterId != null && HasColumn("ClusterId"))
            parameters.AddWithValue("@ci", clusterId);
        if (level != null)
            parameters.AddWithValue("@lv", level);
        if (statusCodeMin != null && HasColumn("StatusCode"))
            parameters.AddWithValue("@scmin", statusCodeMin.Value);
        if (statusCodeMax != null && HasColumn("StatusCode"))
            parameters.AddWithValue("@scmax", statusCodeMax.Value);
        if (startTime != null)
            parameters.AddWithValue("@st", startTime.Value.ToString("O"));
        if (endTime != null)
            parameters.AddWithValue("@et", endTime.Value.ToString("O"));
        if (keyword != null)
        {
            var pattern = $"%{keyword}%";
            if (HasColumn("UpstreamPath"))
                parameters.AddWithValue("@kw", pattern);
            if (HasColumn("TraceId"))
                parameters.AddWithValue("@kw2", pattern);
        }
        if (eventType != null && HasColumn("EventType"))
            parameters.AddWithValue("@evt", eventType);
        // Stored paths include the query string; match either bare path or path + '?'.
        if (upstreamPath != null && HasColumn("UpstreamPath"))
        {
            parameters.AddWithValue("@up", upstreamPath);
            parameters.AddWithValue("@upq", upstreamPath + "?%");
        }
        if (traceId != null && HasColumn("TraceId"))
            parameters.AddWithValue("@tid", traceId);
    }
}
