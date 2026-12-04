using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SrvSurvey.net;
using System.IO.Compression;
using System.Net;
using System.Text;
using Xunit;

namespace SrvSurvey.Tests.Eddn;

public sealed class EddnOutboxTests
{
    private static CancellationToken ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task QueueIsPersistedBeforeSendingAndSurvivesRestart()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        using (var first = outbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK))),
            () => now))
        {
            first.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(first.enqueue(queued(now)));
            Assert.True(Directory.Exists(storePath(path)));
            Assert.Equal(1, first.pendingCount);
        }

        var calls = 0;
        using var restarted = outbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }),
            () => now);
        restarted.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.Equal(1, restarted.pendingCount);

        await restarted.processDue(ct);

        Assert.Equal(1, calls);
        Assert.Equal(0, restarted.pendingCount);
        Assert.False(Directory.Exists(storePath(path)));
    }

    [Fact]
    public async Task CompanionPayloadsWithoutEventFieldSurviveRestart()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-11-10T12:00:00Z");
        var context = new EddnMessageContext(
            new EddnLocationContext("Test A", 123, [1, 2, 3]),
            horizons: true,
            odyssey: true);
        var header = EddnTransportTests.header();

        var companions = new[]
        {
            JObject.Parse("""{"timestamp":"2026-11-10T12:00:01Z","event":"Market","MarketID":3228342528,"StationName":"Port A","StarSystem":"Test A","Items":[]}"""),
            JObject.Parse("""{"timestamp":"2026-11-10T12:00:02Z","event":"Outfitting","MarketID":3228342528,"StationName":"Port A","StarSystem":"Test A","Items":[{"id":100,"Name":"hpt_beamlaser_fixed_small","BuyPrice":5000}]}"""),
            JObject.Parse("""{"timestamp":"2026-11-10T12:00:03Z","event":"Outfitting","MarketID":3228342529,"StationName":"Port B","StarSystem":"Test A","Items":[{"Name":"hpt_beamlaser_fixed_small"}]}"""),
            JObject.Parse("""{"timestamp":"2026-11-10T12:00:04Z","event":"Shipyard","MarketID":3228342528,"StationName":"Port A","StarSystem":"Test A","PriceList":[{"ShipType":"adder"}]}"""),
        };

        using (var first = outbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK))),
            () => now))
        {
            first.setEnabled(true, discardPendingWhenDisabled: false);
            for (var i = 0; i < companions.Length; i++)
            {
                Assert.True(EddnMessageSanitizer.tryBuildCompanion(
                    companions[i], context, out var prepared, out var reason), reason);
                Assert.Null(prepared!.message["event"]);
                Assert.True(first.enqueue(EddnTransport.prepare(
                    prepared.message, prepared.schemaRef, header, now.AddSeconds(i))));
            }

            Assert.Equal(4, first.pendingCount);
        }

        var deliveredSchemas = new List<string?>();
        using var restarted = outbox(
            path,
            EddnTransportTests.createTransport(async request =>
            {
                deliveredSchemas.Add(await readSchemaRef(request));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            () => now.AddMinutes(1));
        restarted.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.Equal(4, restarted.pendingCount);
        Assert.Empty(Directory.GetFiles(storePath(path), "*.bad-*"));

        await restarted.processDue(ct);

        Assert.Equal(
            [
                "https://eddn.edcd.io/schemas/commodity/3",
                "https://eddn.edcd.io/schemas/outfitting/3",
                "https://eddn.edcd.io/schemas/outfitting/2",
                "https://eddn.edcd.io/schemas/shipyard/2",
            ],
            deliveredSchemas);
        Assert.Equal(0, restarted.pendingCount);
        Assert.False(Directory.Exists(storePath(path)));
    }

    [Fact]
    public async Task StaleStationSnapshotsExpireWhileDelayedExplorationReportsPersist()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var start = DateTimeOffset.Parse("2026-11-10T12:00:00Z");
        var now = start;
        var header = EddnTransportTests.header();

        var marketMessage = JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","systemName":"Test A","stationName":"Port A","marketId":3228342528,"commodities":[],"horizons":true,"odyssey":true}
            """);
        var scanMessage = JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"Scan","StarSystem":"Test A","SystemAddress":123,"StarPos":[1,2,3],"BodyName":"Test A 1","BodyID":1,"horizons":true,"odyssey":true}
            """);
        var navRouteMessage = JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"NavRoute","Route":[{"StarSystem":"Test A","SystemAddress":123,"StarPos":[1,2,3],"StarClass":"K"}],"horizons":true,"odyssey":true}
            """);

        using (var first = outbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
            () => now))
        {
            first.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(first.enqueue(EddnTransport.prepare(
                marketMessage, "https://eddn.edcd.io/schemas/commodity/3", header, start)));
            Assert.True(first.enqueue(EddnTransport.prepare(
                scanMessage, "https://eddn.edcd.io/schemas/journal/1", header, start.AddSeconds(1))));
            Assert.True(first.enqueue(EddnTransport.prepare(
                navRouteMessage, "https://eddn.edcd.io/schemas/navroute/1", header, start.AddSeconds(2))));
            Assert.Equal(3, first.pendingCount);
        }

        // Advance clock by 12 hours: station snapshot expires on restart load, exploration & navroute remain intact.
        now = start.AddHours(12);
        var deliveredSchemas = new List<string?>();
        using var restarted = outbox(
            path,
            EddnTransportTests.createTransport(async request =>
            {
                deliveredSchemas.Add(await readSchemaRef(request));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            () => now);
        restarted.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.Equal(2, restarted.pendingCount);
        await restarted.processDue(ct);

        Assert.Equal(
            [
                "https://eddn.edcd.io/schemas/journal/1",
                "https://eddn.edcd.io/schemas/navroute/1",
            ],
            deliveredSchemas);
        Assert.Equal(0, restarted.pendingCount);
    }

    [Fact]
    public async Task StaleStationSnapshotExpiresDuringActiveQueueProcessing()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var start = DateTimeOffset.Parse("2026-11-10T12:00:00Z");
        var now = start;
        var calls = 0;

        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(EddnTransport.prepare(
            JObject.Parse("""{"timestamp":"2026-11-10T12:00:00Z","systemName":"Test A","stationName":"Port A","marketId":3228342528,"modules":["Hpt_beamlaser_fixed_small"],"horizons":true}"""),
            "https://eddn.edcd.io/schemas/outfitting/2",
            EddnTransportTests.header(),
            start)));

        now = start.AddMinutes(56);
        await queue.processDue(ct);

        Assert.Equal(0, calls);
        Assert.Equal(0, queue.pendingCount);
        Assert.False(Directory.Exists(storePath(path)));
    }

    [Fact]
    public async Task RevokedPurgeMarkerPreventsSurvivingOptOutFileFromReplaying()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var store = storePath(path);
        Directory.CreateDirectory(store);
        var now = DateTimeOffset.Parse("2026-11-10T12:00:00Z");

        var revoked = queued(now, "Revoked Port");
        var survivingFile = revoked.id.ToString("N") + ".json";
        writeQueued(store, revoked);
        await File.WriteAllTextAsync(Path.Combine(store, ".purged"), survivingFile, ct);

        var deliveredStations = new List<string?>();
        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(async request =>
            {
                deliveredStations.Add(await readStationName(request));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.Equal(0, queue.pendingCount);
        Assert.False(File.Exists(Path.Combine(store, survivingFile)));
        Assert.False(File.Exists(Path.Combine(store, ".purged")));

        Assert.True(queue.enqueue(queued(now, "Fresh Port")));
        await queue.processDue(ct);

        Assert.Equal(["Fresh Port"], deliveredStations);
    }

    [Fact]
    public async Task EnqueueDuringProcessingDrainStillTriggersDelivery()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-11-10T12:00:00Z");
        var delivered = new List<string?>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(async request =>
            {
                var call = Interlocked.Increment(ref calls);
                var station = await readStationName(request);
                lock (delivered) delivered.Add(station);
                if (call == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                }
                else
                {
                    secondDelivered.TrySetResult();
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            log: _ => { },
            utcNow: () => now,
            automaticProcessing: true);

        queue.setEnabled(true, discardPendingWhenDisabled: false, startProcessing: false);
        Assert.True(queue.enqueue(queued(now, "First Port")));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Enqueue while processDue is already active and about to exit.
        Assert.True(queue.enqueue(queued(now, "Second Port")));
        releaseFirst.TrySetResult();

        await secondDelivered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(["First Port", "Second Port"], delivered);
    }

    [Fact]
    public void EnqueuePersistsOneIndependentFilePerMessage()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK))),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.True(queue.enqueue(queued(now, "First Port")));
        var firstFile = Assert.Single(Directory.GetFiles(storePath(path), "*.json"));
        using var firstFileLease = new FileStream(
            firstFile,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        Assert.True(queue.enqueue(queued(now.AddSeconds(1), "Second Port")));
        Assert.Equal(2, Directory.GetFiles(storePath(path), "*.json").Length);
    }

    [Fact]
    public void CorruptMessageFileDoesNotBlockOtherPendingMessages()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var transport = EddnTransportTests.createTransport(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)));
        using (var first = outbox(path, transport, () => now))
        {
            first.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(first.enqueue(queued(now)));
        }

        File.WriteAllText(
            Path.Combine(storePath(path), "corrupt.json"),
            "{not valid json");
        var logs = new List<string>();
        using var restarted = new EddnOutbox(
            path,
            transport,
            logs.Add,
            () => now,
            automaticProcessing: false);
        restarted.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.Equal(1, restarted.pendingCount);
        Assert.Single(Directory.GetFiles(storePath(path), "corrupt.json.bad-*"));
        Assert.Contains(logs, line => line.Contains(
            "could not load a pending upload",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task MessageLimitLoadsOldestValidFilesFirstAndContinuesInLaterBatches()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var store = storePath(path);
        Directory.CreateDirectory(store);
        var now = DateTimeOffset.UtcNow;
        var newest = queued(now.AddSeconds(-1), "Newest Port");
        newest.id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        writeQueued(store, newest);
        var oldest = queued(now.AddSeconds(-2), "Oldest Port");
        oldest.id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        writeQueued(store, oldest);
        var logs = new List<string>();
        var deliveredStations = new List<string?>();

        using var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(async request =>
            {
                deliveredStations.Add(await readStationName(request));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            logs.Add,
            () => now,
            automaticProcessing: false,
            maximumPendingMessages: 1);
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.Equal(1, queue.pendingCount);
        Assert.Equal(2, Directory.GetFiles(store, "*.json").Length);
        Assert.Empty(Directory.GetFiles(store, "*.bad-*"));
        await queue.processDue(ct);

        Assert.Equal(new[] { "Oldest Port", "Newest Port" }, deliveredStations);
        Assert.Equal(0, queue.pendingCount);
        Assert.False(Directory.Exists(store));
        Assert.Contains(logs, line => line.Contains(
            "stopped loading pending uploads",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task StorageLimitLeavesOversizedValidFileUnchanged()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var store = storePath(path);
        Directory.CreateDirectory(store);
        writeQueued(store, queued(DateTimeOffset.UtcNow));
        var logs = new List<string>();
        var calls = 0;

        using var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }),
            logs.Add,
            automaticProcessing: false,
            maximumStoreBytes: 1);
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.Equal(0, queue.pendingCount);
        await queue.processDue(ct);

        Assert.Equal(0, calls);
        Assert.Single(Directory.GetFiles(store, "*.json"));
        Assert.Empty(Directory.GetFiles(store, "*.bad-*"));
        Assert.Contains(logs, line => line.Contains(
            "stopped loading pending uploads",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task QueuedTestSchemaIsQuarantinedInsteadOfPromotedToLive()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var store = storePath(path);
        Directory.CreateDirectory(store);
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var item = queued(now);
        item.schemaRef = "https://eddn.edcd.io/schemas/dockinggranted/1/test";
        writeQueued(store, item);

        var calls = 0;
        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        await queue.processDue(ct);

        Assert.Equal(0, calls);
        Assert.Equal(0, queue.pendingCount);
        Assert.Empty(Directory.GetFiles(store, "*.json"));
        Assert.Single(Directory.GetFiles(store, "*.bad-*"));
    }

    [Fact]
    public async Task TransientFailureWaitsAtLeastOneMinuteAndPreservesOrder()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var calls = 0;
        var logs = new List<string>();
        using var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }),
            logs.Add,
            () => now,
            automaticProcessing: false);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now, "first")));
        Assert.True(queue.enqueue(queued(now.AddSeconds(1), "second")));

        await queue.processDue(ct);

        Assert.Equal(1, calls);
        Assert.Equal(2, queue.pendingCount);
        var saved = loadSaved(path);
        Assert.True(saved[0].nextAttempt >= now.AddMinutes(1));
        Assert.Equal(now.AddSeconds(1), saved[1].nextAttempt);
        Assert.Equal(1, saved[0].attempts);
        Assert.Equal(0, saved[1].attempts);
        Assert.Contains(logs, line => line.Contains("will retry", StringComparison.Ordinal));

        await queue.processDue(ct);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RetriedHeadDoesNotBlockNewlyQueuedMessage()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var calls = 0;
        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(
                    calls == 1
                        ? HttpStatusCode.ServiceUnavailable
                        : HttpStatusCode.OK));
            }),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now, "First Port")));

        await queue.processDue(ct);
        Assert.Equal(1, calls);
        Assert.True(queue.enqueue(queued(now, "Second Port")));

        await queue.processDue(ct);
        Assert.Equal(2, calls);
        Assert.Equal(1, queue.pendingCount);

        now = now.AddMinutes(1);
        await queue.processDue(ct);

        Assert.Equal(3, calls);
        Assert.Equal(0, queue.pendingCount);
    }

    [Fact]
    public async Task SuccessLogsAreAggregatedAcrossTheFifteenMinuteWindow()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-11-10T12:00:00Z");
        var logs = new List<string>();
        using (var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK))),
            logs.Add,
            () => now,
            automaticProcessing: false))
        {
            queue.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(queue.enqueue(queued(now, "Port 1")));
            Assert.True(queue.enqueue(queued(now, "Port 2")));
            await queue.processDue(ct);

            Assert.Empty(logs);

            now = now.AddMinutes(15);
            Assert.True(queue.enqueue(queued(now, "Port 3")));
            await queue.processDue(ct);

            Assert.Single(logs);
            Assert.Contains("EDDN uploaded 2 message(s) in the previous 15-minute activity window.", logs[0]);
        }

        Assert.Equal(2, logs.Count);
        Assert.Contains("EDDN uploaded 1 message(s) in the active session window.", logs[1]);
    }

    [Fact]
    public async Task DisablingWithoutDiscardCancelsActiveUploadWithoutMutatingRetryState()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var handler = new CancelThenSucceedHandler();
        using var client = new HttpClient(handler);
        var transport = new EddnTransport(
            client,
            new Uri("https://live.example.test/upload/"));
        using var queue = outbox(path, transport, () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now)));
        var processing = queue.processDue(ct);
        await handler.Entered.WaitAsync(TimeSpan.FromSeconds(2), ct);

        queue.setEnabled(false, discardPendingWhenDisabled: false);
        await processing.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var saved = Assert.Single(loadSaved(path));
        Assert.Equal(0, saved.attempts);
        Assert.Equal(now, saved.nextAttempt);

        queue.setEnabled(true, discardPendingWhenDisabled: false);
        await queue.processDue(ct);

        Assert.Equal(2, handler.Calls);
        Assert.Equal(0, queue.pendingCount);
    }

    [Fact]
    public async Task EmptyOutboxDoesNotInvokeRuntimeGate()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var gateCalls = 0;
        using var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
            log: _ => { },
            utcNow: () => now,
            automaticProcessing: false,
            runtimeUploadAllowed: () =>
            {
                gateCalls++;
                return true;
            });
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        await queue.processDue(ct);

        Assert.Equal(0, gateCalls);
    }

    [Fact]
    public void FailedPersistDeletesOrphanedTempFile()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var store = storePath(path);
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var item = queued(now);
        // Occupy the destination message path with a directory so File.Move fails cleanly on Windows and Linux.
        Directory.CreateDirectory(Path.Combine(store, item.id.ToString("N") + ".json"));

        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);

        Assert.False(queue.enqueue(item));
        Assert.Equal(0, queue.pendingCount);
        Assert.Empty(Directory.GetFiles(store, "*.tmp"));
    }

    [Fact]
    public async Task RuntimeGateBlocksDeliveryWithoutDroppingTheQueue()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var mayUpload = false;
        var calls = 0;
        using var queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }),
            log: _ => { },
            utcNow: () => now,
            automaticProcessing: false,
            runtimeUploadAllowed: () => mayUpload);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now)));

        await queue.processDue(ct);

        Assert.Equal(0, calls);
        Assert.Equal(1, queue.pendingCount);
        Assert.True(Directory.Exists(storePath(path)));

        mayUpload = true;
        await queue.processDue(ct);

        Assert.Equal(1, calls);
        Assert.Equal(0, queue.pendingCount);
    }

    [Fact]
    public async Task RuntimeGateNeverRunsWhileTheQueueLockIsHeld()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var callbackCouldAcquireSync = false;
        EddnOutbox? queue = null;
        queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
            log: _ => { },
            utcNow: () => now,
            automaticProcessing: false,
            runtimeUploadAllowed: () =>
            {
                var inspection = Task.Run(() => queue!.hasExclusiveOwnership, ct);
                callbackCouldAcquireSync = inspection.Wait(TimeSpan.FromSeconds(1));
                return true;
            });
        using (queue)
        {
            queue.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(queue.enqueue(queued(now)));

            await queue.processDue(ct);

            Assert.True(callbackCouldAcquireSync);
        }
    }

    [Fact]
    public async Task OnlyOneProcessCanOwnAnOutboxAndContenderAcquiresOnRetry()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var transport = EddnTransportTests.createTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var secondLogs = new List<string>();
        var first = outbox(path, transport, () => now);
        var second = new EddnOutbox(
            path,
            transport,
            secondLogs.Add,
            () => now,
            automaticProcessing: false);
        try
        {
            first.setEnabled(true, discardPendingWhenDisabled: false);
            second.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(first.hasExclusiveOwnership);
            Assert.False(second.hasExclusiveOwnership);
            Assert.True(first.enqueue(queued(now, "First Port")));
            Assert.False(second.enqueue(queued(now, "Second Port")));
            Assert.Single(loadSaved(path));

            // Quiet retry while still owned produces no duplicate warning spam.
            await second.processDue(ct);
            Assert.Single(secondLogs);
            Assert.False(second.hasExclusiveOwnership);

            // Releasing the first instance lets the second take ownership on its retry tick.
            first.Dispose();
            await second.processDue(ct);

            Assert.True(second.hasExclusiveOwnership);
            Assert.Equal(0, second.pendingCount);
            Assert.Contains(secondLogs, line => line.Contains(
                "acquired the local outbox",
                StringComparison.Ordinal));
        }
        finally
        {
            second.Dispose();
            first.Dispose();
        }
    }

    [Fact]
    public void DisabledOutboxWithoutPendingStoreDoesNotContendForOwnershipLease()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var transport = EddnTransportTests.createTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var disabledLogs = new List<string>();

        using var active = outbox(path, transport, () => now);
        active.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(active.hasExclusiveOwnership);

        using var disabled = new EddnOutbox(
            path,
            transport,
            disabledLogs.Add,
            () => now,
            automaticProcessing: false);
        disabled.setEnabled(false, discardPendingWhenDisabled: true);

        Assert.False(disabled.hasExclusiveOwnership);
        Assert.Empty(disabledLogs);
    }

    [Fact]
    public async Task DisabledOwnerKeepsLeaseUntilActiveUploadStops()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var handler = new HoldAfterCancellationHandler();
        using var client = new HttpClient(handler);
        var transport = new EddnTransport(
            client,
            new Uri("https://live.example.test/upload/"));
        var first = outbox(path, transport, () => now);
        EddnOutbox? second = null;
        try
        {
            first.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(first.enqueue(queued(now)));
            var processing = first.processDue(ct);
            await handler.Entered.WaitAsync(TimeSpan.FromSeconds(2), ct);

            first.setEnabled(false, discardPendingWhenDisabled: false);
            await handler.Cancelled.WaitAsync(TimeSpan.FromSeconds(2), ct);
            second = outbox(
                path,
                EddnTransportTests.createTransport(_ =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
                () => now);
            second.setEnabled(true, discardPendingWhenDisabled: false);

            Assert.False(second.hasExclusiveOwnership);

            handler.Release();
            await processing.WaitAsync(TimeSpan.FromSeconds(2), ct);
            second.setEnabled(true, discardPendingWhenDisabled: false);

            Assert.True(second.hasExclusiveOwnership);
            Assert.Equal(1, second.pendingCount);
        }
        finally
        {
            handler.Release();
            second?.Dispose();
            first.Dispose();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UpgradeRequired)]
    public async Task PermanentGatewayRejectionIsDropped(HttpStatusCode statusCode)
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(statusCode))),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now)));

        await queue.processDue(ct);

        Assert.Equal(0, queue.pendingCount);
        Assert.False(Directory.Exists(storePath(path)));
    }

    [Fact]
    public void DisablingSharingDeletesPendingUploads()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        using var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK))),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now)));

        queue.setEnabled(false, discardPendingWhenDisabled: true);

        Assert.Equal(0, queue.pendingCount);
        Assert.False(Directory.Exists(storePath(path)));
    }

    [Fact]
    public async Task UploadAndDisableLoggingNeverRunWhileTheQueueLockIsHeld()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var logCalls = 0;
        var allLogsLockFree = true;
        EddnOutbox? queue = null;
        queue = new EddnOutbox(
            path,
            EddnTransportTests.createTransport(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            _ =>
            {
                logCalls++;
                var inspection = Task.Run(() => queue!.hasExclusiveOwnership, ct);
                allLogsLockFree &= inspection.Wait(TimeSpan.FromSeconds(1));
            },
            () => now,
            automaticProcessing: false);
        using (queue)
        {
            queue.setEnabled(true, discardPendingWhenDisabled: false);
            Assert.True(queue.enqueue(queued(now)));

            await queue.processDue(ct);
            queue.setEnabled(false, discardPendingWhenDisabled: true);

            Assert.True(logCalls >= 2);
            Assert.True(allLogsLockFree);
        }
    }

    [Fact]
    public async Task DisposeDoesNotRaceAnActiveUpload()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var now = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var enteredTransport = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTransport = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = outbox(
            path,
            EddnTransportTests.createTransport(_ =>
            {
                enteredTransport.SetResult();
                return releaseTransport.Task;
            }),
            () => now);
        queue.setEnabled(true, discardPendingWhenDisabled: false);
        Assert.True(queue.enqueue(queued(now)));
        var processing = queue.processDue(ct);
        await enteredTransport.Task;

        queue.Dispose();
        releaseTransport.SetResult(new HttpResponseMessage(HttpStatusCode.OK));

        await processing;
    }

    private static EddnOutbox outbox(
        string path,
        EddnTransport transport,
        Func<DateTimeOffset> clock)
    {
        return new EddnOutbox(
            path,
            transport,
            log: _ => { },
            utcNow: clock,
            automaticProcessing: false);
    }

    private static string storePath(string basePath) => basePath + ".d";

    private static List<EddnQueuedMessage> loadSaved(string basePath)
    {
        return Directory.EnumerateFiles(storePath(basePath), "*.json")
            .Select(path => JsonConvert.DeserializeObject<EddnQueuedMessage>(
                File.ReadAllText(path))!)
            .OrderBy(message => message.created)
            .ToList();
    }

    private static void writeQueued(string store, EddnQueuedMessage message)
    {
        File.WriteAllText(
            Path.Combine(store, message.id.ToString("N") + ".json"),
            JsonConvert.SerializeObject(message));
    }

    private static async Task<string?> readStationName(HttpRequestMessage request)
    {
        var payload = await readPayload(request);
        return payload["message"]?["StationName"]?.ToObject<string>();
    }

    private static async Task<string?> readSchemaRef(HttpRequestMessage request)
    {
        var payload = await readPayload(request);
        return payload.Value<string>("$schemaRef");
    }

    private static async Task<JObject> readPayload(HttpRequestMessage request)
    {
        var compressed = await request.Content!.ReadAsByteArrayAsync(ct);
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return JObject.Parse(await reader.ReadToEndAsync(ct));
    }

    private static EddnQueuedMessage queued(
        DateTimeOffset created,
        string stationName = "Test Port")
    {
        return new EddnQueuedMessage
        {
            id = Guid.NewGuid(),
            created = created,
            nextAttempt = created,
            schemaRef = "https://eddn.edcd.io/schemas/dockinggranted/1",
            header = EddnTransportTests.header(),
            message = new JObject
            {
                ["timestamp"] = "2026-07-28T12:00:00Z",
                ["event"] = "DockingGranted",
                ["MarketID"] = 1,
                ["StationName"] = stationName,
            },
        };
    }

    private sealed class TemporaryFolder : IDisposable
    {
        internal readonly string path = Path.Combine(
            Path.GetTempPath(),
            "SrvSurvey-EddnTests-" + Guid.NewGuid().ToString("N"));

        internal TemporaryFolder()
        {
            Directory.CreateDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private sealed class CancelThenSucceedHandler : HttpMessageHandler
    {
        private int calls;

        internal Task Entered => entered.Task;

        internal int Calls => calls;

        private readonly TaskCompletionSource entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class HoldAfterCancellationHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource cancelled = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Entered => entered.Task;

        internal Task Cancelled => cancelled.Task;

        internal void Release() => release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                await release.Task;
                throw;
            }

            throw new InvalidOperationException("The cancellation test transport completed unexpectedly.");
        }
    }
}
