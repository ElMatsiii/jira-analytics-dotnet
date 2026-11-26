namespace JiraAi.Analytics.UnitTests.Messaging;

using System.Text;
using System.Text.Json;
using FluentAssertions;
using JiraAi.Analytics.Contracts.Dtos;
using JiraAi.Analytics.Domain.Models;
using JiraAi.Analytics.Domain.Services;
using JiraAi.Analytics.Infrastructure.Messaging;
using JiraAi.Analytics.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using JiraAi.Analytics.UnitTests.TestDoubles;
using Xunit;

public class AnalyticsQueryProcessorTests
{
    private readonly InMemorySnapshotRepository _snapshotRepo = new();
    private readonly InMemoryVelocityRepository _velocityRepo = new();
    private readonly IBurndownCalculator _burndownCalculator = new BurndownCalculator();
    private readonly IVelocityCalculator _velocityCalculator = new VelocityCalculator();
    private readonly IHealthScoreCalculator _healthScoreCalculator = new HealthScoreCalculator();
    private readonly IRiskDetectionEngine _riskEngine = new RiskDetectionEngine();
    private readonly IKafkaProducerWrapper _producer = Substitute.For<IKafkaProducerWrapper>();
    private readonly AnalyticsQueryProcessor _sut;

    public AnalyticsQueryProcessorTests()
    {
        var kafkaOptions = Options.Create(new KafkaOptions
        {
            ReplyTopic = "analytics.reply"
        });

        _sut = new AnalyticsQueryProcessor(
            _snapshotRepo,
            _velocityRepo,
            _burndownCalculator,
            _velocityCalculator,
            _healthScoreCalculator,
            _riskEngine,
            _producer,
            kafkaOptions,
            NullLogger<AnalyticsQueryProcessor>.Instance,
            TestSprintSync.Create(_snapshotRepo, _velocityRepo));
    }

    [Fact]
    public async Task ProcessQuery_T1_F22_01_04_ProducesReply_PreservingCorrelationIdHeader()
    {
        // Arrange
        await _snapshotRepo.UpsertSnapshotAsync(new SprintSnapshotDocument
        {
            SprintId = "sprint-query-1",
            ProjectId = "proj-1",
            TotalStoryPoints = 40,
            CompletedStoryPoints = 20,
            RemainingStoryPoints = 20
        });

        var queryJson = JsonSerializer.Serialize(new AnalyticsQueryDto
        {
            QueryId = "q-1",
            CorrelationId = "corr-header-123",
            SprintId = "sprint-query-1",
            QueryType = "BURNDOWN"
        });

        // Act
        var result = await _sut.ProcessQueryAsync(queryJson, correlationIdHeader: "corr-header-123");

        // Assert
        result.Should().BeTrue();
        await _producer.Received(1).ProduceAsync(
            "analytics.reply",
            "sprint-query-1",
            Arg.Is<string>(json => json.Contains("\"correlationId\":\"corr-header-123\"") && json.Contains("\"status\":\"SUCCESS\"")),
            Arg.Is<IDictionary<string, byte[]>>(headers =>
                headers.ContainsKey("kafka_correlationId") &&
                Encoding.UTF8.GetString(headers["kafka_correlationId"]) == "corr-header-123"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ComputeReply_T2_F22_01_UninitializedSprint_ReturnsZeroedMetricsAndStatusSuccess()
    {
        var query = new AnalyticsQueryDto
        {
            QueryId = "q-init",
            CorrelationId = "corr-init",
            SprintId = "sprint-nonexistent",
            QueryType = "BURNDOWN"
        };

        var reply = await _sut.ComputeReplyAsync(query, "corr-init");

        reply.Should().NotBeNull();
        reply.Status.Should().Be("SUCCESS");
        reply.TotalPoints.Should().Be(0);
        reply.CompletedPoints.Should().Be(0);
        reply.RemainingPoints.Should().Be(0);
        reply.HealthScore.Should().Be(100.0);
        reply.Diagnostics.Should().Contain(d => d.Contains("INITIALIZING"));
        reply.BurndownData.Should().NotBeNull();
    }

    [Fact]
    public async Task ProcessQuery_T2_F22_02_MissingCorrelationId_GeneratesFallbackUUID()
    {
        var queryJson = JsonSerializer.Serialize(new AnalyticsQueryDto
        {
            QueryId = "q-no-corr",
            SprintId = "sprint-default",
            QueryType = "BURNDOWN"
        });

        var result = await _sut.ProcessQueryAsync(queryJson, correlationIdHeader: null);
        result.Should().BeTrue();

        await _producer.Received(1).ProduceAsync(
            "analytics.reply",
            "sprint-default",
            Arg.Is<string>(json => !string.IsNullOrEmpty(json)),
            Arg.Is<IDictionary<string, byte[]>>(headers =>
                headers.ContainsKey("kafka_correlationId") && headers["kafka_correlationId"].Length > 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessQuery_T2_F22_04_EmptyQueryJson_ReturnsFalseGracefully()
    {
        var result = await _sut.ProcessQueryAsync("");
        result.Should().BeFalse();

        var wsResult = await _sut.ProcessQueryAsync("   ");
        wsResult.Should().BeFalse();
    }

    [Fact]
    public async Task ComputeReply_T2_F22_05_UnrecognizedQueryType_AppendsWarningInDiagnostics()
    {
        var query = new AnalyticsQueryDto
        {
            QueryId = "q-unknown",
            CorrelationId = "corr-unk",
            SprintId = "sprint-unk",
            QueryType = "SOME_CUSTOM_UNRECOGNIZED_QUERY"
        };

        var reply = await _sut.ComputeReplyAsync(query, "corr-unk");
        reply.Diagnostics.Should().Contain(d => d.Contains("Unrecognized queryType"));
    }

    [Fact]
    public async Task ComputeReply_ProjectTrend_ReturnsVelocityHistoryOldestFirst()
    {
        // Arrange
        var projectId = "proj-trend-1";
        await _velocityRepo.RecordVelocityAsync(new VelocityRecordDocument
        {
            ProjectId = projectId,
            SprintId = "sprint-old",
            SprintName = "Sprint 1",
            CommittedStoryPoints = 30,
            CompletedStoryPoints = 25,
            CompletedDate = DateTime.UtcNow.AddDays(-20)
        });
        await _velocityRepo.RecordVelocityAsync(new VelocityRecordDocument
        {
            ProjectId = projectId,
            SprintId = "sprint-new",
            SprintName = "Sprint 2",
            CommittedStoryPoints = 35,
            CompletedStoryPoints = 32,
            CompletedDate = DateTime.UtcNow.AddDays(-5)
        });

        var query = new AnalyticsQueryDto
        {
            QueryId = "q-trend-1",
            CorrelationId = "corr-trend-1",
            ProjectId = projectId,
            QueryType = "PROJECT_TREND"
        };

        // Act
        var reply = await _sut.ComputeReplyAsync(query, "corr-trend-1");

        // Assert
        reply.Should().NotBeNull();
        reply.Status.Should().Be("SUCCESS");
        reply.QueryType.Should().Be("PROJECT_TREND");
        reply.ProjectId.Should().Be(projectId);
        reply.SprintId.Should().BeNull();
        reply.VelocityHistory.Should().NotBeNull();
        reply.VelocityHistory!.Count.Should().Be(2);
        reply.VelocityHistory[0].SprintName.Should().Be("Sprint 1");
        reply.VelocityHistory[1].SprintName.Should().Be("Sprint 2");
        reply.TotalPoints.Should().Be(65);
        reply.CompletedPoints.Should().Be(57);
        reply.Velocity.Should().Be(28.5);
    }

    [Fact]
    public async Task ProcessQuery_ProjectTrend_ProducesReplyWithProjectIdKey()
    {
        // Arrange
        var projectId = "proj-trend-key";
        var queryJson = JsonSerializer.Serialize(new AnalyticsQueryDto
        {
            QueryId = "q-key",
            CorrelationId = "corr-key-456",
            ProjectId = projectId,
            QueryType = "PROJECT_TREND"
        });

        // Act
        var result = await _sut.ProcessQueryAsync(queryJson, correlationIdHeader: "corr-key-456");

        // Assert
        result.Should().BeTrue();
        await _producer.Received(1).ProduceAsync(
            "analytics.reply",
            projectId,
            Arg.Is<string>(json => json.Contains("\"queryType\":\"PROJECT_TREND\"") && json.Contains("\"projectId\":\"proj-trend-key\"")),
            Arg.Any<IDictionary<string, byte[]>>(),
            Arg.Any<CancellationToken>());
    }
}
