// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace DotnetFencingTokens.Tests;

public sealed class SqliteSplitBrainStressTests(ITestOutputHelper output)
{
    private const int CandidateCount = 8;
    private static readonly TimeSpan RunDuration = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CompletionLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan TotalLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WriteInterval = TimeSpan.FromMilliseconds(10);

    [Theory]
    [InlineData("WAL")]
    [InlineData("DELETE")]
    public async Task EightElectorsOnSharedFile_TokensNeverRegress_TermsNeverOverlap(string journalMode)
    {
        var path = Path.Combine(Path.GetTempPath(), $"fencing-stress-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Default Timeout=30";
        var started = Stopwatch.GetTimestamp();
        try
        {
            await SetJournalModeAsync(connectionString, journalMode);
            await new SqliteLeaseStore(connectionString).EnsureSchemaAsync();

            var records = new List<WriteRecord>();
            using var resource = new FencedResource<List<WriteRecord>>(records);
            using var cts = new CancellationTokenSource(RunDuration);

            // Each candidate has its own store instance, so every operation goes through its own SQLite connection.
            var runs = Enumerable.Range(0, CandidateCount)
                .Select(i => new LeaderElector(new SqliteLeaseStore(connectionString), CandidateOptions($"node-{i}")))
                .Select(elector => elector.RunWhenLeaderAsync("shard-1", ctx => WriteWhileLeaderAsync(ctx, resource), cts.Token))
                .ToArray();

            // A run only faults if an exception escapes the elector; collect them so every run is awaited before asserting.
            var outcomes = await Task.WhenAll(runs.Select(AwaitOutcomeAsync)).WaitAsync(CompletionLimit);
            Assert.Empty(outcomes.OfType<Exception>());
            Assert.NotEmpty(records);

            var terms = new List<List<WriteRecord>>();
            foreach (var record in records)
            {
                if (terms.Count == 0 || terms[^1][0].Token != record.Token)
                {
                    terms.Add([]);
                }

                terms[^1].Add(record);
            }

            output.WriteLine($"journal={journalMode} writes={records.Count} terms={terms.Count}");

            for (var i = 0; i < terms.Count; i++)
            {
                var term = terms[i];
                var holder = term[0].Holder;
                Assert.All(term, w => Assert.Equal(holder, w.Holder));

                if (i > 0)
                {
                    var previous = terms[i - 1];
                    Assert.True(term[0].Token > previous[0].Token,
                        $"Token regressed from {previous[0].Token} to {term[0].Token}.");
                    Assert.True(term[0].At >= previous[^1].At,
                        $"Term {term[0].Token} ({holder}) started at {term[0].At:O}, before term {previous[0].Token} ({previous[0].Holder}) last wrote at {previous[^1].At:O}.");
                }
            }

            Assert.True(Stopwatch.GetElapsedTime(started) < TotalLimit);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            {
                File.Delete(file);
            }
        }
    }

    private static async Task<Exception?> AwaitOutcomeAsync(Task run)
    {
        try
        {
            await run.ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static LeaderElectionOptions CandidateOptions(string holder) => new()
    {
        HolderId = holder,
        LeaseDuration = TimeSpan.FromMilliseconds(600),
        RenewInterval = TimeSpan.FromMilliseconds(150),
        ClockSkewMargin = TimeSpan.FromMilliseconds(150),
        RetryInterval = TimeSpan.FromMilliseconds(50),
    };

    private static async Task WriteWhileLeaderAsync(LeadershipContext context, FencedResource<List<WriteRecord>> resource)
    {
        var ct = context.CancellationToken;
        var token = context.FencingToken;
        var holder = context.Lease.Holder;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await resource.UseAsync(token, (list, _) =>
                    {
                        list.Add(new WriteRecord(token, holder, TimeProvider.System.GetUtcNow()));
                        return Task.CompletedTask;
                    }, ct).ConfigureAwait(false);
                }
                catch (StaleFencingTokenException)
                {
                    // A newer term already wrote, so the fence rejected this stale leader. Expected during a takeover.
                }

                await Task.Delay(WriteInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task SetJournalModeAsync(string connectionString, string mode)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA journal_mode = {mode};";
        var actual = (string?)await command.ExecuteScalarAsync();
        Assert.Equal(mode, actual, ignoreCase: true);
    }

    private sealed record WriteRecord(long Token, string Holder, DateTimeOffset At);
}
