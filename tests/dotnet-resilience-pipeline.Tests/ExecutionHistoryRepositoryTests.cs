#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Linq;
using DotNetResiliencePipeline.Data;
using DotNetResiliencePipeline.Exceptions;
using FluentAssertions;
using Xunit;

namespace DotNetResiliencePipeline.Tests;

public class ExecutionHistoryRepositoryTests
{
    private const string PolicyId = "policy-1";
    private const string PolicyName = "TestPolicy";

    private static ExecutionRecord CreateRecord(string id, DateTime executedAt, bool isSuccess = true)
    {
        return new ExecutionRecord
        {
            ExecutionId = id,
            PolicyId = PolicyId,
            PolicyName = PolicyName,
            IsSuccess = isSuccess,
            ExecutionTimeMs = 10,
            ExecutedAt = executedAt
        };
    }

    [Fact]
    public void Record_ExceedsMaxRecords_DropsOldestRecordsFirst()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository(maxRecords: 3);
        var baseTime = DateTime.UtcNow;

        // Act
        for (var i = 0; i < 5; i++)
        {
            repository.Record(CreateRecord($"r{i}", baseTime.AddSeconds(i)));
        }

        // Assert
        repository.Count().Should().Be(3);
        repository.GetAll().Select(r => r.ExecutionId).Should().Equal("r2", "r3", "r4");
    }

    [Fact]
    public void Record_BelowMaxRecords_KeepsAllRecords()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository(maxRecords: 3);
        var baseTime = DateTime.UtcNow;

        // Act
        repository.Record(CreateRecord("r0", baseTime));
        repository.Record(CreateRecord("r1", baseTime.AddSeconds(1)));

        // Assert
        repository.GetAll().Select(r => r.ExecutionId).Should().Equal("r0", "r1");
    }

    [Fact]
    public void Constructor_NonPositiveMaxRecords_ThrowsArgumentOutOfRangeException()
    {
        // Act
        Action act = () => _ = new ExecutionHistoryRepository(maxRecords: 0);

        // Assert
        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("maxRecords");
    }

    [Fact]
    public void GetLatest_Count_ReturnsNewestRecordsInDescendingOrder()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository();
        var baseTime = DateTime.UtcNow;
        repository.Record(CreateRecord("middle", baseTime.AddSeconds(5)));
        repository.Record(CreateRecord("oldest", baseTime));
        repository.Record(CreateRecord("newest", baseTime.AddSeconds(10)));

        // Act
        var latest = repository.GetLatest(2);

        // Assert
        latest.Select(r => r.ExecutionId).Should().Equal("newest", "middle");
    }

    [Fact]
    public void GetLatest_ZeroCount_ThrowsValidationException()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository();

        // Act
        Func<object> act = () => repository.GetLatest(0);

        // Assert
        act.Should().Throw<ValidationException>();
    }

    [Fact]
    public void GetByTimeRange_RecordsAtBoundaries_AreIncluded()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository();
        var start = DateTime.UtcNow.AddMinutes(-10);
        var end = DateTime.UtcNow;
        repository.Record(CreateRecord("before", start.AddTicks(-1)));
        repository.Record(CreateRecord("atStart", start));
        repository.Record(CreateRecord("inside", start.AddMinutes(5)));
        repository.Record(CreateRecord("atEnd", end));
        repository.Record(CreateRecord("after", end.AddTicks(1)));

        // Act
        var results = repository.GetByTimeRange(start, end);

        // Assert
        results.Select(r => r.ExecutionId).Should().BeEquivalentTo("atStart", "inside", "atEnd");
    }

    [Fact]
    public void GetByTimeRange_StartAfterEnd_ThrowsValidationException()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository();
        var now = DateTime.UtcNow;

        // Act
        Func<object> act = () => repository.GetByTimeRange(now, now.AddMinutes(-1));

        // Assert
        act.Should().Throw<ValidationException>();
    }

    [Fact]
    public void GetSuccessRate_EmptyRepository_ReturnsZero()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository();

        // Act
        var rate = repository.GetSuccessRate();

        // Assert
        rate.Should().Be(0);
    }

    [Fact]
    public void DeleteOldRecords_BackdatedRecords_RemovesOnlyRecordsOutsideRetention()
    {
        // Arrange
        var repository = new ExecutionHistoryRepository(maxRetentionMinutes: 60);
        repository.Record(CreateRecord("expired", DateTime.UtcNow.AddMinutes(-120)));
        repository.Record(CreateRecord("recent", DateTime.UtcNow.AddMinutes(-30)));

        // Act
        var deleted = repository.DeleteOldRecords();

        // Assert
        deleted.Should().Be(1);
        repository.GetAll().Select(r => r.ExecutionId).Should().Equal("recent");
    }
}
