namespace JiraAi.Analytics.Infrastructure.Messaging;

using System.Text;
using System.Text.Json;
using JiraAi.Analytics.Contracts.Dtos;
using JiraAi.Analytics.Domain.Models;
using JiraAi.Analytics.Domain.Repositories;
using JiraAi.Analytics.Domain.Services;
using JiraAi.Analytics.Infrastructure.Sprints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public interface IAnalyticsQueryProcessor
{
    Task<bool> ProcessQueryAsync(
        string queryJson,
        string? correlationIdHeader = null,
        CancellationToken cancellationToken = default);

    Task<AnalyticsReplyDto> ComputeReplyAsync(
        AnalyticsQueryDto query,
        string correlationId,
        CancellationToken cancellationToken = default);
}

public class AnalyticsQueryProcessor : IAnalyticsQueryProcessor
{
    private readonly ISnapshotRepository _snapshotRepository;
    private readonly IVelocityRepository _velocityRepository;
    private readonly IBurndownCalculator _burndownCalculator;
    private readonly IVelocityCalculator _velocityCalculator;
    private readonly IHealthScoreCalculator _healthScoreCalculator;
    private readonly IRiskDetectionEngine _riskEngine;
    private readonly IKafkaProducerWrapper _producer;
    private readonly KafkaOptions _kafkaOptions;
    private readonly ILogger<AnalyticsQueryProcessor> _logger;
    private readonly ISprintSnapshotSynchronizer _sprintSync;

    private static readonly HashSet<string> ValidQueryTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BURNDOWN",
        "VELOCITY",
        "SPRINT_HEALTH",
        "FULL_DIAGNOSTIC",
        "BURNDOWN_SNAPSHOT",
        "VELOCITY_FORECAST",
        "SPRINT_HEALTH_AUDIT",
        "PROJECT_TREND"
    };

    public AnalyticsQueryProcessor(
        ISnapshotRepository snapshotRepository,
        IVelocityRepository velocityRepository,
        IBurndownCalculator burndownCalculator,
        IVelocityCalculator velocityCalculator,
        IHealthScoreCalculator healthScoreCalculator,
        IRiskDetectionEngine riskEngine,
        IKafkaProducerWrapper producer,
        IOptions<KafkaOptions> kafkaOptions,
        ILogger<AnalyticsQueryProcessor> logger,
        ISprintSnapshotSynchronizer sprintSync)
    {
        _sprintSync = sprintSync ?? throw new ArgumentNullException(nameof(sprintSync));
        _snapshotRepository = snapshotRepository ?? throw new ArgumentNullException(nameof(snapshotRepository));
        _velocityRepository = velocityRepository ?? throw new ArgumentNullException(nameof(velocityRepository));
        _burndownCalculator = burndownCalculator ?? throw new ArgumentNullException(nameof(burndownCalculator));
        _velocityCalculator = velocityCalculator ?? throw new ArgumentNullException(nameof(velocityCalculator));
        _healthScoreCalculator = healthScoreCalculator ?? throw new ArgumentNullException(nameof(healthScoreCalculator));
        _riskEngine = riskEngine ?? throw new ArgumentNullException(nameof(riskEngine));
        _producer = producer ?? throw new ArgumentNullException(nameof(producer));
        _kafkaOptions = kafkaOptions?.Value ?? new KafkaOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<bool> ProcessQueryAsync(
        string queryJson,
        string? correlationIdHeader = null,
        CancellationToken cancellationToken = default)
    {
        // T2-F22-04: Empty or null query payload does not throw NullReferenceException
        if (string.IsNullOrWhiteSpace(queryJson))
        {
            _logger.LogWarning("Received empty or null analytics query.");
            return false;
        }

        AnalyticsQueryDto? query;
        try
        {
            query = JsonSerializer.Deserialize<AnalyticsQueryDto>(queryJson);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize analytics.query payload: {Json}", queryJson);
            return false;
        }

        if (query == null)
        {
            _logger.LogWarning("Deserialized analytics query is null.");
            return false;
        }

        // T1-F22-02 & T2-F22-02: Read correlationId from header, fallback to body, fallback to generated UUID
        var correlationId = !string.IsNullOrWhiteSpace(correlationIdHeader)
            ? correlationIdHeader
            : (!string.IsNullOrWhiteSpace(query.CorrelationId)
                ? query.CorrelationId
                : Guid.NewGuid().ToString());

        var replyDto = await ComputeReplyAsync(query, correlationId, cancellationToken);
        var replyJson = JsonSerializer.Serialize(replyDto);
        var replyTopic = !string.IsNullOrWhiteSpace(query.ReplyTopic) ? query.ReplyTopic : _kafkaOptions.ReplyTopic;

        // T1-F22-04: Produce reply preserving kafka_correlationId in headers
        var headers = new Dictionary<string, byte[]>
        {
            { "kafka_correlationId", Encoding.UTF8.GetBytes(correlationId) }
        };

        var messageKey = !string.IsNullOrWhiteSpace(query.SprintId)
            ? query.SprintId
            : (!string.IsNullOrWhiteSpace(query.ProjectId) ? query.ProjectId : correlationId);

        // T2-F22-03: Retries inside producer or with Polly
        int attempts = 0;
        while (attempts < 3)
        {
            attempts++;
            try
            {
                await _producer.ProduceAsync(replyTopic, messageKey, replyJson, headers, cancellationToken);
                _logger.LogInformation(
                    "Published analytics reply for key {MessageKey} (correlationId: {CorrelationId}) to topic {Topic}",
                    messageKey, correlationId, replyTopic);
                return true;
            }
            catch (Exception ex) when (attempts < 3)
            {
                _logger.LogWarning(ex, "Attempt {Attempt} to publish analytics.reply failed, retrying...", attempts);
                await Task.Delay(200 * attempts, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish analytics.reply after {Attempts} attempts.", attempts);
                throw;
            }
        }

        return false;
    }

    public async Task<AnalyticsReplyDto> ComputeReplyAsync(
        AnalyticsQueryDto query,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (string.Equals(query.QueryType, "PROJECT_TREND", StringComparison.OrdinalIgnoreCase))
        {
            return await ComputeProjectTrendReplyAsync(query, correlationId, cancellationToken);
        }

        bool isUnrecognizedType = !string.IsNullOrWhiteSpace(query.QueryType) &&
            !ValidQueryTypes.Contains(query.QueryType);

        var snapshot = await _snapshotRepository.GetBySprintIdAsync(query.SprintId, cancellationToken);

        // T2-F22-01: Query for sprint with no data returns valid reply with zeroed metrics and status SUCCESS
        bool isInitializing = false;
        if (snapshot == null)
        {
            // Not persisted: only events create stored snapshots. Dates come from MS2 when available.
            isInitializing = true;
            snapshot = await _sprintSync.CreateSnapshotAsync(query.SprintId, query.ProjectId ?? string.Empty, cancellationToken);
        }
        else if (await _sprintSync.SynchronizeAsync(snapshot, cancellationToken))
        {
            // Real dates/status from MS2 (and closure + velocity when the sprint was completed).
            await _snapshotRepository.UpsertSnapshotAsync(snapshot, cancellationToken);
        }

        var burndownData = _burndownCalculator.CalculateBurndownSeries(snapshot);
        var velocityHistory = await _velocityRepository.GetRecentCompletedSprintsAsync(
            snapshot.ProjectId, 3, cancellationToken);

        var velocity = _velocityCalculator.CalculateRollingVelocity(velocityHistory);
        var velocitySampleSize = VelocityCalculator.RollingSampleSize(velocityHistory);
        var healthScore = _healthScoreCalculator.CalculateHealthScore(snapshot);
        var healthStatus = SprintHealthRules.Classify(snapshot, healthScore);
        var (diagnostics, recommendations) = _riskEngine.GenerateDiagnosticsAndRecommendations(snapshot);

        if (isInitializing)
        {
            diagnostics.Clear();
            diagnostics.Add("Sprint is INITIALIZING: No committed issues or snapshots have been recorded yet.");
            recommendations.Clear();
            recommendations.Add("Assign issues to sprint and establish initial story point commitment.");
        }

        // T2-F22-05: Unrecognized queryType returns diagnostic warning
        if (isUnrecognizedType)
        {
            diagnostics.Add($"Warning: Unrecognized queryType '{query.QueryType}'. Computed full standard analytics.");
        }

        return new AnalyticsReplyDto
        {
            ReplyId = Guid.NewGuid().ToString(),
            CorrelationId = correlationId,
            SprintId = query.SprintId,
            Status = "SUCCESS",
            ErrorMessage = null,
            TotalPoints = snapshot.TotalStoryPoints,
            CompletedPoints = snapshot.CompletedStoryPoints,
            RemainingPoints = snapshot.RemainingStoryPoints,
            Velocity = velocity,
            VelocitySampleSize = velocitySampleSize,
            HealthScore = healthScore,
            HealthStatus = SprintHealthRules.ToWireValue(healthStatus),
            BurndownData = ToDtos(burndownData),
            Diagnostics = diagnostics,
            Recommendations = recommendations,
            Timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };
    }

    private async Task<AnalyticsReplyDto> ComputeProjectTrendReplyAsync(
        AnalyticsQueryDto query,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var projectId = query.ProjectId ?? string.Empty;
        var history = await _velocityRepository.GetRecentCompletedSprintsAsync(projectId, 100, cancellationToken);
        var oldestFirst = history.OrderBy(v => v.CompletedDate).ToList();

        var velocityHistoryDtos = oldestFirst.Select(v => new VelocityHistoryItemDto
        {
            SprintId = v.SprintId,
            SprintName = v.SprintName,
            CommittedStoryPoints = v.CommittedStoryPoints,
            CompletedStoryPoints = v.CompletedStoryPoints,
            CompletedDate = v.CompletedDate.ToString("yyyy-MM-ddTHH:mm:ssZ")
        }).ToList();

        var rollingHistory = history.Take(3).ToList();
        var velocity = _velocityCalculator.CalculateRollingVelocity(rollingHistory);
        var velocitySampleSize = VelocityCalculator.RollingSampleSize(rollingHistory);

        var totalCommitted = oldestFirst.Sum(x => x.CommittedStoryPoints);
        var totalCompleted = oldestFirst.Sum(x => x.CompletedStoryPoints);

        var diagnostics = new List<string>();
        var recommendations = new List<string>();

        if (velocityHistoryDtos.Count == 0)
        {
            diagnostics.Add("El proyecto aun no tiene sprints cerrados para calcular la tendencia de velocidad.");
            recommendations.Add("Completa al menos un sprint para generar metricas historicas de velocidad y prediccion.");
        }
        else
        {
            diagnostics.Add($"Historial de {velocityHistoryDtos.Count} sprint(s) completado(s). Velocidad promedio reciente: {velocity:F1} SP.");
            if (velocitySampleSize >= 3)
            {
                recommendations.Add("Se cuenta con suficiente muestra historica para estimar con alta confianza la capacidad de futuros sprints.");
            }
            else
            {
                recommendations.Add("Se recomienda completar al menos 3 sprints para estabilizar el calculo de velocidad predictiva.");
            }
        }

        return new AnalyticsReplyDto
        {
            ReplyId = Guid.NewGuid().ToString(),
            CorrelationId = correlationId,
            ProjectId = projectId,
            SprintId = !string.IsNullOrWhiteSpace(query.SprintId) ? query.SprintId : null,
            QueryType = "PROJECT_TREND",
            Status = "SUCCESS",
            ErrorMessage = null,
            TotalPoints = totalCommitted,
            CompletedPoints = totalCompleted,
            RemainingPoints = Math.Max(0, totalCommitted - totalCompleted),
            Velocity = velocity,
            VelocitySampleSize = velocitySampleSize,
            HealthScore = 100.0,
            HealthStatus = "HEALTHY",
            BurndownData = new List<BurndownPointDto>(),
            Diagnostics = diagnostics,
            Recommendations = recommendations,
            VelocityHistory = velocityHistoryDtos,
            Timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };
    }

    /// <summary>MS3's burndown series → analytics.reply wire DTOs (Kafka edge).</summary>
    /// <remarks>Days that have not happened yet keep actualRemaining = null, so the real line ends today.</remarks>
    public static List<BurndownPointDto> ToDtos(IReadOnlyList<BurndownPoint> points) =>
        points.Select(ToDto).ToList();

    public static BurndownPointDto ToDto(BurndownPoint point) => new()
    {
        Date = point.Date,
        DayIndex = point.DayIndex,
        IdealRemaining = point.IdealRemaining,
        ActualRemaining = point.ActualRemaining,
        CompletedOnDay = point.CompletedOnDay
    };
}
